namespace Granville.Rpc
{
    /// <summary>
    /// State of a single client-to-server RPC connection.
    /// </summary>
    public enum RpcConnectionState
    {
        /// <summary>
        /// An initial connection attempt is in progress. Initial-connect failures propagate to
        /// the caller and do not engage automatic reconnection.
        /// </summary>
        Connecting = 0,

        /// <summary>
        /// The connection is established: transport connected, handshake acknowledged and
        /// validated, manifest received. Requests can be sent.
        /// </summary>
        Connected = 1,

        /// <summary>
        /// An established connection was lost and automatic reconnection attempts are in
        /// progress. Requests routed to the connection fail fast with
        /// <see cref="RpcConnectionLostException"/>; the server's zone mappings and manifest
        /// are retained so zone-targeted requests are not silently rerouted to another server.
        /// </summary>
        Reconnecting = 2,

        /// <summary>
        /// The connection was lost and will not be recovered (reconnection disabled, or all
        /// attempts exhausted). The connection, its zone mappings, and its manifest have been
        /// removed.
        /// </summary>
        Failed = 3,

        /// <summary>
        /// The connection was closed deliberately (client stop/dispose or explicit disconnect).
        /// Never a failure signal; automatic reconnection does not engage.
        /// </summary>
        Closed = 4,
    }
}
