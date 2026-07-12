using System;
using System.Diagnostics;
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
    /// Coverage for WP-B-2 finding N1: retry policy defaults and scope. Retries must be
    /// opt-in (<c>MaxRetryAttempts</c> defaults to 0), because a retry re-invokes the grain
    /// method - at-least-once dispatch and multiplied failure latency are not something a
    /// consumer should get from an unconfigured client. And even when retries are opted in,
    /// methods attributed <see cref="RpcDeliveryMode.Unreliable"/> must never be retried:
    /// their callers accepted response loss, and replaying a stale unreliable message
    /// contradicts the mode's contract.
    /// </summary>
    public class RetryPolicyTests : IAsyncLifetime
    {
        private const int ServerPort = 11911;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public RetryPolicyTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _ = typeof(RetryProbeGrain).Assembly;
            _ = typeof(IRetryProbeGrain).Assembly;

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<RetryProbeGrain>()
                       .AddAssemblyContaining<IRetryProbeGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IRetryProbeGrain).Assembly));

                    // Short per-attempt timeout so the grain's slow first call (600ms) times
                    // out quickly. MaxRetryAttempts is deliberately NOT set here - the
                    // defaults test asserts the shipped default - and is overridden per-test
                    // via IOptions mutation where retries need to be opted in.
                    rpc.Services.Configure<RpcClientOptions>(options =>
                    {
                        options.RequestTimeoutMs = 150;
                        options.RetryDelayMs = 100;
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IClusterClient>();
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Retries_Are_Disabled_By_Default_So_A_Timeout_Invokes_The_Grain_Exactly_Once()
        {
            var options = _clientHost.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RpcClientOptions>>().Value;
            Assert.Equal(0, options.MaxRetryAttempts);

            var grain = _client.GetGrain<IRetryProbeGrain>("retry-default-probe");

            var sw = Stopwatch.StartNew();
            await Assert.ThrowsAsync<TimeoutException>(() => grain.SlowPing());
            sw.Stop();

            _output.WriteLine($"caller observed TimeoutException after {sw.ElapsedMilliseconds}ms");

            // One attempt at 150ms, no retry loop: well under a second even on a slow machine.
            Assert.True(sw.ElapsedMilliseconds < 1000,
                $"expected a single ~150ms attempt, saw {sw.ElapsedMilliseconds}ms - retries may have re-enabled themselves");

            // Let the abandoned in-flight invocation finish before counting.
            await Task.Delay(RetryProbeGrain.FirstCallDelayMs + 200);
            var count = await grain.GetCallCount();
            _output.WriteLine($"grain was physically invoked {count} time(s)");
            Assert.Equal(1, count);
        }

        [Fact]
        public async Task Unreliable_Methods_Are_Never_Retried_Even_When_Retries_Are_Opted_In()
        {
            var options = _clientHost.Services.GetRequiredService<Microsoft.Extensions.Options.IOptions<RpcClientOptions>>().Value;
            options.MaxRetryAttempts = 2;

            try
            {
                var grain = _client.GetGrain<IRetryProbeGrain>("retry-unreliable-probe");

                var sw = Stopwatch.StartNew();
                await Assert.ThrowsAsync<TimeoutException>(() => grain.SlowUnreliablePing());
                sw.Stop();

                _output.WriteLine($"caller observed TimeoutException after {sw.ElapsedMilliseconds}ms");
                Assert.True(sw.ElapsedMilliseconds < 1000,
                    $"expected a single ~150ms attempt with no retries, saw {sw.ElapsedMilliseconds}ms");

                await Task.Delay(RetryProbeGrain.FirstCallDelayMs + 200);
                var count = await grain.GetCallCount();
                _output.WriteLine($"grain was physically invoked {count} time(s)");
                Assert.Equal(1, count);
            }
            finally
            {
                options.MaxRetryAttempts = 0;
            }
        }
    }
}
