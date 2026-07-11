using System;
using System.Runtime.CompilerServices;
using Orleans.Runtime;

namespace Granville.Rpc.Runtime
{
    /// <summary>
    /// The single audited gateway to Orleans-internal APIs (see the <c>orleans-integration</c>
    /// spec). Everything else in Granville RPC builds on public Orleans APIs; the irreducible
    /// remainder is <c>Orleans.Runtime.RuntimeContext</c> — the ambient grain context that the
    /// <c>Grain</c> base constructor and context-flowing code read — which has no public setter.
    /// Reached via <see cref="UnsafeAccessorTypeAttribute"/> (net10.0+), which binds lazily at
    /// first call: <see cref="VerifyAccessible"/> exercises every binding at server startup so a
    /// future Orleans release that moves or reshapes a member fails loudly and immediately.
    /// </summary>
    internal static class OrleansInternals
    {
#if GRANVILLE_ORLEANS
        // Fork pipeline (UseGranvilleOrleans=true): the same types live in renamed assemblies.
        private const string RuntimeContextType = "Orleans.Runtime.RuntimeContext, Granville.Orleans.Core.Abstractions";
#else
        private const string RuntimeContextType = "Orleans.Runtime.RuntimeContext, Orleans.Core.Abstractions";
#endif

        /// <summary>
        /// Sets the ambient <c>RuntimeContext</c> to <paramref name="newContext"/>, returning the
        /// previous context in <paramref name="existingContext"/>.
        /// </summary>
        public static void SetExecutionContext(IGrainContext newContext, out IGrainContext existingContext)
            => SetExecutionContextAccessor(null, newContext, out existingContext);

        /// <summary>
        /// Restores the ambient <c>RuntimeContext</c> to <paramref name="previousContext"/>.
        /// </summary>
        public static void ResetExecutionContext(IGrainContext previousContext)
            => ResetExecutionContextAccessor(null, previousContext);

        /// <summary>
        /// Gets the current ambient <c>RuntimeContext</c>.
        /// </summary>
        public static IGrainContext Current => GetCurrentAccessor(null);

        /// <summary>
        /// Exercises every accessor binding against the loaded Orleans assemblies. Called from
        /// RPC server startup: accessor targets resolve lazily at first invocation, so without
        /// this check a broken binding (renamed/reshaped internal in a future Orleans release)
        /// would only surface at first grain activation.
        /// </summary>
        /// <exception cref="InvalidOperationException">
        /// A binding failed; the message names the missing Orleans member.
        /// </exception>
        public static void VerifyAccessible()
        {
            Verify("Orleans.Runtime.RuntimeContext.SetExecutionContext(IGrainContext, out IGrainContext) / .ResetExecutionContext(IGrainContext)", static () =>
            {
                SetExecutionContext(null, out var previous);
                ResetExecutionContext(previous);
            });

            Verify("Orleans.Runtime.RuntimeContext.Current", static () => _ = Current);

            static void Verify(string member, Action probe)
            {
                try
                {
                    probe();
                }
                catch (Exception ex)
                {
                    throw new InvalidOperationException(
                        $"Granville RPC could not bind to the Orleans internal member '{member}' "
                        + $"in the loaded Orleans assemblies (Orleans.Core.Abstractions "
                        + $"{typeof(IGrainContext).Assembly.GetName().Version}). This Orleans release is "
                        + "not compatible with this build of Granville RPC — the internal API surface it "
                        + "relies on (documented in granville/docs/FORK-EXIT-SPIKE.md) has changed. "
                        + "Run the fork-exit-spike probe against this Orleans version and update "
                        + "OrleansInternals accordingly.", ex);
                }
            }
        }

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SetExecutionContext")]
        private static extern void SetExecutionContextAccessor(
            [UnsafeAccessorType(RuntimeContextType)] object ignored,
            IGrainContext newContext, out IGrainContext existingContext);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "ResetExecutionContext")]
        private static extern void ResetExecutionContextAccessor(
            [UnsafeAccessorType(RuntimeContextType)] object ignored,
            IGrainContext previousContext);

        [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "get_Current")]
        private static extern IGrainContext GetCurrentAccessor(
            [UnsafeAccessorType(RuntimeContextType)] object ignored);
    }
}
