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

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// A transport-layer test hook: wraps the real client transport and records the
    /// <see cref="RpcDeliveryMode"/> passed to every send, without altering behavior.
    /// </summary>
    internal sealed class RecordingRpcTransport : IRpcTransport
    {
        private readonly IRpcTransport _inner;
        private readonly ConcurrentQueue<RpcDeliveryMode> _recordedSends;

        public RecordingRpcTransport(IRpcTransport inner, ConcurrentQueue<RpcDeliveryMode> recordedSends)
        {
            _inner = inner;
            _recordedSends = recordedSends;
        }

        public event EventHandler<RpcDataReceivedEventArgs> DataReceived
        {
            add => _inner.DataReceived += value;
            remove => _inner.DataReceived -= value;
        }

        public event EventHandler<RpcConnectionEventArgs> ConnectionEstablished
        {
            add => _inner.ConnectionEstablished += value;
            remove => _inner.ConnectionEstablished -= value;
        }

        public event EventHandler<RpcConnectionEventArgs> ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken) => _inner.StartAsync(endpoint, cancellationToken);

        public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken) => _inner.ConnectAsync(remoteEndpoint, cancellationToken);

        public Task StopAsync(CancellationToken cancellationToken) => _inner.StopAsync(cancellationToken);

        public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            _recordedSends.Enqueue(deliveryMode);
            return _inner.SendAsync(remoteEndpoint, data, deliveryMode, cancellationToken);
        }

        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
        {
            _recordedSends.Enqueue(deliveryMode);
            return _inner.SendToConnectionAsync(connectionId, data, deliveryMode, cancellationToken);
        }

        public void Dispose() => _inner.Dispose();
    }

    internal sealed class RecordingRpcTransportFactory : IRpcTransportFactory
    {
        private readonly IRpcTransportFactory _inner;
        private readonly ConcurrentQueue<RpcDeliveryMode> _recordedSends;

        public RecordingRpcTransportFactory(IRpcTransportFactory inner, ConcurrentQueue<RpcDeliveryMode> recordedSends)
        {
            _inner = inner;
            _recordedSends = recordedSends;
        }

        public IRpcTransport CreateTransport(IServiceProvider serviceProvider) =>
            new RecordingRpcTransport(_inner.CreateTransport(serviceProvider), _recordedSends);
    }

    /// <summary>
    /// End-to-end coverage of ROADMAP 1.2 / D3: <c>[RpcMethod(DeliveryMode = ...)]</c> must
    /// actually select a different wire delivery channel per method, not just exist as a
    /// decorative attribute.
    /// </summary>
    public class DeliveryModeRoutingTests : IAsyncLifetime
    {
        private const int ServerPort = 11411;

        private readonly ITestOutputHelper _output;
        private readonly ConcurrentQueue<RpcDeliveryMode> _recordedSends = new();
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public DeliveryModeRoutingTests(ITestOutputHelper output) => _output = output;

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

                    // Wrap the real transport factory with the recording hook, after
                    // UseLiteNetLib() has registered the real one - last registration wins.
                    rpc.Services.AddSingleton<IRpcTransportFactory>(_ =>
                        new RecordingRpcTransportFactory(new LiteNetLibTransportFactory(isServer: false), _recordedSends));
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IClusterClient>();

            // Connecting and handshaking already enqueued sends (handshake, etc.) - the
            // per-method assertions below only care about sends made after this point.
            _recordedSends.Clear();
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Unreliable_And_ReliableOrdered_Methods_Use_Different_Delivery_Modes()
        {
            var grain = _client.GetGrain<IDeliveryModeTestGrain>("delivery-mode-probe");

            await grain.UnreliablePing();
            await grain.ReliableOrderedPing();

            Assert.True(_recordedSends.TryDequeue(out var unreliableSend));
            Assert.True(_recordedSends.TryDequeue(out var reliableOrderedSend));

            Assert.Equal(RpcDeliveryMode.Unreliable, unreliableSend);
            Assert.Equal(RpcDeliveryMode.ReliableOrdered, reliableOrderedSend);
            Assert.NotEqual(unreliableSend, reliableOrderedSend);

            _output.WriteLine($"UnreliablePing send used {unreliableSend}; ReliableOrderedPing send used {reliableOrderedSend}");
        }

        [Fact]
        public async Task Unattributed_Method_Defaults_To_ReliableOrdered()
        {
            var grain = _client.GetGrain<IDeliveryModeTestGrain>("delivery-mode-default-probe");

            await grain.UnattributedPing();

            Assert.True(_recordedSends.TryDequeue(out var send));
            Assert.Equal(RpcDeliveryMode.ReliableOrdered, send);
        }

        /// <summary>
        /// Adversarial: a method decorated with <c>[RpcMethod]</c> for an unrelated property
        /// (here <c>MaxMessageSize</c>), without ever setting <c>DeliveryMode</c>, has made no
        /// more of an explicit delivery-mode choice than <see cref="UnattributedPing"/> above -
        /// which the resolver defaults to ReliableOrdered. But <c>RpcDeliveryModeResolver</c>
        /// only applies that default when the attribute is entirely absent; when the attribute
        /// is present, it reads <c>RpcMethodAttribute.DeliveryMode</c>'s own property
        /// initializer, which is <c>RpcDeliveryMode.Reliable</c> (unordered), not
        /// ReliableOrdered. This asserts the documented "unattributed defaults to
        /// ReliableOrdered" behavior should hold for any method that didn't explicitly choose a
        /// mode - not just methods with no attribute at all.
        /// </summary>
        [Fact]
        public async Task Method_Attributed_Without_Explicit_DeliveryMode_Also_Defaults_To_ReliableOrdered()
        {
            var grain = _client.GetGrain<IDeliveryModeTestGrain>("delivery-mode-partial-attr-probe");

            await grain.PartiallyAttributedPing();

            Assert.True(_recordedSends.TryDequeue(out var send));
            Assert.Equal(RpcDeliveryMode.ReliableOrdered, send);
        }
    }
}
