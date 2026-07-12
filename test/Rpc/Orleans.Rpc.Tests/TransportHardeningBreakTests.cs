using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading;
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

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Adversarial coverage written during the WP-C-1 review of the D8 transport-hardening
    /// commits (4d280237d / e803c31ef / 779b56c92). These tests deliberately push harder than the
    /// existing <see cref="TransportStressTests"/> at the two failure modes that change is most
    /// likely to have gotten wrong:
    ///
    /// 1. Peer identity keyed by full endpoint (address AND port). The old code matched peers by
    ///    IP address alone, conflating clients behind one public IP. These tests keep MANY clients
    ///    alive simultaneously - all from 127.0.0.1, each on its own ephemeral port - and assert no
    ///    response ever crosses between them. A regression to address-only keying, or a torn
    ///    ArrayPool receive buffer, shows up as a wrong/corrupted echo rather than an exception.
    ///
    /// 2. Concurrent peer-dictionary mutation under connection churn. Connect/disconnect now fire
    ///    on LiteNetLib's own thread (UnsyncedEvents) concurrently with sends. These tests churn
    ///    connections hard while persistent clients keep sending, and assert the server keeps
    ///    correctly serving the survivors (i.e. a disconnect never evicts a live peer's mapping).
    /// </summary>
    public class TransportHardeningBreakTests
    {
        // Large, varied payload sizes chosen to straddle several ArrayPool<byte> bucket
        // boundaries (which are powers of two) on both the send and receive paths, while staying
        // safely under RpcTransportOptions.MaxPacketSize (64KB) once serialized. A use-after-return
        // or truncated-copy bug on the pooled buffers surfaces as a payload mismatch here.
        private static readonly int[] PayloadSizes = { 1, 900, 4096, 9001, 20000 };

        [Fact]
        public async Task LiteNetLib_Many_Simultaneous_Clients_Same_Ip_Distinct_Ports_Never_Cross_Talk()
        {
            const int serverPort = 11630;
            const int ClientCount = 12;
            const int CallsPerClient = 20;

            _ = typeof(HelloGrain).Assembly;
            _ = typeof(IHelloGrain).Assembly;

            IHost serverHost = BuildServerHost(serverPort);
            await serverHost.StartAsync();

            var clientHosts = new IHost[ClientCount];
            var failures = new ConcurrentQueue<string>();

            try
            {
                // Bring every client up first and keep them ALL connected at once, so the server's
                // peer table holds ClientCount distinct 127.0.0.1:<ephemeral> entries concurrently -
                // the strongest form of the "same IP, different port" test.
                for (var i = 0; i < ClientCount; i++)
                {
                    clientHosts[i] = BuildClientHost(serverPort);
                }
                await Task.WhenAll(clientHosts.Select(h => h.StartAsync()));

                var clientTasks = Enumerable.Range(0, ClientCount).Select(clientIndex => Task.Run(async () =>
                {
                    var client = clientHosts[clientIndex].Services.GetRequiredService<IClusterClient>();
                    // A per-client grain key so a cross-routed response would carry another client's
                    // marker and fail the exact-match assertion below.
                    var grain = client.GetGrain<IHelloGrain>($"break-client-{clientIndex}");

                    var callTasks = Enumerable.Range(0, CallsPerClient).Select(async callIndex =>
                    {
                        var size = PayloadSizes[(clientIndex + callIndex) % PayloadSizes.Length];
                        var nonce = MakePayload(clientIndex, callIndex, size);
                        try
                        {
                            var response = await grain.Echo(nonce);
                            if (response != nonce)
                            {
                                failures.Enqueue(
                                    $"client {clientIndex} call {callIndex} (size {size}): echo mismatch " +
                                    $"(len expected {nonce.Length}, got {response?.Length.ToString() ?? "null"}) - " +
                                    "cross-client routing or pooled-buffer corruption.");
                            }
                        }
                        catch (Exception ex)
                        {
                            failures.Enqueue($"client {clientIndex} call {callIndex} (size {size}) threw: {ex.Message}");
                        }
                    });
                    await Task.WhenAll(callTasks);
                })).ToArray();

                var all = Task.WhenAll(clientTasks);
                var done = await Task.WhenAny(all, Task.Delay(TimeSpan.FromSeconds(90)));
                Assert.True(ReferenceEquals(done, all),
                    "Simultaneous-clients run did not complete within 90s - possible hang.");
                await all;

                Assert.True(failures.IsEmpty, "Cross-talk/corruption failures:\n" + string.Join("\n", failures.Take(20)));
            }
            finally
            {
                foreach (var h in clientHosts)
                {
                    if (h != null)
                    {
                        try { await h.StopAsync(); } catch { /* teardown best-effort */ }
                        h.Dispose();
                    }
                }
                await serverHost.StopAsync();
                serverHost.Dispose();
            }
        }

        [Fact]
        public async Task LiteNetLib_Live_Peers_Survive_Aggressive_Concurrent_Churn()
        {
            const int serverPort = 11631;
            const int PersistentClientCount = 4;
            const int ChurnClientCount = 6;
            const int ChurnCyclesPerClient = 6;

            _ = typeof(HelloGrain).Assembly;
            _ = typeof(IHelloGrain).Assembly;

            IHost serverHost = BuildServerHost(serverPort);
            await serverHost.StartAsync();

            var failures = new ConcurrentQueue<string>();
            var stopPersistent = new CancellationTokenSource();

            try
            {
                var persistentHosts = new IHost[PersistentClientCount];
                for (var i = 0; i < PersistentClientCount; i++)
                {
                    persistentHosts[i] = BuildClientHost(serverPort);
                }
                await Task.WhenAll(persistentHosts.Select(h => h.StartAsync()));

                // Persistent clients keep hammering the server for the whole run. If a churn
                // client's disconnect ever evicts a live peer's endpoint mapping (a value-blind
                // TryRemove race), or corrupts the concurrent peer dictionaries, these calls start
                // failing - even though these connections are never themselves torn down.
                var persistentTasks = Enumerable.Range(0, PersistentClientCount).Select(clientIndex => Task.Run(async () =>
                {
                    var client = persistentHosts[clientIndex].Services.GetRequiredService<IClusterClient>();
                    var grain = client.GetGrain<IHelloGrain>($"survivor-{clientIndex}");
                    var call = 0;
                    while (!stopPersistent.IsCancellationRequested)
                    {
                        var nonce = MakePayload(clientIndex, call++, PayloadSizes[call % PayloadSizes.Length]);
                        try
                        {
                            var response = await grain.Echo(nonce);
                            if (response != nonce)
                            {
                                failures.Enqueue($"survivor {clientIndex} call {call}: echo mismatch during churn.");
                            }
                        }
                        catch (Exception ex)
                        {
                            failures.Enqueue($"survivor {clientIndex} call {call} threw during churn: {ex.Message}");
                        }

                        // A small yield/delay so the survivors sustain steady concurrent traffic
                        // through the churn without busy-spinning the CPU (which would starve
                        // other timing-sensitive tests when the suite runs classes in parallel).
                        await Task.Delay(3);
                    }
                })).ToArray();

                // Churn clients: connect, make a couple of calls, then hard-drop (Dispose without a
                // graceful drain) and immediately reconnect - many cycles, many clients, all at once.
                var churnTasks = Enumerable.Range(0, ChurnClientCount).Select(clientIndex => Task.Run(async () =>
                {
                    for (var cycle = 0; cycle < ChurnCyclesPerClient; cycle++)
                    {
                        IHost churnHost = null;
                        try
                        {
                            churnHost = BuildClientHost(serverPort);
                            await churnHost.StartAsync();
                            var client = churnHost.Services.GetRequiredService<IClusterClient>();
                            var grain = client.GetGrain<IHelloGrain>($"churn-{clientIndex}");
                            for (var call = 0; call < 2; call++)
                            {
                                var nonce = MakePayload(1000 + clientIndex, cycle * 10 + call, 512);
                                var response = await grain.Echo(nonce);
                                if (response != nonce)
                                {
                                    failures.Enqueue($"churn {clientIndex} cycle {cycle}: echo mismatch.");
                                }
                            }
                        }
                        catch (Exception ex)
                        {
                            failures.Enqueue($"churn {clientIndex} cycle {cycle} failed: {ex.Message}");
                        }
                        finally
                        {
                            if (churnHost != null)
                            {
                                try { await churnHost.StopAsync(); } catch { /* hard drop */ }
                                churnHost.Dispose();
                            }
                        }
                    }
                })).ToArray();

                await Task.WhenAll(churnTasks);

                // Let the survivors run a little longer after churn settles, then stop them and make
                // a final round of fresh calls: the server must still serve every live peer correctly.
                await Task.Delay(TimeSpan.FromMilliseconds(500));
                stopPersistent.Cancel();
                await Task.WhenAll(persistentTasks);

                foreach (var clientIndex in Enumerable.Range(0, PersistentClientCount))
                {
                    var client = persistentHosts[clientIndex].Services.GetRequiredService<IClusterClient>();
                    var grain = client.GetGrain<IHelloGrain>($"survivor-final-{clientIndex}");
                    var nonce = MakePayload(clientIndex, 999999, 4096);
                    var response = await grain.Echo(nonce);
                    Assert.True(response == nonce,
                        $"Survivor {clientIndex} could not complete a final call after churn - a churn disconnect likely evicted a live peer.");
                }

                foreach (var h in persistentHosts)
                {
                    await h.StopAsync();
                    h.Dispose();
                }

                Assert.True(failures.IsEmpty, "Churn failures:\n" + string.Join("\n", failures.Take(20)));
            }
            finally
            {
                stopPersistent.Cancel();
                await serverHost.StopAsync();
                serverHost.Dispose();
            }
        }

        private static string MakePayload(int clientIndex, int callIndex, int size)
        {
            // Deterministic, self-identifying, and unique per (client, call) so any cross-routed or
            // torn response is caught by an exact string compare. Padded to the requested size to
            // exercise a specific ArrayPool bucket.
            var head = $"c{clientIndex}-n{callIndex}-{Guid.NewGuid():N}-";
            if (size <= head.Length)
            {
                return head.Substring(0, Math.Max(1, size));
            }

            var sb = new StringBuilder(size);
            sb.Append(head);
            // Fill the tail with a client/call-dependent, position-dependent pattern so a
            // mid-buffer corruption (not just a wrong prefix) is still detected.
            var seed = (char)('A' + ((clientIndex + callIndex) % 26));
            while (sb.Length < size)
            {
                sb.Append((char)(seed + (sb.Length % 7)));
            }
            return sb.ToString();
        }

        private static IHost BuildServerHost(int serverPort)
        {
            return Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(serverPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<HelloGrain>()
                       .AddAssemblyContaining<IHelloGrain>();
                })
                .Build();
        }

        private static IHost BuildClientHost(int serverPort)
        {
            return Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", serverPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
                })
                .Build();
        }
    }
}
