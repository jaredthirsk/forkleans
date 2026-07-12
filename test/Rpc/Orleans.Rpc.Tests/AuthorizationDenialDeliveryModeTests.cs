using System;
using System.Collections.Concurrent;
using System.Net;
using System.Threading;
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
using Granville.Rpc.Security;
using Granville.Rpc.Security.Authorization;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Denies every call whose method name matches <see cref="DeniedMethodName"/>, regardless
    /// of grain or user - enough to force the server's authorization-denial response path
    /// without needing real credentials.
    /// </summary>
    internal sealed class DenyByMethodNameAuthorizationFilter : IRpcAuthorizationFilter
    {
        public string DeniedMethodName { get; set; } = "UnreliablePing";

        public Task<AuthorizationResult> AuthorizeAsync(RpcAuthorizationContext context, CancellationToken cancellationToken = default)
        {
            if (context.Method.Name == DeniedMethodName)
            {
                return Task.FromResult(AuthorizationResult.Fail("Denied by test filter"));
            }

            return Task.FromResult(AuthorizationResult.Success());
        }
    }

    /// <summary>
    /// Adversarial coverage for WP-B-1 review finding #3 (D3, PLAUSIBLE): the server resolves
    /// <c>deliveryMode</c> from the invoked method's <see cref="RpcMethodAttribute"/> before
    /// running the authorization check, then reuses that same delivery mode for the
    /// authorization-denial response. For a method attributed
    /// <see cref="RpcDeliveryMode.Unreliable"/>, that means a denial response - control-plane
    /// information the client absolutely must receive - goes out on the lossy channel. This
    /// asserts the denial always uses <see cref="RpcDeliveryMode.ReliableOrdered"/> regardless
    /// of the invoked method's own delivery mode.
    /// </summary>
    public class AuthorizationDenialDeliveryModeTests : IAsyncLifetime
    {
        private const int ServerPort = 11611;

        private readonly ITestOutputHelper _output;
        private readonly ConcurrentQueue<RpcDeliveryMode> _serverSends = new();
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public AuthorizationDenialDeliveryModeTests(ITestOutputHelper output) => _output = output;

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

                    rpc.Services.AddRpcAuthorization(o => o.EnableAuthorization = true);
                    rpc.Services.AddRpcAuthorizationFilter<DenyByMethodNameAuthorizationFilter>();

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
            // etc.) - the per-call assertion below only cares about sends made after this point.
            _serverSends.Clear();
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Authorization_Denial_For_Unreliable_Method_Still_Uses_ReliableOrdered()
        {
            var grain = _client.GetGrain<IDeliveryModeTestGrain>("delivery-mode-auth-deny-probe");

            // UnreliablePing is attributed RpcDeliveryMode.Unreliable and is unconditionally
            // denied by DenyByMethodNameAuthorizationFilter. The call must fail with the
            // authorization error (not hang or time out), and the server's denial response
            // must have gone out ReliableOrdered - never the invoked method's own Unreliable
            // mode - so the client can reliably learn it was denied.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.UnreliablePing());
            Assert.Contains("Authorization denied", ex.Message);

            Assert.True(_serverSends.TryDequeue(out var send));
            _output.WriteLine($"Authorization-denial response for UnreliablePing used {send}");
            Assert.Equal(RpcDeliveryMode.ReliableOrdered, send);
        }
    }
}
