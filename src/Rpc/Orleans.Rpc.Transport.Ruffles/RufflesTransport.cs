using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Granville.Rpc.Configuration;
using Granville.Rpc;
using Ruffles;
using Ruffles.Configuration;
using Ruffles.Connections;
using Ruffles.Core;
using Ruffles.Channeling;

namespace Granville.Rpc.Transport.Ruffles
{
    /// <summary>
    /// Ruffles implementation of IRpcTransport.
    /// </summary>
    public class RufflesTransport : IRpcTransport
    {
        // Channel indices into SocketConfig.ChannelTypes, shared by StartAsync and ConnectAsync
        // (both sides must agree on the mapping) and by the RpcDeliveryMode -> channel mapping below.
        private const byte ReliableChannel = 0;
        private const byte UnreliableChannel = 1;
        private const byte ReliableOrderedChannel = 2;

        private static byte ToChannelId(RpcDeliveryMode deliveryMode) => deliveryMode switch
        {
            RpcDeliveryMode.Unreliable => UnreliableChannel,
            RpcDeliveryMode.Reliable => ReliableChannel,
            RpcDeliveryMode.ReliableOrdered => ReliableOrderedChannel,
            _ => throw new ArgumentOutOfRangeException(nameof(deliveryMode), deliveryMode, null)
        };

        private readonly ILogger<RufflesTransport> _logger;
        private readonly RpcTransportOptions _options;
        private RuffleSocket _socket;
        private bool _disposed;
        private readonly ConcurrentDictionary<ulong, Connection> _connections = new();
        private readonly ConcurrentDictionary<string, ulong> _connectionIdMap = new();
        private readonly ConcurrentDictionary<IPEndPoint, ulong> _endpointToConnection = new();
        private CancellationTokenSource _pollCancellation;
        // Dedicated thread that blocks on the socket's synchronization event instead of a
        // fixed-interval poll loop (ROADMAP 1.4 / D8) - see PollEventsLoop.
        private Thread _pollThread;

        public event EventHandler<RpcDataReceivedEventArgs> DataReceived;
        public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished;
        public event EventHandler<RpcConnectionEventArgs> ConnectionClosed;

