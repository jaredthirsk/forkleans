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

        /// <summary>Options with the required ConfigureClient set. Tests that never actually connect
        /// still need it: it is validated at construction (see
        /// <see cref="ConstructingWithoutConfigureClient_ThrowsAnActionableError"/>).</summary>
        private static RpcClientMultiplexerOptions Options(bool healthChecks = false) => new()
        {
            EnableHealthChecks = healthChecks,
            ConfigureClient = rpc =>
            {
                rpc.UseLiteNetLib();
                rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
            }
        };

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
            var mux = new RpcClientMultiplexer(Options(), NullLogger());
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
            var mux = new RpcClientMultiplexer(Options(), NullLogger());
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
        /// WP-F-1 Finding 2 / WP-F-2 N3 (fixed): <em>every</em> sync GetGrain call shape must have an
        /// async counterpart, since the sync overloads' fail-fast message tells callers to "use the
        /// async grain APIs instead". WP-F-1's version of this guard was scoped to the generic
        /// overloads only, which let the five untyped GetGrain shapes keep pointing at an async API
        /// that did not exist for them. It is now unscoped: a new sync overload cannot be added
        /// without one.
        /// </summary>
        [Fact]
        public void IRpcClientMultiplexer_EveryGetGrainCallShape_HasAnAsyncCounterpart()
        {
            static string Shape(System.Reflection.MethodInfo m) =>
                (m.IsGenericMethodDefinition ? "<T>" : "") +
                string.Join(",", m.GetParameters().Select(p => p.ParameterType.Name));

            var asyncShapes = typeof(IRpcClientMultiplexer).GetMethods()
                .Where(m => m.Name == "GetGrainAsync")
                .Select(Shape)
                .ToHashSet();

            var syncShapes = typeof(IRpcClientMultiplexer).GetMethods()
                .Where(m => m.Name == "GetGrain")
                .ToList();

            Assert.True(syncShapes.Count(m => m.IsGenericMethodDefinition) > 1,
                "Expected multiple typed-key GetGrain overloads (string/Guid/long/compound).");
            Assert.True(syncShapes.Any(m => !m.IsGenericMethodDefinition),
                "Expected the untyped GetGrain(Type, key) / GetGrain(GrainId, ...) overloads to be in scope.");

            var uncovered = syncShapes.Where(m => !asyncShapes.Contains(Shape(m))).Select(Shape).ToList();
            Assert.True(uncovered.Count == 0,
                "GetGrain overloads with no GetGrainAsync counterpart: " + string.Join(" | ", uncovered));
        }

        /// <summary>
        /// WP-F-1 Finding 1 (fixed): RpcClientConnection used to build its per-server client host
        /// with <c>Host.CreateDefaultBuilder().UseOrleansRpcClientStandalone(rpc =&gt; rpc.ConnectTo(...))</c>
        /// and nothing else — no transport was ever selected, so DI could not resolve
        /// IRpcTransportFactory and *every* multiplexer connection failed, sync or async. The
        /// multiplexer now takes a required ConfigureClient callback that selects the transport
        /// (and serializer assemblies). This test drives it end to end against a real, live
        /// LiteNetLib server: the async escape hatch must connect and complete a real RPC call.
        /// </summary>
        [Fact]
        public async Task GetGrainAsync_ConnectsAndCompletesARealCall_AgainstALiveServer()
        {
            const int port = 11913;
            IHost serverHost = null;
            RpcClientMultiplexer mux = null;
            try
            {
                serverHost = Host.CreateDefaultBuilder()
                    .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                    .UseOrleansRpcStandalone(rpc =>
                    {
                        rpc.ConfigureEndpoint(port);
                        rpc.UseLiteNetLib();
                        rpc.AddAssemblyContaining<HelloGrain>()
                           .AddAssemblyContaining<IHelloGrain>();
                    })
                    .Build();
                await serverHost.StartAsync();

                mux = new RpcClientMultiplexer(Options(), NullLogger());
                await mux.RegisterServerAsync(new FakeServer { ServerId = "s1", HostName = "127.0.0.1", Port = port });

                // The server is real and reachable, but was never eagerly connected — the sync
                // overload must still refuse rather than block on connection establishment.
                Assert.Throws<InvalidOperationException>(() => mux.GetGrain<IHelloGrain>("mux-player"));

                // The async path connects (selecting the transport ConfigureClient asked for) and
                // completes a real round trip.
                var grain = await mux.GetGrainAsync<IHelloGrain>("mux-player");
                var reply = await grain.SayHello("multiplexer");
                Assert.Contains("multiplexer", reply);

                // Once connected, the sync overload works too — no blocking involved.
                var syncGrain = mux.GetGrain<IHelloGrain>("mux-player");
                Assert.Contains("multiplexer", await syncGrain.SayHello("multiplexer"));
            }
            finally
            {
                if (mux != null) await mux.DisposeAsync();
                if (serverHost != null) { try { await serverHost.StopAsync(); } catch { } serverHost.Dispose(); }
            }
        }

        /// <summary>
        /// WP-F-2 N3 (fixed): the untyped GetGrain(Type, key) shapes now have async counterparts
        /// too, and they are not merely declared — this drives GetGrainAsync(Type, string) against
        /// the same live server and completes a real call through the returned reference.
        /// </summary>
        [Fact]
        public async Task GetGrainAsync_UntypedTypeAndStringKeyOverload_ConnectsAndCompletesARealCall()
        {
            const int port = 11914;
            IHost serverHost = null;
            RpcClientMultiplexer mux = null;
            try
            {
                serverHost = Host.CreateDefaultBuilder()
                    .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                    .UseOrleansRpcStandalone(rpc =>
                    {
                        rpc.ConfigureEndpoint(port);
                        rpc.UseLiteNetLib();
                        rpc.AddAssemblyContaining<HelloGrain>()
                           .AddAssemblyContaining<IHelloGrain>();
                    })
                    .Build();
                await serverHost.StartAsync();

                mux = new RpcClientMultiplexer(Options(), NullLogger());
                await mux.RegisterServerAsync(new FakeServer { ServerId = "s1", HostName = "127.0.0.1", Port = port });

                var grain = await mux.GetGrainAsync(typeof(IHelloGrain), "untyped-player");
                var reply = await ((IHelloGrain)grain).SayHello("untyped");
                Assert.Contains("untyped", reply);
            }
            finally
            {
                if (mux != null) await mux.DisposeAsync();
                if (serverHost != null) { try { await serverHost.StopAsync(); } catch { } serverHost.Dispose(); }
            }
        }

        /// <summary>
        /// WP-F-2 N4 (fixed): the transport is not optional and the framework registers no default
        /// one, so a multiplexer built without ConfigureClient must fail loudly at construction.
        /// It used to be checked only at first connect, where both registration paths swallow the
        /// exception into a log line — leaving the caller to hit an unrelated "not connected yet"
        /// error at their first GetGrain, which tells them to enable EagerConnect they already have.
        /// </summary>
        [Fact]
        public void ConstructingWithoutConfigureClient_ThrowsAnActionableError()
        {
            var ex = Assert.Throws<ArgumentException>(() => new RpcClientMultiplexer(
                new RpcClientMultiplexerOptions { EnableHealthChecks = false }, NullLogger()));

            Assert.Contains("ConfigureClient", ex.Message);
            Assert.Contains("UseLiteNetLib", ex.Message);
        }

        /// <summary>
        /// Same check through the DI entry point an adopter actually uses: registering the
        /// multiplexer without ConfigureClient must fail when it is resolved, not silently produce
        /// a multiplexer that can never connect.
        /// </summary>
        [Fact]
        public void ResolvingFromDiWithoutConfigureClient_ThrowsAnActionableError()
        {
            var services = new ServiceCollection()
                .AddLogging()
                .AddRpcClientMultiplexer()
                .BuildServiceProvider();

            var ex = Assert.Throws<ArgumentException>(() => services.GetRequiredService<IRpcClientMultiplexer>());
            Assert.Contains("ConfigureClient", ex.Message);
        }

        /// <summary>
        /// WP-F-1 Finding 6 / WP-F-2's caveat on it: DisposeAsync was only ever exercised as test
        /// teardown, which proves it does not throw — not that it disposes. This asserts the
        /// multiplexer is actually disposed afterwards, and that a subsequent synchronous Dispose()
        /// (the IDisposable path) is a safe no-op rather than a double-teardown.
        /// </summary>
        [Fact]
        public async Task DisposeAsync_DisposesTheMultiplexer_AndASubsequentDisposeIsSafe()
        {
            var mux = new RpcClientMultiplexer(Options(), NullLogger());
            await mux.RegisterServerAsync(new FakeServer());

            await mux.DisposeAsync();

            Assert.Throws<ObjectDisposedException>(() => mux.GetRegisteredServers());
            Assert.Throws<ObjectDisposedException>(() => mux.GetGrain<IHelloGrain>("player-1"));

            mux.Dispose();              // IDisposable path after IAsyncDisposable: must not throw
            await mux.DisposeAsync();   // and must stay idempotent
        }
    }
}
