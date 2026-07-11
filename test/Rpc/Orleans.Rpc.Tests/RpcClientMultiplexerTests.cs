using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Xunit;
using Granville.Rpc.Hosting;
using Granville.Rpc.Multiplexing;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// WP-F review (ROADMAP 1.6 / D6, commit 7733d59e3): RpcClientMultiplexer had zero test
    /// coverage before this file, despite being touched by the sync-over-async fix. These tests
    /// probe that fix adversarially: the sync GetGrain overloads must fail fast instead of
    /// blocking a thread on real I/O, and the new GetGrainAsync escape hatch is checked for
    /// completeness rather than taken at face value.
    /// </summary>
    public class RpcClientMultiplexerTests
    {
        private static ILogger<RpcClientMultiplexer> NullLogger() => NullLogger<RpcClientMultiplexer>.Instance;

        private static IServiceProvider EmptyServices() => new ServiceCollection().BuildServiceProvider();

        private sealed class FakeServer : IServerDescriptor
        {
            public string ServerId { get; set; } = "fake-1";
            public string HostName { get; set; } = "127.0.0.1";
            public int Port { get; set; } = 44444;
            public Dictionary<string, string> Metadata { get; set; } = new();
            public bool IsPrimary { get; set; }
            public DateTime LastHealthCheck { get; set; }
            public ServerHealthStatus HealthStatus { get; set; } = ServerHealthStatus.Unknown;
        }

        /// <summary>A routing strategy that is genuinely asynchronous, unlike the built-in strategies
        /// which wrap plain in-memory lookups in Task.FromResult.</summary>
        private sealed class DelayedRoutingStrategy : IGrainRoutingStrategy
        {
            public async Task<string> SelectServerAsync(Type grainInterface, string grainKey,
                IReadOnlyDictionary<string, IServerDescriptor> servers, IRoutingContext context)
            {
                await Task.Delay(50);
                return servers.Keys.First();
            }
        }

        [Fact]
        public async Task GetGrain_StringKeyOverload_FailsFastInsteadOfBlocking_WhenServerNotConnected()
        {
            var mux = new RpcClientMultiplexer(new RpcClientMultiplexerOptions(), EmptyServices(), NullLogger());
            await mux.RegisterServerAsync(new FakeServer()); // EagerConnect defaults to false

            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<InvalidOperationException>(() => mux.GetGrain<IHelloGrain>("player-1"));
            sw.Stop();

            Assert.Contains("not connected yet", ex.Message);
            Assert.Contains("async grain APIs", ex.Message);

            // Pre-fix, GetRpcClient called connection.GetClientAsync().GetAwaiter().GetResult(),
            // which blocks the calling thread until the connection either succeeds or times out
            // (default ConnectionTimeout is 10s against an unreachable fake port). The fix must
            // fail synchronously instead of blocking for anywhere near that long.
            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"GetGrain took {sw.ElapsedMilliseconds}ms — looks like it's still blocking on connection establishment.");
        }

        [Fact]
        public async Task GetGrain_ThrowsClearException_WhenRoutingStrategyIsGenuinelyAsynchronous()
        {
            var mux = new RpcClientMultiplexer(new RpcClientMultiplexerOptions(), EmptyServices(), NullLogger());
            await mux.RegisterServerAsync(new FakeServer());
            mux.SetRoutingStrategy(new DelayedRoutingStrategy());

            var sw = Stopwatch.StartNew();
            var ex = Assert.Throws<InvalidOperationException>(() => mux.GetGrain<IHelloGrain>("player-1"));
            sw.Stop();

            Assert.Contains("did not resolve synchronously", ex.Message);
            Assert.Contains(nameof(DelayedRoutingStrategy), ex.Message);
            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"GetGrain took {sw.ElapsedMilliseconds}ms — expected an immediate synchronous-completion check, not a wait.");
        }

        /// <summary>
        /// WP-F-1 finding: GetGrainAsync exists ONLY for the GrainId-typed overload. The six
        /// other GetGrain overloads (string/Guid/long primary keys and their compound-key
        /// variants) — the shapes every IGrainWithStringKey/IGrainWithGuidKey/IGrainWithIntegerKey
        /// grain actually uses — have no async escape hatch. A caller using one of those
        /// overloads who hits the "not connected yet" exception is told by the message to "use
        /// the async grain APIs instead", but no such API exists for their call shape.
        ///
        /// If this test starts failing because GetGrainAsync grew a typed-key overload, that's
        /// good — update/remove this test and the corresponding finding.
        /// </summary>
        [Fact]
        public void IRpcClientMultiplexer_GetGrainAsync_OnlyCoversTheGrainIdOverload()
        {
            var asyncOverloads = typeof(IRpcClientMultiplexer).GetMethods()
                .Where(m => m.Name == "GetGrainAsync")
                .ToList();
            var syncOverloads = typeof(IRpcClientMultiplexer).GetMethods()
                .Where(m => m.Name == "GetGrain")
                .ToList();

            Assert.True(syncOverloads.Count > 1,
                "Expected multiple typed-key GetGrain overloads (string/Guid/long/compound).");
            var nonGrainIdSyncOverloads = syncOverloads
                .Where(m => m.GetParameters().Length == 0 || m.GetParameters()[0].ParameterType.Name != nameof(GrainId))
                .ToList();
            Assert.NotEmpty(nonGrainIdSyncOverloads);

            Assert.Single(asyncOverloads);
            Assert.Equal(nameof(GrainId), asyncOverloads[0].GetParameters()[0].ParameterType.Name);

            var asyncCoveredShapes = asyncOverloads.Select(m => m.GetParameters()[0].ParameterType.Name).ToHashSet();
            var uncoveredSyncOverloads = nonGrainIdSyncOverloads
                .Where(m => !asyncCoveredShapes.Contains(m.GetParameters()[0].ParameterType.Name))
                .ToList();
            Assert.NotEmpty(uncoveredSyncOverloads); // documents the gap; see summary above
        }

        /// <summary>
        /// Was written to prove the new GetGrainAsync(GrainId) escape hatch actually connects
        /// and completes a call end-to-end against a real, live, reachable server. Instead it
        /// surfaced a pre-existing, more severe bug (not introduced by 7733d59e3, but never
        /// caught because the multiplexer had zero tests until this file): every
        /// RpcClientConnection builds its own throwaway <c>IHost</c> in
        /// <c>EnsureConnectedAsync</c> via <c>Host.CreateDefaultBuilder()....UseOrleansRpcClient(rpc
        /// =&gt; rpc.ConnectTo(...))</c> — it never calls <c>rpc.UseLiteNetLib()</c>/<c>UseRuffles()</c>
        /// and never reuses the multiplexer's own <c>IServiceProvider</c> (stored in a field and
        /// never read). No transport is ever registered, so DI cannot resolve
        /// <c>IRpcTransportFactory</c> for <c>OutsideRpcClient</c> and every real connection
        /// attempt through the multiplexer fails. In its current state
        /// <c>RpcClientMultiplexer</c> cannot connect to any server, sync or async — which is
        /// presumably why it has zero consumers anywhere in this repository.
        /// </summary>
        [Fact]
        public async Task GetGrainAsync_GrainIdOverload_FailsBecauseConnectionNeverSelectsATransport()
        {
            const int port = 11913;
            IHost serverHost = null;
            IHost directClientHost = null;
            RpcClientMultiplexer mux = null;
            try
            {
                serverHost = Host.CreateDefaultBuilder()
                    .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                    .UseOrleansRpc(rpc =>
                    {
                        rpc.ConfigureEndpoint(port);
                        rpc.UseLiteNetLib();
                        rpc.AddAssemblyContaining<HelloGrain>()
                           .AddAssemblyContaining<IHelloGrain>();
                    })
                    .Build();
                await serverHost.StartAsync();

                // Obtain a real GrainId for IHelloGrain the same way application code would.
                directClientHost = Host.CreateDefaultBuilder()
                    .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                    .UseOrleansRpcClient(rpc =>
                    {
                        rpc.ConnectTo("127.0.0.1", port);
                        rpc.UseLiteNetLib();
                        rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
                    })
                    .Build();
                await directClientHost.StartAsync();
                var directClient = directClientHost.Services.GetRequiredService<IRpcClient>();
                var probe = directClient.GetGrain<IHelloGrain>("mux-probe");
                var grainId = probe.GetGrainId();

                mux = new RpcClientMultiplexer(new RpcClientMultiplexerOptions(), EmptyServices(), NullLogger());
                await mux.RegisterServerAsync(new FakeServer { ServerId = "s1", HostName = "127.0.0.1", Port = port });

                // The server is real and reachable, but was never eagerly connected — the sync
                // overload must still refuse rather than block.
                Assert.Throws<InvalidOperationException>(() => mux.GetGrain<IHelloGrain>(grainId));

                // Expected: the async escape hatch connects and completes the call. Actual: it
                // throws, because RpcClientConnection.EnsureConnectedAsync never selects a
                // transport for the connection it builds (see summary above) — so it can't
                // resolve IRpcTransportFactory and DI activation of OutsideRpcClient fails.
                var ex = await Assert.ThrowsAsync<InvalidOperationException>(
                    () => mux.GetGrainAsync<IHelloGrain>(grainId));
                Assert.Contains("IRpcTransportFactory", ex.InnerException?.Message ?? ex.Message);
            }
            finally
            {
                mux?.Dispose();
                if (directClientHost != null) { try { await directClientHost.StopAsync(); } catch { } directClientHost.Dispose(); }
                if (serverHost != null) { try { await serverHost.StopAsync(); } catch { } serverHost.Dispose(); }
            }
        }
    }
}
