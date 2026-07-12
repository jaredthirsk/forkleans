using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Abstractions;
using Orleans;
using Orleans.Metadata;
using Orleans.Serialization;
using Granville.Rpc.Protocol;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// Adversarial dispatch tests that attempt to break invokable-over-the-wire dispatch:
    /// numeric overload resolution, generic-typed arguments, generic grain interfaces,
    /// generic methods, and the client/server contract-hash key alignment that the
    /// "fail loudly on skew" guarantee depends on.
    /// </summary>
    public class AdversarialDispatchTests : IAsyncLifetime
    {
        private const int ServerPort = 11251;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public AdversarialDispatchTests(ITestOutputHelper output) => _output = output;

        public async Task InitializeAsync()
        {
            _ = typeof(NumericOverloadGrain).Assembly;
            _ = typeof(INumericOverloadGrain).Assembly;

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcStandalone(rpc =>
                {
                    rpc.ConfigureEndpoint(ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.AddAssemblyContaining<NumericOverloadGrain>()
                       .AddAssemblyContaining<INumericOverloadGrain>();
                })
                .Build();
            await _serverHost.StartAsync();

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(l => { l.ClearProviders(); l.AddConsole(); l.SetMinimumLevel(LogLevel.Warning); })
                .UseOrleansRpcClientStandalone(rpc =>
                {
                    rpc.ConnectTo("127.0.0.1", ServerPort);
                    rpc.UseLiteNetLib();
                    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(INumericOverloadGrain).Assembly));
                })
                .Build();
            await _clientHost.StartAsync();
            _client = _clientHost.Services.GetRequiredService<IClusterClient>();
        }

        public async Task DisposeAsync()
        {
            if (_clientHost != null) { await _clientHost.StopAsync(); _clientHost.Dispose(); }
            if (_serverHost != null) { await _serverHost.StopAsync(); _serverHost.Dispose(); }
        }

        [Fact]
        public async Task Numeric_Overloads_Each_Reach_Their_Exact_Signature()
        {
            var grain = _client.GetGrain<INumericOverloadGrain>("numeric");

            // The compiler binds each call to a specific overload; the invokable's concrete
            // type must carry that binding intact across the wire (no widening int->long/double).
            Assert.Equal("int:7", await grain.Describe(7));
            Assert.Equal("long:7", await grain.Describe(7L));
            Assert.Equal("double:7.5", await grain.Describe(7.5));
            Assert.Equal("object:hello", await grain.Describe((object)"hello"));
        }

        [Fact]
        public async Task Generic_Collection_Arguments_Roundtrip()
        {
            var grain = _client.GetGrain<IGenericArgGrain>("generic-args");

            Assert.Equal(6, await grain.Sum(new List<int> { 1, 2, 3 }));

            var inverted = await grain.Invert(new Dictionary<int, string> { [1] = "one", [2] = "two" });
            Assert.Equal(1, inverted["one"]);
            Assert.Equal(2, inverted["two"]);

            var wrapped = await grain.Wrap(new List<int> { 4, 5 });
            Assert.Equal(2, wrapped.Count);
            Assert.Equal(4, wrapped[0].Value);
            Assert.Equal(5, wrapped[1].Value);
        }

        [Fact]
        public async Task Generic_Grain_Interface_Dispatches()
        {
            var grain = _client.GetGrain<IEchoGrain<string>>("closed-generic");

            Assert.Equal("payload", await grain.Echo("payload"));
            Assert.Equal(new List<string> { "a", "b" }, await grain.EchoMany(new List<string> { "a", "b" }));
        }

        [Fact]
        public async Task Generic_Method_Dispatches_With_Type_Argument()
        {
            // Orleans codegen emits a generic invokable Invokable_...<T>; the closed type
            // Invokable_...<string> must survive isolated-session (de)serialization on the
            // independent server runtime and execute Reflect<string>.
            var grain = _client.GetGrain<IGenericMethodProbeGrain>("generic-method");

            var result = await grain.Reflect("hi");
            Assert.Equal("String:hi", result);

            var intResult = await grain.Reflect(123);
            Assert.Equal("Int32:123", intResult);
        }

        [Fact]
        public void Server_Published_Contract_Hash_Keys_Align_With_Client_Local_Keys()
        {
            // The "fail loudly on contract skew" guarantee only works if the interface-type-id
            // KEY the server publishes for a contract hash equals the KEY the client computes
            // for its local interface. If they diverge, ValidateInterfaceContracts silently
            // finds no shared interfaces and a genuine mismatch is NOT caught.
            // Both sides resolve the UNKEYED GrainInterfaceTypeResolver exactly as the
            // production code does (RpcServer.BuildGrainManifest / OutsideRpcClient.GetLocalGrainInterfacesById).
            var serverResolver = _serverHost.Services.GetRequiredService<GrainInterfaceTypeResolver>();
            var clientResolver = _clientHost.Services.GetRequiredService<GrainInterfaceTypeResolver>();

            var serverKey = serverResolver.GetGrainInterfaceType(typeof(INumericOverloadGrain)).ToString();
            var clientKey = clientResolver.GetGrainInterfaceType(typeof(INumericOverloadGrain)).ToString();

            _output.WriteLine($"server key = {serverKey}");
            _output.WriteLine($"client key = {clientKey}");

            Assert.Equal(serverKey, clientKey);

            // Guard against a silent no-op: the client's PRODUCTION enumeration
            // (OutsideRpcClient.GetLocalGrainInterfacesById reads GrainTypeOptions.Interfaces)
            // must actually contain the shared interface, else nothing is ever compared.
            var clientGrainTypeOptions = _clientHost.Services
                .GetRequiredService<Microsoft.Extensions.Options.IOptions<Orleans.Configuration.GrainTypeOptions>>().Value;
            Assert.Contains(typeof(INumericOverloadGrain), clientGrainTypeOptions.Interfaces);

            // A real mismatch on that shared key must be rejected.
            var remote = new Dictionary<string, string>
            {
                [serverKey] = RpcInterfaceContractHasher.ComputeHash(typeof(IDispatchTestGrain)) // wrong hash
            };
            var local = new Dictionary<string, Type> { [clientKey] = typeof(INumericOverloadGrain) };

            Assert.Throws<RpcContractMismatchException>(
                () => RpcContractValidator.ValidateInterfaceContracts(remote, local));

            // And a matching hash on the same key must pass.
            var matching = new Dictionary<string, string>
            {
                [serverKey] = RpcInterfaceContractHasher.ComputeHash(typeof(INumericOverloadGrain))
            };
            RpcContractValidator.ValidateInterfaceContracts(matching, local);
        }
    }
}
