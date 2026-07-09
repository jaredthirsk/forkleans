namespace Granville.Rpc.Configuration
{
    /// <summary>
    /// Options for configuring the RPC transport layer.
    /// </summary>
    public class RpcTransportOptions
    {
        /// <summary>
        /// Gets or sets the transport type to use.
        /// </summary>
        public string TransportType { get; set; } = "LiteNetLib";

        /// <summary>
        /// Gets or sets the maximum packet size in bytes. Outbound sends exceeding this size
        /// are rejected by the transport rather than silently fragmented or dropped.
        /// </summary>
        public int MaxPacketSize { get; set; } = 1024 * 64; // 64KB

        /// <summary>
        /// Gets or sets the retry count for reliable messages. Honored by the Ruffles transport
        /// (maps to its per-channel resend attempt limit); LiteNetLib has no equivalent knob
        /// (it resends until acknowledged or the peer disconnect timeout elapses).
        /// </summary>
        public int ReliableRetryCount { get; set; } = 3;

        /// <summary>
        /// Gets or sets the minimum delay between reliable packet resend attempts, in
        /// milliseconds. Honored by the Ruffles transport only (see <see cref="ReliableRetryCount"/>).
        /// </summary>
        public int ReliableRetryTimeoutMs { get; set; } = 1000;
    }
}