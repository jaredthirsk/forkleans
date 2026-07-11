using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Granville.Rpc.Transport;

namespace Granville.Rpc
{
    /// <summary>
    /// Represents a connection to a single RPC server.
    /// </summary>
    internal class RpcConnection : IDisposable
    {
        private readonly ILogger _logger;
        private readonly IRpcTransport _transport;
        private bool _disposed;

        public string ServerId { get; }
        public IPEndPoint Endpoint { get; }
        public bool IsConnected => _transport != null;

        /// <summary>
        /// Whether this connection is usable for requests. False until the handshake completes,
        /// and false again once the connection is lost - a lost connection stays registered in
        /// <see cref="RpcConnectionManager"/> as a routing placeholder while reconnection is in
        /// progress (so zone-targeted requests fail fast instead of being rerouted), and this
        /// flag keeps the no-zone fallback path from preferring it over healthy connections.
        /// Written from connect/loss handling threads, read from request-routing threads.
        /// </summary>
        public bool IsAvailable
        {
            get => _isAvailable;
            set => _isAvailable = value;
        }

        private volatile bool _isAvailable;

        // Events that forward transport events with connection context
        public event EventHandler<RpcDataReceivedEventArgs> DataReceived;
        public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished;
        public event EventHandler<RpcConnectionEventArgs> ConnectionClosed;

        public RpcConnection(string serverId, IPEndPoint endpoint, IRpcTransport transport, ILogger logger)
        {
            ServerId = serverId ?? throw new ArgumentNullException(nameof(serverId));
            Endpoint = endpoint ?? throw new ArgumentNullException(nameof(endpoint));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _logger = logger ?? throw new ArgumentNullException(nameof(logger));

            // Subscribe to transport events
            _transport.DataReceived += OnTransportDataReceived;
            _transport.ConnectionEstablished += OnTransportConnectionEstablished;
            _transport.ConnectionClosed += OnTransportConnectionClosed;
        }

        public Task SendAsync(byte[] data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            if (_disposed)
            {
                // A disposed connection object is only reachable as the routing placeholder a
                // failed reconnect attempt leaves registered between attempts; surface the
                // typed fail-fast exception rather than ObjectDisposedException so callers
                // racing that window see the same contract as every other loss path
                // (validation-1 L5).
                throw new RpcConnectionLostException(ServerId, Endpoint,
                    $"Connection to RPC server {ServerId} at {Endpoint} is not usable (a reconnect attempt is pending); the request was not sent.");
            }

            return _transport.SendAsync(Endpoint, data, deliveryMode, cancellationToken);
        }

        private void OnTransportDataReceived(object sender, RpcDataReceivedEventArgs e)
        {
            // Add connection context to the event
            var newArgs = new RpcDataReceivedEventArgs(e.RemoteEndPoint, e.Data)
            {
                ConnectionId = ServerId
            };
            DataReceived?.Invoke(this, newArgs);
        }

        private void OnTransportConnectionEstablished(object sender, RpcConnectionEventArgs e)
        {
            var newArgs = new RpcConnectionEventArgs(e.RemoteEndPoint)
            {
                ConnectionId = ServerId
            };
            ConnectionEstablished?.Invoke(this, newArgs);
        }

        private void OnTransportConnectionClosed(object sender, RpcConnectionEventArgs e)
        {
            var newArgs = new RpcConnectionEventArgs(e.RemoteEndPoint)
            {
                ConnectionId = ServerId
            };
            ConnectionClosed?.Invoke(this, newArgs);
        }

        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;

            // Unsubscribe from events
            _transport.DataReceived -= OnTransportDataReceived;
            _transport.ConnectionEstablished -= OnTransportConnectionEstablished;
            _transport.ConnectionClosed -= OnTransportConnectionClosed;

            // Note: We don't stop or dispose the transport here because:
            // 1. The transport might be shared between multiple connections
            // 2. The RpcClient manages the transport lifecycle
            // 3. Disposing the transport here causes "ObjectDisposedException" when trying to send subsequent messages
            _logger.LogTrace("RpcConnection {ServerId} disposed (transport not disposed)", ServerId);
        }
    }
}