using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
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
    /// <summary>validation-2 fresh chaos scenarios.</summary>
    public class FreshChaosProbes : IAsyncLifetime
    {
        private const int ServerPort = 11831;
        private static readonly string ServerId = $"server-127.0.0.1:{ServerPort}";

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public FreshChaosProbes(ITestOutputHelper output) => _output = output;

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

        private async Task StartAsync(Action<RpcClientOptions> configure)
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
                    rpc.Services.Configure<RpcClientOptions>(o => configure(o));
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

        private async Task StopServerAsync()
        {
            var host = _serverHost;
            _serverHost = null;
            if (host != null) { await host.StopAsync(); host.Dispose(); }
        }

        /// <summary>
        /// validation-1 H2's disposition claims cleanup precedes the Failed event "in both paths".
        /// The shipped adversarial test only covers the attempts-exhausted path; this covers the
        /// reconnection-disabled path (HandleConnectionLossAsync's early return).
        /// </summary>
        [Fact]
        public async Task Reconnection_Disabled_Failed_Event_Is_Not_Raised_Before_Its_Cleanup()
        {
            await StartAsync(o => o.Reconnection.Enabled = false);

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            Exception probeException = null;
            var probed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _client.ConnectionStateChanged += (_, e) =>
            {
                if (e.NewState != RpcConnectionState.Failed) return;
#pragma warning disable xUnit1031
                try { grain.Echo("after-failed").GetAwaiter().GetResult(); }
#pragma warning restore xUnit1031
                catch (Exception ex) { probeException = ex; }
                probed.TrySetResult(true);
            };

            await StopServerAsync();
            await probed.Task.WaitAsync(TimeSpan.FromSeconds(30));

            _output.WriteLine($"[result] call from inside the Failed handler threw {probeException?.GetType().Name}");
            Assert.NotNull(probeException);
            Assert.False(probeException is RpcConnectionLostException,
                "With reconnection disabled, the Failed event was delivered while the connection was still " +
                "registered and routable: the cleanup the transition announces had not run yet.");
        }

        /// <summary>
        /// A server that rejects the reconnect attempt's connection request (e.g. a connect-key /
        /// version mismatch after a rolling upgrade). LiteNetLibClientTransport.ConnectAsync awaits
        /// a TaskCompletionSource&lt;bool&gt; that OnPeerDisconnected completes with `false`, and
        /// discards the result — so a rejected connect returns as success.
        /// </summary>
        [Fact]
        public async Task Reconnect_Attempt_Against_A_Rejecting_Server_Reports_A_Sane_Error()
        {
            await StartAsync(o =>
            {
                o.ConnectionTimeoutMs = 3_000;
                o.Reconnection.InitialDelayMs = 300;
                o.Reconnection.BackoffMultiplier = 1.0;
                o.Reconnection.MaxDelayMs = 300;
                o.Reconnection.JitterFactor = 0.0;
                o.Reconnection.MaxAttempts = 2;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();

            using var rejector = new RejectingPeer(ServerPort);

            var attemptFailed = await WaitForEventAsync(
                e => (e.PreviousState == RpcConnectionState.Reconnecting && e.NewState == RpcConnectionState.Reconnecting)
                     || e.NewState == RpcConnectionState.Failed,
                TimeSpan.FromSeconds(60));

            Assert.True(rejector.SawRequest, "The rejecting peer never saw a connection request.");
            _output.WriteLine($"[result] attempt reported {attemptFailed.Exception?.GetType().Name}: {attemptFailed.Exception?.Message}");

            Assert.NotNull(attemptFailed.Exception);
            Assert.False(attemptFailed.Exception is InvalidOperationException
                         && attemptFailed.Exception.Message.Contains("Not connected to server"),
                "A rejected connection surfaced as InvalidOperationException(\"Not connected to server.\") from the " +
                "send path: LiteNetLibClientTransport.ConnectAsync awaits TaskCompletionSource<bool> and discards the " +
                "result, so OnPeerDisconnected's TrySetResult(false) makes a rejected/dropped connect return as " +
                "success (it even logs \"Successfully connected\"). The failure only surfaces one step later, when " +
                "SendHandshake finds no peer.");

            // The V2-2 fix contract: the rejection is reported as a typed connection failure
            // from the connect itself, carrying the endpoint and LiteNetLib's disconnect reason.
            Assert.IsAssignableFrom<RpcConnectionLostException>(attemptFailed.Exception);
        }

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
                    if (predicate(snapshot[inspected])) return snapshot[inspected];
                }

                await Task.Delay(25);
            }

            throw new TimeoutException("Expected connection state event not observed within " + timeout +
                ". Events seen: " + string.Join(", ", _events.Select(e => e.ToString())));
        }

        /// <summary>A LiteNetLib peer that rejects every connection request.</summary>
        private sealed class RejectingPeer : INetEventListener, IDisposable
        {
            private readonly NetManager _netManager;
            private int _sawRequest;

            public bool SawRequest => Volatile.Read(ref _sawRequest) != 0;

            public RejectingPeer(int port)
            {
                NetDebug.Logger = null;
                _netManager = new NetManager(this) { AutoRecycle = true, UnsyncedEvents = true };
                if (!_netManager.Start(port))
                {
                    throw new InvalidOperationException($"Rejecting peer could not bind UDP port {port}");
                }
            }

            public void OnConnectionRequest(ConnectionRequest request)
            {
                Interlocked.Exchange(ref _sawRequest, 1);
                request.Reject();
            }

            public void OnPeerConnected(NetPeer peer) { }
            public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo) { }
            public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
            public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod) => reader.Recycle();
            public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
            public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

            public void Dispose() => _netManager.Stop();
        }
    }
}
