using System;
using System.Buffers;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Granville.Rpc.Configuration;
using Granville.Rpc.Telemetry;
using System.Net.Sockets;
using Granville.Rpc;

namespace Granville.Rpc.Transport.LiteNetLib
{
    /// <summary>
    /// LiteNetLib client-specific transport implementation.
    /// </summary>
    public class LiteNetLibClientTransport : IRpcTransport, INetEventListener
    {
        static LiteNetLibClientTransport()
        {
            // Disable LiteNetLib's internal debug logging that outputs "[NM]" and "bad!" messages to console
            NetDebug.Logger = null;
        }
        private readonly ILogger<LiteNetLibClientTransport> _logger;
        private readonly RpcTransportOptions _transportOptions;
        private readonly LiteNetLibOptions _liteNetLibOptions;
        private readonly INetworkStatisticsTracker _networkStatisticsTracker;
        private NetManager _netManager;

        // Written from OnPeerConnected/OnPeerDisconnected, which fire on LiteNetLib's internal
        // receive thread once UnsyncedEvents is set (see ConnectAsync), and read from arbitrary
        // caller threads issuing sends - volatile so a send on another thread observes an
        // up-to-date value instead of a stale cached read.
        private volatile NetPeer _serverPeer;
        private bool _disposed;
        private TaskCompletionSource<bool> _connectionTcs;
        private IPEndPoint _serverEndpoint;

        public event EventHandler<RpcDataReceivedEventArgs> DataReceived;
        public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished;
        public event EventHandler<RpcConnectionEventArgs> ConnectionClosed;

        public LiteNetLibClientTransport(
            ILogger<LiteNetLibClientTransport> logger, 
            IOptions<RpcTransportOptions> transportOptions,
            IOptions<LiteNetLibOptions> liteNetLibOptions,
            INetworkStatisticsTracker networkStatisticsTracker = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _transportOptions = transportOptions?.Value ?? throw new ArgumentNullException(nameof(transportOptions));
            _liteNetLibOptions = liteNetLibOptions?.Value ?? throw new ArgumentNullException(nameof(liteNetLibOptions));
            _networkStatisticsTracker = networkStatisticsTracker;
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        {
            // For client transport, StartAsync should not be used - use ConnectAsync instead
            throw new NotSupportedException("Use ConnectAsync for client transport");
        }

        public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
        {
            if (_netManager != null)
            {
                throw new InvalidOperationException("Transport is already started.");
            }

            _connectionTcs = new TaskCompletionSource<bool>();

            // Kept in a local throughout: a concurrent StopAsync (e.g. the client tearing down
            // while a reconnect attempt is parked in the wait below) nulls the field, which
            // would turn the cleanup in the catch block into a NullReferenceException.
            var netManager = _netManager = new NetManager(this)
            {
                AutoRecycle = true,
                EnableStatistics = _liteNetLibOptions.EnableStatistics,
                UnconnectedMessagesEnabled = false,
                NatPunchEnabled = _liteNetLibOptions.EnableNatPunchthrough,
                // Dispatch Connect/Disconnect/Receive/etc. directly from LiteNetLib's own
                // receive/logic threads instead of queuing them for a polling loop to drain.
                // Removes the fixed polling-interval latency on every receive (ROADMAP 1.4 / D8).
                UnsyncedEvents = true,
                DisconnectTimeout = _liteNetLibOptions.DisconnectTimeoutMs
            };

            if (!netManager.Start())
            {
                throw new InvalidOperationException("Failed to start LiteNetLib client");
            }

            _logger.LogInformation("LiteNetLib client transport started, connecting to {Endpoint}", remoteEndpoint);

            // Connect to server
            _serverEndpoint = remoteEndpoint;
            _serverPeer = netManager.Connect(remoteEndpoint, "RpcConnection");

            // Wait for connection with timeout
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                cts.CancelAfter(_liteNetLibOptions.ConnectionTimeoutMs);

                try
                {
                    // A peer that rejects or drops the connection request completes the source
                    // exceptionally from OnPeerDisconnected. The boolean result is a guard for
                    // any remaining path that completes with false: returning success for a
                    // connection that never came up would defer the failure to the first send,
                    // which surfaces as a misleading "Not connected to server." after this
                    // method logged success (validation-2 V2-2).
                    var connected = await _connectionTcs.Task.WaitAsync(cts.Token);
                    if (!connected)
                    {
                        throw new RpcConnectionLostException(serverId: null, endpoint: remoteEndpoint,
                            $"Connection to RPC server at {remoteEndpoint} was closed before it was established.");
                    }

                    _logger.LogInformation("Successfully connected to RPC server at {Endpoint}", remoteEndpoint);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // Caller cancellation (deliberate stop, or the client's own connect budget)
                    // must stay an OperationCanceledException: rewriting it to TimeoutException
                    // made the reconnect loop treat a deliberate stop as a failed attempt and
                    // raise state events after Closed (validation-1 M1).
                    netManager.Stop();
                    throw;
                }
                catch (OperationCanceledException)
                {
                    netManager.Stop();
                    throw new TimeoutException($"Failed to connect to server at {remoteEndpoint} within {_liteNetLibOptions.ConnectionTimeoutMs}ms");
                }
                catch (Exception)
                {
                    // Rejected/closed during connect: the transport never came up, so stop it
                    // here as the cancellation paths do.
                    netManager.Stop();
                    throw;
                }
            }
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_netManager != null)
            {
                if (_serverPeer != null && _serverPeer.ConnectionState == ConnectionState.Connected)
                {
                    _serverPeer.Disconnect();
                }
                
                _netManager.Stop();
                _netManager = null;
                _logger.LogInformation("LiteNetLib client transport stopped");
            }

