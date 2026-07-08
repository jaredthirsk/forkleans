// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

namespace Shooter.ActionServer.Configuration;

/// <summary>
/// Configuration options for cluster security and RPC encryption.
/// </summary>
public class ClusterSecurityOptions
{
    /// <summary>
    /// Configuration section name for binding from appsettings.json.
    /// </summary>
    public const string SectionName = "ClusterSecurity";

    /// <summary>
    /// Whether to enable encryption for ActionServer-to-ActionServer RPC traffic.
    /// When false, connections are authenticated but not encrypted.
    /// Default: false (for development), should be true in production.
    /// </summary>
    public bool EnableActionServerEncryption { get; set; } = false;

    /// <summary>
    /// IP ranges that are considered trusted infrastructure.
    /// Format: CIDR notation (e.g., "192.168.0.0/16").
    /// Default: Well-known private IP ranges.
    /// </summary>
    public string[] TrustedIpRanges { get; set; } = new[]
    {
        "127.0.0.0/8",      // Loopback
        "10.0.0.0/8",       // Class A private
        "172.16.0.0/12",    // Class B private
        "192.168.0.0/16",   // Class C private
        "::1/128",          // IPv6 loopback
        "fc00::/7",         // IPv6 unique local
        "fe80::/10"         // IPv6 link-local
    };

    /// <summary>
    /// Whether to skip encryption for connections from trusted IP ranges.
    /// When true and the connecting IP is in TrustedIpRanges, encryption is skipped
    /// but token authentication still occurs.
    /// Default: true (trust local network), should consider false for high-security environments.
    /// </summary>
    public bool SkipEncryptionForTrustedIpRanges { get; set; } = true;

    /// <summary>
    /// Encryption algorithm for game client connections.
    /// Options: "PSK-AES-256-GCM", "PSK-AES-128-GCM", "none"
    /// Default: "PSK-AES-256-GCM" (but requires client PSK session setup)
    /// Note: "none" allows anonymous clients (current development behavior).
    /// </summary>
    public string ClientEncryptionAlgo { get; set; } = "none";

    /// <summary>
    /// Whether to require token validation even when encryption is disabled.
    /// This ensures ActionServers prove they can reach the Orleans cluster.
    /// Default: true (always verify cluster membership).
    /// </summary>
    public bool RequireTokenValidationWhenUnencrypted { get; set; } = true;

    /// <summary>
    /// Enable verbose logging for security handshakes and authentication.
    /// Default: true (for debugging), should be false in production.
    /// </summary>
    public bool EnableSecurityLogging { get; set; } = true;
}
