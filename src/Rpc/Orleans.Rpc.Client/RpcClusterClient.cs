using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;

namespace Granville.Rpc
{
    /// <summary>
    /// Client for communicating with RPC servers.
    /// This is a thin wrapper following Orleans' pattern of separating public API from implementation.
    /// Implements the public <see cref="IClusterClient"/> contract; RPC has no system targets or
    /// internal cluster surface.
    /// </summary>
    internal class RpcClusterClient : IRpcClient, IHostedService
    {
        private readonly OutsideRpcClient _runtimeClient;
        private readonly ILogger<RpcClusterClient> _logger;
        private readonly IClusterClientLifecycle _clusterClientLifecycle;

        /// <summary>
        /// Initializes a new instance of the <see cref="RpcClusterClient"/> class.
        /// </summary>
        public RpcClusterClient(
            IServiceProvider serviceProvider,
            OutsideRpcClient runtimeClient,
            ILoggerFactory loggerFactory,
            IClusterClientLifecycle clusterClientLifecycle)
        {
            ServiceProvider = serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider));
            _runtimeClient = runtimeClient ?? throw new ArgumentNullException(nameof(runtimeClient));
            _logger = loggerFactory?.CreateLogger<RpcClusterClient>() ?? throw new ArgumentNullException(nameof(loggerFactory));
            _clusterClientLifecycle = clusterClientLifecycle ?? throw new ArgumentNullException(nameof(clusterClientLifecycle));

            ValidateSystemConfiguration(serviceProvider);

            // Register all lifecycle participants
            var lifecycleParticipants = ServiceProvider.GetServices<ILifecycleParticipant<IClusterClientLifecycle>>();
            foreach (var participant in lifecycleParticipants)
            {
                participant?.Participate(_clusterClientLifecycle);
            }
        }

        /// <inheritdoc />
        public IServiceProvider ServiceProvider { get; }

        /// <inheritdoc />
        public bool IsInitialized => _runtimeClient.IsInitialized;

        /// <inheritdoc />
        public event EventHandler<RpcConnectionStateChangedEventArgs> ConnectionStateChanged
        {
            add => _runtimeClient.ConnectionStateChanged += value;
            remove => _runtimeClient.ConnectionStateChanged -= value;
        }

        /// <inheritdoc />
        public RpcConnectionState GetConnectionState(string serverId)
            => _runtimeClient.GetConnectionState(serverId);

        /// <inheritdoc />
        public System.Collections.Generic.IReadOnlyDictionary<string, RpcConnectionState> GetConnectionStates()
            => _runtimeClient.GetConnectionStates();

        /// <inheritdoc />
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            _logger.LogInformation("Starting RPC client");

            await _runtimeClient.StartAsync(cancellationToken).ConfigureAwait(false);

            if (_clusterClientLifecycle is ILifecycleSubject lifecycleSubject)
            {
                await lifecycleSubject.OnStart(cancellationToken).ConfigureAwait(false);
            }

            _logger.LogInformation("RPC client started successfully");
        }

        /// <inheritdoc />
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            try
            {
                _logger.LogInformation("RPC client shutting down");

                if (_clusterClientLifecycle is ILifecycleSubject lifecycleSubject)
                {
                    await lifecycleSubject.OnStop(cancellationToken).ConfigureAwait(false);
                }

                await _runtimeClient.StopAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _logger.LogInformation("RPC client shutdown completed");
            }
        }

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidKey
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerKey
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithStringKey
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(primaryKey, grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidCompoundKey
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerCompoundKey
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(primaryKey, keyExtension, grainClassNamePrefix);

        /// <inheritdoc />
        public TGrainInterface GetGrain<TGrainInterface>(GrainId grainId)
            where TGrainInterface : IAddressable
            => _runtimeClient.GrainFactory.GetGrain<TGrainInterface>(grainId);

        /// <inheritdoc />
        public IAddressable GetGrain(GrainId grainId)
            => _runtimeClient.GrainFactory.GetGrain(grainId);

        /// <inheritdoc />
        public IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType)
            => _runtimeClient.GrainFactory.GetGrain(grainId, interfaceType);

        /// <inheritdoc />
        public IAddressable GetGrain(Type grainInterfaceType, IdSpan grainKey)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainKey);

        /// <inheritdoc />
        public IAddressable GetGrain(Type grainInterfaceType, IdSpan grainKey, string? grainClassNamePrefix)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainKey, grainClassNamePrefix);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainPrimaryKey);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainPrimaryKey);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainPrimaryKey);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey, string keyExtension)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainPrimaryKey, keyExtension);

        /// <inheritdoc />
        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey, string keyExtension)
            => _runtimeClient.GrainFactory.GetGrain(grainInterfaceType, grainPrimaryKey, keyExtension);

        /// <inheritdoc />
        public TGrainObserverInterface CreateObjectReference<TGrainObserverInterface>(IGrainObserver obj)
            where TGrainObserverInterface : IGrainObserver
        {
            throw new NotSupportedException("Grain observers are not supported in RPC mode");
        }

        /// <inheritdoc />
        public void DeleteObjectReference<TGrainObserverInterface>(IGrainObserver obj)
            where TGrainObserverInterface : IGrainObserver
        {
            throw new NotSupportedException("Grain observers are not supported in RPC mode");
        }

        /// <inheritdoc />
        public async Task WaitForManifestAsync(TimeSpan timeout = default)
        {
            await _runtimeClient.WaitForManifestAsync(timeout).ConfigureAwait(false);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            _runtimeClient?.Dispose();
        }

        private static void ValidateSystemConfiguration(IServiceProvider serviceProvider)
        {
            var validators = serviceProvider.GetServices<IConfigurationValidator>();
            foreach (var validator in validators)
            {
                validator.ValidateConfiguration();
            }
        }
    }
}
