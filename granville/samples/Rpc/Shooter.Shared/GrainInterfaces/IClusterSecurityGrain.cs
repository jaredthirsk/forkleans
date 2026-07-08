// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using Orleans;
using Granville.Rpc.Security;
using RpcUserRole = Granville.Rpc.Security.UserRole;

namespace Shooter.Shared.GrainInterfaces;

/// <summary>
/// Singleton grain that manages cluster-wide RPC security tokens.
/// Any component that can reach the Orleans cluster can get a token,
/// proving they are trusted infrastructure (not external clients).
/// </summary>
/// <remarks>
/// This provides a simple trust model: if you can talk to Orleans, you're trusted.
/// The Orleans cluster itself is assumed to be on a secure internal network.
/// </remarks>
[ServerOnly]  // Only servers should access this grain
public interface IClusterSecurityGrain : IGrainWithStringKey
{
    /// <summary>
    /// Gets the cluster RPC token for server-to-server authentication.
    /// This token is generated once per cluster lifetime and shared by all ActionServers.
    /// </summary>
    /// <returns>The cluster RPC token (base64 encoded).</returns>
    Task<string> GetClusterRpcTokenAsync();

    /// <summary>
    /// Gets a PSK session for an ActionServer.
    /// The session includes the shared cluster token and Server role.
    /// </summary>
    /// <param name="serverId">The ActionServer's identifier (e.g., "actionserver-zone-0-0").</param>
    /// <returns>A session with Server role for RPC authentication.</returns>
    Task<ClusterServerSession> GetServerSessionAsync(string serverId);

    /// <summary>
    /// Validates a cluster RPC token.
    /// </summary>
    /// <param name="token">The token to validate.</param>
    /// <returns>True if the token is valid.</returns>
    Task<bool> ValidateClusterTokenAsync(string token);
}

/// <summary>
/// Session information for an ActionServer's RPC connections.
/// </summary>
[GenerateSerializer]
public sealed record ClusterServerSession
{
    /// <summary>
    /// The server's unique identifier.
    /// </summary>
    [Id(0)]
    public required string ServerId { get; init; }

    /// <summary>
    /// The PSK for RPC encryption (base64 encoded).
    /// All ActionServers share the same cluster-wide PSK.
    /// </summary>
    [Id(1)]
    public required string SessionKey { get; init; }

    /// <summary>
    /// The role assigned to this server.
    /// </summary>
    [Id(2)]
    public RpcUserRole Role { get; init; } = RpcUserRole.Server;

    /// <summary>
    /// When the session was created.
    /// </summary>
    [Id(3)]
    public DateTime CreatedAt { get; init; } = DateTime.UtcNow;

    /// <summary>
    /// Gets the session key as raw bytes.
    /// </summary>
    public byte[] GetSessionKeyBytes() => Convert.FromBase64String(SessionKey);
}
