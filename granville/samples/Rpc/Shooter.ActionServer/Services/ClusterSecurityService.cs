// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans;
using Shooter.Shared.GrainInterfaces;
using Shooter.ActionServer.Configuration;
using Shooter.ActionServer.Security;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Configuration;

namespace Shooter.ActionServer.Services;

/// <summary>
/// Describes what type of security to use for a connection.
/// </summary>
public enum ConnectionSecurityMode
{
    /// <summary>
    /// No security - anonymous connection.
    /// </summary>
    None,

    /// <summary>
    /// Token authentication only - validates cluster membership but no encryption.
    /// </summary>
    TokenOnly,

    /// <summary>
    /// Full PSK encryption with authentication.
    /// </summary>
    Encrypted
}

/// <summary>
/// Service that manages cluster security token for server-to-server RPC authentication.
/// Fetches the shared cluster token from Orleans on startup and makes it available
/// for both validating incoming connections and authenticating outgoing connections.
/// </summary>
public class ClusterSecurityService : IHostedService
{
    private readonly ILogger<ClusterSecurityService> _logger;
    private readonly IClusterClient _clusterClient;
    private readonly ClusterSecurityOptions _options;
    private readonly IpRangeMatcher _ipRangeMatcher;
    private readonly string _serverId;

    private ClusterServerSession? _serverSession;
    private readonly TaskCompletionSource _initialized = new();

    /// <summary>
    /// Identity prefix used for cluster server authentication.
    /// Format: "cluster-server:{serverId}"
    /// </summary>
    public const string ClusterServerIdentityPrefix = "cluster-server:";

    /// <summary>
    /// Gets the server session containing the cluster PSK and Server role.
    /// </summary>
    public ClusterServerSession? ServerSession => _serverSession;

    /// <summary>
    /// Gets the server ID for this ActionServer.
    /// </summary>
    public string ServerId => _serverId;

    /// <summary>
    /// Gets whether the service has been initialized with a cluster token.
    /// </summary>
    public bool IsInitialized => _serverSession != null;

    /// <summary>
    /// Gets the security options.
    /// </summary>
    public ClusterSecurityOptions Options => _options;

    /// <summary>
    /// Waits for the service to be initialized with the cluster token.
    /// </summary>
    public Task WaitForInitializationAsync(CancellationToken cancellationToken = default)
    {
        return _initialized.Task.WaitAsync(cancellationToken);
    }

    public ClusterSecurityService(
        ILogger<ClusterSecurityService> logger,
        IClusterClient clusterClient,
        IOptions<ClusterSecurityOptions> options)
    {
        _logger = logger;
        _clusterClient = clusterClient;
        _options = options.Value;
        _ipRangeMatcher = new IpRangeMatcher(_options.TrustedIpRanges);

        // Generate a unique server ID based on instance
        var instanceId = Environment.GetEnvironmentVariable("ASPIRE_INSTANCE_ID") ?? "0";
        _serverId = $"actionserver-{instanceId}";

        LogSecurityConfiguration();
    }

    private void LogSecurityConfiguration()
    {
        _logger.LogInformation("[ClusterSecurity] Configuration:");
        _logger.LogInformation("[ClusterSecurity]   EnableActionServerEncryption: {Value}", _options.EnableActionServerEncryption);
        _logger.LogInformation("[ClusterSecurity]   SkipEncryptionForTrustedIpRanges: {Value}", _options.SkipEncryptionForTrustedIpRanges);
        _logger.LogInformation("[ClusterSecurity]   TrustedIpRanges: [{Ranges}]", string.Join(", ", _options.TrustedIpRanges));
        _logger.LogInformation("[ClusterSecurity]   ClientEncryptionAlgo: {Value}", _options.ClientEncryptionAlgo);
        _logger.LogInformation("[ClusterSecurity]   RequireTokenValidationWhenUnencrypted: {Value}", _options.RequireTokenValidationWhenUnencrypted);
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[ClusterSecurity] Starting cluster security service for server {ServerId}", _serverId);

        try
        {
            // Wait a bit for Orleans client to connect
            // The OrleansStartupDelayService handles the main delay, but we might need a small additional wait
            await Task.Delay(500, cancellationToken);

            // Get the cluster security grain
            var securityGrain = _clusterClient.GetGrain<IClusterSecurityGrain>("cluster-security");

            // Get our server session with the cluster PSK
            _serverSession = await securityGrain.GetServerSessionAsync(_serverId);

            _logger.LogInformation(
                "[ClusterSecurity] Obtained cluster session for server {ServerId} with role {Role}",
                _serverId,
                _serverSession.Role);

            // Signal that we're initialized
            _initialized.TrySetResult();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ClusterSecurity] Failed to obtain cluster security token");
            _initialized.TrySetException(ex);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("[ClusterSecurity] Stopping cluster security service");
        return Task.CompletedTask;
    }

