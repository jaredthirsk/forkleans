// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Granville.Rpc;
using Granville.Rpc.Security.Configuration;
using Granville.Rpc.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Granville.Rpc.Security.Transport;

/// <summary>
/// Transport decorator that adds PSK-based AES-GCM encryption to any underlying transport.
/// Uses a simple challenge-response handshake to establish the session, then encrypts
/// all subsequent traffic with AES-256-GCM.
/// </summary>
/// <remarks>
/// Protocol overview:
/// 1. Client sends: HELLO + Identity (player ID)
/// 2. Server looks up PSK via callback, sends: CHALLENGE + 16-byte nonce
/// 3. Client computes HMAC(nonce, PSK), sends: RESPONSE + HMAC
/// 4. Server verifies HMAC, both derive session keys from PSK + nonce
/// 5. All subsequent messages are AES-256-GCM encrypted
///
/// Message format after handshake:
/// [1 byte: MessageType] [8 bytes: SequenceNumber] [12 bytes: Nonce] [N bytes: Ciphertext] [16 bytes: Tag]
/// </remarks>
public class PskEncryptedTransport : IRpcTransport, IConnectionUserAccessor
{
    private readonly IRpcTransport _innerTransport;
    private readonly DtlsPskOptions _options;
    private readonly ILogger<PskEncryptedTransport> _logger;
    private readonly ConcurrentDictionary<string, PskSession> _sessions = new();
    private readonly ConcurrentDictionary<IPEndPoint, string> _endpointToConnection = new();

    /// <summary>
    /// Tracks connections that are in pass-through mode (no PSK encryption).
    /// These connections received non-PSK messages first, indicating the client
    /// is not using PSK encryption. All subsequent messages should be passed through.
    /// </summary>
    private readonly ConcurrentDictionary<string, bool> _passThroughConnections = new();

    /// <summary>
    /// TaskCompletionSource for signaling when a client-side handshake completes.
    /// Used to avoid race conditions between the async data received callback and the handshake wait loop.
    /// </summary>
    private TaskCompletionSource<bool>? _clientHandshakeCompletion;

    private bool _disposed;

    // Message types for the handshake protocol
    private const byte MSG_HELLO = 0x01;
    private const byte MSG_CHALLENGE = 0x02;
    private const byte MSG_RESPONSE = 0x03;
    private const byte MSG_ENCRYPTED = 0x10;
    private const byte MSG_HANDSHAKE_ERROR = 0xFF;

    public event EventHandler<RpcDataReceivedEventArgs>? DataReceived;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed;

    public PskEncryptedTransport(
        IRpcTransport innerTransport,
        IOptions<DtlsPskOptions> options,
        ILogger<PskEncryptedTransport> logger)
    {
        _innerTransport = innerTransport ?? throw new ArgumentNullException(nameof(innerTransport));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        // Subscribe to inner transport events
        _innerTransport.DataReceived += OnInnerDataReceived;
        _innerTransport.ConnectionEstablished += OnInnerConnectionEstablished;
        _innerTransport.ConnectionClosed += OnInnerConnectionClosed;
    }

