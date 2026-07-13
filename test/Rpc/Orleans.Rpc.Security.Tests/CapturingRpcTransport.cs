// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using Granville.Rpc;
using Granville.Rpc.Transport;

namespace Orleans.Rpc.Security.Tests;

/// <summary>
/// Identifies the direction in which a frame crossed the in-memory network.
/// </summary>
internal enum CapturedFrameDirection
{
    ClientToServer,
    ServerToClient,
}

/// <summary>
/// Identifies how a frame entered the in-memory network.
/// </summary>
internal enum CapturedFrameOrigin
{
    Send,
    Injected,
    Replayed,
}

/// <summary>
/// Describes the action taken for a captured frame.
/// </summary>
internal enum CapturedFrameDisposition
{
    Pending,
    Delivered,
    Held,
    Dropped,
}

/// <summary>
/// An immutable, owned snapshot of a frame observed by <see cref="CapturingRpcTransportNetwork"/>.
/// </summary>
/// <remarks>
/// The payload is copied when the frame enters the network and copied again for each delivery.
/// Tests can therefore retain a frame indefinitely without retaining or racing a transport-owned
/// pooled buffer.
/// </remarks>
internal sealed class CapturedRpcFrame
{
    private readonly byte[] _data;

    internal CapturedRpcFrame(
        long sequence,
        CapturedFrameDirection direction,
        CapturedFrameOrigin origin,
        IPEndPoint sourceEndpoint,
        IPEndPoint destinationEndpoint,
        string serverConnectionId,
        RpcDeliveryMode deliveryMode,
        ReadOnlySpan<byte> data)
    {
        Sequence = sequence;
        Direction = direction;
        Origin = origin;
        SourceEndpoint = CapturingRpcTransportNetwork.CopyEndpoint(sourceEndpoint);
        DestinationEndpoint = CapturingRpcTransportNetwork.CopyEndpoint(destinationEndpoint);
        ServerConnectionId = serverConnectionId;
        DeliveryMode = deliveryMode;
        _data = data.ToArray();
    }

    public long Sequence { get; }

    public CapturedFrameDirection Direction { get; }

    public CapturedFrameOrigin Origin { get; }

    public IPEndPoint SourceEndpoint { get; }

    public IPEndPoint DestinationEndpoint { get; }

    /// <summary>
    /// Gets the stable connection id used on server-side events and sends.
    /// Client-side data events deliberately carry an empty connection id.
    /// </summary>
    public string ServerConnectionId { get; }

    public RpcDeliveryMode DeliveryMode { get; }

    public ReadOnlyMemory<byte> Data => _data;

    public CapturedFrameDisposition Disposition { get; internal set; }

    public byte[] CopyData() => _data.ToArray();

    internal byte[] CopyDataForDelivery() => _data.ToArray();
}

/// <summary>
/// Deterministic, owned-copy in-memory network for transport security tests.
/// </summary>
/// <remarks>
/// One server transport can host multiple client transports. Every client has a stable server-side
/// connection id, while client-side <see cref="RpcDataReceivedEventArgs.ConnectionId"/> values are
/// empty to exercise the production endpoint-keyed client path. Frame delivery is synchronous and
/// serialized, preserving capture and delivery order without requiring timing sleeps in tests.
/// </remarks>
internal sealed class CapturingRpcTransportNetwork : IDisposable
{
    private readonly object _sync = new();
    private readonly Dictionary<string, ConnectionRoute> _activeByConnectionId = new(StringComparer.Ordinal);
    private readonly Dictionary<IPEndPoint, ConnectionRoute> _activeByClientEndpoint = new();
    private readonly Dictionary<string, IPEndPoint> _knownClientEndpoints = new(StringComparer.Ordinal);
    private readonly List<CapturedRpcFrame> _capturedFrames = [];
    private readonly List<CapturedRpcFrame> _heldFrames = [];
    private readonly List<OneShotRule> _oneShotRules = [];
    private long _nextFrameSequence;
    private bool _disposed;

    public CapturingRpcTransportNetwork(IPEndPoint serverEndpoint)
    {
        ArgumentNullException.ThrowIfNull(serverEndpoint);
        ServerEndpoint = CopyEndpoint(serverEndpoint);
        Server = new CapturingRpcTransport(this, TransportRole.Server, ServerEndpoint, connectionId: null);
    }

