using System;
using System.Net;

namespace Granville.Rpc
{
    /// <summary>
    /// Describes a transition of a single client-to-server connection between
    /// <see cref="RpcConnectionState"/> values.
    /// </summary>
    /// <remarks>
    /// Raised synchronously from framework threads: transport callbacks, the reconnection
    /// loop, or — for the initial connection — the thread running <c>StartAsync</c>. Handlers
    /// must not block; handler exceptions are caught and logged by the client. A
    /// <see cref="RpcConnectionState.Connected"/> transition with
    /// <see cref="IsReconnection"/> <c>true</c> fires only after the handshake has been
    /// validated and the manifest updated, so handlers may immediately issue grain calls
    /// (e.g. to re-register application-level subscriptions).
    /// </remarks>
    public sealed class RpcConnectionStateChangedEventArgs : EventArgs
    {
        public RpcConnectionStateChangedEventArgs(
            string serverId,
            IPEndPoint endpoint,
            RpcConnectionState previousState,
            RpcConnectionState newState,
            int attemptNumber = 0,
            Exception exception = null,
            bool isReconnection = false)
        {
            ServerId = serverId;
            Endpoint = endpoint;
            PreviousState = previousState;
            NewState = newState;
            AttemptNumber = attemptNumber;
            Exception = exception;
            IsReconnection = isReconnection;
        }

        /// <summary>The logical server id of the connection (e.g. "server-127.0.0.1:11111").</summary>
        public string ServerId { get; }

        /// <summary>The remote endpoint of the connection.</summary>
        public IPEndPoint Endpoint { get; }

        /// <summary>The state the connection transitioned from.</summary>
        public RpcConnectionState PreviousState { get; }

        /// <summary>The state the connection transitioned to.</summary>
        public RpcConnectionState NewState { get; }

        /// <summary>
        /// The reconnection attempt number this transition relates to, when applicable
        /// (e.g. the attempt that just failed for a <see cref="RpcConnectionState.Reconnecting"/>
        /// update, or the attempt that succeeded for a reconnected
        /// <see cref="RpcConnectionState.Connected"/>); 0 when not attempt-related.
        /// </summary>
        public int AttemptNumber { get; }

        /// <summary>The exception that triggered or accompanied the transition, if any.</summary>
        public Exception Exception { get; }

        /// <summary>
        /// For transitions to <see cref="RpcConnectionState.Connected"/>: <c>true</c> when this
        /// connection replaces a previously established connection (the application's hook to
        /// re-register observers and other server-side subscriptions). <c>false</c> for the
        /// initial connection.
        /// </summary>
        public bool IsReconnection { get; }

        public override string ToString()
            => $"{ServerId} {PreviousState}->{NewState}" +
               (AttemptNumber > 0 ? $" (attempt {AttemptNumber})" : string.Empty) +
               (IsReconnection ? " [reconnection]" : string.Empty);
    }
}
