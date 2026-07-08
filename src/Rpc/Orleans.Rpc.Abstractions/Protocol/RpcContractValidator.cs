using System;
using System.Collections.Generic;

namespace Granville.Rpc.Protocol
{
    /// <summary>
    /// Validates a remote grain manifest against locally known interface contracts.
    /// </summary>
    public static class RpcContractValidator
    {
        /// <summary>
        /// Validates that the remote protocol version matches <see cref="RpcProtocolVersion.Current"/>.
        /// </summary>
        /// <exception cref="RpcContractMismatchException">The versions differ.</exception>
        public static void ValidateProtocolVersion(int remoteVersion, string remoteId)
        {
            if (remoteVersion != RpcProtocolVersion.Current)
            {
                throw new RpcContractMismatchException(
                    $"RPC protocol version mismatch with '{remoteId}': expected {RpcProtocolVersion.Current}, received {remoteVersion}. " +
                    "Client and server must run compatible Granville RPC versions.");
            }
        }

        /// <summary>
        /// Compares the remote per-interface contract hashes against locally loaded interface
        /// types. Interfaces known to only one side are ignored; clients may legitimately use
        /// a subset of the server's surface.
        /// </summary>
        /// <param name="remoteHashes">Interface type id → contract hash, from the remote manifest.</param>
        /// <param name="localInterfacesById">Interface type id → locally loaded CLR interface type.</param>
        /// <exception cref="RpcContractMismatchException">Any shared interface hash differs.</exception>
        public static void ValidateInterfaceContracts(
            IReadOnlyDictionary<string, string> remoteHashes,
            IReadOnlyDictionary<string, Type> localInterfacesById)
        {
            if (remoteHashes is null || remoteHashes.Count == 0) return;

            List<(string, string, string)>? mismatches = null;
            foreach (var (interfaceTypeId, remoteHash) in remoteHashes)
            {
                if (!localInterfacesById.TryGetValue(interfaceTypeId, out var localType)) continue;

                var localHash = RpcInterfaceContractHasher.ComputeHash(localType);
                if (!string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                {
                    (mismatches ??= new()).Add((interfaceTypeId, localHash, remoteHash));
                }
            }

            if (mismatches is not null)
            {
                throw new RpcContractMismatchException(mismatches);
            }
        }
    }
}
