using Xunit;

// Every class in this assembly drives real UDP sockets on fixed localhost ports with
// wall-clock timing models (request timeouts, retry windows, disconnect-detection timeouts,
// reconnection backoff). Running classes in parallel makes those models flaky: e.g.
// RetryCorrelationTests' 300ms-timeout/650ms-response window fails when a concurrently
// running reconnection test is starting hosts and burning connect attempts. Sequential
// execution trades a longer wall-clock run for a deterministic suite.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
