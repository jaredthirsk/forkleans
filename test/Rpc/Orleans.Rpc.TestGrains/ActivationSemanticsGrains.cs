using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using Orleans;
using Orleans.Concurrency;
using Granville.Rpc.TestGrainInterfaces;

namespace Granville.Rpc.TestGrains
{
    /// <summary>
    /// Non-reentrant probe for per-activation serial turns. Tracks the maximum number of
    /// concurrently-executing calls this activation has observed; under turn-based execution
    /// that maximum stays 1 no matter how many concurrent requests target the grain.
    /// </summary>
    public class SerialProbeGrain : Grain, ISerialProbeGrain
    {
        private sealed class RendezvousGroup
        {
            public int Arrived;
            public readonly TaskCompletionSource<bool> Both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private static readonly ConcurrentDictionary<string, RendezvousGroup> Groups = new();

        private int _concurrent;
        private int _maxConcurrent;
        private volatile bool _insideSlowCall;

        public async Task<int> SlowCall(int delayMs)
        {
            var current = Interlocked.Increment(ref _concurrent);
            InterlockedMax(ref _maxConcurrent, current);
            _insideSlowCall = true;
            try
            {
                await Task.Delay(delayMs);
            }
            finally
            {
                _insideSlowCall = false;
                Interlocked.Decrement(ref _concurrent);
            }

            return Volatile.Read(ref _maxConcurrent);
        }

        public Task ThrowingCall() => throw new InvalidOperationException("Deliberate failure from ThrowingCall");

        public Task<string> Ping() => Task.FromResult("pong");

        public async Task<bool> CrossActivationRendezvous(string group, int timeoutMs)
        {
            var g = Groups.GetOrAdd(group, _ => new RendezvousGroup());
            if (Interlocked.Increment(ref g.Arrived) >= 2)
            {
                g.Both.TrySetResult(true);
            }

            var winner = await Task.WhenAny(g.Both.Task, Task.Delay(timeoutMs));
            return winner == g.Both.Task;
        }

        public Task<bool> IsInsideSlowCall() => Task.FromResult(_insideSlowCall);

        private static void InterlockedMax(ref int location, int value)
        {
            int current;
            while (value > (current = Volatile.Read(ref location)))
            {
                if (Interlocked.CompareExchange(ref location, value, current) == current)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Reentrant probe: two concurrent calls to the SAME activation rendezvous inside the
    /// method body, which is only possible when [Reentrant] bypasses the serial turn gate.
    /// </summary>
    [Reentrant]
    public class ReentrantProbeGrain : Grain, IReentrantProbeGrain
    {
        private int _arrived;
        private readonly TaskCompletionSource<bool> _both = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<bool> SameActivationRendezvous(int timeoutMs)
        {
            if (Interlocked.Increment(ref _arrived) >= 2)
            {
                _both.TrySetResult(true);
            }

            var winner = await Task.WhenAny(_both.Task, Task.Delay(timeoutMs));
            return winner == _both.Task;
        }
    }

    /// <summary>
    /// Records lifecycle events per grain key in static state that outlives the activation.
    /// OnActivateAsync is deliberately slow (to widen first-call races) and OnDeactivateAsync
    /// is deliberately slow (so tests can race a follow-up request against deactivation).
    /// </summary>
    public class LifecycleProbeGrain : Grain, ILifecycleProbeGrain
    {
        public const int ActivateDelayMs = 200;
        public const int DeactivateDelayMs = 400;

        /// <summary>Per-key lifecycle event log: (event, timestamp from Environment.TickCount64).</summary>
        public static readonly ConcurrentDictionary<string, ConcurrentQueue<(string Event, long Timestamp)>> EventLog = new();

        private static readonly ConcurrentDictionary<string, int> ActivationCounts = new();

        private int _counter;
        private int _activationNumber;
        private volatile bool _activateCompleted;

        private string Key => this.GetPrimaryKeyString();

        public override async Task OnActivateAsync(CancellationToken cancellationToken)
        {
            Log(Key, "activate-start");
            await Task.Delay(ActivateDelayMs, cancellationToken);
            _activationNumber = ActivationCounts.AddOrUpdate(Key, 1, (_, v) => v + 1);
            _activateCompleted = true;
            Log(Key, "activate-end");
            await base.OnActivateAsync(cancellationToken);
        }

        public override async Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
        {
            Log(Key, $"deactivate-start:{reason.ReasonCode}");
            await Task.Delay(DeactivateDelayMs);
            Log(Key, $"deactivate-end:{reason.ReasonCode}");
            await base.OnDeactivateAsync(reason, cancellationToken);
        }

        public Task<int> IncrementCounter() => Task.FromResult(++_counter);

        public Task<int> GetActivationNumber() => Task.FromResult(_activationNumber);

        public Task<bool> WasActivateCompletedBeforeThisCall() => Task.FromResult(_activateCompleted);

        public Task DeactivateSelf()
        {
            DeactivateOnIdle();
            return Task.CompletedTask;
        }

        private static void Log(string key, string evt)
        {
            EventLog.GetOrAdd(key, _ => new ConcurrentQueue<(string, long)>())
                .Enqueue((evt, Environment.TickCount64));
        }
    }

    /// <summary>
    /// OnActivateAsync throws on the first activation attempt for a key and succeeds on later
    /// attempts, proving a failed activation is not cached by the catalog.
    /// </summary>
    public class FailingActivationGrain : Grain, IFailingActivationGrain
    {
        private static readonly ConcurrentDictionary<string, int> Attempts = new();

        private int _attempt;

        public override Task OnActivateAsync(CancellationToken cancellationToken)
        {
            _attempt = Attempts.AddOrUpdate(this.GetPrimaryKeyString(), 1, (_, v) => v + 1);
            if (_attempt == 1)
            {
                throw new InvalidOperationException("Deliberate first-activation failure");
            }

            return base.OnActivateAsync(cancellationToken);
        }

        public Task<int> GetActivationAttempt() => Task.FromResult(_attempt);
    }
}