    public IPEndPoint ServerEndpoint { get; }

    public CapturingRpcTransport Server { get; }

    /// <summary>
    /// When false, frames which are not matched by an explicit drop rule are held.
    /// </summary>
    public bool AutoDeliver { get; set; } = true;

    /// <summary>
    /// Optional persistent policy evaluated after one-shot rules and before <see cref="AutoDeliver"/>.
    /// </summary>
    public Func<CapturedRpcFrame, CapturedFrameDisposition>? FramePolicy { get; set; }

    public event Action<CapturedRpcFrame>? FrameCaptured;

    public IReadOnlyList<CapturedRpcFrame> CapturedFrames
    {
        get
        {
            lock (_sync)
            {
                return _capturedFrames.ToArray();
            }
        }
    }

    public IReadOnlyList<CapturedRpcFrame> HeldFrames
    {
        get
        {
            lock (_sync)
            {
                return _heldFrames.OrderBy(frame => frame.Sequence).ToArray();
            }
        }
    }

    /// <summary>
    /// Creates a client transport. The route becomes active when the client calls ConnectAsync.
    /// </summary>
    public CapturingRpcTransport CreateClient(IPEndPoint clientEndpoint, string serverConnectionId)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(clientEndpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(serverConnectionId);

        return new CapturingRpcTransport(
            this,
            TransportRole.Client,
            CopyEndpoint(clientEndpoint),
            serverConnectionId);
    }

    /// <summary>
    /// Holds the next frame matching <paramref name="predicate"/>, or simply the next frame when
    /// no predicate is supplied.
    /// </summary>
    public void HoldNext(Func<CapturedRpcFrame, bool>? predicate = null) =>
        AddOneShotRule(CapturedFrameDisposition.Held, predicate);

    /// <summary>
    /// Drops the next frame matching <paramref name="predicate"/>, or simply the next frame when
    /// no predicate is supplied.
    /// </summary>
    public void DropNext(Func<CapturedRpcFrame, bool>? predicate = null) =>
        AddOneShotRule(CapturedFrameDisposition.Dropped, predicate);

    public void ClearCapturedFrames()
    {
        lock (_sync)
        {
            _capturedFrames.Clear();
        }
    }

    /// <summary>
    /// Releases a previously held frame. A frame can be released only once; use <see cref="Replay"/>
    /// to deliver an already delivered frame again.
    /// </summary>
    public void Release(CapturedRpcFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_heldFrames.Remove(frame))
            {
                throw new InvalidOperationException("The frame is not currently held by this network.");
            }

