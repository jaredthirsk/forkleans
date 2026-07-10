using System.Threading.Tasks;
using Orleans;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Implementation of <see cref="IReconnectProbeGrain"/>.
    /// </summary>
    public class ReconnectProbeGrain : Grain, IReconnectProbeGrain
    {
        public Task<string> Echo(string message) => Task.FromResult(message);

        public async Task<string> DelayedEcho(string message, int delayMs)
        {
            await Task.Delay(delayMs);
            return message;
        }
    }
}
