using System;
using System.Threading.Tasks;
using Orleans;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Implementation of <see cref="IDispatchTestGrain"/>. Each method returns a value that
    /// identifies exactly which method (and overload) executed.
    /// </summary>
    public class DispatchTestGrain : Grain, IDispatchTestGrain
    {
        private string _lastMessage = string.Empty;

        public Task<string> Zebra() => Task.FromResult("zebra");

        public Task<string> Alpha() => Task.FromResult("alpha");

        public Task<string> Describe(int value) => Task.FromResult($"int:{value}");

        public Task<string> Describe(string value) => Task.FromResult($"string:{value}");

        public Task<string> Describe(int first, int second) => Task.FromResult($"int-pair:{first},{second}");

        public Task SetLastMessage(string message)
        {
            _lastMessage = message;
            return Task.CompletedTask;
        }

        public Task<string> GetLastMessage() => Task.FromResult(_lastMessage);

        public Task ThrowInvalidOperation(string message) => throw new InvalidOperationException(message);
    }
}
