using Orleans;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;

namespace Granville.Rpc.Hosting
{
    /// <summary>Validates standalone aliases after the final service collection is composed.</summary>
    internal sealed class RpcServerServiceRegistrationValidator
    {
        private readonly RpcStandaloneRegistrationState _standaloneState;

        public RpcServerServiceRegistrationValidator(RpcStandaloneRegistrationState standaloneState)
            => _standaloneState = standaloneState;

        public void Validate() => _standaloneState.ThrowIfAmbiguous(
            new[]
            {
                typeof(IGrainRuntime),
                typeof(IGrainFactory),
                typeof(GrainReferenceActivator),
                typeof(GrainClassMap),
                typeof(GrainPropertiesResolver),
                typeof(IClusterManifestProvider),
                typeof(ILocalSiloDetails),
            },
            "UseOrleansRpcStandalone()");
    }
}
