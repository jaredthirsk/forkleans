using System;
using System.Collections.Generic;
using System.Linq;
using Granville.Rpc.Configuration;
using Granville.Rpc.Protocol;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Runtime;

namespace Granville.Rpc;

/// <summary>
/// Maps observer ids to their live, handshaken client connection and tracks reverse ownership
/// for deterministic connection teardown.
/// </summary>
internal sealed class RpcObserverRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<GrainId, RpcConnection> _registrations = new();
    private readonly Dictionary<RpcConnection, HashSet<GrainId>> _ownedByConnection = new();
    private readonly int _maxRegistrationsPerConnection;

    public RpcObserverRegistry(IOptions<RpcServerOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _maxRegistrationsPerConnection = options.Value.MaxObserverRegistrationsPerConnection;
        if (_maxRegistrationsPerConnection <= 0)
        {
            throw new OrleansConfigurationException(
                $"{nameof(RpcServerOptions)}.{nameof(RpcServerOptions.MaxObserverRegistrationsPerConnection)} " +
                $"must be greater than 0; got {_maxRegistrationsPerConnection}.");
        }
    }

    internal int Count
    {
        get
        {
            lock (_lock)
            {
                return _registrations.Count;
            }
        }
    }

    public void ReplaceSnapshot(RpcConnection connection, string clientId, IEnumerable<GrainId> observerIds)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(observerIds);

        var validated = new HashSet<GrainId>();
        foreach (var observerId in observerIds)
        {
            ValidateOwner(observerId, clientId);
            validated.Add(observerId);
        }

        ThrowIfOverLimit(validated.Count);

        lock (_lock)
        {
            RemoveConnectionLocked(connection);
            foreach (var observerId in validated)
            {
                RegisterLocked(observerId, connection);
            }
        }
    }

    public void Register(GrainId observerId, RpcConnection connection, string clientId)
    {
        RegisterMany(new[] { observerId }, connection, clientId);
    }

    public void RegisterMany(IEnumerable<GrainId> observerIds, RpcConnection connection, string clientId)
    {
        ArgumentNullException.ThrowIfNull(observerIds);
        ArgumentNullException.ThrowIfNull(connection);

        var validated = observerIds.Distinct().ToArray();
        foreach (var observerId in validated)
        {
            ValidateOwner(observerId, clientId);
        }

        lock (_lock)
        {
            _ownedByConnection.TryGetValue(connection, out var owned);
            var additional = validated.Count(observerId => owned is null || !owned.Contains(observerId));
            ThrowIfOverLimit((owned?.Count ?? 0) + additional);

            foreach (var observerId in validated)
            {
                RegisterLocked(observerId, connection);
            }
        }
    }

    public bool TryGetConnection(GrainId observerId, out RpcConnection? connection)
    {
        lock (_lock)
        {
            return _registrations.TryGetValue(observerId, out connection);
        }
    }

    public bool Remove(GrainId observerId, RpcConnection connection)
    {
        lock (_lock)
        {
            if (!_registrations.TryGetValue(observerId, out var owner) || !ReferenceEquals(owner, connection))
            {
                return false;
            }

            _registrations.Remove(observerId);
            if (_ownedByConnection.TryGetValue(connection, out var owned))
            {
                owned.Remove(observerId);
                if (owned.Count == 0)
                {
                    _ownedByConnection.Remove(connection);
                }
            }

            return true;
        }
    }

    public void RemoveConnection(RpcConnection connection)
    {
        lock (_lock)
        {
            RemoveConnectionLocked(connection);
        }
    }

    internal bool IsRegistered(GrainId observerId)
    {
        lock (_lock)
        {
            return _registrations.ContainsKey(observerId);
        }
    }

    private void RegisterLocked(GrainId observerId, RpcConnection connection)
    {
        if (_registrations.TryGetValue(observerId, out var previousOwner)
            && !ReferenceEquals(previousOwner, connection)
            && _ownedByConnection.TryGetValue(previousOwner, out var previousOwned))
        {
            previousOwned.Remove(observerId);
            if (previousOwned.Count == 0)
            {
                _ownedByConnection.Remove(previousOwner);
            }
        }

        _registrations[observerId] = connection;
        if (!_ownedByConnection.TryGetValue(connection, out var owned))
        {
            owned = new HashSet<GrainId>();
            _ownedByConnection.Add(connection, owned);
        }

        owned.Add(observerId);
    }

    private void RemoveConnectionLocked(RpcConnection connection)
    {
        if (!_ownedByConnection.Remove(connection, out var owned))
        {
            return;
        }

        foreach (var observerId in owned)
        {
            if (_registrations.TryGetValue(observerId, out var owner) && ReferenceEquals(owner, connection))
            {
                _registrations.Remove(observerId);
            }
        }
    }

    private static void ValidateOwner(GrainId observerId, string clientId)
    {
        if (!RpcObserverId.IsOwnedBy(observerId, clientId))
        {
            throw new InvalidOperationException(
                $"Observer id {observerId} is malformed or is not owned by handshaken client '{clientId}'.");
        }
    }

    private void ThrowIfOverLimit(int count)
    {
        if (count > _maxRegistrationsPerConnection)
        {
            throw new InvalidOperationException(
                $"Observer registration limit of {_maxRegistrationsPerConnection} per connection was exceeded.");
        }
    }
}
