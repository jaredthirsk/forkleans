using System;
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
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Hosting;

namespace Granville.Rpc.Tests
{
    /// <summary>
    /// End-to-end tests for invokable-based dispatch: method identity travels as the
    /// serialized Orleans invokable, so overloads, declaration-order-sensitive interfaces,
    /// void methods and typed exceptions must all behave correctly over the wire.
    /// </summary>
    public class InvokableDispatchTests : IAsyncLifetime
    {
        private const int ServerPort = 11213;

        private readonly ITestOutputHelper _output;
        private IHost _serverHost;
        private IHost _clientHost;
        private IClusterClient _client;

        public InvokableDispatchTests(ITestOutputHelper output)
        {
            _output = output;
        }

        public async Task InitializeAsync()
        {
            _ = typeof(DispatchTestGrain).Assembly;
            _ = typeof(IDispatchTestGrain).Assembly;

            _serverHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddConsole();
                    logging.SetMinimumLevel(LogLevel.Warning);
                })
                .UseOrleansRpcStandalone(rpcServer =>
                {
                    rpcServer.ConfigureEndpoint(ServerPort);
                    rpcServer.UseLiteNetLib();
                    rpcServer.AddAssemblyContaining<DispatchTestGrain>()
                             .AddAssemblyContaining<IDispatchTestGrain>();
                })
                .Build();

            await _serverHost.StartAsync();
            _output.WriteLine($"RPC server started on port {ServerPort}");

            _clientHost = Host.CreateDefaultBuilder()
                .ConfigureLogging(logging =>
                {
                    logging.ClearProviders();
                    logging.AddConsole();
                    logging.SetMinimumLevel(LogLevel.Warning);
                })
                .UseOrleansRpcClientStandalone(rpcClient =>
                {
                    rpcClient.ConnectTo("127.0.0.1", ServerPort);
                    rpcClient.UseLiteNetLib();
                    rpcClient.Services.AddSerializer(serializer =>
                    {
                        serializer.AddAssembly(typeof(IDispatchTestGrain).Assembly);
                    });
                })
                .Build();

            await _clientHost.StartAsync();
            _client = _clientHost.Services.GetRequiredService<IClusterClient>();
            _output.WriteLine("RPC client connected");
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
        public async Task Methods_Dispatch_By_Identity_Not_By_Alphabetical_Position()
        {
            // IDispatchTestGrain declares Zebra before Alpha and contains overloads, so any
            // positional (ordinal) scheme would disagree between name order and declaration
            // order. Each call must reach exactly the method it names.
            var grain = _client.GetGrain<IDispatchTestGrain>("ordering");

            Assert.Equal("zebra", await grain.Zebra());
            Assert.Equal("alpha", await grain.Alpha());
        }

        [Fact]
        public async Task Overloads_Dispatch_To_The_Correct_Overload()
        {
            var grain = _client.GetGrain<IDispatchTestGrain>("overloads");

            Assert.Equal("int:42", await grain.Describe(42));
            Assert.Equal("string:forty-two", await grain.Describe("forty-two"));
            Assert.Equal("int-pair:1,2", await grain.Describe(1, 2));
        }

        [Fact]
        public async Task Void_Task_Method_Completes_And_Takes_Effect()
        {
            var grain = _client.GetGrain<IDispatchTestGrain>("void-method");

            await grain.SetLastMessage("stored");

            Assert.Equal("stored", await grain.GetLastMessage());
        }

        [Fact]
        public async Task Grain_Exception_Propagates_With_Original_Type_And_Message()
        {
            var grain = _client.GetGrain<IDispatchTestGrain>("throws");

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => grain.ThrowInvalidOperation("deliberate failure"));

            Assert.Equal("deliberate failure", exception.Message);
        }

        [Fact]
        public async Task Repeated_String_Arguments_Roundtrip_Across_Consecutive_Calls()
        {
            // Session-isolation regression: Orleans reference-tracking sessions must not
            // span messages. The same string sent twice must deserialize by value both times.
            var grain = _client.GetGrain<IDispatchTestGrain>("session-isolation");
            const string repeated = "repeated-value";

            Assert.Equal($"string:{repeated}", await grain.Describe(repeated));
            Assert.Equal($"string:{repeated}", await grain.Describe(repeated));
        }
    }
}
