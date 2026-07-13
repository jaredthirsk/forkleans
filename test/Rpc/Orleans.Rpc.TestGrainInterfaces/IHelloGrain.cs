using System.Threading.Tasks;
using Orleans;
using Granville.Rpc;
using Orleans.Concurrency;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Test grain interface for RPC communication.
    /// </summary>
    public interface IHelloGrain : IRpcGrainInterfaceWithStringKey
    {
        /// <summary>
        /// Simple greeting method.
        /// </summary>
        [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
        ValueTask<string> SayHello(string name);

        /// <summary>
        /// Echo method for testing.
        /// </summary>
        [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
        ValueTask<string> Echo(string message);

        /// <summary>
        /// Method that returns a complex object.
        /// </summary>
        [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
        ValueTask<HelloResponse> GetDetailedGreeting(HelloRequest request);

        [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
        [OneWay]
        Task Notify(int value);

        [RpcMethod(DeliveryMode = RpcDeliveryMode.Reliable)]
        Task<int> GetNotificationValue();
    }

    /// <summary>
    /// Test request object.
    /// </summary>
    [GenerateSerializer]
    public class HelloRequest
    {
        [Id(0)]
        public string Name { get; set; }
        
        [Id(1)]
        public int Age { get; set; }
        
        [Id(2)]
        public string Location { get; set; }
    }

    /// <summary>
    /// Test response object.
    /// </summary>
    [GenerateSerializer]
    public class HelloResponse
    {
        [Id(0)]
        public string Greeting { get; set; }
        
        [Id(1)]
        public string ServerTime { get; set; }
        
        [Id(2)]
        public int ProcessId { get; set; }
    }
}
