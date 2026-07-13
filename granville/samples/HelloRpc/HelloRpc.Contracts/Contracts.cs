using System.Threading.Tasks;
using Granville.Rpc;
using Orleans;
using Orleans.Serialization;

namespace HelloRpc.Contracts;

// Observers are ordinary Orleans contracts. The RPC runtime sends these generated callbacks
// back over the same client connection which created the object reference.
public interface IHelloObserver : IGrainObserver
{
    void OnPulse(string message);
}

public interface IHelloGrain : IRpcGrainInterfaceWithStringKey
{
    Task<string> SayHello(string name);

    // This is intentionally best-effort: use it for transient game-state updates, not commands.
    [RpcMethod(DeliveryMode = RpcDeliveryMode.Unreliable)]
    Task SendPulse(IHelloObserver observer, int pulse);
}

// RPC's safe serializer defaults allow Orleans/Granville assemblies. The front-door sample
// explicitly opts its contract assembly in so the reason is visible when it is copied.
public sealed class HelloRpcTypeFilter : ITypeNameFilter
{
    public bool? IsTypeNameAllowed(string typeName, string assemblyName)
        => assemblyName?.Contains("HelloRpc", StringComparison.Ordinal) == true;
}
