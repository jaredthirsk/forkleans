using System.Threading.Tasks;
using Orleans;
using Orleans.CodeGeneration;

// Deliberately outside any "Rpc"-containing namespace: exit-orleans-fork validation-1 F1
// showed that reference binding silently required the substring "Rpc" in the interface's
// fully-qualified name, and every other test interface satisfies it via its namespace. This
// interface exists so the suite fails if any name-based binding heuristic ever returns.
namespace TestApp.Contracts
{
    /// <summary>
    /// A conventionally-named grain interface (no "Rpc" anywhere in its fully-qualified name).
    /// Carries a [Version] so server-side references can be checked for manifest-derived
    /// interface versions (validation-1 F5).
    /// </summary>
    [Version(3)]
    public interface IPlainNamedGrain : IGrainWithStringKey
    {
        Task<string> Echo(string message);
    }
}
