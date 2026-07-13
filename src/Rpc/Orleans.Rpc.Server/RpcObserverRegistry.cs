using System;
using System.Collections.Generic;
using Granville.Rpc.Protocol;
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

        var validated = new List<GrainId>();
        foreach (var observerId in observerIds)
        {
            ValidateOwner(observerId, clientId);
            validated.Add(observerId);
        }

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
        ValidateOwner(observerId, clientId);
        lock (_lock)
        {
            RegisterLocked(observerId, connection);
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
}
