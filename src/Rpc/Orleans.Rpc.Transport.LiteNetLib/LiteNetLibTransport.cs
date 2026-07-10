using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Granville.Rpc.Configuration;
using Granville.Rpc.Telemetry;
using Granville.Rpc;

namespace Granville.Rpc.Transport.LiteNetLib
{
    /// <summary>
    /// LiteNetLib implementation of IRpcTransport.
    /// </summary>
    public class LiteNetLibTransport : IRpcTransport, INetEventListener
    {
        static LiteNetLibTransport()
        {
            // Disable LiteNetLib's internal debug logging that outputs "[NM]" and "bad!" messages to console
            NetDebug.Logger = null;
        }
        private readonly ILogger<LiteNetLibTransport> _logger;
        private readonly RpcTransportOptions _options;
        private readonly INetworkStatisticsTracker _networkStatisticsTracker;
        private readonly LiteNetLibOptions _liteNetLibOptions;
        private NetManager _netManager;
        private bool _isServer;
        private bool _disposed;
        private int _serverPort;

        // Peer state is mutated from LiteNetLib's internal receive thread (events are
        // dispatched unsynced - see StartAsync/ConnectAsync) and read from arbitrary
        // caller threads issuing sends, so these must be safe for concurrent access.
        // Keyed by both connection id (for SendToConnectionAsync, the primary path) and
        // by the peer's full remote endpoint - address AND port - so two different
        // clients behind the same NAT/public IP are never confused with one another
        // (D8 NAT-collision bug).
        private readonly ConcurrentDictionary<int, NetPeer> _peers = new();
        private readonly ConcurrentDictionary<IPEndPoint, NetPeer> _peersByEndpoint = new();

        public event EventHandler<RpcDataReceivedEventArgs> DataReceived;
        public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished;
        public event EventHandler<RpcConnectionEventArgs> ConnectionClosed;

        public LiteNetLibTransport(
            ILogger<LiteNetLibTransport> logger,
            IOptions<RpcTransportOptions> options,
            INetworkStatisticsTracker networkStatisticsTracker = null,
            IOptions<LiteNetLibOptions> liteNetLibOptions = null)
        {
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));
            _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
            _networkStatisticsTracker = networkStatisticsTracker;
            _liteNetLibOptions = liteNetLibOptions?.Value ?? new LiteNetLibOptions();
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
        {
            if (_netManager != null)
            {
                throw new InvalidOperationException("Transport is already started.");
            }

            _isServer = true;
            _serverPort = endpoint.Port;
            _netManager = new NetManager(this)
            {
                AutoRecycle = true,
                EnableStatistics = true,
                UnconnectedMessagesEnabled = false,
                NatPunchEnabled = false,
                // Dispatch Connect/Disconnect/Receive/etc. directly from LiteNetLib's own
                // receive/logic threads instead of queuing them for a polling loop to drain.
                // This removes the up-to-15ms latency a fixed poll interval injects on every
                // receive (ROADMAP 1.4 / D8) - LiteNetLib already runs its own background
                // threads for socket I/O once Start() is called, so there is nothing left for
                // an external poll loop to do except add latency.
                UnsyncedEvents = true,
                DisconnectTimeout = _liteNetLibOptions.DisconnectTimeoutMs
            };

            if (!_netManager.Start(endpoint.Port))
            {
                throw new InvalidOperationException($"Failed to start LiteNetLib on port {endpoint.Port}");
            }

            _logger.LogInformation("LiteNetLib transport started on {Endpoint}", endpoint);

            return Task.CompletedTask;
        }

