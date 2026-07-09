// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using Granville.Rpc;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Configuration;
using Granville.Rpc.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Shooter.ActionServer.Security;

/// <summary>
/// Transport decorator that provides token-based authentication without encryption.
/// Uses the same handshake protocol as PSK to prove identity, but does not encrypt traffic.
/// This is useful for trusted networks where encryption overhead is not desired.
/// </summary>
/// <remarks>
/// Protocol overview:
/// 1. Client sends: TOKEN_HELLO + Identity (server ID)
/// 2. Server looks up token via callback, sends: TOKEN_CHALLENGE + 16-byte nonce
/// 3. Client computes HMAC(nonce, token), sends: TOKEN_RESPONSE + HMAC
/// 4. Server verifies HMAC, marks connection as authenticated
/// 5. All subsequent messages pass through unencrypted
///
/// This proves the client has the shared cluster token without encrypting all traffic.
/// </remarks>
public class TokenAuthenticatedTransport : IRpcTransport, IConnectionUserAccessor
{
    private readonly IRpcTransport _innerTransport;
    private readonly TokenAuthOptions _options;
    private readonly ILogger<TokenAuthenticatedTransport> _logger;
    private readonly ConcurrentDictionary<string, TokenSession> _sessions = new();
    private readonly ConcurrentDictionary<IPEndPoint, string> _endpointToConnection = new();
    private bool _disposed;

    // Message types for the token auth protocol (different from PSK to avoid conflicts)
    private const byte MSG_TOKEN_HELLO = 0x20;
    private const byte MSG_TOKEN_CHALLENGE = 0x21;
    private const byte MSG_TOKEN_RESPONSE = 0x22;
    private const byte MSG_TOKEN_ACK = 0x23;
    private const byte MSG_TOKEN_REJECT = 0x24;

    public event EventHandler<RpcDataReceivedEventArgs>? DataReceived;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished;
    public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed;

    public TokenAuthenticatedTransport(
        IRpcTransport innerTransport,
        IOptions<TokenAuthOptions> options,
        ILogger<TokenAuthenticatedTransport> logger)
    {
        _innerTransport = innerTransport ?? throw new ArgumentNullException(nameof(innerTransport));
        _options = options?.Value ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        _innerTransport.DataReceived += OnInnerDataReceived;
        _innerTransport.ConnectionEstablished += OnInnerConnectionEstablished;
        _innerTransport.ConnectionClosed += OnInnerConnectionClosed;
    }

