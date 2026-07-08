using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Orleans;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    public class NumericOverloadGrain : Grain, INumericOverloadGrain
    {
        public Task<string> Describe(int value) => Task.FromResult($"int:{value}");
        public Task<string> Describe(long value) => Task.FromResult($"long:{value}");
        public Task<string> Describe(double value) => Task.FromResult($"double:{value}");
        public Task<string> Describe(object value) => Task.FromResult($"object:{value}");
    }

    public class GenericArgGrain : Grain, IGenericArgGrain
    {
        public Task<int> Sum(List<int> values) => Task.FromResult(values.Sum());

        public Task<Dictionary<string, int>> Invert(Dictionary<int, string> map)
            => Task.FromResult(map.ToDictionary(kvp => kvp.Value, kvp => kvp.Key));

        public Task<List<TItemHolder>> Wrap(List<int> values)
            => Task.FromResult(values.Select(v => new TItemHolder { Value = v }).ToList());
    }

    public class StringEchoGrain : Grain, IEchoGrain<string>
    {
        public Task<string> Echo(string value) => Task.FromResult(value);
        public Task<List<string>> EchoMany(List<string> values) => Task.FromResult(values);
    }

    public class GenericMethodProbeGrain : Grain, IGenericMethodProbeGrain
    {
        public Task<string> Reflect<T>(T value) => Task.FromResult($"{typeof(T).Name}:{value}");
    }
}