        public RufflesTransport(ILogger<RufflesTransport> logger, IOptions<RpcTransportOptions> options)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        {
            if (_socket != null)
            {
                throw new InvalidOperationException("Transport is already started.");
            }

            var config = new SocketConfig
            {
                DualListenPort = endpoint.Port,
                IPv4ListenAddress = endpoint.Address,
                ChallengeDifficulty = 0, // Disable challenge for simplicity
                // Indices must match ReliableChannel/UnreliableChannel/ReliableOrderedChannel above.
                // Reliable uses the fragmented variant: unlike LiteNetLib (which transparently
                // fragments/reassembles large reliable messages internally), Ruffles only
                // supports messages up to the connection MTU on non-fragmented channel types -
                // anything bigger (e.g. a manifest-heavy handshake payload, routinely tens of KB)
                // would otherwise be silently rejected at send time. There is no ordered+
                // fragmented channel type in Ruffles, so ReliableOrdered instead relies on the
                // raised MinimumMTU/MaximumMTU below to cover realistic RPC payload sizes without
                // needing fragmentation, preserving true in-order delivery semantics.
                ChannelTypes = new ChannelType[]
                {
                    ChannelType.ReliableFragmented,
                    ChannelType.Unreliable,
                    ChannelType.ReliableOrdered
                },
                UseSimulator = false,
                AllowUnconnectedMessages = false,
                EnableTimeouts = true,
                HeartbeatDelay = 5000, // 5 seconds
                HandshakeTimeout = 5000, // 5 seconds
                ConnectionRequestTimeout = 5000, // 5 seconds
                HandshakeResendDelay = 500,
                MaxHandshakeResends = 10,
                MaxFragments = 512,
                MaxBufferSize = 1024 * 1024, // 1MB
                // Fixed (not grown via path-MTU discovery, which we don't enable) at a size
                // that comfortably covers realistic RPC payloads - including handshake messages,
                // which carry the full grain interface/assembly manifest and routinely run into
                // the tens of KB - up to RpcTransportOptions.MaxPacketSize's default of 64KB.
                // Without this, MTU sits at Ruffles' own default of 512 bytes forever (it only
                // grows via EnablePathMTU, which is off), and the non-fragmented ReliableOrdered
                // channel would reject anything past that.
                MinimumMTU = 65000,
                MaximumMTU = 65000,
                ReliabilityWindowSize = 512,
                ReliableAckFlowWindowSize = 1024,
                ReliabilityMaxResendAttempts = _options.ReliableRetryCount,
                ReliabilityResendRoundtripMultiplier = 1.2,
                ReliabilityMinPacketResendDelay = _options.ReliableRetryTimeoutMs,
                ReliabilityMinAckResendDelay = 100,
                EnableChannelUpdates = true,
                LogicDelay = 0,
                ProcessingQueueSize = 1024,
                HeapMemoryPoolSize = 1024,
                MemoryWrapperPoolSize = 1024,
                EventQueueSize = 1024,
                // Signal a dedicated AutoResetEvent whenever a new event is published, so the
                // dispatch thread can block-wait instead of polling on a fixed delay (ROADMAP
                // 1.4 / D8). We don't use Ruffles' SynchronizationContext-based callbacks
                // (EnableSyncronizedCallbacks), so disable them to skip that per-event lock.
                EnableSyncronizationEvent = true,
                EnableSyncronizedCallbacks = false
            };

            _socket = new RuffleSocket(config);

            // NOTE: without this, RuffleSocket.IsRunning stays false forever, which makes
            // RuffleSocket.Poll() unconditionally return NetworkEventType.Nothing and the
            // underlying UDP socket never gets bound - i.e. the transport silently does nothing.
            // This was a pre-existing gap (this transport predates any test coverage exercising
            // it end-to-end); fixed here because it blocks the event-driven dispatch loop below
            // from ever having anything to dispatch.
            if (!_socket.Start())
            {
                _socket = null;
                throw new InvalidOperationException($"Failed to start Ruffles socket on {endpoint}");
            }

            _logger.LogInformation("Ruffles transport started on {Endpoint}", endpoint);

            StartPollThread();

            return Task.CompletedTask;
        }