    /// <summary>
    /// Gets the PSK identity string for this server to use when connecting to other ActionServers.
    /// </summary>
    public string GetPskIdentity()
    {
        return $"{ClusterServerIdentityPrefix}{_serverId}";
    }

    /// <summary>
    /// Gets the PSK key bytes for this server to use when connecting to other ActionServers.
    /// </summary>
    public byte[]? GetPskKeyBytes()
    {
        return _serverSession?.GetSessionKeyBytes();
    }

    /// <summary>
    /// PSK lookup callback for validating incoming server connections.
    /// This should be configured on the RPC server's PSK options.
    /// </summary>
    /// <param name="identity">The PSK identity from the connecting client.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>PSK lookup result with key and user identity, or null if invalid.</returns>
    public async Task<PskLookupResult?> PskLookupAsync(string identity, CancellationToken cancellationToken)
    {
        // Check if this is a cluster server identity
        if (identity.StartsWith(ClusterServerIdentityPrefix))
        {
            var connectingServerId = identity.Substring(ClusterServerIdentityPrefix.Length);
            _logger.LogDebug("[ClusterSecurity] PSK lookup for cluster server: {ServerId}", connectingServerId);

            // Validate that we have the cluster token
            if (_serverSession == null)
            {
                _logger.LogWarning("[ClusterSecurity] PSK lookup failed - not initialized");
                return null;
            }

            // All cluster servers share the same PSK
            var result = new PskLookupResult
            {
                Psk = _serverSession.GetSessionKeyBytes(),
                User = new RpcUserIdentity
                {
                    UserId = connectingServerId,
                    UserName = $"Server:{connectingServerId}",
                    Role = Granville.Rpc.Security.UserRole.Server
                }
            };

            _logger.LogDebug("[ClusterSecurity] PSK lookup success for {ServerId} - assigning Server role", connectingServerId);
            return result;
        }

        // Check if this is a player identity
        if (identity.StartsWith(PlayerIdentityPrefix))
        {
            var playerId = identity.Substring(PlayerIdentityPrefix.Length);
            _logger.LogDebug("[ClusterSecurity] PSK lookup for player: {PlayerId}", playerId);

            try
            {
                // Get the player's session from Orleans
                var sessionGrain = _clusterClient.GetGrain<IPlayerSessionGrain>(playerId);
                var session = await sessionGrain.GetSessionAsync();

                if (session == null || !session.IsValid)
                {
                    _logger.LogWarning("[ClusterSecurity] PSK lookup failed for player {PlayerId} - no valid session", playerId);
                    return null;
                }

                var result = new PskLookupResult
                {
                    Psk = session.GetSessionKeyBytes(),
                    User = new RpcUserIdentity
                    {
                        UserId = playerId,
                        UserName = session.PlayerName,
                        Role = MapPlayerRoleToRpcRole(session.Role)
                    }
                };

                _logger.LogDebug("[ClusterSecurity] PSK lookup success for player {PlayerId} ({PlayerName}) - role: {Role}",
                    playerId, session.PlayerName, session.Role);
                return result;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[ClusterSecurity] Error looking up player session for {PlayerId}", playerId);
                return null;
            }
        }

        _logger.LogDebug("[ClusterSecurity] PSK lookup - unknown identity format: {Identity}", identity);
        return null;
    }

    /// <summary>
    /// Player identity prefix for PSK lookup.
    /// </summary>
    private const string PlayerIdentityPrefix = "player:";

