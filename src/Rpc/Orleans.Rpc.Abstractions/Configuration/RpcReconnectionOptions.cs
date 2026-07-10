namespace Granville.Rpc.Configuration
{
    /// <summary>
    /// Controls automatic reconnection of client connections whose transport was lost after
    /// being established. Initial connection attempts are never retried by this mechanism —
    /// startup failures propagate to the caller.
    /// </summary>
    public class RpcReconnectionOptions
    {
        /// <summary>
        /// Gets or sets whether automatic reconnection is enabled. When <c>false</c>, a lost
        /// connection transitions directly to <see cref="RpcConnectionState.Failed"/> and is
        /// cleaned up immediately (pre-reconnection behavior).
        /// </summary>
        public bool Enabled { get; set; } = true;

        /// <summary>
        /// Gets or sets the delay before the first reconnection attempt, in milliseconds.
        /// </summary>
        public int InitialDelayMs { get; set; } = 500;

        /// <summary>
        /// Gets or sets the multiplier applied to the delay after each failed attempt.
        /// Attempt n waits min(<see cref="MaxDelayMs"/>, <see cref="InitialDelayMs"/> ×
        /// <see cref="BackoffMultiplier"/>^(n-1)), randomized by <see cref="JitterFactor"/>.
        /// </summary>
        public double BackoffMultiplier { get; set; } = 2.0;

        /// <summary>
        /// Gets or sets the upper bound for the backoff delay, in milliseconds.
        /// </summary>
        public int MaxDelayMs { get; set; } = 30_000;

        /// <summary>
        /// Gets or sets the jitter factor: each delay is multiplied by a uniform random value
        /// in [1 − JitterFactor, 1 + JitterFactor] so simultaneously-disconnected clients do
        /// not reconnect in lockstep. Must be in [0, 1).
        /// </summary>
        public double JitterFactor { get; set; } = 0.2;

        /// <summary>
        /// Gets or sets the maximum number of reconnection attempts per outage before the
        /// connection transitions to <see cref="RpcConnectionState.Failed"/> and is removed.
        /// Use -1 to retry forever.
        /// </summary>
        public int MaxAttempts { get; set; } = 10;
    }
}
