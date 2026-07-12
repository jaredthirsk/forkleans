using System;
using System.Collections.Concurrent;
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
    /// Coverage for silent UDP loss (openspec add-client-reconnection, "Configurable Transport
    /// Disconnect Detection"): unlike a server kill - where LiteNetLib's graceful disconnect
    /// packet reaches the client - a blackhole drops everything, so loss is only detectable via
    /// the transport's disconnect timeout. The client and server talk through an in-test UDP
    /// proxy whose forwarding can be switched off (blackhole) and back on, and the test asserts
    /// the Connected → Reconnecting → Connected(IsReconnection) transitions around it.
    /// </summary>
    public class UdpDropReconnectionTests : IAsyncLifetime
    {
        private const int ServerPort = 11551;
        private const int ProxyPort = 11552;
        private const int DisconnectTimeoutMs = 1_500;
        private static readonly string ServerId = $"server-127.0.0.1:{ProxyPort}";

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IRpcClient _client;
        private UdpProxy _proxy;
        private readonly ConcurrentQueue<RpcConnectionStateChangedEventArgs> _events = new();

        public UdpDropReconnectionTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _ = typeof(ReconnectProbeGrain).Assembly;
            _ = typeof(IReconnectProbeGrain).Assembly;

            _proxy = new UdpProxy(ProxyPort, new IPEndPoint(IPAddress.Loopback, ServerPort));

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.ConfigureLiteNetLib(o => o.DisconnectTimeoutMs = DisconnectTimeoutMs);
                    rpc.AddAssemblyContaining<ReconnectProbeGrain>()
                       .AddAssemblyContaining<IReconnectProbeGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ProxyPort);
                    rpc.UseLiteNetLib();
                    rpc.ConfigureLiteNetLib(o => o.DisconnectTimeoutMs = DisconnectTimeoutMs);
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IReconnectProbeGrain).Assembly));
                    rpc.Services.Configure<RpcClientOptions>(options =>
                    {
                        options.Reconnection.InitialDelayMs = 200;
                        options.Reconnection.BackoffMultiplier = 1.5;
                        options.Reconnection.MaxDelayMs = 1_000;
                        options.Reconnection.MaxAttempts = 60;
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

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
            _proxy?.Dispose();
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
        public async Task Udp_Blackhole_Triggers_Reconnecting_Then_Recovery_When_Traffic_Resumes()
        {
            var grain = _client.GetGrain<IReconnectProbeGrain>("probe");
            Assert.Equal("before", await grain.Echo("before"));
            Assert.Equal(RpcConnectionState.Connected, _client.GetConnectionState(ServerId));

            // Blackhole: no packets in either direction, no disconnect notification. Loss must
            // be detected via the transport's disconnect timeout.
            _proxy.Forwarding = false;

            var reconnecting = await WaitForEventAsync(
                e => e.PreviousState == RpcConnectionState.Connected && e.NewState == RpcConnectionState.Reconnecting,
                TimeSpan.FromMilliseconds(DisconnectTimeoutMs * 4));
            Assert.IsType<RpcConnectionLostException>(reconnecting.Exception);

            // While blackholed, requests fail fast with the typed exception.
            await Assert.ThrowsAsync<RpcConnectionLostException>(() => grain.Echo("blackholed"));

            // Restore traffic; the backoff loop's next attempt goes through the proxy again.
            _proxy.Forwarding = true;

            await WaitForEventAsync(
                e => e.NewState == RpcConnectionState.Connected && e.IsReconnection,
                TimeSpan.FromSeconds(60));

            Assert.Equal(RpcConnectionState.Connected, _client.GetConnectionState(ServerId));
            Assert.Equal("after", await grain.Echo("after"));
        }

        /// <summary>
        /// Minimal bidirectional UDP forwarder. The client talks to <c>listenPort</c>; datagrams
        /// are relayed to the server endpoint from a second socket, and server replies are
        /// relayed back to the most recent client source endpoint (reconnecting clients bind
        /// new ephemeral ports, so the mapping must follow the latest sender). Setting
        /// <see cref="Forwarding"/> to false blackholes both directions without closing
        /// anything - exactly a silent network outage.
        /// </summary>
        private sealed class UdpProxy : IDisposable
        {
            private readonly UdpClient _clientSide;
            private readonly UdpClient _serverSide;
            private readonly IPEndPoint _serverEndpoint;
            private readonly CancellationTokenSource _cts = new();
            private volatile bool _forwarding = true;
            private IPEndPoint _lastClient;

            public bool Forwarding
            {
                get => _forwarding;
                set => _forwarding = value;
            }

            public UdpProxy(int listenPort, IPEndPoint serverEndpoint)
            {
                _serverEndpoint = serverEndpoint;
                _clientSide = new UdpClient(new IPEndPoint(IPAddress.Loopback, listenPort));
                _serverSide = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                _ = Task.Run(() => PumpAsync(_clientSide, _serverSide, isClientToServer: true));
                _ = Task.Run(() => PumpAsync(_serverSide, _clientSide, isClientToServer: false));
            }

            private async Task PumpAsync(UdpClient from, UdpClient to, bool isClientToServer)
            {
                while (!_cts.IsCancellationRequested)
                {
                    UdpReceiveResult datagram;
                    try
                    {
                        datagram = await from.ReceiveAsync(_cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        continue; // e.g. ICMP port-unreachable surfaced on the socket
                    }

                    if (isClientToServer)
                    {
                        Volatile.Write(ref _lastClient, datagram.RemoteEndPoint);
                    }

                    if (!_forwarding)
                    {
                        continue; // blackhole
                    }

                    var destination = isClientToServer ? _serverEndpoint : Volatile.Read(ref _lastClient);
                    if (destination == null)
                    {
                        continue;
                    }

                    try
                    {
                        await to.SendAsync(datagram.Buffer, destination, _cts.Token);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (SocketException)
                    {
                        // Transient send failure; keep pumping.
                    }
                }
            }

            public void Dispose()
            {
                _cts.Cancel();
                _clientSide.Dispose();
                _serverSide.Dispose();
                _cts.Dispose();
            }
        }
    }
}
