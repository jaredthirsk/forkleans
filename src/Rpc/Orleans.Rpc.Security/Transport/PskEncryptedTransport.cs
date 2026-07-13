// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using Granville.Rpc.Security.Configuration;
using Granville.Rpc.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Granville.Rpc.Security.Transport;

/// <summary>
/// Encrypted-only PSK transport decorator using the mutually authenticated Granville RPC PSK v2
/// handshake and AES-256-GCM records.
/// </summary>
/// <remarks>
/// <para>
/// A logical connection is not exposed until both endpoints prove possession of the PSK. Public
/// send APIs fail before authentication. <see cref="DtlsPskOptions.AllowUnencrypted"/> is an
/// explicitly insecure migration escape hatch and is disabled by default.
/// </para>
/// <para>
/// Encrypted record layout (25-byte overhead):
/// <c>[1: versioned record type][8: sequence][N: ciphertext][16: authentication tag]</c>.
/// The nine-byte header is authenticated associated data. The 12-byte GCM nonce is derived from a
/// directional session nonce base and the authenticated sequence, so it is not transmitted.
/// </para>
/// </remarks>
public class PskEncryptedTransport : IRpcTransport, IConnectionUserAccessor
{
    private readonly IRpcTransport _innerTransport;
    private readonly DtlsPskOptions _options;
    private readonly ILogger<PskEncryptedTransport> _logger;
    private readonly ConcurrentDictionary<string, PskConnectionState> _connections = new();
    private readonly ConcurrentDictionary<IPEndPoint, PskConnectionState> _endpointConnections = new();
    private readonly object _mappingLock = new();

    private long _nextGeneration;
    private int _insecureWarningLogged;
    private bool _disposed;

    public event EventHandler<RpcDataReceivedEventArgs>? DataReceived;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed;

    public PskEncryptedTransport(
        IRpcTransport innerTransport,
        IOptions<DtlsPskOptions> options,
        ILogger<PskEncryptedTransport> logger)
    {
        _innerTransport = innerTransport ?? throw new ArgumentNullException(nameof(innerTransport));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        var configuredOptions = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _options = SnapshotOptions(configuredOptions);
        try
        {
            ValidateConfiguration(_options);
        }
        catch
        {
            if (_options.PskKey is not null)
            {
                CryptographicOperations.ZeroMemory(_options.PskKey);
            }

            throw;
        }

        _innerTransport.DataReceived += OnInnerDataReceived;
        _innerTransport.ConnectionEstablished += OnInnerConnectionEstablished;
        _innerTransport.ConnectionClosed += OnInnerConnectionClosed;
    }

