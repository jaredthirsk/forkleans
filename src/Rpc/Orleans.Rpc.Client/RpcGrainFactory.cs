using System;
using Orleans;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime;

namespace Granville.Rpc
{
    /// <summary>
    /// RPC grain factory: a public-API <see cref="IGrainFactory"/> implementation over
    /// <see cref="GrainReferenceActivator"/> and <see cref="GrainInterfaceTypeToGrainTypeResolver"/>
    /// (mirroring Orleans' internal <c>GrainFactory</c> reference-creation logic, minus system
    /// targets and object references, which RPC does not support).
    /// </summary>
    internal sealed class RpcGrainFactory : IGrainFactory
    {
        private readonly GrainReferenceActivator _referenceActivator;
        private readonly GrainInterfaceTypeResolver _interfaceTypeResolver;
        private readonly GrainInterfaceTypeToGrainTypeResolver _interfaceTypeToGrainTypeResolver;
        private readonly RpcObserverDirectory _observerDirectory;
        private readonly OutsideRpcClient _runtimeClient;

        public RpcGrainFactory(
            GrainReferenceActivator referenceActivator,
            GrainInterfaceTypeResolver interfaceTypeResolver,
            GrainInterfaceTypeToGrainTypeResolver interfaceToTypeResolver,
            RpcObserverDirectory observerDirectory,
            OutsideRpcClient runtimeClient)
        {
            _referenceActivator = referenceActivator ?? throw new ArgumentNullException(nameof(referenceActivator));
            _interfaceTypeResolver = interfaceTypeResolver ?? throw new ArgumentNullException(nameof(interfaceTypeResolver));
            _interfaceTypeToGrainTypeResolver = interfaceToTypeResolver ?? throw new ArgumentNullException(nameof(interfaceToTypeResolver));
            _observerDirectory = observerDirectory ?? throw new ArgumentNullException(nameof(observerDirectory));
            _runtimeClient = runtimeClient ?? throw new ArgumentNullException(nameof(runtimeClient));
        }

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidKey
            => (TGrainInterface)GetGrain(typeof(TGrainInterface), GrainIdKeyExtensions.CreateGuidKey(primaryKey), grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerKey
            => (TGrainInterface)GetGrain(typeof(TGrainInterface), GrainIdKeyExtensions.CreateIntegerKey(primaryKey), grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string grainClassNamePrefix = null) where TGrainInterface : IGrainWithStringKey
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(primaryKey);
            return (TGrainInterface)GetGrain(typeof(TGrainInterface), IdSpan.Create(primaryKey), grainClassNamePrefix);
        }

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidCompoundKey
        {
            ValidateGrainKeyExtension(keyExtension);
            return (TGrainInterface)GetGrain(typeof(TGrainInterface), GrainIdKeyExtensions.CreateGuidKey(primaryKey, keyExtension), grainClassNamePrefix);
        }

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerCompoundKey
        {
            ValidateGrainKeyExtension(keyExtension);
            return (TGrainInterface)GetGrain(typeof(TGrainInterface), GrainIdKeyExtensions.CreateIntegerKey(primaryKey, keyExtension), grainClassNamePrefix);
        }

        /// <inheritdoc />
        public TGrainObserverInterface CreateObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver
            => _observerDirectory.Create<TGrainObserverInterface>(obj);

        /// <inheritdoc />
        public void DeleteObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver
        {
            var observerId = _observerDirectory.Delete<TGrainObserverInterface>(obj);
            _runtimeClient.SendObserverDeregistration(observerId);
        }

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey)
            => (IGrain)GetGrain(grainInterfaceType, GrainIdKeyExtensions.CreateGuidKey(grainPrimaryKey), grainClassNamePrefix: null);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey)
            => (IGrain)GetGrain(grainInterfaceType, GrainIdKeyExtensions.CreateIntegerKey(grainPrimaryKey), grainClassNamePrefix: null);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(grainPrimaryKey);
            return (IGrain)GetGrain(grainInterfaceType, IdSpan.Create(grainPrimaryKey), grainClassNamePrefix: null);
        }

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey, string keyExtension)
            => (IGrain)GetGrain(grainInterfaceType, GrainIdKeyExtensions.CreateGuidKey(grainPrimaryKey, keyExtension), grainClassNamePrefix: null);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey, string keyExtension)
            => (IGrain)GetGrain(grainInterfaceType, GrainIdKeyExtensions.CreateIntegerKey(grainPrimaryKey, keyExtension), grainClassNamePrefix: null);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(GrainId grainId) where TGrainInterface : IAddressable
            => (TGrainInterface)(object)_referenceActivator.CreateReference(grainId, _interfaceTypeResolver.GetGrainInterfaceType(typeof(TGrainInterface)));

        /// <inheritdoc />
        public IAddressable GetGrain(GrainId grainId) => _referenceActivator.CreateReference(grainId, default);

        /// <inheritdoc />
        public IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType)
            => _referenceActivator.CreateReference(grainId, interfaceType);

        /// <inheritdoc />
        public IAddressable GetGrain(Type interfaceType, IdSpan grainKey)
            => GetGrain(interfaceType, grainKey, grainClassNamePrefix: null);

        /// <inheritdoc />
        public IAddressable GetGrain(Type interfaceType, IdSpan grainKey, string? grainClassNamePrefix)
        {
            ArgumentNullException.ThrowIfNull(interfaceType);
            var grainInterfaceType = _interfaceTypeResolver.GetGrainInterfaceType(interfaceType);
            var grainType = string.IsNullOrWhiteSpace(grainClassNamePrefix)
                ? _interfaceTypeToGrainTypeResolver.GetGrainType(grainInterfaceType)
                : _interfaceTypeToGrainTypeResolver.GetGrainType(grainInterfaceType, grainClassNamePrefix);
            return _referenceActivator.CreateReference(GrainId.Create(grainType, grainKey), grainInterfaceType);
        }

        private static void ValidateGrainKeyExtension(string keyExt)
        {
            ArgumentNullException.ThrowIfNull(keyExt);
            if (string.IsNullOrWhiteSpace(keyExt))
            {
                throw new ArgumentException("Key extension is empty or white space.", nameof(keyExt));
            }
        }
    }
}