    public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[TokenAuth] Starting token-authenticated transport on {Endpoint}", endpoint);
        return _innerTransport.StartAsync(endpoint, cancellationToken);
    }

    public async Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        _logger.LogInformation("[TokenAuth] Connecting to {Endpoint}", remoteEndpoint);

        // First establish the underlying connection
        await _innerTransport.ConnectAsync(remoteEndpoint, cancellationToken);

        // Then perform token handshake
        if (!string.IsNullOrEmpty(_options.TokenIdentity) && _options.TokenKey != null)
        {
            await PerformClientHandshakeAsync(remoteEndpoint, cancellationToken);
        }
        else
        {
            _logger.LogWarning("[TokenAuth] No token credentials configured - connection will be anonymous");
            // Still raise ConnectionEstablished for anonymous connections
            ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(remoteEndpoint)
            {
                ConnectionId = remoteEndpoint.ToString()
            });
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[TokenAuth] Stopping token-authenticated transport");
        _sessions.Clear();
        _endpointToConnection.Clear();
        return _innerTransport.StopAsync(cancellationToken);
    }

    public Task SendAsync(IPEndPoint remoteEndpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
    {
        // No encryption - pass through directly
        return _innerTransport.SendAsync(remoteEndpoint, data, deliveryMode, cancellationToken);
    }

    public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode deliveryMode, CancellationToken cancellationToken)
    {
        // No encryption - pass through directly
        return _innerTransport.SendToConnectionAsync(connectionId, data, deliveryMode, cancellationToken);
    }

    private async void OnInnerDataReceived(object? sender, RpcDataReceivedEventArgs e)
    {
        try
        {
            await ProcessReceivedDataAsync(e);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[TokenAuth] Error processing received data from {Endpoint}", e.RemoteEndPoint);
        }
    }

    private async Task ProcessReceivedDataAsync(RpcDataReceivedEventArgs e)
    {
        if (e.Data.Length == 0)
            return;

        var messageType = e.Data.Span[0];
        var connectionId = e.ConnectionId ?? e.RemoteEndPoint.ToString();

        switch (messageType)
        {
            case MSG_TOKEN_HELLO:
                await HandleHelloAsync(e, connectionId);
                break;

            case MSG_TOKEN_CHALLENGE:
                await HandleChallengeAsync(e, connectionId);
                break;

            case MSG_TOKEN_RESPONSE:
                await HandleResponseAsync(e, connectionId);
                break;

            case MSG_TOKEN_ACK:
                HandleAck(e, connectionId);
                break;

            case MSG_TOKEN_REJECT:
                HandleReject(e, connectionId);
                break;

            default:
                // Not a token auth message - pass through
                // Check if session is established for authenticated connections
                if (_sessions.TryGetValue(connectionId, out var session) && session.IsAuthenticated)
                {
                    // Authenticated - pass through
                    DataReceived?.Invoke(this, e);
                }
                else if (_options.AllowAnonymous)
                {
                    // Allow anonymous traffic
                    DataReceived?.Invoke(this, e);
                }
                else
                {
                    _logger.LogDebug("[TokenAuth] Dropping unauthenticated message from {Endpoint}", e.RemoteEndPoint);
                }
                break;
        }
    }

    private async Task HandleHelloAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (!_options.IsServer)
        {
            _logger.LogWarning("[TokenAuth] Received HELLO but not in server mode");
            return;
        }

        // Parse identity from HELLO message
        // Format: [1: MSG_TOKEN_HELLO] [4: identity length] [N: identity bytes]
        if (e.Data.Length < 5)
        {
            _logger.LogWarning("[TokenAuth] Invalid HELLO message - too short");
            return;
        }

        var identityLength = BinaryPrimitives.ReadInt32LittleEndian(e.Data.Span.Slice(1, 4));
        if (e.Data.Length < 5 + identityLength || identityLength > 256)
        {
            _logger.LogWarning("[TokenAuth] Invalid HELLO message - identity length mismatch");
            return;
        }

        var identity = System.Text.Encoding.UTF8.GetString(e.Data.Span.Slice(5, identityLength));
        _logger.LogDebug("[TokenAuth] Received HELLO from identity '{Identity}'", identity);

        // Look up token for this identity
        byte[]? token = null;
        RpcUserIdentity? userIdentity = null;

        if (_options.TokenLookupWithIdentity != null)
        {
            var lookupResult = await _options.TokenLookupWithIdentity(identity, CancellationToken.None);
            if (lookupResult != null)
            {
                token = lookupResult.Psk;
                userIdentity = lookupResult.User;
            }
        }
        else if (_options.TokenLookup != null)
        {
            token = await _options.TokenLookup(identity, CancellationToken.None);
        }

        if (token == null)
        {
            _logger.LogWarning("[TokenAuth] No token found for identity '{Identity}'", identity);
            await SendRejectAsync(e.RemoteEndPoint, "Unknown identity");
            return;
        }

        // Create session with challenge
        var session = new TokenSession(identity, token);
        session.GenerateChallenge();
        session.AuthenticatedUser = userIdentity;
        _sessions[connectionId] = session;
        _endpointToConnection[e.RemoteEndPoint] = connectionId;

        // Send CHALLENGE
        // Format: [1: MSG_TOKEN_CHALLENGE] [16: challenge nonce]
        var response = new byte[1 + 16];
        response[0] = MSG_TOKEN_CHALLENGE;
        session.Challenge.CopyTo(response.AsSpan(1));

        await _innerTransport.SendAsync(e.RemoteEndPoint, response, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
        _logger.LogDebug("[TokenAuth] Sent CHALLENGE to {Endpoint}", e.RemoteEndPoint);
    }

    private async Task HandleChallengeAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (_options.IsServer)
        {
            _logger.LogWarning("[TokenAuth] Received CHALLENGE but in server mode");
            return;
        }

        // Parse challenge
        // Format: [1: MSG_TOKEN_CHALLENGE] [16: challenge nonce]
        if (e.Data.Length != 17)
        {
            _logger.LogWarning("[TokenAuth] Invalid CHALLENGE message - wrong size");
            return;
        }

        var challenge = e.Data.Slice(1, 16).ToArray();
        _logger.LogDebug("[TokenAuth] Received CHALLENGE from {Endpoint}", e.RemoteEndPoint);

        // Get or create session
        if (!_sessions.TryGetValue(connectionId, out var session))
        {
            if (_options.TokenKey == null || string.IsNullOrEmpty(_options.TokenIdentity))
            {
                _logger.LogError("[TokenAuth] No token credentials configured for client");
                return;
            }

            session = new TokenSession(_options.TokenIdentity, _options.TokenKey);
            _sessions[connectionId] = session;
            _endpointToConnection[e.RemoteEndPoint] = connectionId;
        }

        // Compute response: HMAC-SHA256(challenge, token)
        session.SetChallenge(challenge);
        var responseHash = session.ComputeChallengeResponse();

        // Send RESPONSE
        // Format: [1: MSG_TOKEN_RESPONSE] [32: HMAC response]
        var response = new byte[1 + 32];
        response[0] = MSG_TOKEN_RESPONSE;
        responseHash.CopyTo(response.AsSpan(1));

        await _innerTransport.SendAsync(e.RemoteEndPoint, response, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
        _logger.LogDebug("[TokenAuth] Sent RESPONSE to {Endpoint}", e.RemoteEndPoint);

        // Wait for ACK (don't mark as authenticated until ACK received)
    }

    private async Task HandleResponseAsync(RpcDataReceivedEventArgs e, string connectionId)
    {
        if (!_options.IsServer)
        {
            _logger.LogWarning("[TokenAuth] Received RESPONSE but not in server mode");
            return;
        }

        // Parse response
        // Format: [1: MSG_TOKEN_RESPONSE] [32: HMAC response]
        if (e.Data.Length != 33)
        {
            _logger.LogWarning("[TokenAuth] Invalid RESPONSE message - wrong size");
            return;
        }

        if (!_sessions.TryGetValue(connectionId, out var session))
        {
            _logger.LogWarning("[TokenAuth] Received RESPONSE but no session for {ConnectionId}", connectionId);
            return;
        }

        var receivedHash = e.Data.Slice(1, 32).ToArray();

        // Verify response
        var expectedHash = session.ComputeChallengeResponse();
        if (!CryptographicOperations.FixedTimeEquals(receivedHash, expectedHash))
        {
            _logger.LogWarning("[TokenAuth] RESPONSE verification failed for {Endpoint}", e.RemoteEndPoint);
            await SendRejectAsync(e.RemoteEndPoint, "Authentication failed");
            _sessions.TryRemove(connectionId, out _);
            return;
        }

        // Mark as authenticated
        session.IsAuthenticated = true;

        _logger.LogInformation("[TokenAuth] Authenticated connection from {Endpoint} for identity '{Identity}'",
            e.RemoteEndPoint, session.Identity);

        // Send ACK
        var ack = new byte[] { MSG_TOKEN_ACK };
        await _innerTransport.SendAsync(e.RemoteEndPoint, ack, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);

        // Notify connection established
        ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(e.RemoteEndPoint)
        {
            ConnectionId = connectionId
        });
    }

    private void HandleAck(RpcDataReceivedEventArgs e, string connectionId)
    {
        _logger.LogDebug("[TokenAuth] Received ACK from {Endpoint}", e.RemoteEndPoint);

        if (_sessions.TryGetValue(connectionId, out var session))
        {
            session.IsAuthenticated = true;

            _logger.LogInformation("[TokenAuth] Authentication complete with {Endpoint} (client side)", e.RemoteEndPoint);

            // Notify connection established
            ConnectionEstablished?.Invoke(this, new RpcConnectionEventArgs(e.RemoteEndPoint)
            {
                ConnectionId = connectionId
            });
        }
    }

    private void HandleReject(RpcDataReceivedEventArgs e, string connectionId)
    {
        var message = e.Data.Length > 1
            ? System.Text.Encoding.UTF8.GetString(e.Data.Span.Slice(1))
            : "Unknown reason";

        _logger.LogWarning("[TokenAuth] Authentication rejected by {Endpoint}: {Message}", e.RemoteEndPoint, message);

        _sessions.TryRemove(connectionId, out _);
    }

    private async Task SendRejectAsync(IPEndPoint endpoint, string message)
    {
        var msgBytes = System.Text.Encoding.UTF8.GetBytes(message);
        var packet = new byte[1 + msgBytes.Length];
        packet[0] = MSG_TOKEN_REJECT;
        msgBytes.CopyTo(packet.AsSpan(1));

        await _innerTransport.SendAsync(endpoint, packet, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
    }

    private async Task PerformClientHandshakeAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
    {
        _logger.LogDebug("[TokenAuth] Initiating handshake with {Endpoint}", remoteEndpoint);

        // Send HELLO
        // Format: [1: MSG_TOKEN_HELLO] [4: identity length] [N: identity bytes]
        var identityBytes = System.Text.Encoding.UTF8.GetBytes(_options.TokenIdentity!);
        var hello = new byte[1 + 4 + identityBytes.Length];
        hello[0] = MSG_TOKEN_HELLO;
        BinaryPrimitives.WriteInt32LittleEndian(hello.AsSpan(1, 4), identityBytes.Length);
        identityBytes.CopyTo(hello.AsSpan(5));

        await _innerTransport.SendAsync(remoteEndpoint, hello, RpcDeliveryMode.ReliableOrdered, cancellationToken);
        _logger.LogDebug("[TokenAuth] Sent HELLO to {Endpoint}", remoteEndpoint);

        // Wait for authentication to complete
        var connectionId = remoteEndpoint.ToString();
        var timeout = TimeSpan.FromMilliseconds(_options.HandshakeTimeoutMs);
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline)
        {
            if (_sessions.TryGetValue(connectionId, out var session) && session.IsAuthenticated)
            {
                _logger.LogInformation("[TokenAuth] Handshake completed with {Endpoint}", remoteEndpoint);
                return;
            }
            await Task.Delay(10, cancellationToken);
        }

        throw new TimeoutException($"Token handshake with {remoteEndpoint} timed out after {timeout.TotalMilliseconds}ms");
    }

    private void OnInnerConnectionEstablished(object? sender, RpcConnectionEventArgs e)
    {
        // Don't forward yet - wait for token handshake to complete
        _logger.LogDebug("[TokenAuth] Inner transport connection established with {Endpoint}", e.RemoteEndPoint);
    }

    private void OnInnerConnectionClosed(object? sender, RpcConnectionEventArgs e)
    {
        var connectionId = e.ConnectionId ?? e.RemoteEndPoint.ToString();
        _sessions.TryRemove(connectionId, out _);
        _endpointToConnection.TryRemove(e.RemoteEndPoint, out _);

        ConnectionClosed?.Invoke(this, e);
    }

    /// <summary>
    /// Gets the authenticated user for the given connection ID.
    /// Returns null if the connection is anonymous or not found.
    /// </summary>
    public RpcUserIdentity? GetUserForConnection(string connectionId)
    {
        if (_sessions.TryGetValue(connectionId, out var session) && session.IsAuthenticated)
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

        _sessions.Clear();
        _innerTransport.Dispose();
    }

    /// <summary>
    /// Session state for token authentication.
    /// </summary>
    private class TokenSession
    {
        public string Identity { get; }
        public byte[] Token { get; }
        public byte[] Challenge { get; private set; } = Array.Empty<byte>();
        public bool IsAuthenticated { get; set; }
        public RpcUserIdentity? AuthenticatedUser { get; set; }

        public TokenSession(string identity, byte[] token)
        {
            Identity = identity;
            Token = token;
        }

        public void GenerateChallenge()
        {
            Challenge = new byte[16];
            RandomNumberGenerator.Fill(Challenge);
        }

        public void SetChallenge(byte[] challenge)
        {
            Challenge = challenge;
        }

        public byte[] ComputeChallengeResponse()
        {
            using var hmac = new HMACSHA256(Token);
            return hmac.ComputeHash(Challenge);
        }
    }
}

