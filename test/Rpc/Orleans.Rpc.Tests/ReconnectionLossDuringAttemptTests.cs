using System;
using System.Collections.Concurrent;
using System.Diagnostics;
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
    /// <summary>
    /// validation-2 coverage for the spec sentence the validation-1 fix pass added and left
    /// untested: "A transport-level loss observed while an attempt is in flight SHALL fail that
    /// attempt rather than being ignored."
    ///
    /// A peer accepts the reconnect attempt's LiteNetLib connection, waits for the RPC handshake,
    /// and then drops the connection without ever acknowledging it. Before the fix,
    /// HandleConnectionLossAsync discarded any loss observed while the state was
    /// Connecting/Reconnecting, so the attempt sat out the full handshake wait instead of failing
    /// on the loss it had already been told about.
    /// </summary>
    public class ReconnectionLossDuringAttemptTests : IAsyncLifetime
    {
        private const int ServerPort = 11791;
        private static readonly string ServerId = $"server-127.0.0.1:{ServerPort}";
        private const int ConnectionTimeoutMs = 8_000;
        private const int InitialDelayMs = 500;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<(DateTime At, RpcConnectionStateChangedEventArgs Args)> _events = new();

        public ReconnectionLossDuringAttemptTests(ITestOutputHelper output) => _output = output;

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

        [Fact]
        public async Task Loss_During_A_Reconnect_Attempt_Fails_That_Attempt_Instead_Of_Waiting_Out_The_Handshake()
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
                        o.ConnectionTimeoutMs = ConnectionTimeoutMs;
                        o.Reconnection.InitialDelayMs = InitialDelayMs;
                        o.Reconnection.BackoffMultiplier = 1.0;
                        o.Reconnection.MaxDelayMs = InitialDelayMs;
                        o.Reconnection.JitterFactor = 0.0;
                        o.Reconnection.MaxAttempts = 3;
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IRpcClient>();
            _client.ConnectionStateChanged += (_, e) =>
            {
                _output.WriteLine($"[{DateTime.UtcNow:HH:mm:ss.fff}] [event] {e}");
                _events.Enqueue((DateTime.UtcNow, e));
            };

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            // Kill the real server and put a peer on its port that accepts the reconnect attempt's
            // transport connection, takes delivery of the RPC handshake, and then drops the
            // connection without acknowledging it.
            var host = _serverHost;
            _serverHost = null;
            await host.StopAsync();
            host.Dispose();

            using var dropper = new AcceptThenDropPeer(ServerPort, msg => _output.WriteLine($"[peer] {msg}"));

            var lost = await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Connected && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(15));

            var attemptFailed = await WaitForEventAsync(
                e => (e.PreviousState == RpcConnectionState.Reconnecting && e.NewState == RpcConnectionState.Reconnecting)
                     || e.NewState == RpcConnectionState.Failed,
                TimeSpan.FromSeconds(90));

            var elapsed = attemptFailed.At - lost.At;
            _output.WriteLine($"[result] attempt 1 failed {elapsed.TotalSeconds:F2}s after loss; " +
                              $"exception = {attemptFailed.Args.Exception?.GetType().Name}");

            Assert.True(dropper.SawHandshake,
                "The peer never received the client's RPC handshake; the test did not exercise the intended path.");
            Assert.NotNull(attemptFailed.Args.Exception);

            // The attempt was told the transport died. It must fail on that, not sit out the
            // handshake-acknowledgment wait. Budget: the backoff plus generous slack — but well
            // under ConnectionTimeoutMs (8s), so a pass cannot be explained by the H1(a) bound
            // alone, and far under the pre-fix hard-coded 30s handshake wait.
            var budget = TimeSpan.FromMilliseconds(InitialDelayMs) + TimeSpan.FromSeconds(3);
            Assert.True(elapsed < budget,
                $"A transport-level loss during the reconnect attempt was not routed to the attempt: it took " +
                $"{elapsed.TotalSeconds:F2}s to fail (budget {budget.TotalSeconds:F2}s). The loss was reported to " +
                $"OnConnectionClosed while the state was Reconnecting, so HandleConnectionLossAsync's Connected-only " +
                $"guard discarded it and the attempt waited out its handshake budget instead (validation-1 H1).");
        }

        private async Task<(DateTime At, RpcConnectionStateChangedEventArgs Args)> WaitForEventAsync(
            Func<RpcConnectionStateChangedEventArgs, bool> predicate, TimeSpan timeout)
        {
            var deadline = DateTime.UtcNow + timeout;
            var inspected = 0;
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = _events.ToArray();
                for (; inspected < snapshot.Length; inspected++)
                {
                    if (predicate(snapshot[inspected].Args))
                    {
                        return snapshot[inspected];
                    }
                }

                await Task.Delay(20);
            }

            throw new TimeoutException(
                $"Expected connection state event not observed within {timeout}. Events seen: " +
                string.Join(", ", _events.Select(e => e.Args.ToString())));
        }

        /// <summary>
        /// Accepts a LiteNetLib connection and, on receiving the first application payload (the
        /// RPC handshake), immediately disconnects the peer — a server that dies, is restarted, or
        /// rejects the session in the middle of a reconnect attempt, after the transport is up.
        /// </summary>
        private sealed class AcceptThenDropPeer : INetEventListener, IDisposable
        {
            private readonly NetManager _netManager;
            private readonly Action<string> _log;
            private int _handshakeSeen;

            public bool SawHandshake => Volatile.Read(ref _handshakeSeen) != 0;

            public AcceptThenDropPeer(int port, Action<string> log)
            {
                _log = log;
                NetDebug.Logger = null;
                _netManager = new NetManager(this) { AutoRecycle = true, UnsyncedEvents = true };
                if (!_netManager.Start(port))
                {
                    throw new InvalidOperationException($"Peer could not bind UDP port {port}");
                }
            }

            public void OnConnectionRequest(ConnectionRequest request) => request.Accept();

            public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
            {
                Interlocked.Exchange(ref _handshakeSeen, 1);
                reader.Recycle();
                _log("received the client's handshake; dropping the connection without acknowledging it");
                peer.Disconnect();
            }

            public void OnPeerConnected(NetPeer peer) => _log("accepted the reconnect attempt's transport connection");
            public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo) { }
            public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
            public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
            public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

            public void Dispose() => _netManager.Stop();
        }
    }
}
