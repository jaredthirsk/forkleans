using System.Collections.Generic;
using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Numeric overloads. A name-only or loosely-typed dispatch scheme (or a serializer that
    /// widens the argument) could route <c>Describe(1)</c> to the <c>long</c>/<c>double</c>/
    /// <c>object</c> overload. The invokable's concrete type must pin the exact overload.
    /// </summary>
    public interface INumericOverloadGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<string> Describe(int value);
        Task<string> Describe(long value);
        Task<string> Describe(double value);
        Task<string> Describe(object value);
    }

    /// <summary>
    /// Methods whose parameters/returns are constructed generic types (collections). Exercises
    /// codec resolution for generic argument types under the isolated-session serialization.
    /// </summary>
    public interface IGenericArgGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<int> Sum(List<int> values);
        Task<Dictionary<string, int>> Invert(Dictionary<int, string> map);
        Task<List<TItemHolder>> Wrap(List<int> values);
    }

    /// <summary>
    /// A closed generic grain interface (Orleans supports generic grain interfaces). The open
    /// definition <c>IEchoGrain&lt;T&gt;</c> is what ends up in GrainTypeOptions.Interfaces and is
    /// what the contract hasher must handle (its methods reference the generic parameter T).
    /// </summary>
    public interface IEchoGrain<T> : IGrainWithStringKey
    {
        Task<T> Echo(T value);
        Task<List<T>> EchoMany(List<T> values);
    }

    [GenerateSerializer]
    public class TItemHolder
    {
        [Id(0)]
        public int Value { get; set; }
    }
}
