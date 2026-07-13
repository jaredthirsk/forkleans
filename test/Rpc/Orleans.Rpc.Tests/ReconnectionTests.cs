using System;
using System.Collections.Concurrent;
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
using Orleans.Serialization;
using Granville.Rpc.Configuration;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Coverage for ROADMAP 1.3 / D4 (openspec add-client-reconnection): connection loss must
    /// not be terminal. Kills and restarts a real server host mid-traffic and asserts the
    /// client's state transitions (Connected → Reconnecting → Connected/Failed/Closed), the
    /// fail-fast <see cref="RpcConnectionLostException"/> semantics for in-flight and
    /// reconnecting-window requests, and the Connected(IsReconnection=true) re-registration
    /// hook.
    /// </summary>
    public class ReconnectionTests : IAsyncLifetime
    {
        private const int ServerPort = 11541;
        private static readonly string ServerId = $"server-127.0.0.1:{ServerPort}";

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public ReconnectionTests(ITestOutputHelper output) => _output = output;

        public Task InitializeAsync()
        {
            _ = typeof(ReconnectProbeGrain).Assembly;
            _ = typeof(IReconnectProbeGrain).Assembly;
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        private async Task StartServerAsync()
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
        }

        private async Task StopServerAsync()
        {
            var host = _serverHost;
            _serverHost = null;
            if (host != null)
            {
                await host.StopAsync();
                host.Dispose();
            }
        }

        private async Task StartClientAsync(Action<RpcClientOptions> configureOptions = null)
        {
            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IReconnectProbeGrain).Assembly));
                    rpc.Services.Configure<RpcClientOptions>(options =>
                    {
                        // Fast attempts so tests do not sit in backoff; individual tests
                        // override via configureOptions.
                        options.ConnectionTimeoutMs = 2_000;
                        options.Reconnection.InitialDelayMs = 200;
                        options.Reconnection.BackoffMultiplier = 1.5;
                        options.Reconnection.MaxDelayMs = 1_000;
                        options.Reconnection.MaxAttempts = 60;
                        configureOptions?.Invoke(options);
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IRpcClient>();
            _client.ConnectionStateChanged += (_, e) =>
            {
                _output.WriteLine($"[event] {e}");
                _events.Enqueue(e);
            };
        }

        /// <summary>
        /// Waits until an already-recorded or future state-change event matches the predicate.
        /// </summary>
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

        [Fact]
        public async Task Server_Restart_Reconnects_And_Grain_Calls_Succeed()
        {
            await StartServerAsync();
            await StartClientAsync();

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("before", await grain.Echo("before"));
            Assert.Equal(RpcConnectionState.Connected, _client.GetConnectionState(ServerId));

            // The re-registration hook: a grain call issued from the reconnected handler must
            // go over the new connection.
            var handlerCallResult = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            _client.ConnectionStateChanged += (_, e) =>
            {
                if (e.NewState == RpcConnectionState.Connected && e.IsReconnection)
                {
                    _ = Task.Run(async () =>
                    {
                        try { handlerCallResult.TrySetResult(await grain.Echo("from-handler")); }
                        catch (Exception ex) { handlerCallResult.TrySetException(ex); }
                    });
                }
            };

            await StopServerAsync();
            await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Connected && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(10));

            await StartServerAsync();
            var reconnected = await WaitForEventAsync(
                e => e.NewState == RpcConnectionState.Connected && e.IsReconnection,
                TimeSpan.FromSeconds(30));

            Assert.True(reconnected.AttemptNumber >= 1);
            Assert.Equal(RpcConnectionState.Connected, _client.GetConnectionState(ServerId));

            // Same client, same grain reference, no re-creation of anything.
            Assert.Equal("after", await grain.Echo("after"));
            Assert.Equal("from-handler", await handlerCallResult.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task InFlight_Request_Fails_Fast_With_RpcConnectionLostException()
        {
            await StartServerAsync();
            await StartClientAsync(o => o.Reconnection.InitialDelayMs = 10_000); // park the loop out of the way

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            // Hold a request in flight (server-side delay far above any test wait), then kill
            // the server underneath it. Default request timeout is 30s; fail-fast must beat it
            // by a wide margin.
            var inFlight = grain.DelayedEcho("never", 60_000);
            await Task.Delay(500); // let the request reach the server

            var stopwatch = Stopwatch.StartNew();
            await StopServerAsync();

            var ex = await Assert.ThrowsAsync<RpcConnectionLostException>(() => inFlight.WaitAsync(TimeSpan.FromSeconds(10)));
            stopwatch.Stop();

            Assert.Equal(ServerId, ex.ServerId);
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5),
                $"In-flight request took {stopwatch.Elapsed} to fail; expected prompt fail-fast");
        }

        [Fact]
        public async Task Request_During_Reconnecting_Fails_Fast_And_Is_Not_Retried()
        {
            await StartServerAsync();
            // Long first backoff keeps the state at Reconnecting for the whole test; retries
            // opted in to prove connection-lost failures bypass the timeout-retry policy.
            await StartClientAsync(o =>
            {
                o.Reconnection.InitialDelayMs = 30_000;
                o.MaxRetryAttempts = 2;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();
            await WaitForEventAsync(e => e.NewState == RpcConnectionState.Reconnecting, TimeSpan.FromSeconds(10));

            var stopwatch = Stopwatch.StartNew();
            var ex = await Assert.ThrowsAsync<RpcConnectionLostException>(() => grain.Echo("too-late"));
            stopwatch.Stop();

            Assert.Equal(ServerId, ex.ServerId);
            // Immediate rejection: no send, no request timeout, and no MaxRetryAttempts
            // retry cycle (which would add RetryDelayMs per attempt).
            Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(2),
                $"Request during Reconnecting took {stopwatch.Elapsed}; expected immediate fail-fast");
        }

        [Fact]
        public async Task Exhausted_Attempts_Transition_To_Failed_And_Clean_Up()
        {
            await StartServerAsync();
            await StartClientAsync(o =>
            {
                o.Reconnection.InitialDelayMs = 100;
                o.Reconnection.MaxDelayMs = 200;
                o.Reconnection.MaxAttempts = 2;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();

            var failed = await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Reconnecting && e.NewState == RpcConnectionState.Failed,
                TimeSpan.FromSeconds(60));

            Assert.Equal(2, failed.AttemptNumber);
            Assert.Equal(RpcConnectionState.Failed, _client.GetConnectionState(ServerId));

            // The connection (and with it the manifest/zone state) is gone: further calls fail
            // with the pre-existing "no connections" error rather than fail-fast-and-recover.
            await Assert.ThrowsAsync<InvalidOperationException>(() => grain.Echo("gone"));
        }

        [Fact]
        public async Task Reconnection_Disabled_Fails_Immediately_Without_Attempts()
        {
            await StartServerAsync();
            await StartClientAsync(o => o.Reconnection.Enabled = false);

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();

            var failed = await WaitForEventAsync(e => e.NewState == RpcConnectionState.Failed, TimeSpan.FromSeconds(10));
            Assert.Equal(RpcConnectionState.Connected, failed.PreviousState);
            Assert.DoesNotContain(_events, e => e.NewState == RpcConnectionState.Reconnecting);
        }

        [Fact]
        public async Task Deliberate_Stop_Transitions_To_Closed_Not_Failed()
        {
            await StartServerAsync();
            await StartClientAsync();

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            var clientHost = _clientHost;
            _clientHost = null;
            await clientHost.StopAsync();
            clientHost.Dispose();

            await WaitForEventAsync(e => e.NewState == RpcConnectionState.Closed, TimeSpan.FromSeconds(10));
            Assert.DoesNotContain(_events, e => e.NewState == RpcConnectionState.Reconnecting);
            Assert.DoesNotContain(_events, e => e.NewState == RpcConnectionState.Failed);
        }
    }
}
