using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Serialization;
using Granville.Rpc.Protocol;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    // Two differently-shaped interfaces pinned to the SAME grain interface type id —
    // simulating a client and server built from different versions of one contract
    // assembly. Deliberately not IGrain-derived, so assembly scanning cannot register
    // both variants on both sides (Orleans' duplicate-pinned-id manifest guard would
    // reject that); each host opts into exactly one variant via PostConfigure.
    [GrainInterfaceType("contract.mismatch.probe")]
    public interface IMismatchProbeServerVersion
    {
        Task<int> GetValue();
    }

    [GrainInterfaceType("contract.mismatch.probe")]
    public interface IMismatchProbeClientVersion
    {
        Task<string> GetValue();
    }

    /// <summary>
    /// End-to-end coverage of the handshake rejection path: a real client connecting to a
    /// real server over a real socket must fail loudly — through
    /// <c>OutsideRpcClient.HandleHandshakeAck</c>, the handshake completion, and the
    /// connect call — when a shared interface's contract hash differs.
    /// </summary>
    public class HandshakeContractRejectionTests : IAsyncLifetime
    {
        private const int ServerPort = 11311;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;

        public HandshakeContractRejectionTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpc(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<HelloGrain>()
                       .AddAssemblyContaining<IHelloGrain>();
                    rpc.Services.PostConfigure<GrainTypeOptions>(
                        options => options.Interfaces.Add(typeof(IMismatchProbeServerVersion)));
                })
                .Build();
            await _serverHost.StartAsync();
        }

        public async Task DisposeAsync()
        {
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        private IHost BuildClientHost(Type probeVariant)
        {
            return Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClient(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
                    rpc.Services.PostConfigure<GrainTypeOptions>(
                        options => options.Interfaces.Add(probeVariant));
                })
                .Build();
        }

        [Fact]
        public async Task Mismatched_Contract_Fails_The_Real_Connection_Loudly()
        {
            using var clientHost = BuildClientHost(typeof(IMismatchProbeClientVersion));

            var exception = await Assert.ThrowsAnyAsync<Exception>(() => clientHost.StartAsync());

            var mismatch = FindInChain<RpcContractMismatchException>(exception);
            Assert.NotNull(mismatch);
            Assert.Contains("contract.mismatch.probe", mismatch.Message);
            _output.WriteLine($"Connection failed as required: {mismatch.Message}");
        }

        [Fact]
        public async Task Matching_Contract_Connects()
        {
            // Positive control: identical probe variant on both sides — the same wiring that
            // rejects a mismatch must accept a match.
            using var clientHost = BuildClientHost(typeof(IMismatchProbeServerVersion));

            await clientHost.StartAsync();
            await clientHost.StopAsync();
        }

        private static T FindInChain<T>(Exception exception) where T : Exception
        {
            for (var current = exception; current != null; current = current.InnerException)
            {
                if (current is T match) return match;
                if (current is AggregateException aggregate)
                {
                    foreach (var inner in aggregate.InnerExceptions)
                    {
                        var found = FindInChain<T>(inner);
                        if (found != null) return found;
                    }
                }
            }

            return null;
        }
    }

    /// <summary>
    /// End-to-end coverage of the server's pre-handshake guard: a request sent on a raw
    /// transport connection that never completed a handshake must be refused with a
    /// descriptive failure response — not dispatched, not hung.
    /// </summary>
    public class PreHandshakeRequestRefusalTests : IAsyncLifetime
    {
        private const int ServerPort = 11312;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost; // never started: donates its DI container only

        public PreHandshakeRequestRefusalTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpc(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<HelloGrain>()
                       .AddAssemblyContaining<IHelloGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClient(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
                })
                .Build();
        }

        public async Task DisposeAsync()
        {
            _clientHost?.Dispose();
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Request_Without_Handshake_Is_Refused_With_Failure_Response()
        {
            var messageSerializer = _clientHost.Services.GetRequiredService<RpcMessageSerializer>();
            var transportFactory = _clientHost.Services.GetRequiredService<IRpcTransportFactory>();

            using var transport = transportFactory.CreateTransport(_clientHost.Services);
            var responseTcs = new TaskCompletionSource<RpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            transport.DataReceived += (_, e) =>
            {
                var message = messageSerializer.DeserializeMessage(e.Data);
                if (message is RpcResponse response) responseTcs.TrySetResult(response);
            };

            var endpoint = new IPEndPoint(IPAddress.Loopback, ServerPort);
            await transport.ConnectAsync(endpoint, CancellationToken.None);

            // Straight to a request — no RpcHandshake was ever sent on this connection.
            var request = new RpcRequest
            {
                MessageId = Guid.NewGuid(),
                GrainId = GrainId.Create("test", "pre-handshake"),
                InterfaceType = GrainInterfaceType.Create("granville.rpc.tests.ihellograin"),
                InvokablePayload = new byte[] { 0x01, 0x02, 0x03 },
                TimeoutMs = 5000,
            };
            await transport.SendAsync(endpoint, messageSerializer.SerializeMessage(request), CancellationToken.None);

            var response = await responseTcs.Task.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal(request.MessageId, response.RequestId);
            Assert.False(response.Success);
            Assert.Contains("handshake", response.ErrorMessage, StringComparison.OrdinalIgnoreCase);
            _output.WriteLine($"Server refused pre-handshake request: {response.ErrorMessage}");

            await transport.StopAsync(CancellationToken.None);
        }
    }
}
