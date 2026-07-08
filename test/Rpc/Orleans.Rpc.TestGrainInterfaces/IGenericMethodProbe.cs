using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    public interface IGenericMethodProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> Reflect<T>(T value);
    }
}