/// <summary>
/// Configuration options for token authentication.
/// </summary>
public class TokenAuthOptions
{
    /// <summary>
    /// Callback to look up the token for a given identity.
    /// Server-side: Called during handshake to get the token for validation.
    /// </summary>
    public Func<string, CancellationToken, Task<byte[]?>>? TokenLookup { get; set; }

    /// <summary>
    /// Callback to look up token and user info by identity.
    /// Preferred over TokenLookup when user identity info is available.
    /// </summary>
    public Func<string, CancellationToken, Task<PskLookupResult?>>? TokenLookupWithIdentity { get; set; }

    /// <summary>
    /// Client-side: The token identity to present during handshake.
    /// </summary>
    public string? TokenIdentity { get; set; }

    /// <summary>
    /// Client-side: The token to use for authentication.
    /// </summary>
    public byte[]? TokenKey { get; set; }

    /// <summary>
    /// Timeout for handshake in milliseconds.
    /// Default: 5000ms (5 seconds)
    /// </summary>
    public int HandshakeTimeoutMs { get; set; } = 5000;

    /// <summary>
    /// Whether this is a server (listening) or client (connecting) instance.
    /// </summary>
    public bool IsServer { get; set; } = true;

    /// <summary>
    /// Whether to allow anonymous (unauthenticated) connections.
    /// Default: true (allow game clients without tokens)
    /// </summary>
    public bool AllowAnonymous { get; set; } = true;
}

/// <summary>
/// Factory for creating TokenAuthenticatedTransport instances.
/// </summary>
public class TokenAuthenticatedTransportFactory : IRpcTransportFactory
{
    private readonly IRpcTransportFactory _innerFactory;
    private readonly TokenAuthOptions _options;

    public TokenAuthenticatedTransportFactory(IRpcTransportFactory innerFactory, TokenAuthOptions options)
    {
        _innerFactory = innerFactory;
        _options = options;
    }

    public IRpcTransport CreateTransport(IServiceProvider serviceProvider)
    {
        var innerTransport = _innerFactory.CreateTransport(serviceProvider);
        var logger = serviceProvider.GetRequiredService<ILogger<TokenAuthenticatedTransport>>();
        return new TokenAuthenticatedTransport(
            innerTransport,
            Microsoft.Extensions.Options.Options.Create(_options),
            logger);
    }
}
