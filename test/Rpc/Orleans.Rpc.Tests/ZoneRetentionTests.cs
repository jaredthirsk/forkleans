using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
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
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;
using Granville.Rpc.Zones;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// validation-2: the first multi-server zone-routing coverage in test/Rpc/. The
    /// rpc-client-resilience requirement "Zone Mapping and Manifest Retention During Reconnection"
    /// is specifically about NOT falling back to a different zone's server during an outage, and
    /// every existing reconnection test uses exactly one server — so the requirement's whole point
    /// has never been exercised.
    ///
    /// Two servers own zone 1 and zone 2. A client-side zone-detection strategy routes grain "z1"
    /// to zone 1 and "z2" to zone 2.
    /// </summary>
    public class ZoneRetentionTests : IAsyncLifetime
    {
        private const int PortZone1 = 11811;
        private const int PortZone2 = 11812;
        private static readonly string ServerZone1 = $"server-127.0.0.1:{PortZone1}";
        private static readonly string ServerZone2 = $"server-127.0.0.1:{PortZone2}";

        private readonly ITestOutputHelper _output;
        private IHost _zone1Host;
        private IHost _zone2Host;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public ZoneRetentionTests(ITestOutputHelper output) => _output = output;

        public Task InitializeAsync()
        {
            _ = typeof(ReconnectProbeGrain).Assembly;
            _ = typeof(IReconnectProbeGrain).Assembly;
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { try { await _clientHost.StopAsync(); } catch { } _clientHost.Dispose(); }
            if (_zone1Host != null) { try { await _zone1Host.StopAsync(); } catch { } _zone1Host.Dispose(); }
            if (_zone2Host != null) { try { await _zone2Host.StopAsync(); } catch { } _zone2Host.Dispose(); }
        }

        private static IHost BuildZoneServer(int port, int zoneId) =>
            Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(port);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSingleton<IZoneAwareRpcServer>(new FixedZone(zoneId));
                    rpc.AddAssemblyContaining<ReconnectProbeGrain>()
                       .AddAssemblyContaining<IReconnectProbeGrain>();
                })
                .Build();

        private async Task StartAsync(int maxAttempts)
        {
            _zone1Host = BuildZoneServer(PortZone1, 1);
            _zone2Host = BuildZoneServer(PortZone2, 2);
            await _zone1Host.StartAsync();
            await _zone2Host.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", PortZone1);
                    rpc.ConnectTo("127.0.0.1", PortZone2);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IReconnectProbeGrain).Assembly));
                    rpc.Services.AddSingleton<IZoneDetectionStrategy, KeyPrefixZoneStrategy>();
                    rpc.Services.Configure<RpcClientOptions>(o =>
                    {
                        o.ConnectionTimeoutMs = 3_000;
                        o.Reconnection.InitialDelayMs = 300;
                        o.Reconnection.BackoffMultiplier = 1.0;
                        o.Reconnection.MaxDelayMs = 300;
                        o.Reconnection.JitterFactor = 0.0;
                        o.Reconnection.MaxAttempts = maxAttempts;
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IRpcClient>();
            _client.ConnectionStateChanged += (_, e) =>
            {
                _output.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [event] {e}");
                _events.Enqueue(e);
            };
        }

        /// <summary>
        /// Spec scenario "Zone-targeted request during an outage": the request must fail fast, not
        /// land on the other server.
        /// </summary>
        [Fact]
        public async Task Zone_Targeted_Request_During_Outage_Fails_Fast_Instead_Of_Hitting_The_Other_Zones_Server()
        {
            await StartAsync(maxAttempts: 30); // stay in Reconnecting for the duration of the test

            var z1 = _client.GetGrain<IReconnectProbeGrain>("z1");
            var z2 = _client.GetGrain<IReconnectProbeGrain>("z2");
            Assert.Equal("a", await z1.Echo("a"));
            Assert.Equal("b", await z2.Echo("b"));

            var dead = _zone1Host;
            _zone1Host = null;
            await dead.StopAsync();
            dead.Dispose();

            await WaitForEventAsync(
                e => e.ServerId == ServerZone1 && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(15));

            // Zone 1's server is Reconnecting. Its zone mapping is retained as a routing
            // placeholder, so a zone-1 request must fail fast rather than silently reaching the
            // zone-2 server.
            await Assert.ThrowsAsync<RpcConnectionLostException>(() => z1.Echo("during-outage"));

            // Zone 2 is unaffected.
            Assert.Equal("still-fine", await z2.Echo("still-fine"));
        }

        /// <summary>
        /// The follow-on the spec does not describe: once zone 1's server is Failed, its zone
        /// mapping is removed (spec: "On transition to Failed or Closed, the mappings and manifest
        /// entry SHALL be removed"). What happens to zone-1 traffic after that?
        /// </summary>
        [Fact]
        public async Task Zone_Targeted_Request_After_Failed_Does_Not_Silently_Land_On_The_Other_Zones_Server()
        {
            await StartAsync(maxAttempts: 2); // exhaust quickly

            var z1 = _client.GetGrain<IReconnectProbeGrain>("z1");
            var z2 = _client.GetGrain<IReconnectProbeGrain>("z2");
            Assert.Equal("a", await z1.Echo("a"));
            Assert.Equal("b", await z2.Echo("b"));

            var dead = _zone1Host;
            _zone1Host = null;
            await dead.StopAsync();
            dead.Dispose();

            await WaitForEventAsync(
                e => e.ServerId == ServerZone1 && e.NewState == RpcConnectionState.Failed,
                TimeSpan.FromSeconds(60));

            Assert.Equal(RpcConnectionState.Failed, _client.GetConnectionState(ServerZone1));

            // Zone 2 still works.
            Assert.Equal("b2", await z2.Echo("b2"));

            // Zone 1 has no server. The request must not be quietly served by the zone-2
            // server (validation-2 V2-1): a zone-targeted request whose zone has no mapped
            // server fails with the typed zone-unavailable exception.
            Exception failure = null;
            string result = null;
            try
            {
                result = await z1.Echo("after-failed");
            }
            catch (Exception ex)
            {
                failure = ex;
            }

            _output.WriteLine($"[result] zone-1 call after Failed: result={result ?? "<none>"}, exception={failure?.GetType().Name}");

            Assert.True(failure != null,
                "A request targeting zone 1 succeeded after zone 1's server transitioned to Failed. " +
                "RemoveConnectionAsync deletes the zone→server mapping, so GetConnectionForRequest's zone lookup " +
                "misses and it falls through to `_connections.Values.FirstOrDefault(c => c.IsAvailable)` — the " +
                "zone-2 server. The request is silently executed on a server that does not own the target zone: " +
                "exactly the misrouting the zone-retention requirement exists to prevent, moved from the outage " +
                "window to the post-Failed window.");

            var zoneUnavailable = Assert.IsType<RpcZoneUnavailableException>(failure);
            Assert.Equal(1, zoneUnavailable.ZoneId);
        }

        /// <summary>
        /// validation-1 M4, end to end: a server that restarts owning a DIFFERENT zone must not
        /// keep its previous zone mapped to it. This is the "multi-server zone retention"
        /// integration gap the fix pass left open (only unit-level pruning tests were added).
        /// Reads the live zone→server table out of the client's RpcConnectionManager.
        /// </summary>
        [Fact]
        public async Task Server_Restarting_Into_A_Different_Zone_Has_Its_Stale_Zone_Pruned()
        {
            await StartAsync(maxAttempts: 30);

            var z1 = _client.GetGrain<IReconnectProbeGrain>("z1");
            var z2 = _client.GetGrain<IReconnectProbeGrain>("z2");
            Assert.Equal("a", await z1.Echo("a"));
            Assert.Equal("b", await z2.Echo("b"));

            Assert.Equal(ServerZone1, ZoneMappings()[1]);
            _output.WriteLine("[zones] before restart: " + Describe(ZoneMappings()));

            // Restart the zone-1 server on the same endpoint, now owning zone 3.
            var dead = _zone1Host;
            _zone1Host = null;
            await dead.StopAsync();
            dead.Dispose();

            await WaitForEventAsync(
                e => e.ServerId == ServerZone1 && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(15));

            _zone1Host = BuildZoneServer(PortZone1, 3);
            await _zone1Host.StartAsync();

            await WaitForEventAsync(
                e => e.ServerId == ServerZone1 && e.NewState == RpcConnectionState.Connected && e.IsReconnection,
                TimeSpan.FromSeconds(60));

            // Let the handshake ack's zone refresh settle.
            await Task.Delay(500);

            var mappings = ZoneMappings();
            _output.WriteLine("[zones] after restart into zone 3: " + Describe(mappings));

            Assert.Equal(ServerZone1, mappings[3]);      // its new zone is mapped
            Assert.Equal(ServerZone2, mappings[2]);      // the other server is untouched
            Assert.False(mappings.ContainsKey(1),
                "The restarted server no longer owns zone 1, but zone 1 still maps to it. Zone-1 requests " +
                "would keep landing on a server that does not serve that zone (validation-1 M4).");
        }

        private IReadOnlyDictionary<int, string> ZoneMappings()
        {
            var outside = _clientHost.Services.GetRequiredService<OutsideRpcClient>();
            var field = typeof(OutsideRpcClient).GetField("_connectionManager",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var manager = (RpcConnectionManager)field.GetValue(outside);
            return manager.GetZoneMappings();
        }

        private static string Describe(IReadOnlyDictionary<int, string> m) =>
            string.Join(", ", m.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}->{kv.Value}"));

        private async Task<RpcConnectionStateChangedEventArgs> WaitForEventAsync(
            Func<RpcConnectionStateChangedEventArgs, bool> predicate, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            var inspected = 0;
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = _events.ToArray();
                for (; inspected < snapshot.Length; inspected++)
                {
                    if (predicate(snapshot[inspected]))
                    {
                        return snapshot[inspected];
                    }
                }

                await Task.Delay(25);
            }

            throw new TimeoutException(
                $"Expected connection state event not observed within {timeout}. Events seen: " +
                string.Join(", ", _events.Select(e => e.ToString())));
        }

        private sealed class FixedZone : IZoneAwareRpcServer
        {
            private readonly int _zoneId;
            public FixedZone(int zoneId) => _zoneId = zoneId;
            public int? GetZoneId() => _zoneId;
        }

        /// <summary>Grain "z1" belongs to zone 1, "z2" to zone 2; anything else is zone-agnostic.</summary>
        private sealed class KeyPrefixZoneStrategy : IZoneDetectionStrategy
        {
            public int? GetZoneId(GrainId grainId) => GetZoneId(grainId.Type, grainId.Key.ToString());

            public int? GetZoneId(GrainType grainType, string grainKey) => grainKey switch
            {
                "z1" => 1,
                "z2" => 2,
                _ => null,
            };
        }
    }
}
