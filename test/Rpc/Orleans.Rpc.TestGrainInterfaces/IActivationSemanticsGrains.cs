using System.Threading.Tasks;
using Orleans;
using Orleans.Concurrency;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Probe grains for the activation-semantics tests (openspec add-activation-semantics /
    /// ROADMAP 1.5 / D5): per-activation serial turns, reentrancy opt-outs, lifecycle hooks,
    /// and idle activation collection.
    /// </summary>
    public interface ISerialProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        /// <summary>
        /// Sleeps <paramref name="delayMs"/> inside the grain and returns the maximum number of
        /// concurrently-executing calls this activation observed so far (1 = serial turns held).
        /// </summary>
        Task<int> SlowCall(int delayMs);

        /// <summary>
        /// Throws <see cref="System.InvalidOperationException"/>. Used to prove a faulted turn
        /// does not poison the activation's turn queue.
        /// </summary>
        Task ThrowingCall();

        Task<string> Ping();

        /// <summary>
        /// Rendezvous across two different grain activations, keyed by <paramref name="group"/>:
        /// returns true if another activation entered the same group while this call was inside
        /// the method body (proving different activations are not serialized against each other).
        /// </summary>
        Task<bool> CrossActivationRendezvous(string group, int timeoutMs);

        /// <summary>
        /// Returns true if a <see cref="SlowCall"/> turn is executing on this activation right
        /// now. Marked <see cref="AlwaysInterleaveAttribute"/>, so it must bypass the serial
        /// gate even though the grain class is not reentrant.
        /// </summary>
        [AlwaysInterleave]
        Task<bool> IsInsideSlowCall();
    }

    /// <summary>
    /// Same rendezvous contract as <see cref="ISerialProbeGrain.CrossActivationRendezvous"/>,
    /// but within one activation: the implementation is marked [Reentrant], so two concurrent
    /// calls to the same grain id must be able to meet inside the method body.
    /// </summary>
    public interface IReentrantProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<bool> SameActivationRendezvous(int timeoutMs);
    }

    /// <summary>
    /// Records lifecycle events (activations, deactivations and their reasons) in static
    /// per-key state that outlives the activation, plus a per-activation counter to detect
    /// state loss across re-activations.
    /// </summary>
    public interface ILifecycleProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        /// <summary>Increments and returns this activation's in-memory counter.</summary>
        Task<int> IncrementCounter();

        /// <summary>Returns how many times this grain key has been activated (static count).</summary>
        Task<int> GetActivationNumber();

        /// <summary>
        /// Returns true if this activation's OnActivateAsync had fully completed before this
        /// call began executing.
        /// </summary>
        Task<bool> WasActivateCompletedBeforeThisCall();

        /// <summary>
        /// Requests deactivation of this activation (DeactivateOnIdle). OnDeactivateAsync is
        /// deliberately slow so tests can race a follow-up call against it.
        /// </summary>
        Task DeactivateSelf();
    }

    /// <summary>
    /// A grain whose OnActivateAsync throws on the first activation attempt for a given key and
    /// succeeds afterwards, to prove failed activations are not cached.
    /// </summary>
    public interface IFailingActivationGrain : IRpcGrainInterfaceWithStringKey
    {
        Task<int> GetActivationAttempt();
    }
}
