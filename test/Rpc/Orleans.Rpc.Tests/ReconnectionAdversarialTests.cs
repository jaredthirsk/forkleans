using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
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
    /// Adversarial coverage for the rpc-client-resilience spec, written against the chaos cases
    /// the shipped <see cref="ReconnectionTests"/> and <see cref="UdpDropReconnectionTests"/> do
    /// not exercise: a peer that accepts the transport connection but never completes the
    /// handshake ("half-open" server), and a deliberate stop that lands while a reconnect attempt
    /// is in flight.
    ///
    /// Both tests assert behavior the spec promises. They currently FAIL; see
    /// openspec/changes/archive/2026-07-10-add-client-reconnection/reviews/validation-1.md
    /// (findings 1, 2 and 3).
    /// </summary>
    public class ReconnectionAdversarialTests : IAsyncLifetime
    {
        private const int ServerPort = 11721;
        private static readonly string ServerId = $"server-127.0.0.1:{ServerPort}";

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public ReconnectionAdversarialTests(ITestOutputHelper output) => _output = output;

        public Task InitializeAsync()
        {
            _ = typeof(ReconnectProbeGrain).Assembly;
            _ = typeof(IReconnectProbeGrain).Assembly;
            return Task.CompletedTask;
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { try { await _clientHost.StopAsync(); } catch { } _clientHost.Dispose(); }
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

        private async Task StartClientAsync(Action<RpcClientOptions> configureOptions)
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
                        // A failed UDP connect can consume the whole production default on
                        // hosts which do not return ICMP port-unreachable. Keep test attempts
                        // bounded; individual timeout-specific cases override this value.
                        options.ConnectionTimeoutMs = 2_000;
                        configureOptions(options);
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

        private async Task<RpcConnectionStateChangedEventArgs> WaitForEventAsync(
            Func<RpcConnectionStateChangedEventArgs, bool> predicate, TimeSpan timeout, int skip = 0)
        {
            var deadline = DateTime.UtcNow + timeout;
            var inspected = skip;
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

        /// <summary>
        /// Spec (Automatic Reconnection): "Each attempt SHALL perform a full connection sequence:
        /// new transport, handshake, protocol/contract validation, and manifest update."
        ///
        /// A server that accepts the UDP connection but never acknowledges the handshake — a
        /// process restarted into a wedged state, a stale peer that answers LiteNetLib pings, a
        /// middlebox that passes the connect but drops the (large, fragmented) ack — makes the
        /// attempt block on a hard-coded 30s handshake wait. Nothing in RpcClientOptions bounds
        /// it, so with the default MaxAttempts=10 the connection can sit in Reconnecting (failing
        /// every request fast) for five minutes before it either recovers or gives up.
        ///
        /// Asserts the attempt is bounded by the connect budget the caller configured.
        /// </summary>
        [Fact]
        public async Task Reconnect_Attempt_Against_Half_Open_Server_Is_Bounded_By_ConnectionTimeoutMs()
        {
            const int connectionTimeoutMs = 2_000;
            const int initialDelayMs = 3_000;

            await StartServerAsync();
            await StartClientAsync(o =>
            {
                o.ConnectionTimeoutMs = connectionTimeoutMs;
                // A long first backoff gives the half-open listener time to claim the port
                // before attempt 1 fires, so the attempt we measure is the one that reaches it.
                o.Reconnection.InitialDelayMs = initialDelayMs;
                o.Reconnection.BackoffMultiplier = 1.0;
                o.Reconnection.MaxDelayMs = initialDelayMs;
                o.Reconnection.JitterFactor = 0.0;
                o.Reconnection.MaxAttempts = 3;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();

            // A peer that completes the LiteNetLib handshake and answers keepalive pings (so the
            // transport never reports a disconnect) but never answers the RPC handshake.
            using var halfOpen = new HalfOpenLiteNetLibPeer(ServerPort);

            var lossObservedAt = Stopwatch.StartNew();
            await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Connected && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(10));

            // The first attempt fires ~initialDelayMs after loss and must fail within the
            // configured connect budget rather than the framework's hard-coded 30s handshake wait.
            var budget = TimeSpan.FromMilliseconds(initialDelayMs + connectionTimeoutMs) + TimeSpan.FromSeconds(5);

            var attemptFailed = await WaitForEventAsync(
                e => (e.PreviousState == RpcConnectionState.Reconnecting && e.NewState == RpcConnectionState.Reconnecting)
                     || e.NewState == RpcConnectionState.Failed,
                TimeSpan.FromSeconds(90));
            lossObservedAt.Stop();

            Assert.True(halfOpen.SawHandshake, "The half-open peer never received the client's handshake; the test did not exercise the intended path.");
            Assert.NotNull(attemptFailed.Exception);
            Assert.True(lossObservedAt.Elapsed < budget,
                $"Reconnect attempt against a half-open server took {lossObservedAt.Elapsed.TotalSeconds:F1}s to fail. " +
                $"ConnectionTimeoutMs={connectionTimeoutMs} and InitialDelayMs={initialDelayMs} budget {budget.TotalSeconds:F1}s. " +
                "The handshake wait in ConnectToServerCoreAsync is hard-coded to 30s and is bounded by no client option, " +
                "so recovery latency is not configurable and a wedged peer stalls every attempt.");
        }

        /// <summary>
        /// Spec (Connection State Model, "Deliberate shutdown is not a failure"): "WHEN the client
        /// is stopped via StopAsync or disposed THEN each connection transitions to Closed and no
        /// Reconnecting or Failed transition is raised for it."
        ///
        /// The shipped test only stops a *Connected* client. Stopping while a reconnect attempt is
        /// mid-flight is the interesting case: cancelling the loop surfaces inside the attempt as a
        /// non-OperationCanceledException (LiteNetLibClientTransport.ConnectAsync rewrites caller
        /// cancellation into TimeoutException, and OutsideRpcClient.DisconnectAllAsync concurrently
        /// stops the attempt's transport), so ReconnectLoopAsync's generic catch treats it as a
        /// failed attempt and raises a Reconnecting progress event after the client is Closed.
        /// </summary>
        [Fact]
        public async Task Stop_While_Reconnect_Attempt_In_Flight_Raises_No_State_Events_After_Closed()
        {
            await StartServerAsync();
            await StartClientAsync(o =>
            {
                // Do not let the client-level connect budget end the attempt; we want the stop to
                // land while the attempt is parked inside the transport's connect.
                o.ConnectionTimeoutMs = 60_000;
                o.Reconnection.InitialDelayMs = 200;
                o.Reconnection.BackoffMultiplier = 1.0;
                o.Reconnection.MaxDelayMs = 200;
                o.Reconnection.JitterFactor = 0.0;
                o.Reconnection.MaxAttempts = -1;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            await StopServerAsync();

            // A bound-but-silent UDP socket: the reconnect attempt's connect packets are swallowed
            // with no ICMP port-unreachable, so the attempt parks inside transport.ConnectAsync
            // for LiteNetLib's own connection timeout instead of failing instantly.
            using var blackhole = new UdpClient(new IPEndPoint(IPAddress.Loopback, ServerPort));

            await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Connected && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromSeconds(10));

            // Attempt 1 starts ~200ms after loss and parks for seconds. Land the stop inside it.
            await Task.Delay(1_500);

            var eventsBeforeStop = _events.Count;
            var clientHost = _clientHost;
            _clientHost = null;
            await clientHost.StopAsync();

            // Give any straggling reconnect-loop continuation time to raise its event.
            await Task.Delay(3_000);

            var afterStop = _events.Skip(eventsBeforeStop).ToArray();
            Assert.Contains(afterStop, e => e.NewState == RpcConnectionState.Closed);
            Assert.Equal(RpcConnectionState.Closed, _client.GetConnectionState(ServerId));

            var violations = afterStop.Where(e => e.NewState != RpcConnectionState.Closed).ToArray();
            Assert.True(violations.Length == 0,
                "Deliberate shutdown raised non-Closed state events after StopAsync: " +
                string.Join(", ", violations.Select(e => e.ToString())) +
                ". The reconnect loop's generic catch reports the cancelled in-flight attempt as a " +
                "failed attempt, so subscribers see the connection flip back to Reconnecting after " +
                $"Closed while GetConnectionState still reports {_client.GetConnectionState(ServerId)}.");

            clientHost.Dispose();
        }

        /// <summary>
        /// Spec (Automatic Reconnection): "When MaxAttempts is exhausted, the connection transitions
        /// to Failed and is removed (connection entry, zone mappings, and server manifest)."
        ///
        /// The Failed event is raised *before* CleanupAbandonedConnectionAsync runs, so a handler —
        /// which ReconnectLoopAsync invokes synchronously — observes a connection that is still
        /// registered and routable. The shipped Exhausted_Attempts_Transition_To_Failed_And_Clean_Up
        /// only sees the post-cleanup world because its polling wait adds latency; under load it
        /// loses that race and fails.
        /// </summary>
        [Fact]
        public async Task Failed_Event_Is_Not_Raised_Before_The_Cleanup_It_Announces()
        {
            await StartServerAsync();
            await StartClientAsync(o =>
            {
                o.Reconnection.InitialDelayMs = 100;
                o.Reconnection.BackoffMultiplier = 1.0;
                o.Reconnection.MaxDelayMs = 100;
                o.Reconnection.JitterFactor = 0.0;
                o.Reconnection.MaxAttempts = 1;
            });

            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("warmup", await grain.Echo("warmup"));

            // Probe synchronously from inside the handler: RaiseConnectionStateChanged invokes
            // handlers inline on the reconnect-loop thread, strictly before the loop awaits
            // CleanupAbandonedConnectionAsync. Whatever we observe here is what the spec means by
            // "transitions to Failed and is removed".
            Exception probeException = null;
            var probed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _client.ConnectionStateChanged += (_, e) =>
            {
                if (e.NewState != RpcConnectionState.Failed) return;
                // Blocking is the point: this runs on the framework's reconnect-loop thread, and
                // blocking it pins the observation to the instant the event was delivered.
#pragma warning disable xUnit1031
                try { grain.Echo("after-failed").GetAwaiter().GetResult(); }
#pragma warning restore xUnit1031
                catch (Exception ex) { probeException = ex; }
                probed.TrySetResult(true);
            };

            await StopServerAsync();
            await probed.Task.WaitAsync(TimeSpan.FromSeconds(60));

            Assert.NotNull(probeException);
            Assert.False(probeException is RpcConnectionLostException,
                "At the moment the Failed event was delivered the connection was still registered and routable " +
                $"(the call was rejected by the fail-fast path with {probeException.GetType().Name}), so the removal " +
                "the Failed transition announces had not happened yet. Cleanup must precede the event.");
        }

        /// <summary>
        /// A LiteNetLib peer that accepts the RPC client's connection and answers its keepalive
        /// pings, but silently swallows every application packet — so the transport stays healthy
        /// while the RPC handshake never completes.
        /// </summary>
        private sealed class HalfOpenLiteNetLibPeer : INetEventListener, IDisposable
        {
            private readonly NetManager _netManager;
            private int _handshakeSeen;

            public bool SawHandshake => Volatile.Read(ref _handshakeSeen) != 0;

            public HalfOpenLiteNetLibPeer(int port)
            {
                NetDebug.Logger = null;
                _netManager = new NetManager(this) { AutoRecycle = true, UnsyncedEvents = true };
                if (!_netManager.Start(port))
                {
                    throw new InvalidOperationException($"Half-open peer could not bind UDP port {port}");
                }
            }

            public void OnConnectionRequest(ConnectionRequest request) => request.Accept();

            public void OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
            {
                Interlocked.Exchange(ref _handshakeSeen, 1);
                reader.Recycle(); // swallow the handshake: never acknowledge it
            }

            public void OnPeerConnected(NetPeer peer) { }
            public void OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo) { }
            public void OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
            public void OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();
            public void OnNetworkLatencyUpdate(NetPeer peer, int latency) { }

            public void Dispose() => _netManager.Stop();
        }
    }
}