        public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
        {
            if (_socket != null)
            {
                throw new InvalidOperationException("Transport is already started.");
            }

            var config = new SocketConfig
            {
                ChallengeDifficulty = 0,
                // Indices must match ReliableChannel/UnreliableChannel/ReliableOrderedChannel above,
                // and must be identical to the server's StartAsync config.
                // Reliable uses the fragmented variant: unlike LiteNetLib (which transparently
                // fragments/reassembles large reliable messages internally), Ruffles only
                // supports messages up to the connection MTU on non-fragmented channel types -
                // anything bigger (e.g. a manifest-heavy handshake payload, routinely tens of KB)
                // would otherwise be silently rejected at send time. There is no ordered+
                // fragmented channel type in Ruffles, so ReliableOrdered instead relies on the
                // raised MinimumMTU/MaximumMTU below to cover realistic RPC payload sizes without
                // needing fragmentation, preserving true in-order delivery semantics.
                ChannelTypes = new ChannelType[]
                {
                    ChannelType.ReliableFragmented,
                    ChannelType.Unreliable,
                    ChannelType.ReliableOrdered
                },
                UseSimulator = false,
                AllowUnconnectedMessages = false,
                EnableTimeouts = true,
                HeartbeatDelay = 5000,
                HandshakeTimeout = 5000,
                ConnectionRequestTimeout = 5000,
                HandshakeResendDelay = 500,
                MaxHandshakeResends = 10,
                MaxFragments = 512,
                MaxBufferSize = 1024 * 1024,
                // Fixed (not grown via path-MTU discovery, which we don't enable) at a size
                // that comfortably covers realistic RPC payloads - including handshake messages,
                // which carry the full grain interface/assembly manifest and routinely run into
                // the tens of KB - up to RpcTransportOptions.MaxPacketSize's default of 64KB.
                // Without this, MTU sits at Ruffles' own default of 512 bytes forever (it only
                // grows via EnablePathMTU, which is off), and the non-fragmented ReliableOrdered
                // channel would reject anything past that.
                MinimumMTU = 65000,
                MaximumMTU = 65000,
                ReliabilityWindowSize = 512,
                ReliableAckFlowWindowSize = 1024,
                ReliabilityMaxResendAttempts = _options.ReliableRetryCount,
                ReliabilityResendRoundtripMultiplier = 1.2,
                ReliabilityMinPacketResendDelay = _options.ReliableRetryTimeoutMs,
                ReliabilityMinAckResendDelay = 100,
                EnableChannelUpdates = true,
                LogicDelay = 0,
                ProcessingQueueSize = 1024,
                HeapMemoryPoolSize = 1024,
                MemoryWrapperPoolSize = 1024,
                EventQueueSize = 1024,
                // See StartAsync for why: event-driven dispatch instead of a poll loop.
                EnableSyncronizationEvent = true,
                EnableSyncronizedCallbacks = false
            };

            _socket = new RuffleSocket(config);

            // See StartAsync for why this is required.
            if (!_socket.Start())
            {
                _socket = null;
                throw new InvalidOperationException("Failed to start Ruffles client socket");
            }

            StartPollThread();

            // Connect to the server
            var connection = _socket.Connect(remoteEndpoint);
            if (connection == null)
            {
                throw new InvalidOperationException($"Failed to connect to server at {remoteEndpoint}");
            }

            _logger.LogInformation("Ruffles transport connecting to {Endpoint}", remoteEndpoint);

            // Wait for connection to be established
            var connectionTimeout = TimeSpan.FromSeconds(5);
            var startTime = DateTime.UtcNow;
            while (connection.State != ConnectionState.Connected && DateTime.UtcNow - startTime < connectionTimeout)
            {
                await Task.Delay(10, cancellationToken);
            }

            if (connection.State != ConnectionState.Connected)
            {
                throw new TimeoutException($"Failed to connect to server at {remoteEndpoint} within {connectionTimeout.TotalSeconds} seconds");
            }

            // Store the connection
            _connections[connection.Id] = connection;
            var connectionId = connection.Id.ToString();
            _connectionIdMap[connectionId] = connection.Id;
            _endpointToConnection[remoteEndpoint] = connection.Id;

            _logger.LogInformation("Successfully connected to {Endpoint}", remoteEndpoint);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_socket != null)
            {
                _pollCancellation?.Cancel();
                // Join before shutting the socket down so the dispatch thread isn't calling
                // Poll() on a socket that's mid-shutdown from another thread.
                JoinPollThread();

                // Disconnect all connections
                foreach (var connection in _connections.Values)
                {
                    connection.Disconnect(true);
                }

                _socket.Shutdown();
                _socket = null;
                _logger.LogInformation("Ruffles transport stopped");
            }

            return Task.CompletedTask;
        }

        public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            if (_socket == null)
            {
                throw new InvalidOperationException("Transport is not started.");
            }

            if (data.Length > _options.MaxPacketSize)
            {
                throw new InvalidOperationException(
                    $"Outbound RPC message of {data.Length} bytes exceeds the configured MaxPacketSize of {_options.MaxPacketSize} bytes.");
            }

            Connection connection = null;

            // Find connection by endpoint
            if (_endpointToConnection.TryGetValue(remoteEndpoint, out var connectionId))
            {
                _connections.TryGetValue(connectionId, out connection);
            }

