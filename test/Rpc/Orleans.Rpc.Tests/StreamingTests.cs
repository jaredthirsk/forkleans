using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Granville.Rpc.Configuration;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Authorization;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// End-to-end coverage for openspec rework-async-enumerable-streaming (ROADMAP 1.8):
    /// IAsyncEnumerable grain methods stream over RPC via Orleans' pull-based enumeration —
    /// generated proxies drive unary IAsyncEnumerableGrainExtension calls, so method identity
    /// travels as the serialized invokable and resilience/turn semantics are inherited from
    /// the unary path. Server-side enumerator lifecycle (progress, cancellation, disposal) is
    /// verified through the probe grain's static tracking state.
    ///
    /// Each test builds its own server/client pair on a dedicated port because several tests
    /// need per-test server options (poll bound, expiration, collection age) or stop the
    /// server mid-test.
    /// </summary>
    public class StreamingTests
    {
        private readonly ITestOutputHelper _output;

        public StreamingTests(ITestOutputHelper output) => _output = output;

        /// <summary>
        /// Denies stream starts for <c>SecuredNumbers</c> by resolved method name. If stream
        /// authorization failed to unwrap the inner request, the resolved method would be
        /// <c>StartEnumeration</c> and nothing would ever be denied.
        /// </summary>
        internal sealed class DenySecuredNumbersFilter : IRpcAuthorizationFilter
        {
            public Task<AuthorizationResult> AuthorizeAsync(RpcAuthorizationContext context, CancellationToken cancellationToken = default)
            {
                if (context.Method.Name == nameof(IStreamingTestGrain.SecuredNumbers))
                {
                    return Task.FromResult(AuthorizationResult.Fail("Denied by streaming test filter"));
                }

                return Task.FromResult(AuthorizationResult.Success());
            }
        }

        /// <summary>
        /// Models a default-deny deployment: application grain methods are allowed, while
        /// framework extension interfaces are not independently whitelisted. Stream polls and
        /// teardown must inherit the successful start decision instead of reaching this filter
        /// as <see cref="IAsyncEnumerableGrainExtension"/> calls.
        /// </summary>
        internal sealed class WhitelistStreamingGrainFilter : IRpcAuthorizationFilter
        {
            public Task<AuthorizationResult> AuthorizeAsync(RpcAuthorizationContext context, CancellationToken cancellationToken = default)
            {
                return Task.FromResult(context.GrainInterface == typeof(IStreamingTestGrain)
                    ? AuthorizationResult.Success()
                    : AuthorizationResult.Fail($"Interface {context.GrainInterface.Name} is not whitelisted"));
            }
        }

        private async Task<(IHost Server, IHost Client, IClusterClient ClusterClient)> StartHostsAsync(
            int port,
            Action<RpcServerOptions> configureServer = null,
            Action<RpcClientOptions> configureClient = null,
            Action<IRpcServerBuilder> configureServerBuilder = null)
        {
            _ = typeof(StreamingTestGrain).Assembly;
            _ = typeof(IStreamingTestGrain).Assembly;

            var server = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(port);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<StreamingTestGrain>()
                       .AddAssemblyContaining<IStreamingTestGrain>();
                    if (configureServer != null)
                    {
                        rpc.Services.Configure(configureServer);
                    }

                    configureServerBuilder?.Invoke(rpc);
                })
                .Build();
            await server.StartAsync();

            var client = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", port);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IStreamingTestGrain).Assembly));
                    if (configureClient != null)
                    {
                        rpc.Services.Configure(configureClient);
                    }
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

        private static async Task<bool> WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (await condition())
                {
                    return true;
                }

                await Task.Delay(100);
            }

            return await condition();
        }

        [Fact]
        public async Task Streams_Items_In_Order_Empty_And_Custom_Payloads()
        {
            var (server, client, cluster) = await StartHostsAsync(11841);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("basic");

                var items = new List<int>();
                await foreach (var item in grain.Counted(25))
                {
                    items.Add(item);
                }

                Assert.Equal(Enumerable.Range(0, 25), items);

                var empty = new List<string>();
                await foreach (var item in grain.Empty())
                {
                    empty.Add(item);
                }

                Assert.Empty(empty);

                var payloads = new List<StreamPayload>();
                await foreach (var payload in grain.Payloads(5))
                {
                    payloads.Add(payload);
                }

                Assert.Equal(5, payloads.Count);
                Assert.Equal(new StreamPayload(3, "payload-3"), payloads[3]);
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Producer_Fault_Propagates_Original_Type_After_Items_And_Disposes_Enumerator()
        {
            var (server, client, cluster) = await StartHostsAsync(11842);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("fault");

                var items = new List<int>();
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                {
                    await foreach (var item in grain.FailAfter("fault-key", 3))
                    {
                        items.Add(item);
                    }
                });

                Assert.Equal(new[] { 0, 1, 2 }, items);
                Assert.Contains("FailAfter(3) deliberate failure", ex.Message);

                // The fault path must have disposed the server-side enumerator.
                Assert.True(await WaitUntilAsync(() => grain.WasFinallyRun("fault-key"), TimeSpan.FromSeconds(5)),
                    "server-side enumerator finally block did not run after producer fault");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Concurrent_Streams_From_One_Client_Are_Independent()
        {
            var (server, client, cluster) = await StartHostsAsync(11843);
            try
            {
                var grainA = cluster.GetGrain<IStreamingTestGrain>("conc-a");
                var grainB = cluster.GetGrain<IStreamingTestGrain>("conc-b");

                async Task<List<int>> ConsumeAsync(IAsyncEnumerable<int> stream)
                {
                    var received = new List<int>();
                    await foreach (var item in stream)
                    {
                        received.Add(item);
                    }

                    return received;
                }

                // Two concurrent streams on the same activation plus one on another grain.
                var results = await Task.WhenAll(
                    ConsumeAsync(grainA.CountedWithDelay(15, 40)),
                    ConsumeAsync(grainA.CountedWithDelay(15, 25)),
                    ConsumeAsync(grainB.CountedWithDelay(15, 30)));

                foreach (var result in results)
                {
                    Assert.Equal(Enumerable.Range(0, 15), result);
                }
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Pull_Based_Backpressure_Producer_Advances_One_Batch_Per_Poll()
        {
            var (server, client, cluster) = await StartHostsAsync(11844);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("backpressure");

                var stream = grain.CountedTracked("bp-key", 50).WithBatchSize(5);
                var enumerator = stream.GetAsyncEnumerator();

                Assert.True(await enumerator.MoveNextAsync());
                Assert.Equal(0, enumerator.Current);

                // The consumer has taken one item of a 50-item synchronously-available
                // stream. Pull-based flow control: the producer advanced exactly one batch
                // (5 yields), not to the end.
                await Task.Delay(500);
                Assert.Equal(5, await grain.GetYieldCount("bp-key"));

                var received = new List<int> { enumerator.Current };
                while (await enumerator.MoveNextAsync())
                {
                    received.Add(enumerator.Current);
                }

                await enumerator.DisposeAsync();

                Assert.Equal(Enumerable.Range(0, 50), received);
                Assert.Equal(50, await grain.GetYieldCount("bp-key"));
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Slow_Producer_Streams_Via_Heartbeats_Without_Timeouts()
        {
            // Poll bound far below the per-item production time: every item needs one or
            // more heartbeat round-trips, and none of the polls may surface as a timeout.
            var (server, client, cluster) = await StartHostsAsync(11845,
                options => options.AsyncEnumerableMoveNextTime = TimeSpan.FromMilliseconds(200));
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("heartbeat");

                var sw = Stopwatch.StartNew();
                var items = new List<int>();
                await foreach (var item in grain.CountedWithDelay(3, 700))
                {
                    items.Add(item);
                }

                sw.Stop();
                Assert.Equal(new[] { 0, 1, 2 }, items);
                Assert.True(sw.ElapsedMilliseconds >= 2000,
                    $"3 items at 700ms each arrived in {sw.ElapsedMilliseconds}ms - production delays must be real");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Consumer_Break_Tears_Down_Server_Side_Enumerator()
        {
            var (server, client, cluster) = await StartHostsAsync(11846);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("break");

                var received = 0;
                await foreach (var item in grain.Endless("break-key", 50))
                {
                    if (++received == 3)
                    {
                        break;
                    }
                }

                Assert.Equal(3, received);

                // break disposes the consumer-side enumerator, which sends the teardown call;
                // the server disposes the enumerator, running the producer's finally block.
                Assert.True(await WaitUntilAsync(() => grain.WasFinallyRun("break-key"), TimeSpan.FromSeconds(5)),
                    "server-side enumerator finally block did not run after consumer break");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task WithCancellation_Stops_Stream_And_Cancels_Server_Side_Token()
        {
            // Short poll bound so the consumer's cancellation (checked between heartbeat
            // polls) is observed quickly while the producer sits in its long delay.
            var (server, client, cluster) = await StartHostsAsync(11847,
                options => options.AsyncEnumerableMoveNextTime = TimeSpan.FromMilliseconds(200));
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("cancel");

                using var cts = new CancellationTokenSource();
                var received = 0;

                var consumer = Task.Run(async () =>
                {
                    await foreach (var item in grain.Endless("cancel-key", 30_000).WithCancellation(cts.Token))
                    {
                        received++;
                    }
                });

                // Let the enumeration start and the producer park in its 30s delay.
                await Task.Delay(700);
                cts.Cancel();

                // Orleans 10's AsyncEnumeratorProxy now follows the standard async-enumerable
                // contract and surfaces the consumer token as OperationCanceledException.
                await Assert.ThrowsAnyAsync<OperationCanceledException>(
                    () => consumer.WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.Equal(0, received);

                // ...and the teardown call cancels the producer's token mid-delay and runs
                // its finally block - verified server-side.
                Assert.True(await WaitUntilAsync(() => grain.WasCancellationObserved("cancel-key"), TimeSpan.FromSeconds(5)),
                    "producer did not observe cancellation of its enumeration token");
                Assert.True(await grain.WasFinallyRun("cancel-key"),
                    "server-side enumerator finally block did not run after cancellation");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Deactivation_Mid_Stream_Disposes_Enumerator_And_Aborts_Consumer()
        {
            var (server, client, cluster) = await StartHostsAsync(11848);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("deact");

                var received = 0;
                var ex = await Assert.ThrowsAsync<EnumerationAbortedException>(async () =>
                {
                    await foreach (var item in grain.Endless("deact-key", 50))
                    {
                        if (++received == 2)
                        {
                            await grain.DeactivateSelf();
                        }
                    }
                }).WaitAsync(TimeSpan.FromSeconds(20));

                _output.WriteLine($"Received {received} items before abort: {ex.Message}");
                Assert.True(received >= 2);

                // Deactivation tore the enumerator down server-side...
                Assert.True(await WaitUntilAsync(() => grain.WasFinallyRun("deact-key"), TimeSpan.FromSeconds(5)),
                    "deactivation did not dispose the server-side enumerator");

                // ...and the grain is freshly usable afterwards (streams do not resurrect).
                Assert.Equal("pong", await grain.Ping());
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Server_Kill_Mid_Stream_Faults_Consumer_Promptly()
        {
            var (server, client, cluster) = await StartHostsAsync(11849,
                // Park the reconnect loop out of the way so the fault is observed cleanly.
                configureClient: options => options.Reconnection.InitialDelayMs = 30_000);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("kill");

                // Producer sits in a non-cancellable 60s delay, so the in-flight poll can
                // only ever complete via connection loss.
                var consumer = Task.Run(async () =>
                {
                    await foreach (var item in grain.CountedWithDelay(1, 60_000))
                    {
                    }
                });

                await Task.Delay(500);

                var sw = Stopwatch.StartNew();
                await server.StopAsync();
                server.Dispose();
                server = null;

                var ex = await Assert.ThrowsAsync<RpcConnectionLostException>(
                    () => consumer.WaitAsync(TimeSpan.FromSeconds(15)));
                sw.Stop();

                _output.WriteLine($"Stream faulted {sw.ElapsedMilliseconds}ms after server stop: {ex.Message}");

                // Prompt: well under the 30s request timeout the poll would otherwise wait out.
                Assert.True(sw.ElapsedMilliseconds < 15_000,
                    $"stream took {sw.ElapsedMilliseconds}ms to fault after server stop");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Actively_Polled_Stream_Keeps_Activation_Alive_And_Orphan_Expires()
        {
            var (server, client, cluster) = await StartHostsAsync(11850, options =>
            {
                options.ActivationCollectionAge = TimeSpan.FromMilliseconds(1200);
                options.ActivationCollectionQuantum = TimeSpan.FromMilliseconds(250);
                options.AsyncEnumerableExpirationTime = TimeSpan.FromSeconds(1);
            });
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("alive");

                // Consume a stream for ~3s - longer than the collection age. The enumeration
                // must survive to completion: an evicted activation would abort it with
                // EnumerationAbortedException.
                var items = new List<int>();
                await foreach (var item in grain.CountedWithDelay(10, 300))
                {
                    items.Add(item);
                }

                Assert.Equal(Enumerable.Range(0, 10), items);

                // Orphan: start an enumeration, take one item, then vanish without disposing.
                // The expiration sweep must cancel and dispose the abandoned enumerator.
                var abandoned = grain.Endless("orphan-key", 50).GetAsyncEnumerator();
                Assert.True(await abandoned.MoveNextAsync());

                Assert.True(await WaitUntilAsync(() => grain.WasFinallyRun("orphan-key"), TimeSpan.FromSeconds(10)),
                    "abandoned enumerator was not expired and disposed by the sweep");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        // ---- validation-1 adversarial additions ----

        [Fact]
        public async Task Overloaded_Streaming_Methods_Resolve_By_Invokable_Identity()
        {
            // The spec requires method identity "including overload resolution" to travel in
            // the serialized invokable. Two IAsyncEnumerable<int> overloads that differ only in
            // arity must each reach their own implementation; if the extension resolved by name
            // or by anything ambiguous, one would shadow the other.
            var (server, client, cluster) = await StartHostsAsync(11852);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("overload");

                var oneArg = new List<int>();
                await foreach (var item in grain.Overloaded(7))
                {
                    oneArg.Add(item);
                }

                var twoArg = new List<int>();
                await foreach (var item in grain.Overloaded(7, 5))
                {
                    twoArg.Add(item);
                }

                Assert.Equal(new[] { 1007 }, oneArg);   // 1000 + 7
                Assert.Equal(new[] { 2012 }, twoArg);   // 2000 + 7 + 5
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Slow_Consumer_Does_Not_Let_A_Fast_Producer_Buffer_Ahead()
        {
            // Slow consumer versus fast (fully synchronous) producer: pull-based flow control
            // means the producer must never run ahead of what the consumer has pulled. With a
            // batch size of 1 the producer may only ever be one item in front, no matter how
            // long the consumer dawdles between pulls.
            var (server, client, cluster) = await StartHostsAsync(11853);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("slow-consumer");

                var stream = grain.CountedTracked("slow-key", 100).WithBatchSize(1);
                var enumerator = stream.GetAsyncEnumerator();

                var received = new List<int>();
                for (var pulled = 0; pulled < 5; pulled++)
                {
                    Assert.True(await enumerator.MoveNextAsync());
                    received.Add(enumerator.Current);

                    // Dawdle. A push producer would keep filling a buffer during this pause; a
                    // pull producer is parked and cannot advance without another poll.
                    await Task.Delay(300);

                    var yielded = await grain.GetYieldCount("slow-key");
                    Assert.True(yielded <= pulled + 1,
                        $"after pulling {pulled + 1} item(s) the producer had yielded {yielded} - it ran ahead of the consumer");
                }

                await enumerator.DisposeAsync();
                Assert.Equal(new[] { 0, 1, 2, 3, 4 }, received);

                // Teardown stops the producer well short of the 100 it would reach unbounded.
                Assert.True(await WaitUntilAsync(() => grain.WasFinallyRun("slow-key"), TimeSpan.FromSeconds(5)),
                    "disposing a partially-consumed stream did not tear down the server-side enumerator");
                Assert.True(await grain.GetYieldCount("slow-key") < 100,
                    "producer ran to completion despite the consumer abandoning the stream early");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Stream_Start_Is_Authorized_Against_The_Streamed_Method()
        {
            var (server, client, cluster) = await StartHostsAsync(11851,
                configureServerBuilder: rpc =>
                {
                    rpc.Services.AddRpcAuthorization(o => o.EnableAuthorization = true);
                    rpc.Services.AddRpcAuthorizationFilter<DenySecuredNumbersFilter>();
                });
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("authz");

                // The denial is keyed to the streamed method's name, which only resolves if
                // the server authorizes the inner request rather than StartEnumeration.
                var ex = await Assert.ThrowsAnyAsync<Exception>(async () =>
                {
                    await foreach (var item in grain.SecuredNumbers("sec-key"))
                    {
                    }
                });

                _output.WriteLine($"Denied stream start: {ex.GetType().Name}: {ex.Message}");
                Assert.Contains("Authorization denied", ex.Message);

                // No server-side enumerator was ever created.
                Assert.Equal(0, await grain.GetYieldCount("sec-key"));
                Assert.False(await grain.WasFinallyRun("sec-key"));

                // Unsecured streams on the same grain still work.
                var items = new List<int>();
                await foreach (var item in grain.Counted(3))
                {
                    items.Add(item);
                }

                Assert.Equal(new[] { 0, 1, 2 }, items);
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Authorized_Stream_Polls_And_Teardown_Bypass_Default_Deny_Filter()
        {
            var (server, client, cluster) = await StartHostsAsync(11854,
                configureServerBuilder: rpc =>
                {
                    rpc.Services.AddRpcAuthorization(o => o.EnableAuthorization = true);
                    rpc.Services.AddRpcAuthorizationFilter<WhitelistStreamingGrainFilter>();
                });
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("authz-whitelist");

                var received = 0;
                await foreach (var item in grain.Endless("authz-whitelist-key", 25))
                {
                    if (++received == 3)
                    {
                        break;
                    }
                }

                Assert.Equal(3, received);
                Assert.True(
                    await WaitUntilAsync(() => grain.WasFinallyRun("authz-whitelist-key"), TimeSpan.FromSeconds(5)),
                    "authorized stream teardown did not reach the server through the default-deny filter");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Deactivation_Wakes_A_Parked_Stream_Poll_Within_The_Deactivation_Budget()
        {
            const string trackingKey = "deact-parked-key";
            var tracking = StreamingTestGrain.TrackingByKey.GetOrAdd(
                trackingKey,
                static _ => new StreamingTestGrain.Tracking());

            var (server, client, cluster) = await StartHostsAsync(11855, options =>
            {
                options.AsyncEnumerableMoveNextTime = TimeSpan.FromSeconds(4);
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(500);
            });
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("deact-parked");
                var enumerator = grain.Endless(trackingKey, 30_000).GetAsyncEnumerator();
                var pendingMove = enumerator.MoveNextAsync().AsTask();

                Assert.True(
                    await WaitUntilAsync(() => Task.FromResult(tracking.Started), TimeSpan.FromSeconds(5)),
                    "stream producer never entered its parked MoveNext");

                var sw = Stopwatch.StartNew();
                await grain.DeactivateSelf();
                var stoppedPromptly = await WaitUntilAsync(
                    () => Task.FromResult(tracking.FinallyRan),
                    TimeSpan.FromSeconds(2));
                sw.Stop();

                Assert.True(stoppedPromptly,
                    $"parked stream delayed deactivation for more than {sw.Elapsed}; expected it to wake within the deactivation budget");
                await Assert.ThrowsAsync<EnumerationAbortedException>(
                    () => pendingMove.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Orphan_Sweep_Does_Not_Expire_An_Active_Long_Poll()
        {
            const string trackingKey = "active-poll-expiry-key";
            var tracking = StreamingTestGrain.TrackingByKey.GetOrAdd(
                trackingKey,
                static _ => new StreamingTestGrain.Tracking());

            var (server, client, cluster) = await StartHostsAsync(11856, options =>
            {
                // Deliberately stress the ordering: the expiration is shorter than a poll.
                // An active request is not an orphan and must survive this configuration.
                options.AsyncEnumerableMoveNextTime = TimeSpan.FromSeconds(3);
                options.AsyncEnumerableExpirationTime = TimeSpan.FromMilliseconds(250);
            });
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("active-poll-expiry");
                using var cts = new CancellationTokenSource();
                var enumerator = grain.Endless(trackingKey, 30_000).GetAsyncEnumerator(cts.Token);
                var pendingMove = enumerator.MoveNextAsync().AsTask();

                try
                {
                    Assert.True(
                        await WaitUntilAsync(() => Task.FromResult(tracking.Started), TimeSpan.FromSeconds(5)),
                        "stream producer never entered its active long-poll");

                    // The sweep runs after one second (its minimum period). The client is
                    // still awaiting this exact poll, so expiring it would be a false orphan.
                    await Task.Delay(1800);
                    Assert.False(pendingMove.IsCompleted,
                        "orphan sweep expired an enumeration while its poll was still active");
                }
                finally
                {
                    cts.Cancel();
                    try { await pendingMove.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                    try { await enumerator.DisposeAsync(); } catch { }
                }
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Type_Mismatched_Poll_Disposes_The_Server_Enumerator()
        {
            const string trackingKey = "type-mismatch-key";
            var tracking = StreamingTestGrain.TrackingByKey.GetOrAdd(
                trackingKey,
                static _ => new StreamingTestGrain.Tracking());

            var (server, client, cluster) = await StartHostsAsync(11857);
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("type-mismatch");
                var request = Assert.IsAssignableFrom<IAsyncEnumerableRequest<int>>(
                    grain.Endless(trackingKey, 25));
                var extension = grain.AsReference<IAsyncEnumerableGrainExtension>();
                var requestId = Guid.NewGuid();

                try
                {
                    var first = await extension.StartEnumeration(requestId, request);
                    Assert.Equal(EnumerationResult.Element, first.Status);

                    await Assert.ThrowsAsync<InvalidCastException>(async () =>
                    {
                        await extension.MoveNext<string>(requestId);
                    });

                    Assert.True(
                        await WaitUntilAsync(() => Task.FromResult(tracking.FinallyRan), TimeSpan.FromSeconds(2)),
                        "type-mismatched poll left its server-side enumerator alive");
                }
                finally
                {
                    try { await extension.DisposeAsync(requestId); } catch { }
                }
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }

        [Fact]
        public async Task Orphan_Teardown_Blocks_A_Successor_Activation_Until_The_Advance_Completes()
        {
            const string trackingKey = "orphan-lifecycle-key";
            var tracking = new StreamingTestGrain.Tracking();
            StreamingTestGrain.TrackingByKey[trackingKey] = tracking;

            var (server, client, cluster) = await StartHostsAsync(11858, options =>
            {
                options.AsyncEnumerableMoveNextTime = TimeSpan.FromMilliseconds(100);
                options.AsyncEnumerableExpirationTime = TimeSpan.FromMilliseconds(250);
                options.ActivationCollectionAge = TimeSpan.FromMilliseconds(1300);
                options.ActivationCollectionQuantum = TimeSpan.FromMilliseconds(100);
            });

            Task<string> successorPing = null;
            try
            {
                var grain = cluster.GetGrain<IStreamingTestGrain>("orphan-lifecycle");
                var request = Assert.IsAssignableFrom<IAsyncEnumerableRequest<int>>(
                    grain.NonCooperativeWait(trackingKey));
                var extension = grain.AsReference<IAsyncEnumerableGrainExtension>();

                // Drive only the first public extension call. It parks the non-cooperative
                // advance, returns a heartbeat, and is then deliberately abandoned without a
                // later poll or DisposeAsync call.
                var first = await extension.StartEnumeration(Guid.NewGuid(), request);
                Assert.Equal(EnumerationResult.Heartbeat, first.Status);
                Assert.True(tracking.Started, "stream producer never entered its pending advance");

                // The sweep's minimum period is one second. By 2.5 seconds the orphan has
                // expired and the activation is old enough for collection. A replacement
                // request must still wait for the predecessor's tracked iterator teardown.
                await Task.Delay(2500);
                successorPing = grain.Ping();

                var winner = await Task.WhenAny(successorPing, Task.Delay(750));
                Assert.NotSame(successorPing, winner);

                tracking.Release.TrySetResult(true);
                Assert.Equal("pong", await successorPing.WaitAsync(TimeSpan.FromSeconds(5)));
                Assert.True(
                    await WaitUntilAsync(() => Task.FromResult(tracking.FinallyRan), TimeSpan.FromSeconds(2)),
                    "orphaned iterator was not disposed after its pending advance completed");
            }
            finally
            {
                tracking.Release.TrySetResult(true);
                if (successorPing is not null)
                {
                    try { await successorPing.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
                }

                await StopHostsAsync(server, client);
            }
        }
    }
}
