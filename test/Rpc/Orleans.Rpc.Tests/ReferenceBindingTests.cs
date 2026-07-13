using System;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Granville.Rpc.Hosting;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.Transport.LiteNetLib;
using TestApp.Contracts;
using TestApp.Grains;
using Xunit;
using Xunit.Abstractions;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Regression tests for the exit-orleans-fork validation-1 findings around grain-reference
    /// binding: binding must be explicit and never name-based (F1) — a conventionally-named
    /// interface with no "Rpc" anywhere in its fully-qualified name must bind and dispatch;
    /// server-side references must carry the manifest interface version (F5); a typed
    /// reference with no generated proxy must fail with an actionable error (F6);
    /// GrainCancellationToken must fail with a clear unsupported error, not a DI error (F2);
    /// and the observer APIs must throw rather than silently no-op (F7).
    /// </summary>
    public class ReferenceBindingTests : IAsyncLifetime
    {
        private const int ServerPort = 12011;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public ReferenceBindingTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public async Task InitializeAsync()
        {
            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.SetMinimumLevel(LogLevel.Warning);
                })
                .UseOrleansRpcStandalone(rpcServer =>
                {
                    rpcServer.ConfigureEndpoint(ServerPort);
                    rpcServer.UseLiteNetLib();
                    rpcServer.AddAssemblyContaining<PlainNamedGrain>()
                             .AddAssemblyContaining<IPlainNamedGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.SetMinimumLevel(LogLevel.Warning);
                })
                .UseOrleansRpcClientStandalone(rpcClient =>
                {
                    rpcClient.ConnectTo("127.0.0.1", ServerPort);
                    rpcClient.UseLiteNetLib();
                    rpcClient.Services.AddSerializer(serializer =>
                    {
                        serializer.AddAssembly(typeof(IPlainNamedGrain).Assembly);
                    });
                })
                .Build();
            await _clientHost.StartAsync();

            _client = _clientHost.Services.GetRequiredService<IClusterClient>();
            await ((IRpcClient)_client).WaitForManifestAsync(TimeSpan.FromSeconds(10));
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null)
            {
                await _clientHost.StopAsync();
                _clientHost.Dispose();
            }

            if (_serverHost != null)
            {
                await _serverHost.StopAsync();
                _serverHost.Dispose();
            }
        }

        [Fact]
        public async Task PlainNamed_Interface_Binds_And_Dispatches_EndToEnd()
        {
            // F1: no "Rpc" anywhere in TestApp.Contracts.IPlainNamedGrain / TestApp.Grains.PlainNamedGrain.
            var grain = _client.GetGrain<IPlainNamedGrain>("k1");
            var result = await grain.Echo("hello");
            Assert.Equal("plain:hello", result);
        }

        [Fact]
        public void PlainNamed_Interface_Binds_By_GrainId_On_The_Client()
        {
            // The deserialization-shaped path (GrainReferenceCodec goes through
            // IGrainFactory.GetGrain(GrainId, interfaceType) / GetGrain<T>(GrainId)).
            var factory = _clientHost.Services.GetRequiredRpcGrainFactory();
            var grain = factory.GetGrain<IPlainNamedGrain>(GrainId.Create("plainnamedgrain", "k1"));
            Assert.IsAssignableFrom<IPlainNamedGrain>(grain);
        }

        [Fact]
        public async Task Orleans10_IdSpan_Overloads_Bind_On_Client_And_Server()
        {
            var key = IdSpan.Create("idspan-key");
            var clientFactory = _clientHost.Services.GetRequiredRpcGrainFactory();
            var serverFactory = _serverHost.Services.GetRequiredRpcGrainFactory();

            var clientGrain = Assert.IsAssignableFrom<IPlainNamedGrain>(
                clientFactory.GetGrain(typeof(IPlainNamedGrain), key));
            var serverGrain = Assert.IsAssignableFrom<IPlainNamedGrain>(
                serverFactory.GetGrain(typeof(IPlainNamedGrain), key, grainClassNamePrefix: null));

            Assert.Equal("plain:idspan", await clientGrain.Echo("idspan"));
            Assert.Equal((ushort)3, Assert.IsAssignableFrom<GrainReference>(serverGrain).InterfaceVersion);
        }

        [Fact]
        public void ServerSide_Reference_Carries_Manifest_Interface_Version()
        {
            // F5: [Version(3)] on IPlainNamedGrain must reach server-created references.
            var factory = _serverHost.Services.GetRequiredRpcGrainFactory();
            var grain = factory.GetGrain<IPlainNamedGrain>("k1");
            var reference = Assert.IsAssignableFrom<GrainReference>(grain);
            Assert.Equal((ushort)3, reference.InterfaceVersion);
        }

        [Fact]
        public void ServerSide_Missing_Proxy_Fails_With_Actionable_Error()
        {
            // F6: a typed reference with no generated proxy must not silently produce a
            // wrong-typed reference (InvalidCastException at the call site); it must name the
            // interface and point at code generation.
            var factory = _serverHost.Services.GetRequiredRpcGrainFactory();
            var missingInterface = GrainInterfaceType.Create("fake.inoproxygrain");
            var ex = Assert.Throws<InvalidOperationException>(
                () => factory.GetGrain(GrainId.Create("plainnamedgrain", "k1"), missingInterface));
            Assert.Contains("fake.inoproxygrain", ex.Message);
            Assert.Contains("proxy", ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void GrainCancellationToken_Fails_With_Clear_Unsupported_Error()
        {
            // F2: Orleans' own codec needs the internal IGrainCancellationTokenRuntime the RPC
            // hosts do not register; the RPC codec must produce an actionable error instead of
            // an "unable to resolve service" DI failure.
            var serializer = _clientHost.Services.GetRequiredService<Serializer>();
            using var cts = new GrainCancellationTokenSource();
            var ex = Assert.Throws<NotSupportedException>(() => serializer.SerializeToArray(cts.Token));
            Assert.Contains("GrainCancellationToken", ex.Message);
            Assert.Contains("CancellationToken", ex.Message);
        }

        [Fact]
        public void Observer_Apis_Throw_NotSupported_On_Both_Halves()
        {
            // F7: DeleteObjectReference must throw like CreateObjectReference does, not
            // silently no-op.
            var clientFactory = _clientHost.Services.GetRequiredRpcGrainFactory();
            var serverFactory = _serverHost.Services.GetRequiredRpcGrainFactory();
            var observer = new NullObserver();

            Assert.Throws<NotSupportedException>(() => clientFactory.CreateObjectReference<INullObserver>(observer));
            Assert.Throws<NotSupportedException>(() => clientFactory.DeleteObjectReference<INullObserver>(observer));
            Assert.Throws<NotSupportedException>(() => serverFactory.CreateObjectReference<INullObserver>(observer));
            Assert.Throws<NotSupportedException>(() => serverFactory.DeleteObjectReference<INullObserver>(observer));
            Assert.Throws<NotSupportedException>(() => _client.DeleteObjectReference<INullObserver>(observer));
        }

        public interface INullObserver : IGrainObserver
        {
        }

        private sealed class NullObserver : INullObserver
        {
        }
    }
}