        public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
        {
            _logger.LogTrace("ConnectAsync called for endpoint {Endpoint}", remoteEndpoint);
            
            if (_netManager != null)
            {
                throw new InvalidOperationException("Transport is already started.");
            }

            _isServer = false;
            _logger.LogTrace("Creating NetManager for client mode");
            _netManager = new NetManager(this)
            {
                AutoRecycle = true,
                EnableStatistics = true,
                UnconnectedMessagesEnabled = false,
                NatPunchEnabled = false,
                // See StartAsync for why: event-driven dispatch instead of a poll loop.
                UnsyncedEvents = true,
                DisconnectTimeout = _liteNetLibOptions.DisconnectTimeoutMs
            };

            _logger.LogTrace("Starting NetManager in client mode");
            if (!_netManager.Start())
            {
                _logger.LogError("Failed to start NetManager in client mode");
                throw new InvalidOperationException("Failed to start LiteNetLib in client mode");
            }
            _logger.LogTrace("NetManager started successfully in client mode");

            // Connect to the server
            _logger.LogTrace("Initiating connection to {Address}:{Port}", remoteEndpoint.Address, remoteEndpoint.Port);
            var peer = _netManager.Connect(remoteEndpoint.Address.ToString(), remoteEndpoint.Port, "RpcConnection");
            if (peer == null)
            {
                _logger.LogError("NetManager.Connect returned null for {Endpoint}", remoteEndpoint);
                throw new InvalidOperationException($"Failed to connect to server at {remoteEndpoint}");
            }

            _logger.LogInformation("LiteNetLib transport connecting to {Endpoint}, initial peer state: {State}", remoteEndpoint, peer.ConnectionState);

            // Wait for connection to be established (with timeout)
            var connectionTimeout = TimeSpan.FromSeconds(5);
            var startTime = DateTime.UtcNow;
            int loopCount = 0;
            while (peer.ConnectionState != ConnectionState.Connected && DateTime.UtcNow - startTime < connectionTimeout)
            {
                loopCount++;
                if (loopCount % 100 == 0) // Log every second
                {
                    var elapsed = DateTime.UtcNow - startTime;
                    _logger.LogTrace("Connection wait loop iteration {LoopCount}, peer state: {State}, elapsed: {Elapsed}ms", 
                        loopCount, peer.ConnectionState, elapsed.TotalMilliseconds);
                }
                await Task.Delay(10, cancellationToken);
            }

            var finalElapsed = DateTime.UtcNow - startTime;
            if (peer.ConnectionState != ConnectionState.Connected)
            {
                _logger.LogError("Connection timed out after {Elapsed}ms. Final peer state: {State}, Loop iterations: {LoopCount}", 
                    finalElapsed.TotalMilliseconds, peer.ConnectionState, loopCount);
                throw new TimeoutException($"Failed to connect to server at {remoteEndpoint} within {connectionTimeout.TotalSeconds} seconds. Final state: {peer.ConnectionState}");
            }

            _logger.LogInformation("Successfully connected to {Endpoint} after {Elapsed}ms, {LoopCount} iterations", 
                remoteEndpoint, finalElapsed.TotalMilliseconds, loopCount);
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            if (_netManager != null)
            {
                _netManager.Stop();
                _netManager = null;
                _logger.LogInformation("LiteNetLib transport stopped");
            }

            return Task.CompletedTask;
        }

        public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            if (_netManager == null)
            {
                throw new InvalidOperationException("Transport is not started.");
            }

            if (data.Length > _options.MaxPacketSize)
            {
                throw new InvalidOperationException(
                    $"Outbound RPC message of {data.Length} bytes exceeds the configured MaxPacketSize of {_options.MaxPacketSize} bytes.");
            }

            // For server mode, find the peer by its full remote endpoint (address AND port -
            // never address alone, which would confuse two clients behind the same NAT/public
            // IP, see D8). O(1) dictionary lookup instead of a per-send linear scan.
            NetPeer peer = null;
            if (_isServer)
            {
                _peersByEndpoint.TryGetValue(remoteEndpoint, out peer);
            }
            else
            {
                // For client mode, use the first peer
                peer = _netManager.FirstPeer;
            }

            if (peer == null || peer.ConnectionState != ConnectionState.Connected)
            {
                _logger.LogWarning("No connected peer available for endpoint {Endpoint}. Connection state: {State}",
                    remoteEndpoint, peer?.ConnectionState.ToString() ?? "null");
                throw new InvalidOperationException("No connected peer available.");
            }

            var deliveryMethod = LiteNetLibDeliveryMethodMapper.ToDeliveryMethod(deliveryMode);
            // LiteNetLib's Span overload copies the payload into its own pooled packet buffer
            // synchronously before returning, so no intermediate array is needed here.
            peer.Send(data.Span, deliveryMethod);

