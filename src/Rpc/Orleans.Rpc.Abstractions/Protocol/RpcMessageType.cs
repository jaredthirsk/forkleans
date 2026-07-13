namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// RPC message types.
    /// </summary>
    public enum RpcMessageType
    {
        /// <summary>
        /// Request message for invoking a grain method.
        /// </summary>
        Request = 1,

        /// <summary>
        /// Response message containing a grain result.
        /// </summary>
        Response = 2,

        /// <summary>
        /// Heartbeat message for connection health checks.
        /// </summary>
        Heartbeat = 3,

        /// <summary>
        /// Handshake message for establishing a connection.
        /// </summary>
        Handshake = 4,

        /// <summary>
        /// Handshake acknowledgment from the server.
        /// </summary>
        HandshakeAck = 5,

        /// <summary>
        /// Reserved for the retired async-enumerable start message.
        /// </summary>
        ReservedAsyncEnumerableRequest = 6,

        /// <summary>
        /// Reserved for the retired async-enumerable item message.
        /// </summary>
        ReservedAsyncEnumerableItem = 7,

        /// <summary>
        /// Reserved for the retired async-enumerable cancellation message.
        /// </summary>
        ReservedAsyncEnumerableCancel = 8,

        /// <summary>
        /// Observer registration control message.
        /// </summary>
        ObserverRegistration = 9,

        /// <summary>
        /// Server-to-client observer invocation.
        /// </summary>
        ObserverRequest = 10,

        /// <summary>
        /// Client rejection of an observer invocation.
        /// </summary>
        ObserverRejection = 11
    }
}
