using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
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
    /// validation-2: the M2 fix made StopAsync and Dispose await the reconnect loop with a 10s
    /// backstop. These probes check the wait does not become a shutdown stall in the ordinary
    /// cases: stopping (and disposing without stopping) while a connection is parked in a long
    /// reconnect backoff, and while an attempt is parked against a silent blackhole.
    /// </summary>
    public class ShutdownLatencyProbes : IAsyncLifetime
    {
        private const int ServerPort = 11821;
        private static readonly string ServerId = $"server-127.0.0.1:{ServerPort}";

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public ShutdownLatencyProbes(ITestOutputHelper output) => _output = output;

        public Task InitializeAsync()
        {
            _ = typeof(ReconnectProbeGrain).Assembly;
            _ = typeof(IReconnectProbeGrain).Assembly;
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { try { await _clientHost.StopAsync(); } catch { } _clientHost.Dispose(); }
            if (_serverHost != null) { try { await _serverHost.StopAsync(); } catch { } _serverHost.Dispose(); }
        }

        private async Task StartAsync(int initialDelayMs, int maxDelayMs)
        {
            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<ReconnectProbeGrain>()
                       .AddAssemblyContaining<IReconnectProbeGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IReconnectProbeGrain).Assembly));
                    rpc.Services.Configure<RpcClientOptions>(o =>
                    {
                        o.ConnectionTimeoutMs = 60_000;
                        o.Reconnection.InitialDelayMs = initialDelayMs;
                        o.Reconnection.BackoffMultiplier = 1.0;
                        o.Reconnection.MaxDelayMs = maxDelayMs;
                        o.Reconnection.JitterFactor = 0.0;
                        o.Reconnection.MaxAttempts = -1;
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IRpcClient>();
            _client.ConnectionStateChanged += (_, e) => _events.Enqueue(e);
        }

        private async Task WaitForReconnectingAsync()
        {
            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTime.UtcNow < deadline)
            {
                if (_events.Any(e => e.NewState == RpcConnectionState.Reconnecting)) return;
                await Task.Delay(20);
            }

            throw new TimeoutException("never entered Reconnecting");
        }

        /// <summary>Stopping while the loop is asleep in a 30s backoff must not wait it out.</summary>
        [Fact]
        public async Task StopAsync_During_A_Long_Backoff_Returns_Promptly()
        {
            await StartAsync(initialDelayMs: 30_000, maxDelayMs: 30_000);

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            var server = _serverHost;
            _serverHost = null;
            await server.StopAsync();
            server.Dispose();

            await WaitForReconnectingAsync();
            await Task.Delay(500); // loop is now inside Task.Delay(30s)

            var host = _clientHost;
            _clientHost = null;
            var sw = Stopwatch.StartNew();
            await host.StopAsync();
            sw.Stop();
            _output.WriteLine($"[stop] StopAsync during a 30s backoff took {sw.ElapsedMilliseconds}ms");

            var disposeSw = Stopwatch.StartNew();
            host.Dispose();
            disposeSw.Stop();
            _output.WriteLine($"[stop] Dispose took {disposeSw.ElapsedMilliseconds}ms");

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3),
                $"StopAsync took {sw.Elapsed.TotalSeconds:F1}s while a reconnect loop was in backoff.");
            Assert.True(disposeSw.Elapsed < TimeSpan.FromSeconds(3),
                $"Dispose took {disposeSw.Elapsed.TotalSeconds:F1}s.");
        }

        /// <summary>
        /// validation-2 V2-4: StopAsync's bounded wait must honor the CancellationToken it was
        /// given. An already-cancelled token is the extreme case — the wait must be skipped, no
        /// cancellation may escape StopAsync, and shutdown must still complete promptly.
        /// </summary>
        [Fact]
        public async Task StopAsync_With_A_Cancelled_Token_Still_Shuts_Down_Promptly()
        {
            await StartAsync(initialDelayMs: 30_000, maxDelayMs: 30_000);

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            var server = _serverHost;
            _serverHost = null;
            await server.StopAsync();
            server.Dispose();

            await WaitForReconnectingAsync();
            await Task.Delay(500); // loop is now inside Task.Delay(30s)

            var host = _clientHost;
            _clientHost = null;
            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();

            // Drive the client's StopAsync directly: the generic Host applies its own policy
            // to an already-cancelled shutdown token before hosted services run, which is not
            // what this probe is about.
            var outside = host.Services.GetRequiredService<OutsideRpcClient>();
            var sw = Stopwatch.StartNew();
            await outside.StopAsync(cancelled.Token);
            sw.Stop();
            _output.WriteLine($"[stop] StopAsync with a pre-cancelled token took {sw.ElapsedMilliseconds}ms");

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(3),
                $"StopAsync took {sw.Elapsed.TotalSeconds:F1}s with a pre-cancelled shutdown token; " +
                "the token was not honored by the loss-handling wait.");
            Assert.Equal(RpcConnectionState.Closed, _client.GetConnectionState(ServerId));

            host.Dispose();
        }

        /// <summary>Disposing without StopAsync, mid-attempt against a silent blackhole.</summary>
        [Fact]
        public async Task Dispose_Without_Stop_During_An_InFlight_Attempt_Returns_Promptly()
        {
            await StartAsync(initialDelayMs: 200, maxDelayMs: 200);

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            var server = _serverHost;
            _serverHost = null;
            await server.StopAsync();
            server.Dispose();

            // Swallow the reconnect attempt's packets so it parks inside transport.ConnectAsync.
            using var blackhole = new UdpClient(new IPEndPoint(IPAddress.Loopback, ServerPort));

            await WaitForReconnectingAsync();
            await Task.Delay(1_500); // an attempt is now in flight

            var host = _clientHost;
            _clientHost = null;
            var sw = Stopwatch.StartNew();
            host.Dispose(); // no StopAsync: Dispose blocks on WaitForLossHandlingTasksAsync
            sw.Stop();
            _output.WriteLine($"[stop] Dispose (no StopAsync) mid-attempt took {sw.ElapsedMilliseconds}ms");

            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5),
                $"Dispose took {sw.Elapsed.TotalSeconds:F1}s with an attempt in flight; the 10s backstop in " +
                "WaitForLossHandlingTasksAsync was reached, meaning the loop did not observe cancellation.");
        }
    }
}
