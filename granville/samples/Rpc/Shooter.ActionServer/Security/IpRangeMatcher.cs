// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Net.Sockets;

namespace Shooter.ActionServer.Security;

/// <summary>
/// Utility for matching IP addresses against CIDR ranges.
/// </summary>
public class IpRangeMatcher
{
    private readonly List<CidrRange> _ranges = new();

    /// <summary>
    /// Creates a new IP range matcher with the specified CIDR ranges.
    /// </summary>
    /// <param name="cidrRanges">CIDR ranges in format "192.168.0.0/16".</param>
    public IpRangeMatcher(IEnumerable<string> cidrRanges)
    {
        foreach (var cidr in cidrRanges)
        {
            if (TryParseCidr(cidr, out var range))
            {
                _ranges.Add(range);
            }
        }
    }

    /// <summary>
    /// Checks if the given IP address falls within any of the configured ranges.
    /// </summary>
    /// <param name="ipAddress">The IP address to check.</param>
    /// <returns>True if the IP is in a trusted range.</returns>
    public bool IsInTrustedRange(IPAddress ipAddress)
    {
        if (ipAddress == null)
            return false;

        // Handle IPv4-mapped IPv6 addresses
        if (ipAddress.IsIPv4MappedToIPv6)
        {
            ipAddress = ipAddress.MapToIPv4();
        }

        foreach (var range in _ranges)
        {
            if (range.Contains(ipAddress))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Checks if the given endpoint's IP address falls within any of the configured ranges.
    /// </summary>
    /// <param name="endpoint">The endpoint to check.</param>
    /// <returns>True if the IP is in a trusted range.</returns>
    public bool IsInTrustedRange(IPEndPoint? endpoint)
    {
        return endpoint != null && IsInTrustedRange(endpoint.Address);
    }

    /// <summary>
    /// Checks if the given IP address string falls within any of the configured ranges.
    /// </summary>
    /// <param name="ipString">The IP address string to check.</param>
    /// <returns>True if the IP is in a trusted range.</returns>
    public bool IsInTrustedRange(string? ipString)
    {
        if (string.IsNullOrEmpty(ipString))
            return false;

        // Handle "host:port" format
        var colonIndex = ipString.LastIndexOf(':');
        if (colonIndex > 0 && !ipString.Contains('[')) // IPv4 with port
        {
            ipString = ipString.Substring(0, colonIndex);
        }
        else if (ipString.StartsWith('[') && ipString.Contains("]:")) // IPv6 with port
        {
            var bracketEnd = ipString.IndexOf(']');
            ipString = ipString.Substring(1, bracketEnd - 1);
        }

        if (IPAddress.TryParse(ipString, out var ip))
        {
            return IsInTrustedRange(ip);
        }

        return false;
    }

    private static bool TryParseCidr(string cidr, out CidrRange range)
    {
        range = default;

        if (string.IsNullOrWhiteSpace(cidr))
            return false;

        var parts = cidr.Split('/');
        if (parts.Length != 2)
            return false;

        if (!IPAddress.TryParse(parts[0], out var baseAddress))
            return false;

        if (!int.TryParse(parts[1], out var prefixLength))
            return false;

        var maxPrefix = baseAddress.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
        if (prefixLength < 0 || prefixLength > maxPrefix)
            return false;

        range = new CidrRange(baseAddress, prefixLength);
        return true;
    }

    private readonly struct CidrRange
    {
        private readonly byte[] _baseBytes;
        private readonly byte[] _maskBytes;
        private readonly AddressFamily _addressFamily;

        public CidrRange(IPAddress baseAddress, int prefixLength)
        {
            _addressFamily = baseAddress.AddressFamily;
            _baseBytes = baseAddress.GetAddressBytes();
            _maskBytes = CreateMask(_baseBytes.Length, prefixLength);

            // Apply mask to base address to normalize
            for (int i = 0; i < _baseBytes.Length; i++)
            {
                _baseBytes[i] = (byte)(_baseBytes[i] & _maskBytes[i]);
            }
        }

        public bool Contains(IPAddress address)
        {
            if (address.AddressFamily != _addressFamily)
                return false;

            var addressBytes = address.GetAddressBytes();
            if (addressBytes.Length != _baseBytes.Length)
                return false;

            for (int i = 0; i < _baseBytes.Length; i++)
            {
                if ((addressBytes[i] & _maskBytes[i]) != _baseBytes[i])
                    return false;
            }

            return true;
        }

        private static byte[] CreateMask(int length, int prefixLength)
        {
            var mask = new byte[length];
            var fullBytes = prefixLength / 8;
            var remainingBits = prefixLength % 8;

            for (int i = 0; i < fullBytes && i < length; i++)
            {
                mask[i] = 0xFF;
            }

            if (fullBytes < length && remainingBits > 0)
            {
                mask[fullBytes] = (byte)(0xFF << (8 - remainingBits));
            }

            return mask;
        }
    }
}
