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
        /// Gets or sets the maximum number of observer addresses which one handshaken client
        /// connection may register. This bounds both handshake replay snapshots and observer
        /// references admitted from authorized requests.
        /// </summary>
        public int MaxObserverRegistrationsPerConnection { get; set; } = 1024;

        /// <summary>
        /// Gets or sets the fallback timeout in milliseconds for a two-way observer callback.
        /// An invokable-specific Orleans response timeout takes precedence when supplied.
        /// </summary>
        public int ObserverResponseTimeoutMs { get; set; } = 30000;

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

        /// <summary>
        /// Gets or sets how long an <c>IAsyncEnumerable</c> MoveNext poll waits for the
        /// producer to yield before returning a heartbeat to the client (which transparently
        /// re-polls). Must stay comfortably under the client's request timeout, or slow
        /// producers would surface as spurious request timeouts instead of heartbeats.
        /// </summary>
        public TimeSpan AsyncEnumerableMoveNextTime { get; set; } = DEFAULT_ASYNC_ENUMERABLE_MOVE_NEXT_TIME;

        /// <summary>
        /// The default value for <see cref="AsyncEnumerableMoveNextTime"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_ASYNC_ENUMERABLE_MOVE_NEXT_TIME = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Gets or sets how long a server-side <c>IAsyncEnumerable</c> enumerator may go
        /// without being polled before it is cancelled and disposed. This is the leak guard
        /// for clients that vanish (crash, connection loss) without disposing their
        /// enumerator — and consequently the longest a deliberately slow consumer may pause
        /// between pulls. A poll after expiration faults the consumer with
        /// <c>EnumerationAbortedException</c>.
        /// </summary>
        public TimeSpan AsyncEnumerableExpirationTime { get; set; } = DEFAULT_ASYNC_ENUMERABLE_EXPIRATION_TIME;

        /// <summary>
        /// The default value for <see cref="AsyncEnumerableExpirationTime"/>.
        /// </summary>
        public static readonly TimeSpan DEFAULT_ASYNC_ENUMERABLE_EXPIRATION_TIME = TimeSpan.FromMinutes(2);
    }
}
