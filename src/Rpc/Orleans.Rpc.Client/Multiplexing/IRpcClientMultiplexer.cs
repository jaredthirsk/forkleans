using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Orleans;
using Orleans.Runtime;

namespace Granville.Rpc.Multiplexing
{
    /// <summary>
    /// Manages multiple RPC client connections and routes grain requests to appropriate servers.
    /// </summary>
    public interface IRpcClientMultiplexer : IDisposable, IAsyncDisposable
    {
        // Server management
        /// <summary>
        /// Registers a new server with the multiplexer.
        /// </summary>
        Task<bool> RegisterServerAsync(IServerDescriptor server);

        /// <summary>
        /// Unregisters a server from the multiplexer.
        /// </summary>
        Task<bool> UnregisterServerAsync(string serverId);

        /// <summary>
        /// Gets all registered servers.
        /// </summary>
        IReadOnlyDictionary<string, IServerDescriptor> GetRegisteredServers();
        
        // Grain operations - matches RpcClient interface
        /// <summary>
        /// Gets a grain reference with a GUID key.
        /// </summary>
        TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithGuidKey;

        /// <summary>
        /// Gets a grain reference with an integer key.
        /// </summary>
        TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithIntegerKey;

        /// <summary>
        /// Gets a grain reference with a string key.
        /// </summary>
        TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithStringKey;

        /// <summary>
        /// Gets a grain reference with a GUID compound key.
        /// </summary>
        TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithGuidCompoundKey;

        /// <summary>
        /// Gets a grain reference with an integer compound key.
        /// </summary>
        TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null) 
            where TGrainInterface : IGrainWithIntegerCompoundKey;

        /// <summary>
        /// Gets a grain reference by GrainId.
        /// </summary>
        /// <remarks>
        /// Never blocks a thread on network I/O: it requires the target server to already be
        /// connected (see <see cref="RegisterServerAsync"/> with eager connect, or
        /// <c>EnsureConnectedAsync</c>) and requires the configured routing strategy to resolve
        /// synchronously. If either of those doesn't hold, use
        /// <see cref="GetGrainAsync{TGrainInterface}(GrainId)"/> instead.
        /// </remarks>
        TGrainInterface GetGrain<TGrainInterface>(GrainId grainId)
            where TGrainInterface : IAddressable;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(GrainId)"/> that awaits both
        /// server selection and connection establishment instead of requiring them to already be
        /// resolved/connected.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(GrainId grainId)
            where TGrainInterface : IAddressable;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(string, string)"/>.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithStringKey;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(Guid, string)"/>.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidKey;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(long, string)"/>.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerKey;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(Guid, string, string)"/>.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithGuidCompoundKey;

        /// <summary>
        /// Async equivalent of <see cref="GetGrain{TGrainInterface}(long, string, string)"/>.
        /// </summary>
        Task<TGrainInterface> GetGrainAsync<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null)
            where TGrainInterface : IGrainWithIntegerCompoundKey;

        /// <summary>
        /// Gets an untyped grain reference.
        /// </summary>
        IAddressable GetGrain(GrainId grainId);

        /// <summary>
        /// Async equivalent of <see cref="GetGrain(GrainId)"/>.
        /// </summary>
        Task<IAddressable> GetGrainAsync(GrainId grainId);

        /// <summary>
        /// Gets an untyped grain reference with interface type.
        /// </summary>
        IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType);

        /// <summary>
        /// Async equivalent of <see cref="GetGrain(GrainId, GrainInterfaceType)"/>.
        /// </summary>
        Task<IAddressable> GetGrainAsync(GrainId grainId, GrainInterfaceType interfaceType);

        /// <summary>
        /// Gets a grain reference by type and GUID key.
        /// </summary>
        IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey);

        /// <summary>
        /// Async equivalent of <see cref="GetGrain(Type, Guid)"/>.
        /// </summary>
        Task<IGrain> GetGrainAsync(Type grainInterfaceType, Guid grainPrimaryKey);

        /// <summary>
        /// Gets a grain reference by type and integer key.
        /// </summary>
        IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey);

        /// <summary>
        /// Async equivalent of <see cref="GetGrain(Type, long)"/>.
        /// </summary>
        Task<IGrain> GetGrainAsync(Type grainInterfaceType, long grainPrimaryKey);

        /// <summary>
        /// Gets a grain reference by type and string key.
        /// </summary>
        IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey);

        /// <summary>
        /// Async equivalent of <see cref="GetGrain(Type, string)"/>.
        /// </summary>
        Task<IGrain> GetGrainAsync(Type grainInterfaceType, string grainPrimaryKey);

        // Context management
        /// <summary>
        /// Sets the routing context for grain requests.
        /// </summary>
        void SetRoutingContext(IRoutingContext context);

        /// <summary>
        /// Gets the current routing context.
        /// </summary>
        IRoutingContext GetRoutingContext();
        
        // Health monitoring
        /// <summary>
        /// Gets the health status of all registered servers.
        /// </summary>
        Task<Dictionary<string, ServerHealthStatus>> GetServerHealthAsync();

        /// <summary>
        /// Event raised when a server's health status changes.
        /// </summary>
        event EventHandler<ServerHealthChangedEventArgs> ServerHealthChanged;
    }

    /// <summary>
    /// Event arguments for server health status changes.
    /// </summary>
    public class ServerHealthChangedEventArgs : EventArgs
    {
        /// <summary>
        /// The server whose health changed.
        /// </summary>
        public string ServerId { get; set; }

        /// <summary>
        /// The previous health status.
        /// </summary>
        public ServerHealthStatus OldStatus { get; set; }

        /// <summary>
        /// The new health status.
        /// </summary>
        public ServerHealthStatus NewStatus { get; set; }

        /// <summary>
        /// Timestamp of the health change.
        /// </summary>
        public DateTime Timestamp { get; set; } = DateTime.UtcNow;
    }
}