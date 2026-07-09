using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Granville.Rpc;

namespace Granville.Rpc.Transport
{
    /// <summary>
    /// Abstraction for RPC transport implementations (UDP-based or otherwise).
    /// </summary>
    public interface IRpcTransport : IDisposable
    {
        /// <summary>
        /// Starts the transport listening on the specified endpoint.
        /// </summary>
        Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken);

        /// <summary>
        /// Connects to a remote server endpoint (client mode).
        /// </summary>
        Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken);

        /// <summary>
        /// Stops the transport.
        /// </summary>
        Task StopAsync(CancellationToken cancellationToken);

        /// <summary>
        /// Sends data to a remote endpoint using the given delivery mode.
        /// </summary>
        Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken);

        /// <summary>
        /// Sends data to a specific connection ID (used by server) using the given delivery mode.
        /// </summary>
        Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken);

        /// <summary>
        /// Event raised when data is received.
        /// </summary>
        event EventHandler<RpcDataReceivedEventArgs> DataReceived;

        /// <summary>
        /// Event raised when a connection is established.
        /// </summary>
        event EventHandler<RpcConnectionEventArgs> ConnectionEstablished;

        /// <summary>
        /// Event raised when a connection is closed.
        /// </summary>
        event EventHandler<RpcConnectionEventArgs> ConnectionClosed;
    }

    /// <summary>
    /// Event arguments for data received events.
    /// </summary>
    public class RpcDataReceivedEventArgs : EventArgs
    {
        public IPEndPoint RemoteEndPoint { get; }

        /// <summary>
        /// The received payload.
        /// </summary>
        /// <remarks>
        /// WP-C-1 Finding 4: transport implementations (<c>LiteNetLibTransport</c>,
        /// <c>LiteNetLibClientTransport</c>, <c>RufflesTransport</c>) rent this buffer from
        /// <see cref="System.Buffers.ArrayPool{T}.Shared"/> and return it as soon as the
        /// <c>DataReceived</c> event handler returns - i.e. <b>this memory is only valid for the
        /// synchronous duration of the event dispatch</b>. A subscriber that stashes this
        /// <see cref="Data"/> (or reads it after its first real <c>await</c>) risks observing
        /// corrupted data once the buffer is returned to the pool and re-rented elsewhere. If you
        /// need the payload beyond the synchronous handler, copy it out first
        /// (e.g. <c>Data.ToArray()</c> or deserialize it) before awaiting anything.
        /// </remarks>
        public ReadOnlyMemory<byte> Data { get; }
        public string ConnectionId { get; set; } = string.Empty;

        public RpcDataReceivedEventArgs(IPEndPoint remoteEndPoint, ReadOnlyMemory<byte> data)
        {
            RemoteEndPoint = remoteEndPoint;
            Data = data;
        }
    }

    /// <summary>
    /// Event arguments for connection events.
    /// </summary>
    public class RpcConnectionEventArgs : EventArgs
    {
        public IPEndPoint RemoteEndPoint { get; }
        public string ConnectionId { get; set; } = string.Empty;

        public RpcConnectionEventArgs(IPEndPoint remoteEndPoint)
        {
            RemoteEndPoint = remoteEndPoint;
        }

        public RpcConnectionEventArgs(IPEndPoint remoteEndPoint, string connectionId) : this(remoteEndPoint)
        {
            ConnectionId = connectionId;
        }
    }
}