using System;
using System.Text;
using Orleans.Runtime;

namespace Granville.Rpc.Protocol;

/// <summary>
/// Creates and validates RPC observer ids using Orleans' public client-observer address shape.
/// </summary>
public static class RpcObserverId
{
    /// <summary>
    /// Separates the client identity from the client-scoped observer identity.
    /// </summary>
    public const char SegmentSeparator = '+';

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>
    /// Creates a new observer id owned by <paramref name="clientId"/>.
    /// </summary>
    public static GrainId Create(string clientId)
    {
        ValidateClientId(clientId);
        return GrainId.Create(
            GrainTypePrefix.ClientGrainType,
            IdSpan.Create($"{clientId}{SegmentSeparator}{Guid.NewGuid():N}"));
    }

    /// <summary>
    /// Parses an RPC observer id into its client and observer-scope segments.
    /// </summary>
    public static bool TryParse(GrainId grainId, out string clientId, out string observerScope)
    {
        clientId = string.Empty;
        observerScope = string.Empty;

        if (!grainId.Type.Equals(GrainTypePrefix.ClientGrainType))
        {
            return false;
        }

        var key = grainId.Key.AsSpan();
        var separator = key.IndexOf((byte)SegmentSeparator);
        if (separator <= 0 || separator == key.Length - 1 || key[(separator + 1)..].IndexOf((byte)SegmentSeparator) >= 0)
        {
            return false;
        }

        try
        {
            clientId = StrictUtf8.GetString(key[..separator]);
            observerScope = StrictUtf8.GetString(key[(separator + 1)..]);
            return clientId.Length > 0 && observerScope.Length > 0;
        }
        catch (DecoderFallbackException)
        {
            clientId = string.Empty;
            observerScope = string.Empty;
            return false;
        }
    }

    /// <summary>
    /// Returns whether <paramref name="grainId"/> is a well-formed observer id owned by
    /// <paramref name="expectedClientId"/>.
    /// </summary>
    public static bool IsOwnedBy(GrainId grainId, string expectedClientId)
        => TryParse(grainId, out var clientId, out _)
           && string.Equals(clientId, expectedClientId, StringComparison.Ordinal);

    /// <summary>
    /// Validates a configured client identity for use in observer addresses.
    /// </summary>
    public static void ValidateClientId(string clientId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        if (clientId.Contains(SegmentSeparator, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"RPC client ids cannot contain the observer segment separator '{SegmentSeparator}'.",
                nameof(clientId));
        }
    }
}
