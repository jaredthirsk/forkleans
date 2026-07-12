using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Orleans;
using Orleans.Serialization;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Transport.Ruffles;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// ROADMAP 1.4 / D8 hardening coverage: N concurrent clients exchanging messages while
    /// connections churn (clients disconnecting and reconnecting mid-run), exercised against
    /// both UDP transports.
    ///
    /// This is deliberately end-to-end rather than a transport-layer unit test, because the
    /// defects D8 called out only surface under real concurrency:
    /// - Event-driven receive dispatch (UnsyncedEvents / the Ruffles synchronization-event wait)
    ///   fires on the transport's own internal thread(s) concurrently with sends issued by many
    ///   client hosts and the server's grain-invocation continuations.
    /// - Peer state (now ConcurrentDictionary, keyed by full endpoint/connection id) is mutated
    ///   by connect/disconnect events firing concurrently with sends looking peers up.
    /// - Every client in this test connects from 127.0.0.1 with a different ephemeral port -
    ///   exactly the "same IP, different port" shape of the D8 NAT-collision bug - so a
    ///   regression back to IP-only peer matching would show up as echoes crossing between
    ///   clients (asserted below via a per-message nonce embedded in the payload).
    /// - Rented (ArrayPool) send/receive buffers are reused across many concurrent, interleaved
    ///   sends/receives - a use-after-return or torn-buffer bug would surface as corrupted or
    ///   truncated echo payloads, not just exceptions.
    /// </summary>
    public class TransportStressTests
    {
        [Fact]
        public Task LiteNetLib_Many_Concurrent_Clients_Exchange_Messages_While_Connections_Churn()
            => RunStressAsync("LiteNetLib", serverPort: 11620);

        /// <summary>
        /// Ruffles case of the same stress run - kept in the suite (rather than deleted) so it
        /// can be re-enabled the moment the blocking issue below is fixed, but currently skipped:
        /// getting this far already required two fixes that are squarely D8's territory and are
        /// applied in <c>RufflesTransport</c> regardless of this test's skip status - (1)
        /// <c>RuffleSocket.Start()</c> was never called, so the transport didn't do anything at
        /// all (<c>IsRunning</c> stayed false forever, <c>Poll()</c> unconditionally returned
        /// <c>Nothing</c>, sends went to an unbound socket); (2) MTU was stuck at Ruffles' 512-byte
        /// default forever (no path-MTU growth was enabled), so any message over 512 bytes on a
        /// non-fragmented channel - including the RPC handshake, which carries the full grain
        /// interface/assembly manifest and is routinely tens of KB - was silently rejected.
        ///
        /// Beyond those two, raising the connection MTU enough for the handshake to fit (so it
        /// stops being rejected as "too large") uncovers a third, deeper problem that is a defect
        /// inside the Ruffles library itself (v11.1.9), not in this project's transport code:
        /// <c>ReliableOrderedChannel.InternalUpdate</c>'s resend path throws
        /// <c>ArgumentException: Offset and length were out of bounds</c> from
        /// <c>Connection.SendInternal</c> when resending a large pending packet, which then
        /// prevents the channel from ever successfully delivering/acking that message - so the
        /// handshake (which Granville RPC sends via <c>RpcDeliveryMode.ReliableOrdered</c>) can
        /// never complete once it needs more than a trivial number of bytes. Ruffles has no
        /// ordered+fragmented channel type to route around this by fragmenting instead, so there
        /// is no fix available at the transport-configuration level - it needs either an upstream
        /// Ruffles fix/library bump, or a protocol-level change (e.g. the handshake not going
        /// over ReliableOrdered, or shrinking what it carries) that is out of scope for transport
        /// hardening. Tracked as a follow-up distinct from ROADMAP 1.4/D8.
        /// </summary>
        [Fact(Skip = "Blocked on a Ruffles v11.1.9 library defect in ReliableOrderedChannel's resend path for large messages (see doc comment) - the RPC handshake cannot currently complete over Ruffles. Not a regression from this change; re-enable once fixed.")]
        public Task Ruffles_Many_Concurrent_Clients_Exchange_Messages_While_Connections_Churn()
            => RunStressAsync("Ruffles", serverPort: 11621);

        private static async Task RunStressAsync(string transport, int serverPort)
        {
            const int PersistentClientCount = 6;
            const int CallsPerPersistentClient = 25;
            const int ChurnClientCount = 3;
            const int ChurnCycles = 4;

            _ = typeof(HelloGrain).Assembly;
            _ = typeof(IHelloGrain).Assembly;

            IHost serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(serverPort);
                    ConfigureTransport(rpc, transport);
                    rpc.AddAssemblyContaining<HelloGrain>()
                       .AddAssemblyContaining<IHelloGrain>();
                })
                .Build();
            await serverHost.StartAsync();

            try
            {
                var failures = new ConcurrentQueue<string>();

                // Persistent clients: each holds one connection open for the whole run and
                // hammers Echo concurrently with everyone else - the "N concurrent clients
                // exchanging messages" half of the requirement.
                var persistentClientTasks = Enumerable.Range(0, PersistentClientCount)
                    .Select(clientIndex => RunPersistentClientAsync(transport, serverPort, clientIndex, CallsPerPersistentClient, failures))
                    .ToArray();

                // Churn clients: repeatedly connect, make a couple of calls, then fully tear the
                // client host down (killing its transport/connection) and reconnect - the
                // "connections churn" half - concurrently with the persistent traffic above.
                var churnClientTasks = Enumerable.Range(0, ChurnClientCount)
                    .Select(clientIndex => RunChurnClientAsync(transport, serverPort, clientIndex, ChurnCycles, failures))
                    .ToArray();

                var allTasks = persistentClientTasks.Concat(churnClientTasks).ToArray();
                var completed = await Task.WhenAny(Task.WhenAll(allTasks), Task.Delay(TimeSpan.FromSeconds(90)));
                Assert.True(ReferenceEquals(completed, Task.WhenAll(allTasks)) || allTasks.All(t => t.IsCompleted),
                    "Stress run did not complete within the 90s bound - possible deadlock/hang introduced by the event-driven dispatch or peer-state changes.");

                // Propagate any exception from the tasks (e.g. a hung/broken connection).
                await Task.WhenAll(allTasks);

                Assert.True(failures.IsEmpty, "Failures during stress run:\n" + string.Join("\n", failures));
            }
            finally
            {
                await serverHost.StopAsync();
                serverHost.Dispose();
            }
        }

        private static void ConfigureTransport(IRpcServerBuilder rpc, string transport)
        {
            if (transport == "Ruffles")
            {
                rpc.UseRuffles();
            }
            else
            {
                rpc.UseLiteNetLib();
            }
        }

        private static void ConfigureTransport(IRpcClientBuilder rpc, string transport)
        {
            if (transport == "Ruffles")
            {
                rpc.UseRuffles();
            }
            else
            {
                rpc.UseLiteNetLib();
            }
        }

        private static async Task RunPersistentClientAsync(string transport, int serverPort, int clientIndex, int callCount, ConcurrentQueue<string> failures)
        {
            IHost clientHost = null;
            try
            {
                clientHost = BuildClientHost(transport, serverPort);
                await clientHost.StartAsync();
                var client = clientHost.Services.GetRequiredService<IClusterClient>();
                var grain = client.GetGrain<IHelloGrain>($"stress-persistent-{clientIndex}");

                // Fire all calls for this client concurrently too, not just across clients -
                // this is what actually exercises concurrent dispatch on a single connection's
                // receive path, not just concurrent connections.
                var callTasks = Enumerable.Range(0, callCount).Select(async callIndex =>
                {
                    var nonce = $"persistent-{clientIndex}-{callIndex}-{Guid.NewGuid():N}";
                    try
                    {
                        var response = await grain.Echo(nonce);
                        if (response != nonce)
                        {
                            failures.Enqueue($"[{transport}] persistent client {clientIndex} call {callIndex}: expected '{nonce}' but got '{response}' (payload corruption or cross-client routing).");
                        }
                    }
                    catch (Exception ex)
                    {
                        failures.Enqueue($"[{transport}] persistent client {clientIndex} call {callIndex} threw: {ex}");
                    }
                });

                await Task.WhenAll(callTasks);
            }
            catch (Exception ex)
            {
                failures.Enqueue($"[{transport}] persistent client {clientIndex} setup/teardown failed: {ex}");
            }
            finally
            {
                if (clientHost != null)
                {
                    await clientHost.StopAsync();
                    clientHost.Dispose();
                }
            }
        }

        private static async Task RunChurnClientAsync(string transport, int serverPort, int clientIndex, int cycles, ConcurrentQueue<string> failures)
        {
            for (var cycle = 0; cycle < cycles; cycle++)
            {
                IHost clientHost = null;
                try
                {
                    clientHost = BuildClientHost(transport, serverPort);
                    await clientHost.StartAsync();
                    var client = clientHost.Services.GetRequiredService<IClusterClient>();
                    var grain = client.GetGrain<IHelloGrain>($"stress-churn-{clientIndex}");

                    for (var call = 0; call < 2; call++)
                    {
                        var nonce = $"churn-{clientIndex}-{cycle}-{call}-{Guid.NewGuid():N}";
                        var response = await grain.Echo(nonce);
                        if (response != nonce)
                        {
                            failures.Enqueue($"[{transport}] churn client {clientIndex} cycle {cycle} call {call}: expected '{nonce}' but got '{response}'.");
                        }
                    }
                }
                catch (Exception ex)
                {
                    failures.Enqueue($"[{transport}] churn client {clientIndex} cycle {cycle} failed: {ex}");
                }
                finally
                {
                    // Tear the connection down hard (not a graceful drain) between cycles -
                    // this is the "churn": the server sees a disconnect event for this peer
                    // while other clients keep sending, immediately followed by a brand-new
                    // connection from a new ephemeral port for the next cycle.
                    if (clientHost != null)
                    {
                        await clientHost.StopAsync();
                        clientHost.Dispose();
                    }
                }
            }
        }

        private static IHost BuildClientHost(string transport, int serverPort)
        {
            return Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", serverPort);
                    ConfigureTransport(rpc, transport);
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
                })
                .Build();
        }
    }
}
