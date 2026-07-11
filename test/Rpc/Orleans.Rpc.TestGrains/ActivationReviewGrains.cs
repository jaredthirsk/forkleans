using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Orleans;
using Orleans.Runtime;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Probe grain for the adversarial validation of add-activation-semantics (validation-1).
    /// Records lifecycle and turn events (with Environment.TickCount64 timestamps) in static
    /// per-key state that outlives the activation, so a test can reconstruct the relative
    /// ordering of OnActivateAsync/OnDeactivateAsync against a still-running turn body.
    /// </summary>
    public class AbandonmentProbeGrain : Grain, IAbandonmentProbeGrain
    {
        /// <summary>Per-key event log: (event, timestamp from Environment.TickCount64).</summary>
        public static readonly ConcurrentDictionary<string, ConcurrentQueue<(string Event, long Timestamp)>> EventLog = new();

        /// <summary>
        /// Per "{key}:{activationNumber}": whether the OnDeactivateAsync cancellation token was
        /// already cancelled when the hook was entered. The hook must get its own
        /// DeactivationTimeout budget, not a drain's leftover (validation-1 F1, secondary defect).
        /// </summary>
        public static readonly ConcurrentDictionary<string, bool> DeactivateTokenCancelledAtEntry = new();

        private static readonly ConcurrentDictionary<string, int> ActivationCounts = new();

        private int _activationNumber;

        private string Key => this.GetPrimaryKeyString();

        public override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _activationNumber = ActivationCounts.AddOrUpdate(Key, 1, (_, v) => v + 1);
            Log(Key, $"activate:{_activationNumber}");
            return base.OnActivateAsync(cancellationToken);
        }

        public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            DeactivateTokenCancelledAtEntry[$"{Key}:{_activationNumber}"] = cancellationToken.IsCancellationRequested;
            Log(Key, $"deactivate:{_activationNumber}");
            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        public async Task<int> SelfDeactivateThenRun(int runMs)
        {
            var n = _activationNumber;
            Log(Key, $"turn-start:{n}");
            DeactivateOnIdle();
            await Task.Delay(runMs);
            Log(Key, $"turn-end:{n}");
            return n;
        }

        public Task<int> GetActivationNumber() => Task.FromResult(_activationNumber);

        private static void Log(string key, string evt)
        {
            EventLog.GetOrAdd(key, _ => new ConcurrentQueue<(string, long)>())
                .Enqueue((evt, Environment.TickCount64));
        }
    }
}
