using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.DependencyInjection;

namespace Granville.Rpc.Hosting
{
    /// <summary>
    /// Tracks explicit standalone aliases so startup validation can distinguish them from
    /// conflicting Orleans registrations after all host configuration has completed.
    /// </summary>
    public sealed class RpcStandaloneRegistrationState
    {
        private readonly IServiceCollection _services;
        private readonly HashSet<ServiceDescriptor> _standaloneAliases = new();

        private RpcStandaloneRegistrationState(IServiceCollection services) => _services = services;

        /// <summary>Gets whether an RPC standalone API was selected for this container.</summary>
        public bool IsStandalone { get; private set; }

        /// <summary>Gets or registers the state associated with <paramref name="services"/>.</summary>
        public static RpcStandaloneRegistrationState GetOrAdd(IServiceCollection services)
        {
            ArgumentNullException.ThrowIfNull(services);

            foreach (var descriptor in services)
            {
                if (descriptor.ServiceType == typeof(RpcStandaloneRegistrationState)
                    && descriptor.ImplementationInstance is RpcStandaloneRegistrationState existing)
                {
                    return existing;
                }
            }

            var state = new RpcStandaloneRegistrationState(services);
            services.AddSingleton(state);
            return state;
        }

        /// <summary>Records aliases added by an explicit standalone registration API.</summary>
        public void Enable(IEnumerable<ServiceDescriptor> aliases)
        {
            ArgumentNullException.ThrowIfNull(aliases);
            IsStandalone = true;
            foreach (var alias in aliases)
            {
                _standaloneAliases.Add(alias);
            }
        }

        /// <summary>
        /// Fails when standalone aliases share the final container with a conflicting unkeyed
        /// registration. Descriptor identity avoids relying on Orleans implementation names.
        /// </summary>
        public void ThrowIfAmbiguous(IEnumerable<Type> conflictingServiceTypes, string standaloneApi)
        {
            ArgumentNullException.ThrowIfNull(conflictingServiceTypes);
            ArgumentException.ThrowIfNullOrWhiteSpace(standaloneApi);

            if (!IsStandalone)
            {
                return;
            }

            foreach (var serviceType in conflictingServiceTypes.Distinct())
            {
                var foreignRegistration = _services.FirstOrDefault(descriptor =>
                    descriptor.ServiceType == serviceType
                    && descriptor.ServiceKey is null
                    && !_standaloneAliases.Contains(descriptor));

                if (foreignRegistration is not null)
                {
                    throw new InvalidOperationException(
                        $"Ambiguous RPC/Orleans service registration for '{serviceType.FullName}'. " +
                        $"{standaloneApi} adds unkeyed RPC aliases, but the container also has an " +
                        "unkeyed registration for the same Orleans service. Use the normal keyed RPC " +
                        "registration APIs with GetRequiredRpcService/GetRequiredRpcGrainFactory, or " +
                        "move standalone RPC into a separate service container.");
                }
            }
        }
    }
}
