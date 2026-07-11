using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc
{
    /// <summary>
    /// RPC client interface.
    /// </summary>
    public interface IRpcClient : IClusterClient
    {
        /// <summary>
        /// Waits for the manifest to be populated from at least one server.
        /// </summary>
        /// <param name="timeout">The maximum time to wait. Default is 10 seconds.</param>
        /// <returns>A task that completes when the manifest is ready.</returns>
        /// <exception cref="TimeoutException">Thrown if the manifest is not populated within the timeout.</exception>
        Task WaitForManifestAsync(TimeSpan timeout = default);

        /// <summary>
        /// Raised on every per-server connection state transition (see
        /// <see cref="RpcConnectionState"/>). A transition to
        /// <see cref="RpcConnectionState.Connected"/> with
        /// <see cref="RpcConnectionStateChangedEventArgs.IsReconnection"/> <c>true</c> is the
        /// hook for re-registering application-level subscriptions: it fires after the
        /// handshake and manifest are ready, so grain calls made from the handler go over the
        /// new connection. Handlers are invoked synchronously from framework threads
        /// (transport callbacks, the reconnection loop, or — for the initial connection — the
        /// thread running <c>StartAsync</c>) and must not block; handler exceptions are caught
        /// and logged.
        /// </summary>
        event EventHandler<RpcConnectionStateChangedEventArgs> ConnectionStateChanged;

        /// <summary>
        /// Gets the current state of the connection to the given server, or
        /// <see cref="RpcConnectionState.Closed"/> if the server is unknown.
        /// </summary>
        RpcConnectionState GetConnectionState(string serverId);

        /// <summary>
        /// Gets a snapshot of the state of every known server connection, keyed by server id.
        /// </summary>
        IReadOnlyDictionary<string, RpcConnectionState> GetConnectionStates();
    }
}