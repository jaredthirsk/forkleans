using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Orleans;
using Orleans.Serialization;
using Granville.Rpc.Configuration;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// ADVERSARIAL validation for openspec add-activation-semantics (validation-1) plus the
    /// regression tests from its fix pass. These probe the hardest corners of the change:
    /// (1) a turn outliving the server's DeactivationTimeout (validation-1 F1 — the drain must
    /// wait for the turn, never abandon it), (2) whether a genuinely async turn (awaited
    /// Task.Delay) blocks other activations, and (3) shutdown staying bounded when a turn is
    /// stuck. They are written to FAIL if the spec-stated invariants are violated.
    ///
    /// Each test builds its own per-test host pair on a dedicated port (11821+) so it can set
    /// per-test server options without disturbing the primary ActivationSemanticsTests suite.
    /// </summary>
    public class ActivationSemanticsReviewTests
    {
        private readonly ITestOutputHelper _output;

        public ActivationSemanticsReviewTests(ITestOutputHelper output) => _output = output;

        private async Task<(IHost Server, IHost Client, IClusterClient ClusterClient)> StartHostsAsync(
            int port, Action<RpcServerOptions> configureServer = null)
        {
            _ = typeof(SerialProbeGrain).Assembly;
            _ = typeof(ISerialProbeGrain).Assembly;

            var server = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(port);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<SerialProbeGrain>()
                       .AddAssemblyContaining<ISerialProbeGrain>();
                    if (configureServer != null)
                    {
                        rpc.Services.Configure(configureServer);
                    }
                })
                .Build();
            await server.StartAsync();

            var client = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", port);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(ISerialProbeGrain).Assembly));
                })
                .Build();
            await client.StartAsync();

            await Task.Delay(300);

            return (server, client, client.Services.GetRequiredService<IClusterClient>());
        }

        private static async Task StopHostsAsync(IHost server, IHost client)
        {
            if (client != null) { await client.StopAsync(); client.Dispose(); }
            if (server != null) { await server.StopAsync(); server.Dispose(); }
        }

        private static long TimestampOf(
            System.Collections.Generic.List<(string Event, long Timestamp)> log, string evt)
            => log.Single(e => e.Event == evt).Timestamp;

        /// <summary>
        /// REGRESSION (validation-1 F1, fixed): a turn that runs longer than DeactivationTimeout
        /// must NOT be abandoned by the deactivation drain. Pre-fix, the drain gave up after the
        /// timeout, ran OnDeactivateAsync over the still-executing turn body, removed the
        /// activation from the catalog, and a follow-up request spun up a successor activation
        /// that overlapped the still-running predecessor.
        ///
        /// The spec requires: OnDeactivateAsync runs "after all in-flight turns for that
        /// activation have completed", and "at most one live activation per grain id" with the
        /// successor's OnActivateAsync starting only after the predecessor finished deactivating.
        /// Post-fix, DeactivationTimeout bounds the OnDeactivateAsync hook and the shutdown wait,
        /// never the drain — so a request issued mid-drain waits for the long turn instead of
        /// overlapping it.
        /// </summary>
        [Fact]
        public async Task Turn_Outliving_DeactivationTimeout_Does_Not_Overlap_Its_Successor()
        {
            var (server, client, cluster) = await StartHostsAsync(11821, options =>
            {
                // Short deactivation budget; disable idle collection so DeactivateOnIdle is the
                // only deactivation trigger in play.
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(500);
                options.ActivationCollectionAge = TimeSpan.Zero;
            });
            try
            {
                var grain = cluster.GetGrain<IAbandonmentProbeGrain>("abandon");

                // A1: self-deactivate, then keep the turn body running for 3s — far past the
                // 500ms DeactivationTimeout.
                var longTurn = grain.SelfDeactivateThenRun(3000);

                // Well past the DeactivationTimeout, with A1's turn still in flight, issue a
                // follow-up request. It must wait for A1's turn to drain and OnDeactivateAsync
                // to complete, then be served by a fresh successor activation.
                await Task.Delay(1200);
                Assert.False(longTurn.IsCompleted,
                    "Precondition broke: predecessor turn finished before the successor request was issued — retune timings.");
                var successorNumber = await grain.GetActivationNumber();
                _output.WriteLine($"Successor activation number: {successorNumber}");
                Assert.Equal(2, successorNumber);

                var predecessorResult = await longTurn;
                Assert.Equal(1, predecessorResult);

                var log = AbandonmentProbeGrain.EventLog["abandon"]
                    .OrderBy(e => e.Timestamp)
                    .ToList();
                _output.WriteLine("Events: " + string.Join(", ", log.Select(e => $"{e.Event}@{e.Timestamp}")));

                var turnEnd1 = TimestampOf(log, "turn-end:1");
                var deactivate1 = TimestampOf(log, "deactivate:1");
                var activate2 = TimestampOf(log, "activate:2");

                // Invariant A: OnDeactivateAsync must not run until the in-flight turn drains.
                Assert.True(deactivate1 >= turnEnd1,
                    $"OnDeactivateAsync (t={deactivate1}) ran BEFORE the in-flight turn drained (t={turnEnd1}) — " +
                    "DeactivationTimeout abandoned a live turn and ran OnDeactivateAsync over it.");

                // Invariant B: at most one live activation — the successor must not activate
                // while the predecessor turn is still executing.
                Assert.True(activate2 >= turnEnd1,
                    $"Successor activation (t={activate2}) started BEFORE the predecessor turn finished (t={turnEnd1}) — " +
                    "two live activations for one grain id overlapped.");

                // The hook must get its own DeactivationTimeout budget: even though the drain
                // consumed far more than the 500ms budget, OnDeactivateAsync's token must not be
                // already cancelled at entry (pre-fix it got the drain's exhausted token and was
                // silently abandoned).
                Assert.False(AbandonmentProbeGrain.DeactivateTokenCancelledAtEntry["abandon:1"],
                    "OnDeactivateAsync was entered with an already-cancelled token — the hook got the drain's leftover budget instead of its own.");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        /// <summary>
        /// Bounded shutdown: with the drain no longer abandonable, DeactivationTimeout instead
        /// bounds the catalog's shutdown WAIT. A turn stuck far beyond the budget must not hang
        /// server StopAsync — the catalog logs, abandons the wait (the activation stays
        /// Deactivating, so no successor can ever be created), and shutdown proceeds.
        /// </summary>
        [Fact]
        public async Task Shutdown_With_Stuck_Turn_Completes_Within_Bound()
        {
            var (server, client, _cluster) = await StartHostsAsync(11823, options =>
            {
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(500);
                options.ActivationCollectionAge = TimeSpan.Zero;
            });
            try
            {
                var grain = _cluster.GetGrain<IAbandonmentProbeGrain>("stuck-shutdown");

                // A turn that outlives the entire test; DeactivateOnIdle inside it starts a
                // deactivation whose (unbounded) drain will never finish while we watch.
                var stuckTurn = grain.SelfDeactivateThenRun(60000);
                _ = stuckTurn.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // observe; it will fault when hosts die
                await Task.Delay(400); // let the turn enter its body

                // Stop the client first so the pending call doesn't interfere with its shutdown.
                await client.StopAsync();

                var sw = Stopwatch.StartNew();
                await server.StopAsync();
                sw.Stop();
                _output.WriteLine($"Server StopAsync with a stuck 60s turn took {sw.ElapsedMilliseconds}ms");

                Assert.True(sw.ElapsedMilliseconds < 10000,
                    $"Server shutdown took {sw.ElapsedMilliseconds}ms despite DeactivationTimeout=500ms — a stuck turn hangs shutdown.");
            }
            finally
            {
                client.Dispose();
                server.Dispose();
            }
        }

        /// <summary>
        /// PROPERTY PROBE (expected to PASS): an awaited Task.Delay inside a non-reentrant turn
        /// must not block other activations, nor block an [AlwaysInterleave] method on the same
        /// activation. If the turn queue held a thread or serialized across activations, the
        /// concurrent probes below would be stalled behind the 4s blocker.
        /// </summary>
        [Fact]
        public async Task Slow_Async_Turn_Does_Not_Block_Other_Activations()
        {
            var (server, client, cluster) = await StartHostsAsync(11822);
            try
            {
                var blocker = cluster.GetGrain<ISerialProbeGrain>("blocker");

                // Kick off a long serial turn (awaited Task.Delay(4000)); do not await it.
                var slow = blocker.SlowCall(4000);
                await Task.Delay(400); // let the turn enter the method body

                var sw = Stopwatch.StartNew();

                // 15 pings to 15 DIFFERENT activations, plus an [AlwaysInterleave] probe on the
                // blocker itself — all concurrently, while the blocker turn is mid-flight.
                var pingTasks = Enumerable.Range(0, 15)
                    .Select(i => cluster.GetGrain<ISerialProbeGrain>($"other-{i}").Ping())
                    .ToArray();
                var interleaved = blocker.IsInsideSlowCall();

                var pingResults = await Task.WhenAll(pingTasks);
                var interleavedResult = await interleaved;
                sw.Stop();

                _output.WriteLine($"15 cross-activation pings + interleave probe completed in {sw.ElapsedMilliseconds}ms " +
                                  $"while a 4000ms turn held the blocker; interleave observed inside-slow-call={interleavedResult}");

                Assert.All(pingResults, r => Assert.Equal("pong", r));

                // If other activations were serialized behind the blocker they would take ~4000ms.
                Assert.True(sw.ElapsedMilliseconds < 2000,
                    $"Cross-activation calls took {sw.ElapsedMilliseconds}ms — a slow turn appears to block other activations.");

                // The [AlwaysInterleave] method must have run while the serial turn was inside its body.
                Assert.True(interleavedResult,
                    "[AlwaysInterleave] probe did not observe the serial turn in flight — it was gated behind the slow turn.");

                Assert.Equal(1, await slow); // blocker never saw concurrent execution of its serial method
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }
    }
}