    /// <summary>
    /// Maps the Shooter UserRole to the Granville RPC UserRole.
    /// </summary>
    private static Granville.Rpc.Security.UserRole MapPlayerRoleToRpcRole(Shooter.Shared.GrainInterfaces.UserRole playerRole)
    {
        return playerRole switch
        {
            Shooter.Shared.GrainInterfaces.UserRole.Guest => Granville.Rpc.Security.UserRole.Guest,
            Shooter.Shared.GrainInterfaces.UserRole.User => Granville.Rpc.Security.UserRole.User,
            Shooter.Shared.GrainInterfaces.UserRole.Server => Granville.Rpc.Security.UserRole.Server,
            Shooter.Shared.GrainInterfaces.UserRole.Admin => Granville.Rpc.Security.UserRole.Admin,
            _ => Granville.Rpc.Security.UserRole.Guest
        };
    }

    /// <summary>
    /// Determines what security mode to use for connecting to a given IP address.
    /// </summary>
    /// <param name="targetIp">The target IP address or endpoint string.</param>
    /// <returns>The security mode to use.</returns>
    public ConnectionSecurityMode GetSecurityModeForConnection(string targetIp)
    {
        // If encryption is enabled
        if (_options.EnableActionServerEncryption)
        {
            // Check if we should skip encryption for trusted IPs
            if (_options.SkipEncryptionForTrustedIpRanges && _ipRangeMatcher.IsInTrustedRange(targetIp))
            {
                _logger.LogDebug("[ClusterSecurity] Target {Ip} is in trusted range - using token-only authentication", targetIp);
                return _options.RequireTokenValidationWhenUnencrypted
                    ? ConnectionSecurityMode.TokenOnly
                    : ConnectionSecurityMode.None;
            }

            _logger.LogDebug("[ClusterSecurity] Using full encryption for {Ip}", targetIp);
            return ConnectionSecurityMode.Encrypted;
        }
        else
        {
            // Encryption disabled - use token-only or none
            _logger.LogDebug("[ClusterSecurity] Encryption disabled - using token-only authentication for {Ip}", targetIp);
            return _options.RequireTokenValidationWhenUnencrypted
                ? ConnectionSecurityMode.TokenOnly
                : ConnectionSecurityMode.None;
        }
    }

    /// <summary>
    /// Determines what security mode to use for connecting to a given IP endpoint.
    /// </summary>
    /// <param name="endpoint">The target endpoint.</param>
    /// <returns>The security mode to use.</returns>
    public ConnectionSecurityMode GetSecurityModeForConnection(IPEndPoint endpoint)
    {
        return GetSecurityModeForConnection(endpoint.Address.ToString());
    }

    /// <summary>
    /// Checks if the given IP is in a trusted range.
    /// </summary>
    /// <param name="ipAddress">The IP address to check.</param>
    /// <returns>True if in trusted range.</returns>
    public bool IsInTrustedRange(string ipAddress)
    {
        return _ipRangeMatcher.IsInTrustedRange(ipAddress);
    }

    /// <summary>
    /// Checks if the given endpoint is in a trusted range.
    /// </summary>
    /// <param name="endpoint">The endpoint to check.</param>
    /// <returns>True if in trusted range.</returns>
    public bool IsInTrustedRange(IPEndPoint? endpoint)
    {
        return _ipRangeMatcher.IsInTrustedRange(endpoint);
    }

    /// <summary>
    /// Gets the security mode to use for the RPC server (accepting incoming connections).
    /// </summary>
    /// <returns>The security mode for the server.</returns>
    public ConnectionSecurityMode GetServerSecurityMode()
    {
        // Server always needs to support whatever clients might send
        // If encryption is enabled, we need to handle encrypted connections
        // We'll configure the server to accept both encrypted and token-only based on config
        if (_options.EnableActionServerEncryption && !_options.SkipEncryptionForTrustedIpRanges)
        {
            return ConnectionSecurityMode.Encrypted;
        }

        // If skipping encryption for trusted IPs or encryption disabled, use token-only
        // (The server transport will still accept both)
        return _options.RequireTokenValidationWhenUnencrypted
            ? ConnectionSecurityMode.TokenOnly
            : ConnectionSecurityMode.None;
    }

    /// <summary>
    /// Gets the security mode for game clients based on ClientEncryptionAlgo setting.
    /// </summary>
    /// <returns>The security mode for clients.</returns>
    public ConnectionSecurityMode GetClientSecurityMode()
    {
        return _options.ClientEncryptionAlgo.ToLowerInvariant() switch
        {
            "none" => ConnectionSecurityMode.None,
            "psk-aes-256-gcm" or "psk-aes-128-gcm" => ConnectionSecurityMode.Encrypted,
            _ => ConnectionSecurityMode.None
        };
    }
}
