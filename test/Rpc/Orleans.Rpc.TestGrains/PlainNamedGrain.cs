using System.Threading.Tasks;
using Orleans;
using TestApp.Contracts;

// Deliberately outside any "Rpc"-containing namespace — see IPlainNamedGrain.
namespace TestApp.Grains
{
    public class PlainNamedGrain : Grain, IPlainNamedGrain
    {
        public Task<string> Echo(string message) => Task.FromResult($"plain:{message}");
    }
}
