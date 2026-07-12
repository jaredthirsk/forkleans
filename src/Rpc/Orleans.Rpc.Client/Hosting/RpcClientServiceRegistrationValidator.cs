using System;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Configuration.Internal;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;

namespace Granville.Rpc.Hosting
{
    /// <summary>Validates standalone aliases after the final service collection is composed.</summary>
    internal sealed class RpcClientServiceRegistrationValidator : IConfigurationValidator
    {
        private readonly RpcStandaloneRegistrationState _standaloneState;

        public RpcClientServiceRegistrationValidator(RpcStandaloneRegistrationState standaloneState)
            => _standaloneState = standaloneState;

        public void ValidateConfiguration() => _standaloneState.ThrowIfAmbiguous(
            new[]
            {
                typeof(IClusterClient),
                typeof(IClusterClientLifecycle),
                typeof(ILocalClientDetails),
                typeof(IGrainFactory),
                typeof(GrainReferenceActivator),
                typeof(GrainPropertiesResolver),
                typeof(IClusterManifestProvider),
            },
            "UseOrleansRpcClientStandalone()");
    }
}