    public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[PSK] Starting encrypted transport on {Endpoint}", endpoint);
        return _innerTransport.StartAsync(endpoint, cancellationToken);
    }

    public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[PSK] Connecting to {Endpoint}", remoteEndpoint);

        // First, establish the underlying connection
        await _innerTransport.ConnectAsync(remoteEndpoint, cancellationToken);

        // Then perform PSK handshake
        if (!string.IsNullOrEmpty(_options.PskIdentity) && _options.PskKey != null)
        {
            await PerformClientHandshakeAsync(remoteEndpoint, cancellationToken);
        }
        else
        {
            _logger.LogWarning("[PSK] No PSK credentials configured - connection will not be encrypted");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[PSK] Stopping encrypted transport");

        // Clear all sessions
        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();
        _endpointToConnection.Clear();
        _passThroughConnections.Clear();

        return _innerTransport.StopAsync(cancellationToken);
    }

    public async Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
    {
        // Find session for this endpoint
        if (_endpointToConnection.TryGetValue(remoteEndpoint, out var connectionId) &&
            _sessions.TryGetValue(connectionId, out var session) &&
            session.IsEstablished)
        {
            // Encrypt and send
            var encrypted = session.Encrypt(data.Span);
            await _innerTransport.SendAsync(remoteEndpoint, encrypted, deliveryMode, cancellationToken);
        }
        else
        {
            // No session or not established - send plaintext (for handshake messages)
            await _innerTransport.SendAsync(remoteEndpoint, data, deliveryMode, cancellationToken);
        }
    }

    public async Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
    {
        if (_sessions.TryGetValue(connectionId, out var session) && session.IsEstablished)
        {
            // Encrypt and send
            var encrypted = session.Encrypt(data.Span);
            await _innerTransport.SendToConnectionAsync(connectionId, encrypted, deliveryMode, cancellationToken);
        }
        else
        {
            // No session - send plaintext
            await _innerTransport.SendToConnectionAsync(connectionId, data, deliveryMode, cancellationToken);
        }
    }

    private async void OnInnerDataReceived(object? sender, RpcDataReceivedEventArgs e)
    {
        try
        {
            await ProcessReceivedDataAsync(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[PSK] Error processing received data from {Endpoint}", e.RemoteEndPoint);
        }
    }

    private async Task ProcessReceivedDataAsync(RpcDataReceivedEventArgs e)
    {
        if (e.Data.Length == 0)
            return;

        var messageType = e.Data.Span[0];
        var connectionId = e.ConnectionId ?? e.RemoteEndPoint.ToString();

        // Check if this connection is in pass-through mode (no PSK encryption)
        // If so, pass through all messages without PSK processing
        if (_passThroughConnections.ContainsKey(connectionId))
        {
            DataReceived?.Invoke(this, e);
            return;
        }

        // Check if this connection has a PSK session in progress
        var hasSession = _sessions.TryGetValue(connectionId, out var session);

        switch (messageType)
        {
            case MSG_HELLO:
                // Only process as PSK HELLO if we're a server and don't already have a session
                if (_options.IsServer && !hasSession)
                {
                    // Validate that this looks like a proper PSK HELLO message
                    // Format: [1: MSG_HELLO] [4: identity length] [N: identity bytes]
                    if (e.Data.Length >= 5)
                    {
                        var identityLength = BinaryPrimitives.ReadInt32LittleEndian(e.Data.Span.Slice(1, 4));
                        if (identityLength > 0 && identityLength <= 256 && e.Data.Length >= 5 + identityLength)
                        {
                            // Looks like a valid PSK HELLO - process it
                            await HandleHelloAsync(e, connectionId);
                            return;
                        }
                    }
                }

                // Not a valid PSK HELLO - treat as pass-through
                _logger.LogDebug("[PSK] Message starts with 0x01 but is not a valid PSK HELLO - marking connection {ConnectionId} as pass-through", connectionId);
                _passThroughConnections[connectionId] = true;
                DataReceived?.Invoke(this, e);
                break;

            case MSG_CHALLENGE:
                if (!_options.IsServer)
                {
                    await HandleChallengeAsync(e, connectionId);
                }
                else
                {
                    // Server receiving CHALLENGE is unexpected - pass through
                    _passThroughConnections[connectionId] = true;
                    DataReceived?.Invoke(this, e);
                }
                break;

            case MSG_RESPONSE:
                if (_options.IsServer && hasSession)
                {
                    await HandleResponseAsync(e, connectionId);
                }
                else
                {
                    // Unexpected RESPONSE - pass through
                    _passThroughConnections[connectionId] = true;
                    DataReceived?.Invoke(this, e);
                }
                break;

            case MSG_ENCRYPTED:
                if (hasSession && session!.IsEstablished)
                {
                    HandleEncryptedMessage(e, connectionId);
                }
                else
                {
                    // No established session - pass through
                    _passThroughConnections[connectionId] = true;
                    DataReceived?.Invoke(this, e);
                }
                break;

            case MSG_HANDSHAKE_ERROR:
                _logger.LogWarning("[PSK] Received handshake error from {Endpoint}", e.RemoteEndPoint);
                break;

            default:
                // Not a PSK message type - mark connection as pass-through
                // This is the first non-PSK message from this connection,
                // indicating the client is not using PSK encryption
                _logger.LogDebug("[PSK] Marking connection {ConnectionId} as pass-through (first message type 0x{Type:X2})", connectionId, messageType);
                _passThroughConnections[connectionId] = true;
                DataReceived?.Invoke(this, e);
                break;
        }
    }

    private async Task HandleHelloAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (!_options.IsServer)
        {
            _logger.LogWarning("[PSK] Received HELLO but not in server mode");
            return;
        }

        // Parse identity from HELLO message
        // Format: [1: MSG_HELLO] [4: identity length] [N: identity bytes]
        if (e.Data.Length < 5)
        {
            _logger.LogWarning("[PSK] Invalid HELLO message - too short");
            return;
        }

        var identityLength = BinaryPrimitives.ReadInt32LittleEndian(e.Data.Span.Slice(1, 4));
        if (e.Data.Length < 5 + identityLength || identityLength > 256)
        {
            _logger.LogWarning("[PSK] Invalid HELLO message - identity length mismatch");
            return;
        }

        var identity = System.Text.Encoding.UTF8.GetString(e.Data.Span.Slice(5, identityLength));
        _logger.LogDebug("[PSK] Received HELLO from identity '{Identity}'", identity);

        // Look up PSK for this identity
        byte[]? psk = null;
        RpcUserIdentity? userIdentity = null;

        // Prefer PskLookupWithIdentity if available (provides user identity info)
        if (_options.PskLookupWithIdentity != null)
        {
            var lookupResult = await _options.PskLookupWithIdentity(identity, CancellationToken.None);
            if (lookupResult != null)
            {
                psk = lookupResult.Psk;
                userIdentity = lookupResult.User;
            }
        }
        else if (_options.PskLookup != null)
        {
            psk = await _options.PskLookup(identity, CancellationToken.None);
        }
        else
        {
            _logger.LogError("[PSK] No PSK lookup callback configured");
            await SendHandshakeErrorAsync(e.RemoteEndPoint, "No PSK lookup configured");
            return;
        }

        if (psk == null)
        {
            _logger.LogWarning("[PSK] No PSK found for identity '{Identity}'", identity);
            await SendHandshakeErrorAsync(e.RemoteEndPoint, "Unknown identity");
            return;
        }

        // Create session with challenge
        var session = new PskSession(identity, psk, _logger);
        session.GenerateChallenge();
        session.AuthenticatedUser = userIdentity;
        _sessions[connectionId] = session;
        _endpointToConnection[e.RemoteEndPoint] = connectionId;

        // Send CHALLENGE
        // Format: [1: MSG_CHALLENGE] [16: challenge nonce]
        var response = new byte[1 + 16];
        response[0] = MSG_CHALLENGE;
        session.Challenge.CopyTo(response.AsSpan(1));

        await _innerTransport.SendAsync(e.RemoteEndPoint, response, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
        _logger.LogDebug("[PSK] Sent CHALLENGE to {Endpoint}", e.RemoteEndPoint);
    }

    private async Task HandleChallengeAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (_options.IsServer)
        {
            _logger.LogWarning("[PSK] Received CHALLENGE but in server mode");
            return;
        }

        // Parse challenge
        // Format: [1: MSG_CHALLENGE] [16: challenge nonce]
        if (e.Data.Length != 17)
        {
            _logger.LogWarning("[PSK] Invalid CHALLENGE message - wrong size");
            return;
        }

        var challenge = e.Data.Slice(1, 16).ToArray();
        _logger.LogDebug("[PSK] Received CHALLENGE from {Endpoint}", e.RemoteEndPoint);

        // Get or create session
        if (!_sessions.TryGetValue(connectionId, out var session))
        {
            if (_options.PskKey == null || string.IsNullOrEmpty(_options.PskIdentity))
            {
                _logger.LogError("[PSK] No PSK credentials configured for client");
                return;
            }

            session = new PskSession(_options.PskIdentity, _options.PskKey, _logger);
            _sessions[connectionId] = session;
            _endpointToConnection[e.RemoteEndPoint] = connectionId;
        }

        // Compute response: HMAC-SHA256(challenge, psk)
        session.SetChallenge(challenge);
        var responseHash = session.ComputeChallengeResponse();

        // Send RESPONSE
        // Format: [1: MSG_RESPONSE] [32: HMAC response]
        var response = new byte[1 + 32];
        response[0] = MSG_RESPONSE;
        responseHash.CopyTo(response.AsSpan(1));

        await _innerTransport.SendAsync(e.RemoteEndPoint, response, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
        _logger.LogDebug("[PSK] Sent RESPONSE to {Endpoint}", e.RemoteEndPoint);

        // Derive session keys and mark as established (client side)
        session.DeriveSessionKeys(isServer: false);
        session.IsEstablished = true;

        _logger.LogInformation("[PSK] Session established with {Endpoint} (client side)", e.RemoteEndPoint);

        // Signal handshake completion to PerformClientHandshakeAsync
        _clientHandshakeCompletion?.TrySetResult(true);

        // Notify connection established
        ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(e.RemoteEndPoint)
        {
            ConnectionId = connectionId
        });
    }

    private async Task HandleResponseAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (!_options.IsServer)
        {
            _logger.LogWarning("[PSK] Received RESPONSE but not in server mode");
            return;
        }

        // Parse response
        // Format: [1: MSG_RESPONSE] [32: HMAC response]
        if (e.Data.Length != 33)
        {
            _logger.LogWarning("[PSK] Invalid RESPONSE message - wrong size");
            return;
        }

        if (!_sessions.TryGetValue(connectionId, out var session))
        {
            _logger.LogWarning("[PSK] Received RESPONSE but no session for {ConnectionId}", connectionId);
            return;
        }

        var receivedHash = e.Data.Slice(1, 32).ToArray();

        // Verify response
        var expectedHash = session.ComputeChallengeResponse();
        if (!CryptographicOperations.FixedTimeEquals(receivedHash, expectedHash))
        {
            _logger.LogWarning("[PSK] RESPONSE verification failed for {Endpoint}", e.RemoteEndPoint);
            await SendHandshakeErrorAsync(e.RemoteEndPoint, "Authentication failed");
            _sessions.TryRemove(connectionId, out _);
            return;
        }

        // Derive session keys and mark as established
        session.DeriveSessionKeys(isServer: true);
        session.IsEstablished = true;

        _logger.LogInformation("[PSK] Session established with {Endpoint} for identity '{Identity}' (server side)",
            e.RemoteEndPoint, session.Identity);

        // Notify connection established
        ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(e.RemoteEndPoint)
        {
            ConnectionId = connectionId
        });
    }

    private void HandleEncryptedMessage(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (!_sessions.TryGetValue(connectionId, out var session) || !session.IsEstablished)
        {
            _logger.LogWarning("[PSK] Received encrypted message but no established session for {ConnectionId}", connectionId);
            return;
        }

        try
        {
            var decrypted = session.Decrypt(e.Data.Span);
            if (decrypted != null)
            {
                // Raise event with decrypted data
                DataReceived?.Invoke(this, new RpcDataReceivedEventArgs(e.RemoteEndPoint, decrypted)
                {
                    ConnectionId = connectionId
                });
            }
            else
            {
                _logger.LogWarning("[PSK] Failed to decrypt message from {Endpoint}", e.RemoteEndPoint);
            }
        }
        catch (CryptographicException ex)
        {
            _logger.LogWarning(ex, "[PSK] Decryption failed for message from {Endpoint}", e.RemoteEndPoint);
        }
    }

    private async Task SendHandshakeErrorAsync(IPEndPoint endpoint, string message)
    {
        var msgBytes = System.Text.Encoding.UTF8.GetBytes(message);
        var packet = new byte[1 + msgBytes.Length];
        packet[0] = MSG_HANDSHAKE_ERROR;
        msgBytes.CopyTo(packet.AsSpan(1));

        await _innerTransport.SendAsync(endpoint, packet, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
    }

    private async Task PerformClientHandshakeAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        _logger.LogDebug("[PSK] Initiating handshake with {Endpoint}", remoteEndpoint);

        // Create TaskCompletionSource to be signaled when handshake completes
        // This avoids race conditions with the async data received callback
        _clientHandshakeCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

        // Send HELLO
        // Format: [1: MSG_HELLO] [4: identity length] [N: identity bytes]
        var identityBytes = System.Text.Encoding.UTF8.GetBytes(_options.PskIdentity!);
        var hello = new byte[1 + 4 + identityBytes.Length];
        hello[0] = MSG_HELLO;
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(1, 4), identityBytes.Length);
        identityBytes.CopyTo(hello.AsSpan(5));

        await _innerTransport.SendAsync(remoteEndpoint, hello, RpcDeliveryMode.ReliableOrdered, cancellationToken);
        _logger.LogDebug("[PSK] Sent HELLO to {Endpoint}", remoteEndpoint);

        // Wait for handshake completion via HandleChallengeAsync callback
        var timeout = TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        try
        {
            await _clientHandshakeCompletion.Task.WaitAsync(cts.Token);
            _logger.LogInformation("[PSK] Handshake completed with {Endpoint}", remoteEndpoint);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"PSK handshake with {remoteEndpoint} timed out after {timeout.TotalMilliseconds}ms");
        }
        finally
        {
            _clientHandshakeCompletion = null;
        }
    }

    private void OnInnerConnectionEstablished(object? sender, RpcConnectionEventArgs e)
    {
        // Don't forward yet - wait for PSK handshake to complete
        _logger.LogDebug("[PSK] Inner transport connection established with {Endpoint}", e.RemoteEndPoint);
    }

    private void OnInnerConnectionClosed(object? sender, RpcConnectionEventArgs e)
    {
        var connectionId = e.ConnectionId ?? e.RemoteEndPoint.ToString();

        if (_sessions.TryRemove(connectionId, out var session))
        {
            session.Dispose();
            _logger.LogInformation("[PSK] Session closed for {Endpoint}", e.RemoteEndPoint);
        }

        // Clean up pass-through tracking
        _passThroughConnections.TryRemove(connectionId, out _);

        _endpointToConnection.TryRemove(e.RemoteEndPoint, out _);
        ConnectionClosed?.Invoke(this, e);
    }

    /// <summary>
    /// Gets the authenticated user for the given connection ID.
    /// Returns null if the connection is anonymous or not found.
    /// </summary>
    public RpcUserIdentity? GetUserForConnection(string connectionId)
    {
        if (_sessions.TryGetValue(connectionId, out var session) && session.IsEstablished)
        {
            return session.AuthenticatedUser;
        }
        return null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        _innerTransport.DataReceived -= OnInnerDataReceived;
        _innerTransport.ConnectionEstablished -= OnInnerConnectionEstablished;
        _innerTransport.ConnectionClosed -= OnInnerConnectionClosed;

        foreach (var session in _sessions.Values)
        {
            session.Dispose();
        }
        _sessions.Clear();

        _innerTransport.Dispose();
    }
}