            if (connection == null || connection.State != ConnectionState.Connected)
            {
                throw new InvalidOperationException($"No active connection to {remoteEndpoint}");
            }

            SendViaPooledBuffer(connection, data, deliveryMode);

            return Task.CompletedTask;
        }

        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            if (_socket == null)
            {
                throw new InvalidOperationException("Transport is not started.");
            }

            if (data.Length > _options.MaxPacketSize)
            {
                throw new InvalidOperationException(
                    $"Outbound RPC message of {data.Length} bytes exceeds the configured MaxPacketSize of {_options.MaxPacketSize} bytes.");
            }

            if (!_connectionIdMap.TryGetValue(connectionId, out var connId))
            {
                throw new ArgumentException($"Unknown connection ID: {connectionId}");
            }

            if (!_connections.TryGetValue(connId, out var connection))
            {
                throw new InvalidOperationException($"Connection {connectionId} not found");
            }

            if (connection.State != ConnectionState.Connected)
            {
                throw new InvalidOperationException($"Connection {connectionId} is not connected");
            }

            SendViaPooledBuffer(connection, data, deliveryMode);

            return Task.CompletedTask;
        }

        /// <summary>
        /// Sends <paramref name="data"/> via a rented buffer instead of <c>ReadOnlyMemory.ToArray()</c>
        /// (ROADMAP 1.4 / D8). Safe to return the buffer immediately: every Ruffles channel type
        /// configured above (ReliableFragmented/Unreliable/ReliableOrdered - see
        /// ChannelRouter.CreateOutgoingMessage, and specifically
        /// <c>ReliableFragmentedChannel.CreateOutgoingMessage</c> for the fragmented channel used by
        /// <see cref="RpcDeliveryMode.Reliable"/>, confirmed by decompilation) synchronously
        /// <c>Buffer.BlockCopy</c>s the payload into its own pooled <c>HeapMemory</c> before
        /// <see cref="Connection.Send"/> returns, so nothing retains a reference to the
        /// caller-supplied array past this call.
        /// </summary>
        private static void SendViaPooledBuffer(Connection connection, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode)
        {
            var rented = ArrayPool<byte>.Shared.Rent(data.Length);
            try
            {
                data.Span.CopyTo(rented);
                connection.Send(new ArraySegment<byte>(rented, 0, data.Length), ToChannelId(deliveryMode), false, 0);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        private void StartPollThread()
        {
            _pollCancellation = new CancellationTokenSource();
            _pollThread = new Thread(() => PollEventsLoop(_pollCancellation.Token))
            {
                IsBackground = true,
                Name = "Granville.Rpc.RufflesTransport.Poll"
            };
            _pollThread.Start();
        }

        private void JoinPollThread()
        {
            // Bounded shutdown: give the dispatch thread a chance to notice cancellation and
            // exit cleanly, but never block indefinitely on it.
            if (_pollThread != null && !_pollThread.Join(TimeSpan.FromSeconds(2)))
            {
                _logger.LogWarning("Ruffles poll thread did not exit within the shutdown grace period");
            }
            _pollThread = null;
        }

        /// <summary>
        /// Event-driven dispatch loop (ROADMAP 1.4 / D8): blocks on the socket's synchronization
        /// event - which Ruffles signals every time it publishes a new event internally - instead
        /// of polling on a fixed delay. This is as close to LiteNetLib's <c>UnsyncedEvents</c>
        /// model as Ruffles' API allows: Ruffles has no per-callback "invoke directly from the
        /// network thread" mode, only a wait handle plus a manual drain via <see cref="RuffleSocket.Poll"/>.
        /// </summary>
        private void PollEventsLoop(CancellationToken cancellationToken)
        {
            WaitHandle[] waitHandles;
            try
            {
                waitHandles = new WaitHandle[] { _socket.SyncronizationEvent, cancellationToken.WaitHandle };
            }
            catch (ObjectDisposedException)
            {
                return;
            }

            while (!cancellationToken.IsCancellationRequested)
            {
                try
                {
                    WaitHandle.WaitAny(waitHandles);
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                try
                {
                    DrainEvents();
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Error in Ruffles event dispatch loop");
                }
            }
        }

        private void DrainEvents()
        {
            var socket = _socket;
            if (socket == null)
            {
                return;
            }

            NetworkEvent @event;
            while ((@event = socket.Poll()).Type != NetworkEventType.Nothing)
            {
                try
                {
                    switch (@event.Type)
                    {
                        case NetworkEventType.Connect:
                            HandleConnect(@event);
                            break;

                        case NetworkEventType.Disconnect:
                            HandleDisconnect(@event);
                            break;

                        case NetworkEventType.Data:
                            HandleData(@event);
                            break;
                    }
                }
                finally
                {
                    @event.Recycle();
                }
            }
        }

        private void HandleConnect(NetworkEvent @event)
        {
            var connection = @event.Connection;
            _connections[connection.Id] = connection;
            
            var connectionId = connection.Id.ToString();
            _connectionIdMap[connectionId] = connection.Id;
            
            if (connection.EndPoint != null)
            {
                _endpointToConnection[connection.EndPoint] = connection.Id;
            }
            
            _logger.LogInformation("Connection established: {ConnectionId} from {Endpoint}", 
                connectionId, connection.EndPoint);
            
            ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(connection.EndPoint, connectionId));
        }

        private void HandleDisconnect(NetworkEvent @event)
        {
            var connection = @event.Connection;
            var connectionId = connection.Id.ToString();
            
            _connections.TryRemove(connection.Id, out _);
            _connectionIdMap.TryRemove(connectionId, out _);
            
            if (connection.EndPoint != null)
            {
                _endpointToConnection.TryRemove(connection.EndPoint, out _);
            }
            
            _logger.LogInformation("Connection closed: {ConnectionId} from {Endpoint}", 
                connectionId, connection.EndPoint);
            
            ConnectionClosed?.Invoke(this, new RpcConnectionEventArgs(connection.EndPoint, connectionId));
        }

        private void HandleData(NetworkEvent @event)
        {
            var data = @event.Data;
            var connection = @event.Connection;
            var connectionId = connection.Id.ToString();

            // Rent instead of allocating a fresh byte[] per receive (D8). Safe to return the
            // buffer as soon as this method returns: every current DataReceived subscriber in
            // this codebase (RpcServer, RpcConnection, PskEncryptedTransport) either forwards
            // the event synchronously or fully copies/deserializes the payload before its first
            // await, so nothing observes the memory past this synchronous dispatch. @event's own
            // backing memory is separately recycled by the caller (DrainEvents) once this returns.
            var rented = ArrayPool<byte>.Shared.Rent(data.Count);
            try
            {
                Buffer.BlockCopy(data.Array, data.Offset, rented, 0, data.Count);

                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("Received {ByteCount} bytes from connection {ConnectionId}",
                        data.Count, connectionId);
                }

                // Create a proper endpoint - Ruffles might not expose the actual client port
                var endpoint = connection.EndPoint ?? new IPEndPoint(IPAddress.Any, 0);

                var eventArgs = new RpcDataReceivedEventArgs(endpoint, new ReadOnlyMemory<byte>(rented, 0, data.Count))
                {
                    ConnectionId = connectionId
                };
                DataReceived?.Invoke(this, eventArgs);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public void Dispose()
        {
            if (!_disposed)
            {
                _pollCancellation?.Cancel();
                JoinPollThread();
                _pollCancellation?.Dispose();

                if (_socket != null)
                {
                    // Disconnect all connections
                    foreach (var connection in _connections.Values)
                    {
                        connection.Disconnect(true);
                    }

                    _socket.Shutdown();
                    _socket = null;
                }

                _disposed = true;
            }
        }
    }
}