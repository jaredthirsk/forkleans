using System;
using System.Net;
using System.Threading;

namespace Granville.Rpc.Configuration
{
    /// <summary>
    /// Options for configuring the RPC server.
    /// </summary>
    public class RpcServerOptions
    {
        /// <summary>
        /// Gets or sets the server name.
        /// </summary>
        public string ServerName { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the port to listen on.
        /// </summary>
        public int Port { get; set; } = 11111;

        /// <summary>
        /// Gets or sets the maximum number of concurrent connections.
        /// </summary>
        public int MaxConnections { get; set; } = 1000;

        /// <summary>
        /// Gets or sets the connection timeout in milliseconds.
        /// </summary>
        public int ConnectionTimeoutMs { get; set; } = 30000;

        /// <summary>
        /// Gets or sets the endpoint to listen on.
        /// </summary>
        public IPEndPoint ListenEndpoint { get; set; } = null!;

        /// <summary>
        /// Gets or sets how long a grain activation must be idle (no in-flight or queued
        /// requests) before it is deactivated and collected. Mirrors Orleans'
        /// <c>GrainCollectionOptions.CollectionAge</c> default of 15 minutes.
        /// Set to <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> to
        /// disable idle activation collection.
        /// </summary>
        public TimeSpan ActivationCollectionAge { get; set; } = DEFAULT_ACTIVATION_COLLECTION_AGE;

        /// <summary>
        /// The default value for <see cref="ActivationCollectionAge"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_ACTIVATION_COLLECTION_AGE = TimeSpan.FromMinutes(15);

        /// <summary>
        /// Gets or sets how often the catalog scans for idle activations to collect.
        /// Mirrors Orleans' <c>GrainCollectionOptions.CollectionQuantum</c> default of 1 minute.
        /// </summary>
        public TimeSpan ActivationCollectionQuantum { get; set; } = DEFAULT_ACTIVATION_COLLECTION_QUANTUM;

        /// <summary>
        /// The default value for <see cref="ActivationCollectionQuantum"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_ACTIVATION_COLLECTION_QUANTUM = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Gets or sets the deactivation budget. It bounds the server-shutdown wait for
        /// activations to finish deactivating, and it is the point at which the
        /// <c>OnDeactivateAsync</c> hook's <c>CancellationToken</c> is signalled. Neither
        /// in-flight turns nor the hook are ever abandoned — work that outlives this budget is
        /// logged and waited for, and any successor activation for the same grain id waits for
        /// it to complete, so "at most one live activation per grain id" always holds.
        /// Deliberately much shorter than Orleans' 30-second
        /// <c>GrainCollectionOptions.DeactivationTimeout</c>: an RPC game server has no durable
        /// state to flush, and its in-flight turns are expected to be short.
        /// </summary>
        public TimeSpan DeactivationTimeout { get; set; } = DEFAULT_DEACTIVATION_TIMEOUT;

        /// <summary>
        /// The default value for <see cref="DeactivationTimeout"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_DEACTIVATION_TIMEOUT = TimeSpan.FromSeconds(2);
    }
}