            return Task.CompletedTask;
        }

        public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            // Snapshot the volatile field into a local once (WP-C-1 Finding 1). _serverPeer is
            // written to null concurrently by OnPeerDisconnected on LiteNetLib's own thread
            // (UnsyncedEvents = true). Re-reading the field across the null-check, the
            // ConnectionState check, and the Send call below would let a disconnect landing
            // between any two of those reads turn the intended InvalidOperationException into a
            // NullReferenceException instead - see LiteNetLibClientTransportRaceTests.
            var peer = _serverPeer;
            if (peer == null || peer.ConnectionState != ConnectionState.Connected)
            {
                throw new InvalidOperationException("Not connected to server.");
            }

            if (data.Length > _transportOptions.MaxPacketSize)
            {
                throw new InvalidOperationException(
                    $"Outbound RPC message of {data.Length} bytes exceeds the configured MaxPacketSize of {_transportOptions.MaxPacketSize} bytes.");
            }

            var deliveryMethod = LiteNetLibDeliveryMethodMapper.ToDeliveryMethod(deliveryMode);
            // LiteNetLib's Span overload copies the payload into its own pooled packet buffer
            // synchronously before returning, so no intermediate array is needed here.
            peer.Send(data.Span, deliveryMethod);

            // Track statistics
            _networkStatisticsTracker?.RecordPacketSent(data.Length);

            return Task.CompletedTask;
        }

        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            // For client transport, we only have one connection to the server
            // so we ignore the connectionId and send to the server
            return SendAsync(_serverEndpoint, data, deliveryMode, cancellationToken);
        }

        #region INetEventListener Implementation

        public void OnPeerConnected(NetPeer peer)
        {
            var connectionId = peer.Id.ToString();
            _logger.LogInformation("Connected to server: {PeerId} at {Endpoint}", connectionId, _serverEndpoint);
            
            _serverPeer = peer;
            _connectionTcs?.TrySetResult(true);
            
            ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(_serverEndpoint, connectionId));
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            var connectionId = peer.Id.ToString();
            _logger.LogInformation("Disconnected from server: {PeerId} at {Endpoint}, Reason: {Reason}", 
                connectionId, _serverEndpoint, disconnectInfo.Reason);
            
            if (_serverPeer == peer)
            {
                _serverPeer = null;
            }

            // If the connect wait is still pending, this disconnect IS the connect failure
            // (rejected connect key, server dropped the session mid-connect, ...): fail it with
            // a typed, truthful exception. Completing with `false` here made ConnectAsync —
            // which discarded the boolean — log "Successfully connected" and return success,
            // deferring the failure to the first send's untyped "Not connected to server."
            // (validation-2 V2-2). After a completed connect this is a no-op.
            _connectionTcs?.TrySetException(new RpcConnectionLostException(
                serverId: null, endpoint: _serverEndpoint,
                $"Connection to RPC server at {_serverEndpoint} was rejected or closed during connect: {disconnectInfo.Reason}."));
            ConnectionClosed?.Invoke(this, new RpcConnectionEventArgs(_serverEndpoint, connectionId));
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            _logger.LogError("Network error from {Endpoint}: {Error}", endPoint, socketError);
            _connectionTcs?.TrySetException(new SocketException((int)socketError));
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            var length = reader.AvailableBytes;
            // Rent instead of allocating a fresh byte[] per receive (D8). Safe to return the
            // buffer as soon as this method returns: every current DataReceived subscriber in
            // this codebase (RpcConnection, PskEncryptedTransport) either forwards the event
            // synchronously or fully copies/deserializes the payload before its first await, so
            // nothing observes the memory past this synchronous dispatch.
            var rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                reader.GetBytes(rented, length);

                if (_logger.IsEnabled(LogLevel.Trace))
                {
                    _logger.LogTrace("LiteNetLib client received {ByteCount} bytes from server on channel {Channel} via {DeliveryMethod}",
                        length, channelNumber, deliveryMethod);
                }

                // Track statistics
                _networkStatisticsTracker?.RecordPacketReceived(length);

                DataReceived?.Invoke(this, new RpcDataReceivedEventArgs(_serverEndpoint, new ReadOnlyMemory<byte>(rented, 0, length)));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in OnNetworkReceive");
                throw;
            }
            finally
            {
                reader.Recycle();
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            // Not used for RPC
            reader.Recycle();
        }

        public void OnNetworkLatencyUpdate(NetPeer peer, int latency)
        {
            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("Latency update for server: {Latency}ms", latency);
            }

            // Track statistics
            _networkStatisticsTracker?.RecordLatency(latency);
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            // Client doesn't receive connection requests
            request.Reject();
        }

        #endregion

        public void Dispose()
        {
            if (!_disposed)
            {
                _netManager?.Stop();
                _disposed = true;
            }
        }

    }
}
