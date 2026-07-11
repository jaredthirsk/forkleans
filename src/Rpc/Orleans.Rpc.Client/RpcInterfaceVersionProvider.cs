using System;
using System.Collections.Concurrent;
using Orleans.Metadata;
using Orleans.Runtime;

namespace Granville.Rpc
{
    /// <summary>
    /// Resolves the declared version of a grain interface from the RPC manifest, replacing
    /// Orleans' internal <c>GrainVersionManifest.GetLocalVersion</c>: reads the public
    /// <see cref="WellKnownGrainInterfaceProperties.Version"/> property from the local
    /// <see cref="GrainManifest"/>, with the same constructed-generic fallback semantics.
    /// Lookups are performed against the current manifest on each miss (the RPC manifest is
    /// populated asynchronously from server handshakes), and hits are not cached here — the
    /// reference activator caches per (grain type, interface type) already.
    /// </summary>
    internal sealed class RpcInterfaceVersionProvider
    {
        private readonly IClusterManifestProvider _manifestProvider;
        private readonly ConcurrentDictionary<GrainInterfaceType, GrainInterfaceType> _genericMapping = new();

        public RpcInterfaceVersionProvider(IClusterManifestProvider manifestProvider)
        {
            _manifestProvider = manifestProvider ?? throw new ArgumentNullException(nameof(manifestProvider));
        }

        public ushort GetLocalVersion(GrainInterfaceType interfaceType)
        {
            var manifest = _manifestProvider.LocalGrainManifest;
            if (manifest.Interfaces.TryGetValue(interfaceType, out var properties))
            {
                if (properties.Properties.TryGetValue(WellKnownGrainInterfaceProperties.Version, out var versionString)
                    && ushort.TryParse(versionString, out var version))
                {
                    return version;
                }

                return 0;
            }

            if (_genericMapping.TryGetValue(interfaceType, out var genericInterfaceId))
            {
                return GetLocalVersion(genericInterfaceId);
            }

            if (GenericGrainInterfaceType.TryParse(interfaceType, out var generic) && generic.IsConstructed)
            {
                var genericId = _genericMapping[interfaceType] = generic.GetGenericGrainType().Value;
                return GetLocalVersion(genericId);
            }

            return 0;
        }
    }
}
