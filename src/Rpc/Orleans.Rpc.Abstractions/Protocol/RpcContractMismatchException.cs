using System;
using System.Collections.Generic;
using System.Linq;

namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// Thrown when the client and server disagree on the contract of one or more grain
    /// interfaces, or on the RPC protocol version. Connections that fail this validation
    /// are closed before any requests are sent, so contract skew surfaces as a loud,
    /// descriptive error instead of misrouted or corrupted calls.
    /// </summary>
    public sealed class RpcContractMismatchException : Exception
    {
        /// <summary>
        /// The mismatched interfaces: interface type id, locally computed hash, and the
        /// hash published by the remote side.
        /// </summary>
        public IReadOnlyList<(string InterfaceTypeId, string LocalHash, string RemoteHash)> Mismatches { get; }

        public RpcContractMismatchException(string message)
            : base(message)
        {
            Mismatches = Array.Empty<(string, string, string)>();
        }

        public RpcContractMismatchException(IReadOnlyList<(string InterfaceTypeId, string LocalHash, string RemoteHash)> mismatches)
            : base(BuildMessage(mismatches))
        {
            Mismatches = mismatches;
        }

        private static string BuildMessage(IReadOnlyList<(string InterfaceTypeId, string LocalHash, string RemoteHash)> mismatches)
        {
            var details = string.Join("; ", mismatches.Select(m =>
                $"{m.InterfaceTypeId} (local: {m.LocalHash}, remote: {m.RemoteHash})"));
            return $"Grain interface contract mismatch between client and server for {mismatches.Count} interface(s): {details}. " +
                   "Client and server must be built against the same grain interface contracts.";
        }
    }
}
