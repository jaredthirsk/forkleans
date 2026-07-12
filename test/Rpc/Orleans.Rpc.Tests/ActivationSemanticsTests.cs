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
    /// Coverage for openspec add-activation-semantics (ROADMAP 1.5 / CRITICAL-REVIEW D5):
    /// per-activation serial turns with [Reentrant]/[AlwaysInterleave] opt-outs, grain
    /// lifecycle hooks (OnActivateAsync/OnDeactivateAsync), idle activation collection, and
    /// the at-most-one-live-activation-per-grain-id guarantee.
    ///
    /// Each test builds its own server/client pair on a dedicated port because several tests
    /// need per-test server options (short collection ages) or stop the server mid-test.
    /// </summary>
    public class ActivationSemanticsTests
    {
        private readonly ITestOutputHelper _output;

        public ActivationSemanticsTests(ITestOutputHelper output) => _output = output;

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

            // Give the handshake time to complete (same pattern as the other suites).
            await Task.Delay(300);

            return (server, client, client.Services.GetRequiredService<IClusterClient>());
        }

        private static async Task StopHostsAsync(IHost server, IHost client)
        {
            if (client != null) { await client.StopAsync(); client.Dispose(); }
            if (server != null) { await server.StopAsync(); server.Dispose(); }
        }

        [Fact]
        public async Task Two_Slow_Calls_To_One_Activation_Never_Overlap()
        {
            var (server, client, cluster) = await StartHostsAsync(11801);
            try
            {
                var grain = cluster.GetGrain<ISerialProbeGrain>("serial-overlap");

                var sw = Stopwatch.StartNew();
                var call1 = grain.SlowCall(600);
                var call2 = grain.SlowCall(600);
                var results = await Task.WhenAll(call1, call2);
                sw.Stop();

                _output.WriteLine($"Max observed concurrency: {results.Max()}, elapsed: {sw.ElapsedMilliseconds}ms");

                // Under turn-based execution the activation never observes 2 calls in flight,
                // and the two 600ms bodies must have run back to back.
                Assert.Equal(1, results.Max());
                Assert.True(sw.ElapsedMilliseconds >= 1100,
                    $"Two 600ms serial turns completed in {sw.ElapsedMilliseconds}ms - they must have overlapped");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Calls_To_Different_Activations_Run_Concurrently()
        {
            var (server, client, cluster) = await StartHostsAsync(11802);
            try
            {
                var grainA = cluster.GetGrain<ISerialProbeGrain>("cross-a");
                var grainB = cluster.GetGrain<ISerialProbeGrain>("cross-b");

                // Each call blocks inside the grain until the other activation arrives (or the
                // timeout elapses). Both returning true proves the two activations executed
                // concurrently - they are not serialized against each other.
                var results = await Task.WhenAll(
                    grainA.CrossActivationRendezvous("different-activations", 5000),
                    grainB.CrossActivationRendezvous("different-activations", 5000));

                Assert.True(results[0] && results[1], "Two different activations failed to execute concurrently");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Faulted_Turn_Does_Not_Poison_The_Queue()
        {
            var (server, client, cluster) = await StartHostsAsync(11803);
            try
            {
                var grain = cluster.GetGrain<ISerialProbeGrain>("faulted-turn");

                // Queue a healthy call behind the throwing one, then verify both outcomes.
                var throwing = grain.ThrowingCall();
                var queued = grain.Ping();

                await Assert.ThrowsAnyAsync<Exception>(() => throwing);
                Assert.Equal("pong", await queued);

                // The activation keeps serving requests afterwards too.
                Assert.Equal("pong", await grain.Ping());
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Reentrant_Grain_Executes_Calls_Concurrently()
        {
            var (server, client, cluster) = await StartHostsAsync(11804);
            try
            {
                var grain = cluster.GetGrain<IReentrantProbeGrain>("reentrant");

                // Each call blocks inside the grain until BOTH calls are inside the method
                // body. On a serial (non-reentrant) activation the second call could never
                // start while the first is waiting, and both would time out returning false.
                var results = await Task.WhenAll(
                    grain.SameActivationRendezvous(5000),
                    grain.SameActivationRendezvous(5000));

                Assert.True(results[0] && results[1], "[Reentrant] grain did not execute calls concurrently");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task AlwaysInterleave_Method_Bypasses_The_Gate_On_A_NonReentrant_Grain()
        {
            var (server, client, cluster) = await StartHostsAsync(11805);
            try
            {
                var grain = cluster.GetGrain<ISerialProbeGrain>("always-interleave");

                var slow = grain.SlowCall(1500);
                await Task.Delay(400);

                // If [AlwaysInterleave] were gated, this call would queue behind SlowCall and
                // observe _insideSlowCall == false after it finished.
                var interleaved = await grain.IsInsideSlowCall();

                Assert.True(interleaved, "[AlwaysInterleave] method waited for the in-flight serial turn");
                Assert.Equal(1, await slow);
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task OnActivate_Completes_Before_First_Call_And_Runs_Exactly_Once()
        {
            var (server, client, cluster) = await StartHostsAsync(11806);
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("lifecycle-first-call");

                // Race two "first" calls: activation is single-flight, so OnActivateAsync
                // (which takes 200ms) must run once and complete before either call executes.
                var results = await Task.WhenAll(
                    grain.WasActivateCompletedBeforeThisCall(),
                    grain.WasActivateCompletedBeforeThisCall());

                Assert.True(results[0] && results[1], "A call executed before OnActivateAsync completed");
                Assert.Equal(1, await grain.GetActivationNumber());

                var events = LifecycleProbeGrain.EventLog["lifecycle-first-call"].Select(e => e.Event).ToList();
                _output.WriteLine($"Events: {string.Join(", ", events)}");
                Assert.Equal(1, events.Count(e => e == "activate-end"));
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Failed_Activation_Is_Not_Cached()
        {
            var (server, client, cluster) = await StartHostsAsync(11807);
            try
            {
                var grain = cluster.GetGrain<IFailingActivationGrain>("failing-activation");

                // First call: OnActivateAsync throws, so the request fails...
                await Assert.ThrowsAnyAsync<Exception>(() => grain.GetActivationAttempt());

                // ...and the failed activation was not retained: the next call activates fresh
                // (attempt 2) and succeeds.
                Assert.Equal(2, await grain.GetActivationAttempt());
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Idle_Activation_Is_Evicted_And_Next_Call_Reactivates_Fresh()
        {
            var (server, client, cluster) = await StartHostsAsync(11808, options =>
            {
                options.ActivationCollectionAge = TimeSpan.FromMilliseconds(1200);
                options.ActivationCollectionQuantum = TimeSpan.FromMilliseconds(250);
            });
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("evict-idle");

                Assert.Equal(1, await grain.IncrementCounter());
                Assert.Equal(2, await grain.IncrementCounter());

                // Go idle past the collection age (plus scan-quantum and slow-hook margin).
                await Task.Delay(3000);

                // Fresh activation: in-memory counter reset, activation number bumped, and the
                // idle collection recorded an ActivationIdle deactivation.
                Assert.Equal(1, await grain.IncrementCounter());
                Assert.Equal(2, await grain.GetActivationNumber());

                var events = LifecycleProbeGrain.EventLog["evict-idle"].Select(e => e.Event).ToList();
                _output.WriteLine($"Events: {string.Join(", ", events)}");
                Assert.Contains($"deactivate-end:{DeactivationReasonCode.ActivationIdle}", events);
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Activation_Under_Load_Is_Not_Evicted()
        {
            var (server, client, cluster) = await StartHostsAsync(11809, options =>
            {
                options.ActivationCollectionAge = TimeSpan.FromMilliseconds(1200);
                options.ActivationCollectionQuantum = TimeSpan.FromMilliseconds(250);
            });
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("evict-load");

                // Keep the activation busy at intervals well under the collection age, for
                // longer than the collection age: state must survive the whole run.
                var counter = 0;
                for (var i = 0; i < 8; i++)
                {
                    counter = await grain.IncrementCounter();
                    await Task.Delay(300);
                }

                Assert.Equal(8, counter);
                Assert.Equal(1, await grain.GetActivationNumber());
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Request_During_Deactivation_Is_Served_By_A_Fresh_Successor_Without_Overlap()
        {
            var (server, client, cluster) = await StartHostsAsync(11810);
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("handoff");

                Assert.Equal(1, await grain.IncrementCounter());

                // DeactivateOnIdle: OnDeactivateAsync (400ms) starts once the turn drains. The
                // follow-up request must wait for it to finish, then land on a fresh activation.
                await grain.DeactivateSelf();
                Assert.Equal(1, await grain.IncrementCounter());
                Assert.Equal(2, await grain.GetActivationNumber());

                var log = LifecycleProbeGrain.EventLog["handoff"].ToList();
                _output.WriteLine($"Events: {string.Join(", ", log.Select(e => e.Event))}");

                var deactivateEnd = log.Single(e => e.Event.StartsWith("deactivate-end"));
                var secondActivateStart = log.Where(e => e.Event == "activate-start").Skip(1).Single();
                Assert.True(secondActivateStart.Timestamp >= deactivateEnd.Timestamp,
                    "Successor activation started before the predecessor finished OnDeactivateAsync");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Shutdown_Invokes_OnDeactivateAsync_On_Live_Activations()
        {
            var (server, client, cluster) = await StartHostsAsync(11811);
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("shutdown");
                Assert.Equal(1, await grain.IncrementCounter());
            }
            finally
            {
                await StopHostsAsync(server, client);
            }

            var events = LifecycleProbeGrain.EventLog["shutdown"].Select(e => e.Event).ToList();
            _output.WriteLine($"Events: {string.Join(", ", events)}");
            Assert.Contains($"deactivate-end:{DeactivationReasonCode.ShuttingDown}", events);
        }
    }
}
