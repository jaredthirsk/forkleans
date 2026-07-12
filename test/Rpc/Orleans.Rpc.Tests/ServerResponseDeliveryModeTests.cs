using System.Collections.Concurrent;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Orleans;
using Orleans.Serialization;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// The server-side half of ROADMAP 1.2 / D3: the server resolves the invoked method's
    /// <c>[RpcMethod(DeliveryMode)]</c> independently (no wire-carried field) and must send
    /// its success response on that method's own channel. <c>DeliveryModeRoutingTests</c>
    /// covers the client's sends; this covers the server's. A regression here (e.g. every
    /// response silently falling back to ReliableOrdered) would break nothing functionally,
    /// only the performance contract - which is exactly why it needs an explicit guard.
    /// </summary>
    public class ServerResponseDeliveryModeTests : IAsyncLifetime
    {
        private const int ServerPort = 11711;

        private readonly ITestOutputHelper _output;
        private readonly ConcurrentQueue<RpcDeliveryMode> _serverSends = new();
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public ServerResponseDeliveryModeTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _ = typeof(DeliveryModeTestGrain).Assembly;
            _ = typeof(IDeliveryModeTestGrain).Assembly;

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<DeliveryModeTestGrain>()
                       .AddAssemblyContaining<IDeliveryModeTestGrain>();

                    // Wrap the real transport factory with the recording hook, after
                    // UseLiteNetLib() has registered the real one - last registration wins.
                    rpc.Services.AddSingleton<IRpcTransportFactory>(_ =>
                        new RecordingRpcTransportFactory(new LiteNetLibTransportFactory(isServer: true), _serverSends));
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IDeliveryModeTestGrain).Assembly));
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IClusterClient>();

            // Connecting and handshaking already enqueued server-side sends (handshake ack,
            // manifest, etc.) - the assertions below only care about sends made after this point.
            _serverSends.Clear();
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Server_Success_Response_Uses_The_Invoked_Methods_Own_DeliveryMode()
        {
            var grain = _client.GetGrain<IDeliveryModeTestGrain>("server-response-mode-probe");

            await grain.UnreliablePing();
            Assert.True(_serverSends.TryDequeue(out var unreliableSend));
            _output.WriteLine($"server response for UnreliablePing used {unreliableSend}");

            await grain.ReliableOrderedPing();
            Assert.True(_serverSends.TryDequeue(out var orderedSend));
            _output.WriteLine($"server response for ReliableOrderedPing used {orderedSend}");

            Assert.Equal(RpcDeliveryMode.Unreliable, unreliableSend);
            Assert.Equal(RpcDeliveryMode.ReliableOrdered, orderedSend);
        }
    }
}
