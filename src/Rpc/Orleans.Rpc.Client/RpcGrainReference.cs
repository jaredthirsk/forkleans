using System;
using Orleans.GrainReferences;
using Orleans.Runtime;

namespace Granville.Rpc
{
    /// <summary>
    /// RPC-specific grain reference used for untyped references and proxy-less interfaces.
    /// Typed calls dispatch through code-generated proxies bound to the RPC runtime;
    /// IAsyncEnumerable streaming likewise rides the generated proxies (Orleans' pull-based
    /// enumeration over ordinary unary calls), so this class carries no streaming machinery.
    /// </summary>
    internal class RpcGrainReference : GrainReference, ISpanFormattable
    {
        /// <summary>
        /// Optional zone ID for zone-aware routing.
        /// </summary>
        public int? ZoneId { get; set; }

        public RpcGrainReference(GrainReferenceShared shared, IdSpan key)
            : base(shared, key)
        {
        }

        string IFormattable.ToString(string format, IFormatProvider formatProvider) => ToString();

        bool ISpanFormattable.TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider provider)
            => destination.TryWrite($"RpcGrainReference:{GrainId}", out charsWritten);
    }
}
