using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Grain interface exercising the invokable dispatch path:
    /// - declaration order deliberately differs from alphabetical order (the legacy ordinal
    ///   method-ID scheme depended on alphabetical position),
    /// - overloads are indistinguishable by method name alone,
    /// - a plain-Task method and a throwing method cover void completion and typed
    ///   exception propagation.
    /// </summary>
    public interface IDispatchTestGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> Zebra();

        Task<string> Alpha();

        Task<string> Describe(int value);

        Task<string> Describe(string value);

        Task<string> Describe(int first, int second);

        Task SetLastMessage(string message);

        Task<string> GetLastMessage();

        Task ThrowInvalidOperation(string message);
    }
}
