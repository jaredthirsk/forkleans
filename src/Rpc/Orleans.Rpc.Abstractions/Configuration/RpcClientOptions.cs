using System;
using System.Collections.Generic;
using System.Net;

namespace Granville.Rpc.Configuration
{
    /// <summary>
    /// Options for configuring the RPC client.
    /// </summary>
    public class RpcClientOptions
    {
        /// <summary>
        /// Gets or sets the client ID.
        /// </summary>
        public string ClientId { get; set; } = Guid.NewGuid().ToString("N");

        /// <summary>
        /// Gets or sets the connection timeout in milliseconds. Bounds each phase of a
        /// connection attempt separately: the transport-level connect and the wait for the
        /// server's handshake acknowledgment — so a single attempt (initial or reconnect)
        /// takes at most roughly twice this value before failing. This is what bounds how
        /// long a half-open peer (transport reachable, handshake never acknowledged) can
        /// stall a reconnect attempt.
        /// </summary>
        public int ConnectionTimeoutMs { get; set; } = 30000;

        /// <summary>
        /// Gets or sets the request timeout in milliseconds.
        /// </summary>
        public int RequestTimeoutMs { get; set; } = 30000;

        /// <summary>
        /// Gets or sets how many additional times a timed-out request is retried. Defaults to 0
        /// (retries disabled): a retry re-invokes the grain method, so any value above 0 opts the
        /// client into at-least-once dispatch for non-idempotent methods and multiplies worst-case
        /// failure latency by (1 + MaxRetryAttempts). Methods whose resolved delivery mode is
        /// <see cref="RpcDeliveryMode.Unreliable"/> are never retried regardless of this setting —
        /// callers of unreliable methods have accepted response loss.
        /// </summary>
        public int MaxRetryAttempts { get; set; } = 0;

        /// <summary>
        /// Gets or sets the delay in milliseconds between retry attempts. Only used when
        /// <see cref="MaxRetryAttempts"/> is above 0.
        /// </summary>
        public int RetryDelayMs { get; set; } = 1000;

        /// <summary>
        /// Gets or sets the maximum number of admitted callbacks per observer which can be
        /// executing or waiting for its ordered dispatch queue. New callbacks are rejected
        /// loudly when this bound is reached.
        /// </summary>
        public int MaxPendingObserverCallbacks { get; set; } = 1024;

        /// <summary>
        /// Gets or sets the server endpoints to connect to.
        /// </summary>
        public List<IPEndPoint> ServerEndpoints { get; set; } = new List<IPEndPoint>();

        /// <summary>
        /// Gets or sets the automatic reconnection policy applied when an established
        /// connection is lost. See <see cref="RpcReconnectionOptions"/>.
        /// </summary>
        public RpcReconnectionOptions Reconnection { get; set; } = new RpcReconnectionOptions();
    }
}
