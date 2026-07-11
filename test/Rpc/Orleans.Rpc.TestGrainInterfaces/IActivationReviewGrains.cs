using System.Threading.Tasks;
using Orleans;

namespace Granville.Rpc.TestGrainInterfaces
{
    /// <summary>
    /// Probe for the adversarial validation of add-activation-semantics (validation-1).
    /// A single method both requests self-deactivation (DeactivateOnIdle) and then keeps its
    /// turn body running for a caller-chosen duration, so a test can drive a turn that outlives
    /// the server's DeactivationTimeout and observe whether OnDeactivateAsync / a successor
    /// activation overlap the still-running turn.
    /// </summary>
    public interface IAbandonmentProbeGrain : IRpcGrainInterfaceWithStringKey
    {
        /// <summary>
        /// Records a turn-start event, calls <c>DeactivateOnIdle()</c>, then awaits
        /// <paramref name="runMs"/> before recording a turn-end event. Returns this activation's
        /// activation number (1 for the first activation of the key, 2 for the next, ...).
        /// </summary>
        Task<int> SelfDeactivateThenRun(int runMs);

        /// <summary>Returns this activation's activation number without any delay.</summary>
        Task<int> GetActivationNumber();
    }
}