            // Track statistics
            _networkStatisticsTracker?.RecordPacketSent(data.Length);

            return Task.CompletedTask;
        }

        /// <summary>
        /// Sends data to a specific connection ID (used by server).
        /// </summary>
        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            if (_netManager == null)
            {
                throw new InvalidOperationException("Transport is not started.");
            }

            if (data.Length > _options.MaxPacketSize)
            {
                throw new InvalidOperationException(
                    $"Outbound RPC message of {data.Length} bytes exceeds the configured MaxPacketSize of {_options.MaxPacketSize} bytes.");
            }

            if (!int.TryParse(connectionId, out var peerId))
            {
                throw new ArgumentException($"Invalid connection ID: {connectionId}");
            }

            _peers.TryGetValue(peerId, out var peer);
            if (peer == null || peer.ConnectionState != ConnectionState.Connected)
            {
                _logger.LogWarning("No connected peer available for connection ID {ConnectionId}. Connection state: {State}",
                    connectionId, peer?.ConnectionState.ToString() ?? "null");
                throw new InvalidOperationException($"No connected peer available for connection ID {connectionId}.");
            }

            var deliveryMethod = LiteNetLibDeliveryMethodMapper.ToDeliveryMethod(deliveryMode);

            if (_logger.IsEnabled(LogLevel.Trace))
            {
                _logger.LogTrace("SendToConnectionAsync: Sending {ByteCount} bytes to peer {PeerId} (connectionId: {ConnectionId}) via {DeliveryMethod}, peer state: {State}",
                    data.Length, peerId, connectionId, deliveryMethod, peer.ConnectionState);
            }

            // LiteNetLib's Span overload copies the payload into its own pooled packet buffer
            // synchronously before returning, so no intermediate array is needed here.
            peer.Send(data.Span, deliveryMethod);

            // Track statistics
            _networkStatisticsTracker?.RecordPacketSent(data.Length);

            return Task.CompletedTask;
        }

        #region INetEventListener Implementation

        public void OnPeerConnected(NetPeer peer)
        {
            var connectionId = peer.Id.ToString();
            // NetPeer derives from IPEndPoint and carries the real remote address AND port -
            // using anything less than the full endpoint here is exactly the NAT-collision bug
            // D8 calls out (two clients behind the same public IP would otherwise be
            // indistinguishable).
            var endpoint = new IPEndPoint(peer.Address, peer.Port);
            _peers[peer.Id] = peer;
            _peersByEndpoint[endpoint] = peer;
            _logger.LogInformation("Peer connected: {PeerId} from {Endpoint}", connectionId, endpoint);
            ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(endpoint, connectionId));
        }

        public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo)
        {
            var connectionId = peer.Id.ToString();
            var endpoint = new IPEndPoint(peer.Address, peer.Port);
            // Value-checked removal (WP-C-1 Finding 2): both NetPeer.Id and a client's source
            // IPEndPoint can be reused by a subsequent reconnection. OnPeerConnected overwrites
            // both dictionaries unconditionally, so if this disconnect event (for a now-stale
            // peer) is ever processed after a newer connect event already overwrote the mapping,
            // an unconditional TryRemove(key) would evict the newer, live peer instead of the
            // stale one. Removing only if the current value is still this exact peer instance
            // makes a stale disconnect a safe no-op instead.
            TryRemoveIfCurrent(_peers, peer.Id, peer);
            TryRemoveIfCurrent(_peersByEndpoint, endpoint, peer);
            _logger.LogInformation("Peer disconnected: {PeerId} from {Endpoint}, Reason: {Reason}",
                connectionId, endpoint, disconnectInfo.Reason);
            ConnectionClosed?.Invoke(this, new RpcConnectionEventArgs(endpoint, connectionId));
        }

        /// <summary>
        /// Removes <paramref name="key"/> from <paramref name="dictionary"/> only if it currently
        /// still maps to <paramref name="expectedValue"/>, so a stale/reordered removal can never
        /// evict a mapping a newer event has since overwritten (WP-C-1 Finding 2).
        /// </summary>
        /// <remarks>
        /// Deliberately does <b>not</b> use <see cref="ConcurrentDictionary{TKey,TValue}"/>'s
        /// built-in KeyValuePair-based conditional removal (<c>((ICollection&lt;...&gt;)dictionary).Remove(kvp)</c>
        /// / <c>TryRemove(KeyValuePair)</c>): those compare the value via
        /// <c>EqualityComparer&lt;NetPeer&gt;.Default</c>, and <see cref="NetPeer"/> inherits
        /// <see cref="IPEndPoint"/>'s <c>Equals</c>/<c>GetHashCode</c>, which compare only address
        /// and port - not identity. Two different <see cref="NetPeer"/> instances bound to the same
        /// reused endpoint (exactly the scenario this method guards against for
        /// <c>_peersByEndpoint</c>) would then compare as "equal", silently defeating the guard.
        /// Discovered via <c>LiteNetLibPeerDictionaryEvictionTests</c> while verifying WP-C-1
        /// Finding 2 - the validator's own suggested fix has this same gap. Comparing by reference
        /// explicitly avoids it.
        /// </remarks>
        internal static bool TryRemoveIfCurrent<TKey>(ConcurrentDictionary<TKey, NetPeer> dictionary, TKey key, NetPeer expectedValue)
            where TKey : notnull
        {
            if (dictionary.TryGetValue(key, out var current) && ReferenceEquals(current, expectedValue))
            {
                // A newer connect event could in principle overwrite this exact key between the
                // check above and this removal; that residual window is a handful of machine
                // instructions inside a single method call, versus the original bug's window
                // spanning two independent, asynchronously-delivered network events - vanishingly
                // narrow by comparison, and removing unconditionally by key here (rather than via
                // the content-equality-based conditional remove) avoids re-introducing the same
                // address/port aliasing hole this method exists to close.
                return dictionary.TryRemove(key, out _);
            }

            return false;
        }

        public void OnNetworkError(IPEndPoint endPoint, SocketError socketError)
        {
            _logger.LogError("Network error from {Endpoint}: {Error}", endPoint, socketError);
        }

        public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            var length = reader.AvailableBytes;
            // Rent instead of allocating a fresh byte[] per receive (D8). Safe to return the
            // buffer as soon as this method returns: every current DataReceived subscriber in
            // this codebase (RpcServer, RpcConnection, PskEncryptedTransport) either forwards
            // the event synchronously or fully copies/deserializes the payload before its first
            // await, so nothing observes the memory past this synchronous dispatch.
            var rented = ArrayPool<byte>.Shared.Rent(length);
            try
            {
                reader.GetBytes(rented, length);
                var endpoint = new IPEndPoint(peer.Address, peer.Port);

                // Track statistics
                _networkStatisticsTracker?.RecordPacketReceived(length);

                var eventArgs = new RpcDataReceivedEventArgs(endpoint, new ReadOnlyMemory<byte>(rented, 0, length))
                {
                    ConnectionId = peer.Id.ToString()
                };

                DataReceived?.Invoke(this, eventArgs);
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
                _logger.LogTrace("Latency update for peer {PeerId}: {Latency}ms", peer.Id, latency);
            }

            // Track statistics
            _networkStatisticsTracker?.RecordLatency(latency);
        }

        public void OnConnectionRequest(ConnectionRequest request)
        {
            var connectionKey = request.Data.GetString();
            _logger.LogInformation("Connection request received from {Endpoint} with key '{Key}' (server mode: {IsServer})", 
                request.RemoteEndPoint, connectionKey, _isServer);
            
            if (_isServer)
            {
                // Accept connections with proper key or empty key for backward compatibility
                if (string.IsNullOrEmpty(connectionKey) || connectionKey == "RpcConnection")
                {
                    _logger.LogTrace("Accepting connection request from {Endpoint} with key '{Key}'", request.RemoteEndPoint, connectionKey);
                    request.Accept();
                    _logger.LogTrace("Connection request accepted from {Endpoint}", request.RemoteEndPoint);
                }
                else
                {
                    _logger.LogWarning("Rejecting connection request from {Endpoint} with invalid key '{Key}'", request.RemoteEndPoint, connectionKey);
                    request.Reject();
                }
            }
            else
            {
                _logger.LogWarning("Connection request received in client mode from {Endpoint} - rejecting", request.RemoteEndPoint);
                request.Reject();
            }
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
