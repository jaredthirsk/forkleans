using System;
using System.Net;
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
    /// Adversarial coverage for ROADMAP 1.2 / D3's <c>RpcClientOptions.MaxRetryAttempts</c> /
    /// <c>RetryDelayMs</c> wiring (WP-B, a8999cf58): a retried request reuses the original
    /// request's <c>MessageId</c> verbatim, so the client correlates responses by an ID that
    /// no longer distinguishes "response to the attempt currently in flight" from "late
    /// response to an earlier attempt that merely hadn't answered yet, not one whose response
    /// was actually lost". These tests attempt to break that assumption.
    ///
    /// TIMING DEPENDENCY ON D5 (CRITICAL-REVIEW-2026-07): this test's model requires the retry
    /// attempt to execute on the grain *concurrently* with the still-running first attempt
    /// (call 2 must answer at ~650ms, inside its own 400-700ms window, which only works if it
    /// starts before call 1 finishes at 600ms). That concurrency exists today only because the
    /// server dispatches requests onto the same activation with no turn-based gate - the very
    /// defect D5 / ROADMAP 1.5 will fix. When per-activation queuing lands, call 2 will queue
    /// behind call 1 (start 600ms, answer 850ms, past its 700ms deadline) and this test will
    /// fail with a TimeoutException. That failure is NOT a regression in the retry-correlation
    /// fix (240101086) - rework this test's timing (e.g. mark RetryProbeGrain reentrant, or
    /// widen the retry attempt's timeout) rather than reverting the fix.
    /// </summary>
    public class RetryCorrelationTests : IAsyncLifetime
    {
        private const int ServerPort = 11511;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public RetryCorrelationTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _ = typeof(RetryProbeGrain).Assembly;
            _ = typeof(IRetryProbeGrain).Assembly;

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpc(rpc =>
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
                .UseOrleansRpcClient(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IRetryProbeGrain).Assembly));

                    // Request timeout (300ms) + retry delay (100ms) = 400ms before the retry's
                    // request reaches the server. Attempt 1's real response (from the grain's
                    // 600ms-delayed first physical call) arrives at ~600ms - after the retry has
                    // already registered a pending-request entry (at ~400ms) - and before the
                    // retry's own response (from the grain's 250ms-delayed later calls, arriving
                    // at ~650ms) or the retry's own timeout (~700ms).
                    rpc.Services.Configure<RpcClientOptions>(options =>
                    {
                        options.RequestTimeoutMs = 300;
                        options.MaxRetryAttempts = 1;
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
        public async Task Retry_Delivers_The_Retried_Attempts_Own_Response_Not_A_Stale_Earlier_Ones()
        {
            var grain = _client.GetGrain<IRetryProbeGrain>("retry-probe");

            // Should transparently retry once (attempt 1 times out at ~300ms, since the grain's
            // first physical call takes ~600ms) and return the *second* physical call's
            // response (~650ms, well within attempt 2's own timeout). If the client instead
            // surfaces attempt 1's late response - because it reused attempt 1's MessageId for
            // attempt 2's pending-request registration - this returns "call-1" at ~600ms,
            // before attempt 2's own response could arrive.
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var result = await grain.SlowPing();
            sw.Stop();

            _output.WriteLine($"SlowPing returned '{result}' after {sw.ElapsedMilliseconds}ms");

            Assert.Equal("call-2", result);
        }
    }
}