            frame.Disposition = CapturedFrameDisposition.Pending;
            DeliverUnderLock(frame);
        }
    }

    /// <summary>
    /// Releases the oldest held frame matching <paramref name="predicate"/>.
    /// </summary>
    public CapturedRpcFrame ReleaseNext(Func<CapturedRpcFrame, bool>? predicate = null)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            var frame = _heldFrames
                .Where(candidate => predicate is null || predicate(candidate))
                .MinBy(candidate => candidate.Sequence)
                ?? throw new InvalidOperationException("No matching held frame was found.");

            _heldFrames.Remove(frame);
            frame.Disposition = CapturedFrameDisposition.Pending;
            DeliverUnderLock(frame);
            return frame;
        }
    }

    /// <summary>
    /// Releases the frames which were held when this method was called, in capture order.
    /// Frames produced by those deliveries are not included in the same release operation.
    /// </summary>
    public void ReleaseAllHeld()
    {
        CapturedRpcFrame[] frames;
        lock (_sync)
        {
            ThrowIfDisposed();
            frames = _heldFrames.OrderBy(frame => frame.Sequence).ToArray();
            _heldFrames.Clear();
        }

        foreach (var frame in frames)
        {
            lock (_sync)
            {
                frame.Disposition = CapturedFrameDisposition.Pending;
                DeliverUnderLock(frame);
            }
        }
    }

    public void DropHeld(CapturedRpcFrame frame)
    {
        ArgumentNullException.ThrowIfNull(frame);

        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_heldFrames.Remove(frame))
            {
                throw new InvalidOperationException("The frame is not currently held by this network.");
            }

            frame.Disposition = CapturedFrameDisposition.Dropped;
        }
    }

    /// <summary>
    /// Replays a captured frame with its original bytes and routing metadata.
    /// Replay bypasses hold/drop policies by default so an attack test can deterministically inject
    /// the duplicate even while normal traffic is being held.
    /// </summary>
    public CapturedRpcFrame Replay(CapturedRpcFrame frame, bool bypassPolicy = true) =>
        Replay(frame, frame.Data, bypassPolicy);

    /// <summary>
    /// Replays a captured frame after replacing its bytes, for mutation/tampering tests.
    /// </summary>
    public CapturedRpcFrame Replay(
        CapturedRpcFrame frame,
        ReadOnlyMemory<byte> replacementData,
        bool bypassPolicy = true)
    {
        ArgumentNullException.ThrowIfNull(frame);
        return CaptureAndDispatch(
            frame.Direction,
            CapturedFrameOrigin.Replayed,
            frame.SourceEndpoint,
            frame.DestinationEndpoint,
            frame.ServerConnectionId,
            frame.DeliveryMode,
            replacementData,
            bypassPolicy);
    }

    /// <summary>
    /// Injects attacker-controlled bytes into the server receive path for an active connection.
    /// </summary>
    public CapturedRpcFrame InjectToServer(
        string serverConnectionId,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode = RpcDeliveryMode.Unreliable,
        bool bypassPolicy = true)
    {
        var route = GetActiveRoute(serverConnectionId);
        return CaptureAndDispatch(
            CapturedFrameDirection.ClientToServer,
            CapturedFrameOrigin.Injected,
            route.ClientEndpoint,
            ServerEndpoint,
            route.ConnectionId,
            deliveryMode,
            data,
            bypassPolicy);
    }

    /// <summary>
    /// Injects attacker-controlled bytes into the client receive path for an active connection.
    /// </summary>
    public CapturedRpcFrame InjectToClient(
        string serverConnectionId,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode = RpcDeliveryMode.Unreliable,
        bool bypassPolicy = true)
    {
        var route = GetActiveRoute(serverConnectionId);
        return CaptureAndDispatch(
            CapturedFrameDirection.ServerToClient,
            CapturedFrameOrigin.Injected,
            ServerEndpoint,
            route.ClientEndpoint,
            route.ConnectionId,
            deliveryMode,
            data,
            bypassPolicy);
    }

    /// <summary>
    /// Closes an active physical connection and raises close events on both endpoints.
    /// </summary>
    public void CloseConnection(string serverConnectionId)
    {
        ConnectionRoute route;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_activeByConnectionId.Remove(serverConnectionId, out route!))
            {
                throw new InvalidOperationException($"Connection '{serverConnectionId}' is not active.");
            }

            _activeByClientEndpoint.Remove(route.ClientEndpoint);
            route.Client.MarkDisconnected();
        }

        Server.RaiseConnectionClosed(route.ClientEndpoint, route.ConnectionId);
        route.Client.RaiseConnectionClosed(ServerEndpoint, connectionId: string.Empty);
    }

    /// <summary>
    /// Raises a stale or synthetic server-side close without changing the network's active route.
    /// This is useful for endpoint-replacement cleanup tests.
    /// </summary>
    public void RaiseServerConnectionClosed(string serverConnectionId)
    {
        IPEndPoint clientEndpoint;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!_knownClientEndpoints.TryGetValue(serverConnectionId, out clientEndpoint!))
            {
                throw new InvalidOperationException($"Connection '{serverConnectionId}' is unknown.");
            }

            clientEndpoint = CopyEndpoint(clientEndpoint);
        }

        Server.RaiseConnectionClosed(clientEndpoint, serverConnectionId);
    }

    public void Dispose()
    {
        ConnectionRoute[] routes;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            routes = _activeByConnectionId.Values.ToArray();
            _activeByConnectionId.Clear();
            _activeByClientEndpoint.Clear();
            _heldFrames.Clear();
            _oneShotRules.Clear();
            FramePolicy = null;
        }

        foreach (var route in routes)
        {
            route.Client.MarkDisconnected();
        }
    }

    internal static IPEndPoint CopyEndpoint(IPEndPoint endpoint) => new(endpoint.Address, endpoint.Port);

    internal void StartServer(CapturingRpcTransport transport, IPEndPoint endpoint)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!ReferenceEquals(transport, Server))
            {
                throw new InvalidOperationException("Only the server transport can listen.");
            }

            if (!ServerEndpoint.Equals(endpoint))
            {
                throw new InvalidOperationException(
                    $"The server endpoint is {ServerEndpoint}, not {endpoint}.");
            }
        }
    }

    internal void ConnectClient(CapturingRpcTransport client, IPEndPoint remoteEndpoint)
    {
        ConnectionRoute route;
        lock (_sync)
        {
            ThrowIfDisposed();
            if (!ServerEndpoint.Equals(remoteEndpoint))
            {
                throw new InvalidOperationException(
                    $"The in-memory server endpoint is {ServerEndpoint}, not {remoteEndpoint}.");
            }

            var connectionId = client.ServerConnectionId
                ?? throw new InvalidOperationException("The client has no server connection id.");
            if (_activeByConnectionId.ContainsKey(connectionId))
            {
                throw new InvalidOperationException($"Connection id '{connectionId}' is already active.");
            }

            if (_activeByClientEndpoint.ContainsKey(client.LocalEndpoint))
            {
                throw new InvalidOperationException(
                    $"Client endpoint '{client.LocalEndpoint}' already has an active connection.");
            }

            route = new ConnectionRoute(connectionId, CopyEndpoint(client.LocalEndpoint), client);
            _activeByConnectionId.Add(connectionId, route);
            _activeByClientEndpoint.Add(route.ClientEndpoint, route);
            _knownClientEndpoints[connectionId] = CopyEndpoint(route.ClientEndpoint);
            client.MarkConnected();
        }

        // Preserve the physical transport event order used by the UDP implementations: the server
        // observes the peer before ConnectAsync returns to the client.
        Server.RaiseConnectionEstablished(route.ClientEndpoint, route.ConnectionId);
        client.RaiseConnectionEstablished(ServerEndpoint, connectionId: string.Empty);
    }

    internal Task SendAsync(
        CapturingRpcTransport sender,
        IPEndPoint destinationEndpoint,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (sender.Role == TransportRole.Client)
        {
            if (!ServerEndpoint.Equals(destinationEndpoint))
            {
                throw new InvalidOperationException($"Unknown server endpoint '{destinationEndpoint}'.");
            }

            var route = GetActiveRoute(sender);
            CaptureAndDispatch(
                CapturedFrameDirection.ClientToServer,
                CapturedFrameOrigin.Send,
                route.ClientEndpoint,
                ServerEndpoint,
                route.ConnectionId,
                deliveryMode,
                data,
                bypassPolicy: false);
        }
        else
        {
            var route = GetActiveRoute(destinationEndpoint);
            CaptureAndDispatch(
                CapturedFrameDirection.ServerToClient,
                CapturedFrameOrigin.Send,
                ServerEndpoint,
                route.ClientEndpoint,
                route.ConnectionId,
                deliveryMode,
                data,
                bypassPolicy: false);
        }

        return Task.CompletedTask;
    }

    internal Task SendToConnectionAsync(
        CapturingRpcTransport sender,
        string connectionId,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfDisposed();

        if (sender.Role == TransportRole.Server)
        {
            var route = GetActiveRoute(connectionId);
            CaptureAndDispatch(
                CapturedFrameDirection.ServerToClient,
                CapturedFrameOrigin.Send,
                ServerEndpoint,
                route.ClientEndpoint,
                route.ConnectionId,
                deliveryMode,
                data,
                bypassPolicy: false);
        }
        else
        {
            var route = GetActiveRoute(sender);
            if (!StringComparer.Ordinal.Equals(route.ConnectionId, connectionId))
            {
                throw new InvalidOperationException(
                    $"Client connection '{route.ConnectionId}' cannot send as '{connectionId}'.");
            }

            CaptureAndDispatch(
                CapturedFrameDirection.ClientToServer,
                CapturedFrameOrigin.Send,
                route.ClientEndpoint,
                ServerEndpoint,
                route.ConnectionId,
                deliveryMode,
                data,
                bypassPolicy: false);
        }

        return Task.CompletedTask;
    }

    internal Task StopAsync(CapturingRpcTransport transport)
    {
        if (transport.Role == TransportRole.Server)
        {
            string[] connectionIds;
            lock (_sync)
            {
                connectionIds = _activeByConnectionId.Keys.ToArray();
            }

            foreach (var connectionId in connectionIds)
            {
                CloseConnection(connectionId);
            }
        }
        else if (transport.IsConnected && transport.ServerConnectionId is { } connectionId)
        {
            CloseConnection(connectionId);
        }

        return Task.CompletedTask;
    }

    private void AddOneShotRule(
        CapturedFrameDisposition disposition,
        Func<CapturedRpcFrame, bool>? predicate)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            _oneShotRules.Add(new OneShotRule(disposition, predicate ?? (_ => true)));
        }
    }

    private CapturedRpcFrame CaptureAndDispatch(
        CapturedFrameDirection direction,
        CapturedFrameOrigin origin,
        IPEndPoint sourceEndpoint,
        IPEndPoint destinationEndpoint,
        string serverConnectionId,
        RpcDeliveryMode deliveryMode,
        ReadOnlyMemory<byte> data,
        bool bypassPolicy)
    {
        // Copy before taking any action or invoking any event. The caller may be lending a pooled
        // transport buffer which becomes invalid as soon as its SendAsync task completes.
        var ownedData = data.ToArray();

        lock (_sync)
        {
            ThrowIfDisposed();
            var frame = new CapturedRpcFrame(
                ++_nextFrameSequence,
                direction,
                origin,
                sourceEndpoint,
                destinationEndpoint,
                serverConnectionId,
                deliveryMode,
                ownedData);
            _capturedFrames.Add(frame);

            var disposition = bypassPolicy
                ? CapturedFrameDisposition.Delivered
                : SelectDispositionUnderLock(frame);
            frame.Disposition = disposition;
            FrameCaptured?.Invoke(frame);

            switch (disposition)
            {
                case CapturedFrameDisposition.Delivered:
                    DeliverUnderLock(frame);
                    break;
                case CapturedFrameDisposition.Held:
                    _heldFrames.Add(frame);
                    break;
                case CapturedFrameDisposition.Dropped:
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported frame disposition '{disposition}'.");
            }

            return frame;
        }
    }

    private CapturedFrameDisposition SelectDispositionUnderLock(CapturedRpcFrame frame)
    {
        for (var i = 0; i < _oneShotRules.Count; i++)
        {
            var rule = _oneShotRules[i];
            if (!rule.Predicate(frame))
            {
                continue;
            }

            _oneShotRules.RemoveAt(i);
            return rule.Disposition;
        }

        if (FramePolicy is { } policy)
        {
            var result = policy(frame);
            if (result == CapturedFrameDisposition.Pending)
            {
                throw new InvalidOperationException("A frame policy cannot return Pending.");
            }

            return result;
        }

        return AutoDeliver ? CapturedFrameDisposition.Delivered : CapturedFrameDisposition.Held;
    }

    private void DeliverUnderLock(CapturedRpcFrame frame)
    {
        if (!_activeByConnectionId.TryGetValue(frame.ServerConnectionId, out var route))
        {
            throw new InvalidOperationException(
                $"Cannot deliver frame {frame.Sequence}: connection '{frame.ServerConnectionId}' is not active.");
        }

        // A delivery never shares its byte[] with either the sender or the retained capture. This
        // also lets the same capture be replayed repeatedly without one handler mutating another.
        var deliveryData = frame.CopyDataForDelivery();
        if (frame.Direction == CapturedFrameDirection.ClientToServer)
        {
            Server.RaiseDataReceived(route.ClientEndpoint, deliveryData, route.ConnectionId);
        }
        else
        {
            route.Client.RaiseDataReceived(ServerEndpoint, deliveryData, connectionId: string.Empty);
        }

        frame.Disposition = CapturedFrameDisposition.Delivered;
    }

    private ConnectionRoute GetActiveRoute(string connectionId)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _activeByConnectionId.TryGetValue(connectionId, out var route)
                ? route
                : throw new InvalidOperationException($"Connection '{connectionId}' is not active.");
        }
    }

    private ConnectionRoute GetActiveRoute(IPEndPoint clientEndpoint)
    {
        lock (_sync)
        {
            ThrowIfDisposed();
            return _activeByClientEndpoint.TryGetValue(clientEndpoint, out var route)
                ? route
                : throw new InvalidOperationException($"Client endpoint '{clientEndpoint}' is not active.");
        }
    }

    private ConnectionRoute GetActiveRoute(CapturingRpcTransport client)
    {
        var connectionId = client.ServerConnectionId
            ?? throw new InvalidOperationException("The client has no server connection id.");
        var route = GetActiveRoute(connectionId);
        if (!ReferenceEquals(route.Client, client))
        {
            throw new InvalidOperationException(
                $"Connection '{connectionId}' belongs to a different client transport.");
        }

        return route;
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);

    private sealed record ConnectionRoute(
        string ConnectionId,
        IPEndPoint ClientEndpoint,
        CapturingRpcTransport Client);

    private sealed record OneShotRule(
        CapturedFrameDisposition Disposition,
        Func<CapturedRpcFrame, bool> Predicate);
}

