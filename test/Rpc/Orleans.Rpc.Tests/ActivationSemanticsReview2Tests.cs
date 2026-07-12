using System;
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
    /// validation-2 (fresh review of the F1 fix pass). Probes whether the "at most one live
    /// activation per grain id / successor's OnActivateAsync starts only after the predecessor's
    /// OnDeactivateAsync completed" invariant — which the F1 fix claims now holds unconditionally
    /// — still breaks when the OnDeactivateAsync HOOK itself outlives DeactivationTimeout (the
    /// F1 fix bounded the drain and the shutdown wait, but the per-activation hook was still
    /// abandoned on timeout, after which Deactivated completed and the catalog entry was removed:
    /// finding V2-1). Kept green as the V2-1 regression test: the hook's token is now signalled
    /// at the timeout but the hook is waited for, never abandoned.
    /// </summary>
    public class ActivationSemanticsReview2Tests
    {
        private readonly ITestOutputHelper _output;

        public ActivationSemanticsReview2Tests(ITestOutputHelper output) => _output = output;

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

        /// <summary>
        /// V2-1 regression test (red on the pre-fix code). LifecycleProbeGrain's
        /// OnDeactivateAsync sleeps 400ms (ignoring the cancellation token, like real cleanup
        /// that doesn't cooperate). With DeactivationTimeout=150ms the hook outlives its budget;
        /// pre-fix, DeactivateCoreAsync abandoned the WaitAsync, marked the activation
        /// Deactivated, and removed it from the catalog — so a follow-up request spun up a
        /// successor whose OnActivateAsync overlapped the still-running (detached) predecessor
        /// OnDeactivateAsync. Asserts the spec-correct ordering: the successor activates only
        /// after the hook actually completes.
        /// </summary>
        [Fact]
        public async Task Hook_Outliving_DeactivationTimeout_Does_Not_Overlap_Successor_Activation()
        {
            var (server, client, cluster) = await StartHostsAsync(11831, options =>
            {
                options.DeactivationTimeout = TimeSpan.FromMilliseconds(150);
                options.ActivationCollectionAge = TimeSpan.Zero;
            });
            try
            {
                var grain = cluster.GetGrain<ILifecycleProbeGrain>("hook-overlap");

                Assert.Equal(1, await grain.IncrementCounter()); // activate A1

                // DeactivateOnIdle: the drain is instant (the DeactivateSelf turn ends), then the
                // 400ms OnDeactivateAsync hook runs under a 150ms budget and is abandoned.
                await grain.DeactivateSelf();

                // Follow-up request → successor A2. It should not activate until A1's
                // OnDeactivateAsync has completed.
                Assert.Equal(1, await grain.IncrementCounter());
                Assert.Equal(2, await grain.GetActivationNumber());

                // Give the detached hook time to log its (late) completion.
                await Task.Delay(600);

                var log = LifecycleProbeGrain.EventLog["hook-overlap"]
                    .OrderBy(e => e.Timestamp)
                    .ToList();
                _output.WriteLine("Events: " + string.Join(", ", log.Select(e => $"{e.Event}@{e.Timestamp}")));

                var deactivateEnd = log.Single(e => e.Event.StartsWith("deactivate-end"));
                var secondActivateStart = log.Where(e => e.Event == "activate-start").Skip(1).Single();

                Assert.True(secondActivateStart.Timestamp >= deactivateEnd.Timestamp,
                    $"Successor OnActivateAsync (t={secondActivateStart.Timestamp}) started BEFORE the predecessor " +
                    $"OnDeactivateAsync completed (t={deactivateEnd.Timestamp}) — the hook-timeout path re-opens the " +
                    "successor overlap that the F1 fix claims to close unconditionally.");
            }
            finally
            {
                await StopHostsAsync(server, client);
            }
        }
    }
}
