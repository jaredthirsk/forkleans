using System;
using System.Net;

namespace Granville.Rpc
{
    /// <summary>
    /// Thrown when an RPC request cannot complete because the connection to its target server
    /// was lost: either the request was in flight when the connection dropped, or it was routed
    /// to a connection that is currently <see cref="RpcConnectionState.Reconnecting"/>.
    /// </summary>
    /// <remarks>
    /// This is a fail-fast signal: the client never automatically retries a request across a
    /// connection loss (even when <c>RpcClientOptions.MaxRetryAttempts</c> is above zero, which
    /// applies to timeouts only). Server-side per-connection state does not survive a reconnect,
    /// so the caller — who knows which calls are idempotent and which subscriptions must be
    /// re-registered — decides what to do. Subscribe to the client's connection-state events to
    /// learn when the connection is usable again.
    /// </remarks>
    public class RpcConnectionLostException : Exception
    {
        public RpcConnectionLostException(string serverId, IPEndPoint endpoint, string message, Exception innerException = null)
            : base(message, innerException)
        {
            ServerId = serverId;
            Endpoint = endpoint;
        }

        /// <summary>The logical server id of the lost connection.</summary>
        public string ServerId { get; }

        /// <summary>The remote endpoint of the lost connection.</summary>
        public IPEndPoint Endpoint { get; }
    }
}
