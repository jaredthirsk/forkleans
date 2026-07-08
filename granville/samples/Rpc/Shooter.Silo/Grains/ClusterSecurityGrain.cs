// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Orleans;
using Shooter.Shared.GrainInterfaces;
using Granville.Rpc.Security;

namespace Shooter.Silo.Grains;

/// <summary>
/// Singleton grain that manages cluster-wide RPC security.
/// Generates and stores a shared token that proves cluster membership.
/// </summary>
public class ClusterSecurityGrain : Grain, IClusterSecurityGrain
{
    private readonly ILogger<ClusterSecurityGrain> _logger;

    /// <summary>
    /// The cluster-wide PSK token (256-bit, base64 encoded).
    /// Generated once and reused for the lifetime of the grain.
    /// </summary>
    private string? _clusterToken;

    /// <summary>
    /// Lock for thread-safe token generation.
    /// </summary>
    private readonly object _tokenLock = new();

    public ClusterSecurityGrain(ILogger<ClusterSecurityGrain> logger)
    {
        _logger = logger;
    }

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[ClusterSecurity] Cluster security grain activated");
        return base.OnActivateAsync(cancellationToken);
    }

    public Task<string> GetClusterRpcTokenAsync()
    {
        EnsureTokenGenerated();
        return Task.FromResult(_clusterToken!);
    }

    public Task<ClusterServerSession> GetServerSessionAsync(string serverId)
    {
        EnsureTokenGenerated();

        var session = new ClusterServerSession
        {
            ServerId = serverId,
            SessionKey = _clusterToken!,
            // Role defaults to UserRole.Server
            CreatedAt = DateTime.UtcNow
        };

        _logger.LogInformation(
            "[ClusterSecurity] Created server session for {ServerId} with Server role",
            serverId);

        return Task.FromResult(session);
    }

    public Task<bool> ValidateClusterTokenAsync(string token)
    {
        if (string.IsNullOrEmpty(_clusterToken))
        {
            return Task.FromResult(false);
        }

        // Constant-time comparison to prevent timing attacks
        var isValid = CryptographicOperations.FixedTimeEquals(
            Convert.FromBase64String(token),
            Convert.FromBase64String(_clusterToken));

        return Task.FromResult(isValid);
    }

    private void EnsureTokenGenerated()
    {
        if (_clusterToken != null)
            return;

        lock (_tokenLock)
        {
            if (_clusterToken != null)
                return;

            // Generate a 256-bit (32-byte) cryptographically secure token
            var tokenBytes = new byte[32];
            RandomNumberGenerator.Fill(tokenBytes);
            _clusterToken = Convert.ToBase64String(tokenBytes);

            _logger.LogInformation(
                "[ClusterSecurity] Generated new cluster RPC token (first 8 chars): {TokenPrefix}...",
                _clusterToken[..8]);
        }
    }
}