    public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        WarnIfInsecure();
        _logger.LogInformation("[PSK] Starting encrypted-only PSK v2 transport on {Endpoint}", endpoint);
        return _innerTransport.StartAsync(endpoint, cancellationToken);
    }

    public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_options.IsServer)
        {
            throw new InvalidOperationException("A server PSK transport cannot initiate a client connection.");
        }

        WarnIfInsecure();
        var state = new PskConnectionState(
            GetConnectionKey(remoteEndpoint, string.Empty),
            Interlocked.Increment(ref _nextGeneration),
            remoteEndpoint,
            string.Empty);
        InstallState(state);
        var physicalConnected = false;

        try
        {
            await _innerTransport.ConnectAsync(remoteEndpoint, cancellationToken).ConfigureAwait(false);
            physicalConnected = true;
            if (string.IsNullOrEmpty(_options.PskIdentity) || _options.PskKey is null)
            {
                SelectClientPassThrough(state);
                return;
            }

            await PerformClientHandshakeAsync(state, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            if (!physicalConnected)
            {
                RemoveState(state);
                state.Completion.TrySetException(new AuthenticationException("The physical connection failed before PSK authentication."));
                state.Dispose();
            }
            else if (IsCurrent(state))
            {
                // Keep a terminal Failed state until the physical close. Removing it here would
                // allow later plaintext on the same mixed-mode connection to select pass-through.
                RejectHandshake(state, new AuthenticationException("The PSK connection did not complete.", exception));
            }

            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[PSK] Stopping PSK transport");
        var states = RemoveAllStates();
        foreach (var state in states)
        {
            state.Completion.TrySetException(new AuthenticationException("The PSK transport stopped during authentication."));
            state.Dispose();
        }

        await _innerTransport.StopAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task SendAsync(
        IPEndPoint remoteEndpoint,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!_endpointConnections.TryGetValue(remoteEndpoint, out var state))
        {
            throw new InvalidOperationException($"No authenticated PSK connection exists for {remoteEndpoint}.");
        }

        return SendApplicationDataAsync(state, data, deliveryMode, cancellationToken, useConnectionId: false);
    }

    public Task SendToConnectionAsync(
        string connectionId,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var key = GetConnectionKey(new IPEndPoint(IPAddress.None, 0), connectionId);
        if (!_connections.TryGetValue(key, out var state))
        {
            state = _connections.Values.FirstOrDefault(candidate => candidate.ConnectionId == connectionId);
        }

        if (state is null)
        {
            throw new InvalidOperationException($"No authenticated PSK connection exists for connection '{connectionId}'.");
        }

        return SendApplicationDataAsync(state, data, deliveryMode, cancellationToken, useConnectionId: true);
    }

    private Task SendApplicationDataAsync(
        PskConnectionState state,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken,
        bool useConnectionId)
    {
        var passThrough = false;
        lock (state.SyncRoot)
        {
            if (!IsCurrent(state) || !state.LogicalConnectionRaised)
            {
                throw new InvalidOperationException(
                    "Application data cannot be sent until this connection has been logically admitted.");
            }

            passThrough = state.Mode == PskConnectionMode.PassThrough;
            if (!passThrough && (state.Mode != PskConnectionMode.Established || state.Session is null))
            {
                throw new InvalidOperationException(
                    "Application data cannot be sent until the PSK handshake has mutually authenticated this connection.");
            }
        }

        if (passThrough)
        {
            return useConnectionId
                ? _innerTransport.SendToConnectionAsync(state.ConnectionId, data, deliveryMode, cancellationToken)
                : _innerTransport.SendAsync(state.RemoteEndpoint, data, deliveryMode, cancellationToken);
        }

        return SendEncryptedAsync(state, data, deliveryMode, cancellationToken, useConnectionId);
    }

    private async Task SendEncryptedAsync(
        PskConnectionState state,
        ReadOnlyMemory<byte> data,
        RpcDeliveryMode deliveryMode,
        CancellationToken cancellationToken,
        bool useConnectionId)
    {
        var recordSize = PskSession.GetRecordSize(data.Length);
        var rented = ArrayPool<byte>.Shared.Rent(recordSize);
        try
        {
            int written;
            lock (state.SyncRoot)
            {
                if (!IsCurrent(state) ||
                    state.Mode != PskConnectionMode.Established ||
                    !state.LogicalConnectionRaised ||
                    state.Session is null)
                {
                    throw new InvalidOperationException("The authenticated PSK connection closed before the record was encrypted.");
                }

                // Session disposal also takes SyncRoot, so cached AES-GCM state remains alive
                // through the allocation-free encryption call.
                written = state.Session.Encrypt(data.Span, rented.AsSpan(0, recordSize));
            }

            var record = new ReadOnlyMemory<byte>(rented, 0, written);
            if (useConnectionId)
            {
                await _innerTransport.SendToConnectionAsync(
                    state.ConnectionId,
                    record,
                    deliveryMode,
                    cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await _innerTransport.SendAsync(
                    state.RemoteEndpoint,
                    record,
                    deliveryMode,
                    cancellationToken).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private void OnInnerDataReceived(object? sender, RpcDataReceivedEventArgs e)
    {
        if (e.Data.IsEmpty || _disposed)
        {
            return;
        }

        var state = GetOrCreateIncomingState(e);
        if (state is null)
        {
            _logger.LogWarning(
                "[PSK] Rejected data for stale connection {ConnectionId} at {Endpoint}",
                e.ConnectionId,
                e.RemoteEndPoint);
            return;
        }

        lock (state.DispatchSync)
        {
            HandleInnerDataReceived(state, e);
        }
    }

    private void HandleInnerDataReceived(PskConnectionState state, RpcDataReceivedEventArgs e)
    {
        PskConnectionMode mode;
        PskHandshakePhase phase;
        lock (state.SyncRoot)
        {
            mode = state.Mode;
            phase = state.Phase;
        }

        if (mode == PskConnectionMode.PassThrough)
        {
            DataReceived?.Invoke(this, e);
            return;
        }

        if (mode == PskConnectionMode.Established)
        {
            if (PskProtocol.IsEncryptedRecord(e.Data.Span))
            {
                HandleEncryptedRecord(state, e.Data.Span);
            }
            else
            {
                _logger.LogWarning(
                    "[PSK] Rejected non-record traffic after authentication from {Endpoint}",
                    e.RemoteEndPoint);
            }

            return;
        }

        if (mode is PskConnectionMode.Failed or PskConnectionMode.Closed)
        {
            return;
        }

        if (mode == PskConnectionMode.Handshaking &&
            phase == PskHandshakePhase.ServerFinishedSending &&
            PskProtocol.IsEncryptedRecord(e.Data.Span))
        {
            var queued = false;
            lock (state.SyncRoot)
            {
                if (state.Mode == PskConnectionMode.Handshaking &&
                    state.Phase == PskHandshakePhase.ServerFinishedSending)
                {
                    queued = state.TryQueuePendingEncryptedRecord(e.Data.Span);
                }
            }

            if (!queued)
            {
                // Do not fail the authenticated handshake after ServerFinished may already be in
                // flight. A conforming peer sends no application records until it receives that
                // flight; excess speculative records are safely dropped.
                _logger.LogWarning(
                    "[PSK] Dropped excess encrypted record received before confirmation completed from {Endpoint}",
                    state.RemoteEndpoint);
            }

            return;
        }

        if (PskProtocol.TryParseHandshakeFrame(e.Data.Span, out _, out _, out _))
        {
            var ownedFrame = e.Data.ToArray();
            ProcessHandshakeFrame(state, ownedFrame);
            return;
        }

        if (PskProtocol.LooksLikeProtocol(e.Data.Span))
        {
            RejectHandshake(state, new AuthenticationException("Malformed or unsupported PSK protocol frame."));
            return;
        }

        var selectPassThrough = false;
        var rejectDowngrade = false;
        lock (state.SyncRoot)
        {
            if (state.Mode == PskConnectionMode.AwaitingFirstFrame && _options.AllowUnencrypted)
            {
                state.Mode = PskConnectionMode.PassThrough;
                state.LogicalConnectionRaised = true;
                selectPassThrough = true;
            }
            else if (state.Mode == PskConnectionMode.Handshaking)
            {
                rejectDowngrade = true;
            }
        }

        if (selectPassThrough)
        {
            _logger.LogWarning(
                "[PSK] INSECURE plaintext connection admitted from {Endpoint}; traffic is unauthenticated, observable, and modifiable",
                e.RemoteEndPoint);
            RaiseConnectionEstablished(state);
            DataReceived?.Invoke(this, e);
        }
        else if (rejectDowngrade)
        {
            RejectHandshake(state, new AuthenticationException("Plaintext was received after the PSK handshake began."));
        }
        else
        {
            _logger.LogWarning("[PSK] Rejected unauthenticated plaintext from {Endpoint}", e.RemoteEndPoint);
        }
    }

    private void ProcessHandshakeFrame(PskConnectionState state, byte[] frame)
    {
        _ = ProcessHandshakeFrameCoreAsync(state, frame).ContinueWith(
            task => _logger.LogError(task.Exception, "[PSK] Unhandled handshake processing failure"),
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private async Task ProcessHandshakeFrameCoreAsync(PskConnectionState state, byte[] frame)
    {
        try
        {
            if (!PskProtocol.TryParseHandshakeFrame(frame, out var messageType, out var payloadOffset, out var payloadLength))
            {
                RejectHandshake(state, new AuthenticationException("Malformed PSK handshake frame."));
                return;
            }

            switch (messageType)
            {
                case PskHandshakeMessageType.ClientHello when _options.IsServer:
                    await HandleClientHelloAsync(state, frame, payloadOffset, payloadLength).ConfigureAwait(false);
                    break;
                case PskHandshakeMessageType.ServerChallenge when !_options.IsServer:
                    await HandleServerChallengeAsync(state, frame, payloadOffset, payloadLength).ConfigureAwait(false);
                    break;
                case PskHandshakeMessageType.ClientResponse when _options.IsServer:
                    await HandleClientResponseAsync(state, frame, payloadOffset, payloadLength).ConfigureAwait(false);
                    break;
                case PskHandshakeMessageType.ServerFinished when !_options.IsServer:
                    HandleServerFinished(state, frame, payloadOffset, payloadLength);
                    break;
                case PskHandshakeMessageType.Error:
                    RejectHandshake(state, new AuthenticationException("The remote endpoint rejected PSK authentication."));
                    break;
                default:
                    await RejectHandshakeWithErrorAsync(
                        state,
                        new AuthenticationException("Unexpected PSK handshake transition."),
                        PskHandshakeError.ProtocolError).ConfigureAwait(false);
                    break;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    private async Task HandleClientHelloAsync(
        PskConnectionState state,
        byte[] frame,
        int payloadOffset,
        int payloadLength)
    {
        if (!PskProtocol.TryParseClientHello(
                frame.AsSpan(payloadOffset, payloadLength),
                out var identity,
                out var clientNonce))
        {
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("Invalid PSK client hello."),
                PskHandshakeError.ProtocolError).ConfigureAwait(false);
            return;
        }

        var accepted = false;
        lock (state.SyncRoot)
        {
            if (state.Mode == PskConnectionMode.AwaitingFirstFrame && state.Phase == PskHandshakePhase.None)
            {
                state.Mode = PskConnectionMode.Handshaking;
                state.Phase = PskHandshakePhase.ServerLookupPending;
                state.Identity = identity;
                state.SetClientNonce(clientNonce);
                state.SetClientHello(frame);
                accepted = true;
            }
        }

        CryptographicOperations.ZeroMemory(clientNonce);
        if (!accepted)
        {
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("Duplicate or out-of-order PSK client hello."),
                PskHandshakeError.ProtocolError).ConfigureAwait(false);
            return;
        }

        StartHandshakeDeadline(state);

        byte[]? applicationPsk = null;
        RpcUserIdentity? authenticatedUser = null;
        try
        {
            if (_options.PskLookupWithIdentity is not null)
            {
                var result = await _options.PskLookupWithIdentity(identity, state.Lifetime.Token).ConfigureAwait(false);
                applicationPsk = result?.Psk;
                authenticatedUser = result?.User;
            }
            else if (_options.PskLookup is not null)
            {
                applicationPsk = await _options.PskLookup(identity, state.Lifetime.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (state.Lifetime.IsCancellationRequested)
        {
            return;
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "[PSK] PSK lookup failed for {Endpoint}", state.RemoteEndpoint);
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("PSK authentication failed."),
                PskHandshakeError.AuthenticationFailed).ConfigureAwait(false);
            return;
        }

        if (applicationPsk is null || applicationPsk.Length < 16)
        {
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("PSK authentication failed."),
                PskHandshakeError.AuthenticationFailed).ConfigureAwait(false);
            return;
        }

        byte[]? challenge = null;
        byte[]? serverNonce = null;
        lock (state.SyncRoot)
        {
            if (IsCurrent(state) &&
                state.Mode == PskConnectionMode.Handshaking &&
                state.Phase == PskHandshakePhase.ServerLookupPending)
            {
                state.SetPsk(applicationPsk);
                state.AuthenticatedUser = authenticatedUser;
                serverNonce = RandomNumberGenerator.GetBytes(PskProtocol.NonceSize);
                challenge = PskProtocol.CreateServerChallenge(state.Psk!, state.ClientHello!, serverNonce);
                state.SetServerNonce(serverNonce);
                state.SetServerChallenge(challenge);
                state.Phase = PskHandshakePhase.ServerChallengeSent;
            }
        }

        if (serverNonce is not null)
        {
            CryptographicOperations.ZeroMemory(serverNonce);
        }

        if (challenge is null)
        {
            return;
        }

        try
        {
            await SendHandshakeFrameAsync(state, challenge, state.Lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !state.Lifetime.IsCancellationRequested)
        {
            RejectHandshake(state, new AuthenticationException("Failed to send the PSK server challenge.", exception));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(challenge);
        }
    }

    private async Task HandleServerChallengeAsync(
        PskConnectionState state,
        byte[] frame,
        int payloadOffset,
        int payloadLength)
    {
        byte[]? response = null;
        var valid = false;
        lock (state.SyncRoot)
        {
            if (state.Mode == PskConnectionMode.Handshaking &&
                state.Phase == PskHandshakePhase.ClientHelloSent &&
                state.Psk is not null &&
                state.ClientHello is not null &&
                PskProtocol.VerifyServerChallenge(
                    state.Psk,
                    state.ClientHello,
                    frame,
                    frame.AsSpan(payloadOffset, payloadLength),
                    out var serverNonce))
            {
                state.SetServerNonce(serverNonce);
                state.SetServerChallenge(frame);
                response = PskProtocol.CreateClientResponse(state.Psk, state.ClientHello, state.ServerChallenge!);
                state.SetClientResponse(response);
                state.Phase = PskHandshakePhase.ClientResponseSent;
                CryptographicOperations.ZeroMemory(serverNonce);
                valid = true;
            }
        }

        if (!valid || response is null)
        {
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("The server PSK proof was invalid."),
                PskHandshakeError.AuthenticationFailed).ConfigureAwait(false);
            return;
        }

        try
        {
            await SendHandshakeFrameAsync(state, response, state.Lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !state.Lifetime.IsCancellationRequested)
        {
            RejectHandshake(state, new AuthenticationException("Failed to send the PSK client proof.", exception));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(response);
        }
    }

    private async Task HandleClientResponseAsync(
        PskConnectionState state,
        byte[] frame,
        int payloadOffset,
        int payloadLength)
    {
        byte[]? finished = null;
        byte[]? trafficTranscript = null;
        var valid = false;
        lock (state.SyncRoot)
        {
            if (state.Mode == PskConnectionMode.Handshaking &&
                state.Phase == PskHandshakePhase.ServerChallengeSent &&
                state.Psk is not null &&
                state.ClientHello is not null &&
                state.ServerChallenge is not null &&
                state.ClientNonce is not null &&
                state.ServerNonce is not null &&
                PskProtocol.VerifyClientResponse(
                    state.Psk,
                    state.ClientHello,
                    state.ServerChallenge,
                    frame.AsSpan(payloadOffset, payloadLength)))
            {
                state.SetClientResponse(frame);
                finished = PskProtocol.CreateServerFinished(
                    state.Psk,
                    state.ClientHello,
                    state.ServerChallenge,
                    state.ClientResponse!);
                trafficTranscript = PskProtocol.ComputeTrafficTranscript(
                    state.ClientHello,
                    state.ServerChallenge,
                    state.ClientResponse!,
                    finished);
                state.Session = new PskSession(
                    state.Identity,
                    state.AuthenticatedUser,
                    state.Psk,
                    state.ClientNonce,
                    state.ServerNonce,
                    trafficTranscript,
                    isServer: true,
                    _options.ReplayWindowSize);
                state.Mode = PskConnectionMode.Handshaking;
                state.Phase = PskHandshakePhase.ServerFinishedSending;
                valid = true;
            }
        }

        if (trafficTranscript is not null)
        {
            CryptographicOperations.ZeroMemory(trafficTranscript);
        }

        if (!valid || finished is null)
        {
            await RejectHandshakeWithErrorAsync(
                state,
                new AuthenticationException("The client PSK proof was invalid."),
                PskHandshakeError.AuthenticationFailed).ConfigureAwait(false);
            return;
        }

        // The client proof is authenticated, so the original handshake deadline no longer races
        // the final emission. Records received reentrantly while the inner send is in progress are
        // held in a small bounded queue and exposed only after the final transition below.
        state.StopLifetime();
        using var finalSendTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs));
        try
        {
            await SendHandshakeFrameAsync(state, finished, finalSendTimeout.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RejectHandshake(state, new AuthenticationException("Failed to send PSK server confirmation.", exception));
            return;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(finished);
        }

        var established = false;
        byte[][] pendingRecords = [];
        lock (state.DispatchSync)
        {
            lock (state.SyncRoot)
            {
                if (IsCurrent(state) &&
                    state.Mode == PskConnectionMode.Handshaking &&
                    state.Phase == PskHandshakePhase.ServerFinishedSending)
                {
                    state.Mode = PskConnectionMode.Established;
                    state.Phase = PskHandshakePhase.Complete;
                    state.LogicalConnectionRaised = true;
                    state.ClearHandshakeMaterial();
                    pendingRecords = state.DrainPendingEncryptedRecords();
                    established = true;
                }
            }

            if (established)
            {
                _logger.LogInformation(
                    "[PSK] Mutually authenticated encrypted session established with {Endpoint} for identity '{Identity}'",
                    state.RemoteEndpoint,
                    state.Identity);
                try
                {
                    RaiseConnectionEstablished(state);
                    foreach (var pendingRecord in pendingRecords)
                    {
                        HandleEncryptedRecord(state, pendingRecord);
                    }
                }
                finally
                {
                    foreach (var pendingRecord in pendingRecords)
                    {
                        CryptographicOperations.ZeroMemory(pendingRecord);
                    }
                }
            }
        }
    }

    private void HandleServerFinished(
        PskConnectionState state,
        byte[] frame,
        int payloadOffset,
        int payloadLength)
    {
        byte[]? trafficTranscript = null;
        var established = false;
        lock (state.DispatchSync)
        {
            lock (state.SyncRoot)
            {
                if (IsCurrent(state) &&
                    state.Mode == PskConnectionMode.Handshaking &&
                    state.Phase == PskHandshakePhase.ClientResponseSent &&
                    state.Psk is not null &&
                    state.ClientHello is not null &&
                    state.ServerChallenge is not null &&
                    state.ClientResponse is not null &&
                    state.ClientNonce is not null &&
                    state.ServerNonce is not null &&
                    PskProtocol.VerifyServerFinished(
                        state.Psk,
                        state.ClientHello,
                        state.ServerChallenge,
                        state.ClientResponse,
                        frame.AsSpan(payloadOffset, payloadLength)))
                {
                    trafficTranscript = PskProtocol.ComputeTrafficTranscript(
                        state.ClientHello,
                        state.ServerChallenge,
                        state.ClientResponse,
                        frame);
                    state.Session = new PskSession(
                        state.Identity,
                        authenticatedUser: null,
                        state.Psk,
                        state.ClientNonce,
                        state.ServerNonce,
                        trafficTranscript,
                        isServer: false,
                        _options.ReplayWindowSize);
                    state.Mode = PskConnectionMode.Established;
                    state.Phase = PskHandshakePhase.Complete;
                    state.LogicalConnectionRaised = true;
                    state.ClearHandshakeMaterial();
                    established = true;
                }
            }

            if (established)
            {
                state.StopLifetime();
                _logger.LogInformation("[PSK] Mutually authenticated encrypted session established with {Endpoint}", state.RemoteEndpoint);
                try
                {
                    RaiseConnectionEstablished(state);
                }
                finally
                {
                    if (trafficTranscript is not null)
                    {
                        CryptographicOperations.ZeroMemory(trafficTranscript);
                        trafficTranscript = null;
                    }

                    state.Completion.TrySetResult(true);
                }
            }
        }

        if (trafficTranscript is not null)
        {
            CryptographicOperations.ZeroMemory(trafficTranscript);
        }

        if (!established)
        {
            RejectHandshake(state, new AuthenticationException("The server PSK confirmation was invalid."));
        }
    }

    private async Task PerformClientHandshakeAsync(PskConnectionState state, CancellationToken cancellationToken)
    {
        byte[] hello;
        lock (state.SyncRoot)
        {
            if (!IsCurrent(state) || state.Mode != PskConnectionMode.AwaitingFirstFrame)
            {
                throw new AuthenticationException("The physical connection closed before PSK authentication began.");
            }

            state.Mode = PskConnectionMode.Handshaking;
            state.Phase = PskHandshakePhase.ClientHelloSent;
            state.Identity = _options.PskIdentity!;
            state.SetPsk(_options.PskKey!);
            var clientNonce = RandomNumberGenerator.GetBytes(PskProtocol.NonceSize);
            hello = PskProtocol.CreateClientHello(state.Identity, clientNonce);
            state.SetClientNonce(clientNonce);
            state.SetClientHello(hello);
            CryptographicOperations.ZeroMemory(clientNonce);
        }

        StartHandshakeDeadline(state);
        try
        {
            await SendHandshakeFrameAsync(state, hello, state.Lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            RejectHandshake(state, new AuthenticationException("Failed to send the PSK client hello.", exception));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(hello);
        }

        try
        {
            await state.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            RejectHandshake(state, new AuthenticationException("PSK authentication was canceled."));
            throw;
        }
    }

    private void HandleEncryptedRecord(PskConnectionState state, ReadOnlySpan<byte> record)
    {
        var plaintextSize = PskSession.GetPlaintextSize(record.Length);
        if (plaintextSize < 0)
        {
            return;
        }

        var rented = ArrayPool<byte>.Shared.Rent(Math.Max(1, plaintextSize));
        var written = 0;
        try
        {
            lock (state.DispatchSync)
            {
                PskDecryptResult result;
                lock (state.SyncRoot)
                {
                    if (!IsCurrent(state) ||
                        state.Mode != PskConnectionMode.Established ||
                        !state.LogicalConnectionRaised ||
                        state.Session is null)
                    {
                        return;
                    }

                    // State disposal also takes SyncRoot, so the cached decryptor cannot be
                    // disposed between lookup and authentication.
                    result = state.Session.TryDecrypt(record, rented.AsSpan(0, plaintextSize), out written);
                }

                if (result != PskDecryptResult.Success)
                {
                    _logger.LogWarning(
                        "[PSK] Rejected encrypted record from {Endpoint}: {Reason}",
                        state.RemoteEndpoint,
                        result);
                    return;
                }

                DataReceived?.Invoke(
                    this,
                    new RpcDataReceivedEventArgs(state.RemoteEndpoint, new ReadOnlyMemory<byte>(rented, 0, written))
                    {
                        ConnectionId = state.ConnectionId
                    });
            }
        }
        finally
        {
            if (written > 0)
            {
                CryptographicOperations.ZeroMemory(rented.AsSpan(0, written));
            }

            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private async Task RejectHandshakeWithErrorAsync(
        PskConnectionState state,
        Exception exception,
        PskHandshakeError error)
    {
        if (!RejectHandshake(state, exception))
        {
            return;
        }

        var frame = PskProtocol.CreateError(error);
        try
        {
            await SendHandshakeFrameAsync(state, frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception sendException)
        {
            _logger.LogDebug(sendException, "[PSK] Could not send generic handshake rejection to {Endpoint}", state.RemoteEndpoint);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(frame);
        }
    }

    private bool RejectHandshake(PskConnectionState state, Exception exception)
    {
        lock (state.DispatchSync)
        {
            PskSession? session;
            lock (state.SyncRoot)
            {
                if (state.Mode is PskConnectionMode.Failed or PskConnectionMode.Closed or PskConnectionMode.PassThrough ||
                    (state.Mode == PskConnectionMode.Established && state.LogicalConnectionRaised))
                {
                    return false;
                }

                state.Mode = PskConnectionMode.Failed;
                state.Phase = PskHandshakePhase.Failed;
                session = state.Session;
                state.Session = null;
                state.ClearHandshakeMaterial();
                state.ClearPendingEncryptedRecords();
            }

            state.StopLifetime();
            session?.Dispose();
            state.Completion.TrySetException(exception);
            _logger.LogWarning("[PSK] Authentication failed for {Endpoint}: {Reason}", state.RemoteEndpoint, exception.Message);
            return true;
        }
    }

    private async Task SendHandshakeFrameAsync(
        PskConnectionState state,
        ReadOnlyMemory<byte> frame,
        CancellationToken cancellationToken)
    {
        if (!IsCurrent(state))
        {
            throw new OperationCanceledException("The PSK connection was replaced before its handshake frame could be sent.");
        }

        if (_options.IsServer && !string.IsNullOrEmpty(state.ConnectionId))
        {
            await _innerTransport.SendToConnectionAsync(
                state.ConnectionId,
                frame,
                RpcDeliveryMode.ReliableOrdered,
                cancellationToken).ConfigureAwait(false);
        }
        else
        {
            await _innerTransport.SendAsync(
                state.RemoteEndpoint,
                frame,
                RpcDeliveryMode.ReliableOrdered,
                cancellationToken).ConfigureAwait(false);
        }
    }

    private void StartHandshakeDeadline(PskConnectionState state)
    {
        _ = EnforceHandshakeDeadlineAsync(state);
    }

    private async Task EnforceHandshakeDeadlineAsync(PskConnectionState state)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs), state.Lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (state.Lifetime.IsCancellationRequested)
        {
            return;
        }

        if (RejectHandshake(
                state,
                new TimeoutException($"PSK handshake with {state.RemoteEndpoint} timed out after {_options.HandshakeTimeoutMs}ms.")))
        {
            var frame = PskProtocol.CreateError(PskHandshakeError.AuthenticationFailed);
            try
            {
                await SendHandshakeFrameAsync(state, frame, CancellationToken.None).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                _logger.LogDebug(exception, "[PSK] Could not send handshake timeout notification");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(frame);
            }
        }
    }

    private void SelectClientPassThrough(PskConnectionState state)
    {
        lock (state.DispatchSync)
        {
            lock (state.SyncRoot)
            {
                if (!IsCurrent(state) || state.Mode != PskConnectionMode.AwaitingFirstFrame)
                {
                    throw new AuthenticationException("The plaintext migration connection closed before admission.");
                }

                state.Mode = PskConnectionMode.PassThrough;
                state.LogicalConnectionRaised = true;
            }

            _logger.LogWarning(
                "[PSK] INSECURE plaintext client connection selected for {Endpoint}; traffic is unauthenticated, observable, and modifiable",
                state.RemoteEndpoint);
            RaiseConnectionEstablished(state);
        }
    }

    private void OnInnerConnectionEstablished(object? sender, RpcConnectionEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        if (!_options.IsServer && _endpointConnections.TryGetValue(e.RemoteEndPoint, out var clientState))
        {
            lock (clientState.SyncRoot)
            {
                clientState.ConnectionId = e.ConnectionId;
            }

            return;
        }

        var key = GetConnectionKey(e.RemoteEndPoint, e.ConnectionId);
        if (_connections.TryGetValue(key, out var existing))
        {
            if (existing.RemoteEndpoint.Equals(e.RemoteEndPoint))
            {
                return;
            }
        }

        InstallState(new PskConnectionState(
            key,
            Interlocked.Increment(ref _nextGeneration),
            e.RemoteEndPoint,
            e.ConnectionId));
    }

    private void OnInnerConnectionClosed(object? sender, RpcConnectionEventArgs e)
    {
        var key = GetConnectionKey(e.RemoteEndPoint, e.ConnectionId);
        if (!_connections.TryGetValue(key, out var state) || !state.RemoteEndpoint.Equals(e.RemoteEndPoint))
        {
            if (_options.IsServer && !string.IsNullOrEmpty(e.ConnectionId))
            {
                // A stale close for an old server-side connection id must not remove a replacement
                // which happens to reuse the same endpoint.
                return;
            }

            if (!_endpointConnections.TryGetValue(e.RemoteEndPoint, out state))
            {
                return;
            }
        }

        lock (state.DispatchSync)
        {
            RemoveState(state);
            bool admitted;
            lock (state.SyncRoot)
            {
                admitted = state.LogicalConnectionRaised;
            }

            state.Completion.TrySetException(new AuthenticationException("The physical connection closed during PSK authentication."));
            state.Dispose();
            if (admitted)
            {
                ConnectionClosed?.Invoke(this, e);
            }
        }
    }

    private PskConnectionState? GetOrCreateIncomingState(RpcDataReceivedEventArgs e)
    {
        var key = GetConnectionKey(e.RemoteEndPoint, e.ConnectionId);
        if (_connections.TryGetValue(key, out var state))
        {
            return state.RemoteEndpoint.Equals(e.RemoteEndPoint) ? state : null;
        }

        if (!_options.IsServer && _endpointConnections.TryGetValue(e.RemoteEndPoint, out state))
        {
            return state;
        }

        if (_options.IsServer &&
            !string.IsNullOrEmpty(e.ConnectionId) &&
            _endpointConnections.TryGetValue(e.RemoteEndPoint, out var replacement) &&
            !StringComparer.Ordinal.Equals(replacement.ConnectionId, e.ConnectionId))
        {
            return null;
        }

        state = new PskConnectionState(
            key,
            Interlocked.Increment(ref _nextGeneration),
            e.RemoteEndPoint,
            e.ConnectionId);
        InstallState(state);
        return state;
    }

    private string GetConnectionKey(IPEndPoint endpoint, string? connectionId)
    {
        if (_options.IsServer && !string.IsNullOrEmpty(connectionId))
        {
            return $"id:{connectionId}";
        }

        return $"endpoint:{endpoint}";
    }

    private void InstallState(PskConnectionState state)
    {
        List<PskConnectionState> replaced = [];
        lock (_mappingLock)
        {
            if (_connections.TryGetValue(state.Key, out var byKey) && !ReferenceEquals(byKey, state))
            {
                replaced.Add(byKey);
            }

            if (_endpointConnections.TryGetValue(state.RemoteEndpoint, out var byEndpoint) &&
                !ReferenceEquals(byEndpoint, state) &&
                !replaced.Contains(byEndpoint))
            {
                replaced.Add(byEndpoint);
            }

            foreach (var replacedState in replaced)
            {
                if (_connections.TryGetValue(replacedState.Key, out var oldKeyState) &&
                    ReferenceEquals(oldKeyState, replacedState))
                {
                    _connections.TryRemove(replacedState.Key, out _);
                }

                if (_endpointConnections.TryGetValue(replacedState.RemoteEndpoint, out var oldEndpointState) &&
                    ReferenceEquals(oldEndpointState, replacedState))
                {
                    _endpointConnections.TryRemove(replacedState.RemoteEndpoint, out _);
                }
            }

            _connections[state.Key] = state;
            _endpointConnections[state.RemoteEndpoint] = state;
        }

        foreach (var replacedState in replaced)
        {
            lock (replacedState.DispatchSync)
            {
                bool admitted;
                lock (replacedState.SyncRoot)
                {
                    admitted = replacedState.LogicalConnectionRaised;
                }

                replacedState.Completion.TrySetException(new AuthenticationException("The physical connection was replaced."));
                replacedState.Dispose();
                if (admitted)
                {
                    ConnectionClosed?.Invoke(
                        this,
                        new RpcConnectionEventArgs(replacedState.RemoteEndpoint)
                        {
                            ConnectionId = replacedState.ConnectionId
                        });
                }
            }
        }
    }

    private void RemoveState(PskConnectionState state)
    {
        lock (_mappingLock)
        {
            if (_connections.TryGetValue(state.Key, out var byKey) && ReferenceEquals(byKey, state))
            {
                _connections.TryRemove(state.Key, out _);
            }

            if (_endpointConnections.TryGetValue(state.RemoteEndpoint, out var byEndpoint) && ReferenceEquals(byEndpoint, state))
            {
                _endpointConnections.TryRemove(state.RemoteEndpoint, out _);
            }
        }
    }

    private PskConnectionState[] RemoveAllStates()
    {
        lock (_mappingLock)
        {
            var states = _connections.Values.Distinct().ToArray();
            _connections.Clear();
            _endpointConnections.Clear();
            return states;
        }
    }

    private bool IsCurrent(PskConnectionState state) =>
        _connections.TryGetValue(state.Key, out var current) &&
        ReferenceEquals(current, state) &&
        current.Generation == state.Generation;

    private void RaiseConnectionEstablished(PskConnectionState state)
    {
        ConnectionEstablished?.Invoke(
            this,
            new RpcConnectionEventArgs(state.RemoteEndpoint)
            {
                ConnectionId = state.ConnectionId
            });
    }

    private void WarnIfInsecure()
    {
        if (_options.AllowUnencrypted && Interlocked.Exchange(ref _insecureWarningLogged, 1) == 0)
        {
            _logger.LogWarning(
                "[PSK] INSECURE AllowUnencrypted is enabled. This endpoint accepts unauthenticated plaintext which is observable and modifiable. Use only on a separately restricted migration endpoint.");
        }
    }

    private static void ValidateConfiguration(DtlsPskOptions options)
    {
        if (options.HandshakeTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options.HandshakeTimeoutMs), "Handshake timeout must be positive.");
        }

        if (options.ReplayWindowSize is < 1 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(options.ReplayWindowSize), "Replay window must be between 1 and 4096 packets.");
        }

        if (options.IsServer)
        {
            if (options.PskLookup is null && options.PskLookupWithIdentity is null)
            {
                throw new InvalidOperationException("A PSK server requires PskLookup or PskLookupWithIdentity.");
            }

            return;
        }

        var hasIdentity = !string.IsNullOrEmpty(options.PskIdentity);
        var hasKey = options.PskKey is not null;
        if (hasIdentity != hasKey)
        {
            throw new InvalidOperationException("A PSK client must configure both PskIdentity and PskKey together.");
        }

        if (!hasIdentity)
        {
            if (!options.AllowUnencrypted)
            {
                throw new InvalidOperationException(
                    "A PSK client requires PskIdentity and PskKey. Set AllowUnencrypted only for an explicitly insecure migration endpoint.");
            }

            return;
        }

        if (options.PskKey!.Length < 16)
        {
            throw new ArgumentException("PSK must be at least 16 bytes.", nameof(options.PskKey));
        }

        int identityLength;
        try
        {
            identityLength = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetByteCount(options.PskIdentity!);
        }
        catch (EncoderFallbackException exception)
        {
            throw new ArgumentException("The PSK identity must be valid UTF-8 text.", nameof(options.PskIdentity), exception);
        }
        if (identityLength is 0 or > PskProtocol.MaxIdentitySize)
        {
            throw new ArgumentException(
                $"The UTF-8 PSK identity must contain between 1 and {PskProtocol.MaxIdentitySize} bytes.",
                nameof(options.PskIdentity));
        }
    }

    private static DtlsPskOptions SnapshotOptions(DtlsPskOptions source) => new()
    {
        AllowUnencrypted = source.AllowUnencrypted,
        PskLookup = source.PskLookup,
        PskLookupWithIdentity = source.PskLookupWithIdentity,
        PskIdentity = source.PskIdentity,
        PskKey = source.PskKey?.ToArray(),
        HandshakeTimeoutMs = source.HandshakeTimeoutMs,
        ReplayWindowSize = source.ReplayWindowSize,
        RetransmissionTimeoutMs = source.RetransmissionTimeoutMs,
        MaxRecordSize = source.MaxRecordSize,
        EnableSessionResumption = source.EnableSessionResumption,
        SessionCacheSize = source.SessionCacheSize,
        CipherSuite = source.CipherSuite,
        IsServer = source.IsServer,
        EnableHandshakeLogging = source.EnableHandshakeLogging
    };

    /// <summary>
    /// Gets the authenticated user for an established encrypted connection. Plaintext migration
    /// connections are always unauthenticated and return <see langword="null"/>.
    /// </summary>
    public RpcUserIdentity? GetUserForConnection(string connectionId)
    {
        var key = $"id:{connectionId}";
        if (!_connections.TryGetValue(key, out var state))
        {
            state = _connections.Values.FirstOrDefault(candidate => candidate.ConnectionId == connectionId);
        }

        if (state is null)
        {
            return null;
        }

        lock (state.SyncRoot)
        {
            return state.Mode == PskConnectionMode.Established ? state.Session?.AuthenticatedUser : null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _innerTransport.DataReceived -= OnInnerDataReceived;
        _innerTransport.ConnectionEstablished -= OnInnerConnectionEstablished;
        _innerTransport.ConnectionClosed -= OnInnerConnectionClosed;

        foreach (var state in RemoveAllStates())
        {
            state.Completion.TrySetException(new ObjectDisposedException(nameof(PskEncryptedTransport)));
            state.Dispose();
        }

        if (_options.PskKey is not null)
        {
            CryptographicOperations.ZeroMemory(_options.PskKey);
        }

        _innerTransport.Dispose();
    }
}
