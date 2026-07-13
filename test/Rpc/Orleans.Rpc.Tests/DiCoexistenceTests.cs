using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport.LiteNetLib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Serialization;
using Granville.Rpc.TestGrainInterfaces;
using Xunit;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// WP2.4 regression coverage: RPC-owned Orleans services must be keyed by default, so an
    /// Orleans registration wins unkeyed resolution regardless of which framework is added
    /// first. Standalone aliases are explicit and must fail before startup when mixed with
    /// Orleans services.
    /// </summary>
    public sealed class DiCoexistenceTests
    {
        [Fact]
        public void OrleansThenRpc_LeavesOrleansUnkeyedAndResolvesRpcByTypedAccessor()
        {
            var services = new ServiceCollection();
            var orleansManifest = new TestOrleansManifestProvider();
            services.AddSingleton<IClusterManifestProvider>(orleansManifest);

            services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());

            using var provider = services.BuildServiceProvider();
            Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(IClusterManifestProvider) && descriptor.ServiceKey is null));
            Assert.Same(orleansManifest, provider.GetRequiredService<IClusterManifestProvider>());
            Assert.IsNotType<TestOrleansManifestProvider>(provider.GetRequiredRpcService<IClusterManifestProvider>());
        }

        [Fact]
        public void RpcThenOrleans_LeavesOrleansUnkeyedAndResolvesRpcByTypedAccessor()
        {
            var services = new ServiceCollection();
            services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());
            var orleansManifest = new TestOrleansManifestProvider();
            services.AddSingleton<IClusterManifestProvider>(orleansManifest);

            using var provider = services.BuildServiceProvider();
            Assert.Single(services.Where(descriptor => descriptor.ServiceType == typeof(IClusterManifestProvider) && descriptor.ServiceKey is null));
            Assert.Same(orleansManifest, provider.GetRequiredService<IClusterManifestProvider>());
            Assert.IsNotType<TestOrleansManifestProvider>(provider.GetRequiredRpcService<IClusterManifestProvider>());
        }

        [Fact]
        public void StandaloneAliases_ResolveTheSameRpcFactoryWhenEnabledBeforeOrAfterDefaultSetup()
        {
            using var standaloneFirst = BuildStandaloneClient(addStandaloneFirst: true);
            using var standaloneAfterDefault = BuildStandaloneClient(addStandaloneFirst: false);

            AssertSameFactory(standaloneFirst);
            AssertSameFactory(standaloneAfterDefault);
        }

        [Fact]
        public void NormalRpcRegistration_DoesNotInstallUnkeyedOrleansAliases()
        {
            var services = new ServiceCollection();
            services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());

            using var provider = services.BuildServiceProvider();
            Assert.Null(provider.GetService<IGrainFactory>());
            Assert.NotNull(provider.GetRequiredRpcGrainFactory());
        }

        [Fact]
        public void RepeatedNormalRpcRegistration_RemainsKeyedAndDoesNotDuplicateDefaults()
        {
            var services = new ServiceCollection();
            services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());
            services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());

            using var provider = services.BuildServiceProvider();
            Assert.Single(services.Where(descriptor =>
                descriptor.ServiceType == typeof(IClusterManifestProvider)
                && Equals(descriptor.ServiceKey, RpcServiceProviderExtensions.ServiceKey)));
            Assert.Null(provider.GetService<IGrainFactory>());
            Assert.NotNull(provider.GetRequiredRpcGrainFactory());
        }

        [Fact]
        public async Task StandaloneModeWithOrleansRegistration_FailsFastAtStartup()
        {
            using var host = Host.CreateDefaultBuilder()
                .UseOrleansRpcClientStandalone(builder =>
                {
                    builder.ConnectTo("127.0.0.1", 9);
                    builder.UseLiteNetLib();
                })
                .ConfigureServices(services => services.AddSingleton<IClusterManifestProvider, TestOrleansManifestProvider>())
                .Build();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
            Assert.Contains("Ambiguous RPC/Orleans service registration", exception.Message, StringComparison.Ordinal);
            Assert.Contains("UseOrleansRpcClientStandalone", exception.Message, StringComparison.Ordinal);
            Assert.Contains("GetRequiredRpcService", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task StandaloneServerWithOrleansRegistration_FailsFastAtStartup()
        {
            using var host = Host.CreateDefaultBuilder()
                .UseOrleansRpcStandalone(builder => builder.UseLiteNetLib())
                .ConfigureServices(services => services.AddSingleton<IClusterManifestProvider, TestOrleansManifestProvider>())
                .Build();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync());
            Assert.Contains("Ambiguous RPC/Orleans service registration", exception.Message, StringComparison.Ordinal);
            Assert.Contains("UseOrleansRpcStandalone", exception.Message, StringComparison.Ordinal);
            Assert.Contains("GetRequiredRpcService", exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public void StockOrleansAndRpc_ObserverCodec_UsesContextualFactoryWithoutReplacingUnkeyedBinding()
        {
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOrleansClient(client => client.UseLocalhostClustering());
            services.AddOrleansRpcClient(rpc =>
            {
                rpc.UseLiteNetLib();
                rpc.Services.AddSerializer(serializer => serializer.AddAssembly(typeof(IObserverTestObserver).Assembly));
            });
            using var provider = services.BuildServiceProvider();

            var unkeyedFactory = provider.GetRequiredService<IGrainFactory>();
            var rpcFactory = provider.GetRequiredRpcGrainFactory();
            Assert.NotSame(unkeyedFactory, rpcFactory);
            Assert.Equal("Orleans.Core", unkeyedFactory.GetType().Assembly.GetName().Name);

            var local = new CoexistenceObserver();
            var rpcReference = rpcFactory.CreateObjectReference<IObserverTestObserver>(local);
            var serializer = provider.GetRequiredService<Serializer>();
            var sessions = provider.GetRequiredService<RpcSerializationSessionFactory>();
            var payload = sessions.SerializeWithIsolatedSession(serializer, rpcReference);

            var rpcDecoded = sessions.DeserializeWithIsolatedSession<IObserverTestObserver>(serializer, payload);
            var orleansDecoded = serializer.Deserialize<IObserverTestObserver>(payload);

            Assert.Contains("RpcGrainReferenceRuntime", GetReferenceRuntime(rpcDecoded).GetType().FullName);
            Assert.DoesNotContain("RpcGrainReferenceRuntime", GetReferenceRuntime(orleansDecoded).GetType().FullName);
            Assert.Equal("Orleans.Core", GetReferenceRuntime(orleansDecoded).GetType().Assembly.GetName().Name);
        }

        private static ServiceProvider BuildStandaloneClient(bool addStandaloneFirst)
        {
            var services = new ServiceCollection();
            if (addStandaloneFirst)
            {
                services.AddOrleansRpcClientStandalone(builder => builder.UseLiteNetLib());
            }
            else
            {
                services.AddOrleansRpcClient(builder => builder.UseLiteNetLib());
                services.AddOrleansRpcClientStandalone(builder => builder.UseLiteNetLib());
            }

            return services.BuildServiceProvider();
        }

        private static void AssertSameFactory(IServiceProvider provider)
        {
            var unkeyed = provider.GetRequiredService<IGrainFactory>();
            var keyed = provider.GetRequiredRpcGrainFactory();
            Assert.Same(unkeyed, keyed);
        }

        private sealed class TestOrleansManifestProvider : IClusterManifestProvider
        {
            public ClusterManifest Current => throw new NotSupportedException();
            public IAsyncEnumerable<ClusterManifest> Updates => throw new NotSupportedException();
            public GrainManifest LocalGrainManifest => throw new NotSupportedException();
        }

        private static IGrainReferenceRuntime GetReferenceRuntime(IGrainObserver observer)
        {
            var reference = Assert.IsAssignableFrom<GrainReference>(observer);
            var sharedField = typeof(GrainReference).GetField("_shared", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var shared = Assert.IsType<GrainReferenceShared>(sharedField.GetValue(reference));
            return shared.Runtime;
        }

        private sealed class CoexistenceObserver : IObserverTestObserver
        {
            public void OnNext(int value) { }
            public void OnUnreliable(int value) { }
            public void OnReliable(int value) { }
        }
    }
}