/// <summary>
/// One endpoint of a <see cref="CapturingRpcTransportNetwork"/>.
/// </summary>
internal sealed class CapturingRpcTransport : IRpcTransport
{
    private readonly CapturingRpcTransportNetwork _network;
    private bool _disposed;

    internal CapturingRpcTransport(
        CapturingRpcTransportNetwork network,
        TransportRole role,
        IPEndPoint localEndpoint,
        string? connectionId)
    {
        _network = network;
        Role = role;
        LocalEndpoint = CapturingRpcTransportNetwork.CopyEndpoint(localEndpoint);
        ServerConnectionId = connectionId;
    }

    public event EventHandler<RpcDataReceivedEventArgs>? DataReceived;

    public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished;

    public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed;

    public IPEndPoint LocalEndpoint { get; }

    public string? ServerConnectionId { get; }

    public bool IsConnected { get; private set; }

    internal TransportRole Role { get; }

    public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        _network.StartServer(this, endpoint);
        return Task.CompletedTask;
    }

    public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        if (Role != TransportRole.Client)
        {
            throw new InvalidOperationException("The server transport cannot connect as a client.");
        }

        if (IsConnected)
        {
            throw new InvalidOperationException("The client transport is already connected.");
        }

        _network.ConnectClient(this, remoteEndpoint);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return _network.StopAsync(this);
    }

    public Task SendAsync(
        IPEndPoint remoteEndpoint,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _network.SendAsync(this, remoteEndpoint, data, deliveryMode, cancellationToken);
    }

    public Task SendToConnectionAsync(
        string connectionId,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        return _network.SendToConnectionAsync(this, connectionId, data, deliveryMode, cancellationToken);
    }

    public void Dispose()
    {
        _disposed = true;
        DataReceived = null;
        ConnectionEstablished = null;
        ConnectionClosed = null;
    }

    internal void MarkConnected() => IsConnected = true;

    internal void MarkDisconnected() => IsConnected = false;

    internal void RaiseDataReceived(IPEndPoint remoteEndpoint, byte[] ownedData, string connectionId)
    {
        DataReceived?.Invoke(
            this,
            new RpcDataReceivedEventArgs(
                CapturingRpcTransportNetwork.CopyEndpoint(remoteEndpoint),
                ownedData)
            {
                ConnectionId = connectionId,
            });
    }

    internal void RaiseConnectionEstablished(IPEndPoint remoteEndpoint, string connectionId)
    {
        ConnectionEstablished?.Invoke(
            this,
            new RpcConnectionEventArgs(
                CapturingRpcTransportNetwork.CopyEndpoint(remoteEndpoint),
                connectionId));
    }

    internal void RaiseConnectionClosed(IPEndPoint remoteEndpoint, string connectionId)
    {
        ConnectionClosed?.Invoke(
            this,
            new RpcConnectionEventArgs(
                CapturingRpcTransportNetwork.CopyEndpoint(remoteEndpoint),
                connectionId));
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(_disposed, this);
}

internal enum TransportRole
{
    Server,
    Client,
}
