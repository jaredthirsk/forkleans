// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Granville.Rpc.Security.Transport;

internal enum PskHandshakeMessageType : byte
{
    ClientHello = 1,
    ServerChallenge = 2,
    ClientResponse = 3,
    ServerFinished = 4,
    Error = 255
}

internal enum PskHandshakeError : byte
{
    AuthenticationFailed = 1,
    ProtocolError = 2
}

/// <summary>
/// Canonical codec and transcript primitives for the Granville RPC PSK v2 wire protocol.
/// This is a deliberately small custom protocol; it is not DTLS wire-compatible.
/// </summary>
internal static class PskProtocol
{
    private static readonly byte[] Magic = "GRPS"u8.ToArray();
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    private static readonly byte[] ServerProofLabel = "Granville.Rpc.PSK.v2/server-proof"u8.ToArray();
    private static readonly byte[] ClientProofLabel = "Granville.Rpc.PSK.v2/client-proof"u8.ToArray();
    private static readonly byte[] ServerFinishedLabel = "Granville.Rpc.PSK.v2/server-finished"u8.ToArray();

    internal const byte Version = 2;
    internal const byte EncryptedRecordType = 0x21; // high nibble: v2; low nibble: encrypted record
    internal const int HandshakeHeaderSize = 8;
    internal const int NonceSize = 32;
    internal const int ProofSize = 32;
    internal const int MaxIdentitySize = 256;

    internal static bool LooksLikeProtocol(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty)
        {
            return false;
        }

        if (data[0] == EncryptedRecordType || IsVersionedRecordType(data[0]) || IsLegacyV1Type(data[0]))
        {
            return true;
        }

        var prefixLength = Math.Min(data.Length, Magic.Length);
        return data[..prefixLength].SequenceEqual(Magic.AsSpan(0, prefixLength));
    }

    internal static bool IsEncryptedRecord(ReadOnlySpan<byte> data) =>
        !data.IsEmpty && data[0] == EncryptedRecordType;

    internal static bool TryParseHandshakeFrame(
        ReadOnlySpan<byte> frame,
        out PskHandshakeMessageType messageType,
        out int payloadOffset,
        out int payloadLength)
    {
        messageType = default;
        payloadOffset = 0;
        payloadLength = 0;

        if (frame.Length < HandshakeHeaderSize ||
            !frame[..Magic.Length].SequenceEqual(Magic) ||
            frame[4] != Version)
        {
            return false;
        }

        messageType = (PskHandshakeMessageType)frame[5];
        if (messageType is not PskHandshakeMessageType.ClientHello and
            not PskHandshakeMessageType.ServerChallenge and
            not PskHandshakeMessageType.ClientResponse and
            not PskHandshakeMessageType.ServerFinished and
            not PskHandshakeMessageType.Error)
        {
            return false;
        }

        payloadLength = BinaryPrimitives.ReadUInt16BigEndian(frame.Slice(6, 2));
        payloadOffset = HandshakeHeaderSize;
        return frame.Length == HandshakeHeaderSize + payloadLength;
    }

    internal static byte[] CreateClientHello(string identity, ReadOnlySpan<byte> clientNonce)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (clientNonce.Length != NonceSize)
        {
            throw new ArgumentException($"Client nonce must be {NonceSize} bytes.", nameof(clientNonce));
        }

        var identityBytes = StrictUtf8.GetBytes(identity);
        if (identityBytes.Length is 0 or > MaxIdentitySize)
        {
            throw new ArgumentException(
                $"The UTF-8 PSK identity must contain between 1 and {MaxIdentitySize} bytes.",
                nameof(identity));
        }

        var payload = new byte[NonceSize + sizeof(ushort) + identityBytes.Length];
        clientNonce.CopyTo(payload);
        BinaryPrimitives.WriteUInt16BigEndian(payload.AsSpan(NonceSize, sizeof(ushort)), (ushort)identityBytes.Length);
        identityBytes.CopyTo(payload.AsSpan(NonceSize + sizeof(ushort)));
        CryptographicOperations.ZeroMemory(identityBytes);
        var result = CreateHandshakeFrame(PskHandshakeMessageType.ClientHello, payload);
        CryptographicOperations.ZeroMemory(payload);
        return result;
    }

    internal static bool TryParseClientHello(
        ReadOnlySpan<byte> payload,
        out string identity,
        out byte[] clientNonce)
    {
        identity = string.Empty;
        clientNonce = [];
        if (payload.Length < NonceSize + sizeof(ushort))
        {
            return false;
        }

        var identityLength = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(NonceSize, sizeof(ushort)));
        if (identityLength is 0 or > MaxIdentitySize ||
            payload.Length != NonceSize + sizeof(ushort) + identityLength)
        {
            return false;
        }

        try
        {
            identity = StrictUtf8.GetString(payload.Slice(NonceSize + sizeof(ushort), identityLength));
        }
        catch (DecoderFallbackException)
        {
            return false;
        }

        clientNonce = payload[..NonceSize].ToArray();
        return true;
    }

    internal static byte[] CreateServerChallenge(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverNonce)
    {
        if (serverNonce.Length != NonceSize)
        {
            throw new ArgumentException($"Server nonce must be {NonceSize} bytes.", nameof(serverNonce));
        }

        var payload = new byte[NonceSize + ProofSize];
        serverNonce.CopyTo(payload);
        var result = CreateHandshakeFrame(PskHandshakeMessageType.ServerChallenge, payload);
        var contextHash = ComputeTranscriptHash(clientHello, result.AsSpan(0, HandshakeHeaderSize + NonceSize));
        var proof = ComputeLabeledProof(psk, contextHash, ServerProofLabel);
        proof.CopyTo(result.AsSpan(HandshakeHeaderSize + NonceSize));
        CryptographicOperations.ZeroMemory(payload);
        CryptographicOperations.ZeroMemory(contextHash);
        CryptographicOperations.ZeroMemory(proof);
        return result;
    }

    internal static bool VerifyServerChallenge(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> challengeFrame,
        ReadOnlySpan<byte> payload,
        out byte[] serverNonce)
    {
        serverNonce = [];
        if (payload.Length != NonceSize + ProofSize)
        {
            return false;
        }

        if (challengeFrame.Length != HandshakeHeaderSize + NonceSize + ProofSize ||
            !challengeFrame.Slice(HandshakeHeaderSize, NonceSize + ProofSize).SequenceEqual(payload))
        {
            return false;
        }

        var contextHash = ComputeTranscriptHash(
            clientHello,
            challengeFrame[..(HandshakeHeaderSize + NonceSize)]);
        var expected = ComputeLabeledProof(psk, contextHash, ServerProofLabel);
        var valid = CryptographicOperations.FixedTimeEquals(expected, payload[NonceSize..]);
        CryptographicOperations.ZeroMemory(contextHash);
        CryptographicOperations.ZeroMemory(expected);

        if (valid)
        {
            serverNonce = payload[..NonceSize].ToArray();
        }

        return valid;
    }

    internal static byte[] CreateClientResponse(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverChallenge)
    {
        var transcriptHash = ComputeTranscriptHash(clientHello, serverChallenge);
        var proof = ComputeLabeledProof(psk, transcriptHash, ClientProofLabel);
        var result = CreateHandshakeFrame(PskHandshakeMessageType.ClientResponse, proof);
        CryptographicOperations.ZeroMemory(transcriptHash);
        CryptographicOperations.ZeroMemory(proof);
        return result;
    }

    internal static bool VerifyClientResponse(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverChallenge,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length != ProofSize)
        {
            return false;
        }

        var transcriptHash = ComputeTranscriptHash(clientHello, serverChallenge);
        var expected = ComputeLabeledProof(psk, transcriptHash, ClientProofLabel);
        var valid = CryptographicOperations.FixedTimeEquals(expected, payload);
        CryptographicOperations.ZeroMemory(transcriptHash);
        CryptographicOperations.ZeroMemory(expected);
        return valid;
    }

    internal static byte[] CreateServerFinished(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverChallenge,
        ReadOnlySpan<byte> clientResponse)
    {
        var transcriptHash = ComputeTranscriptHash(clientHello, serverChallenge, clientResponse);
        var confirmation = ComputeLabeledProof(psk, transcriptHash, ServerFinishedLabel);
        var result = CreateHandshakeFrame(PskHandshakeMessageType.ServerFinished, confirmation);
        CryptographicOperations.ZeroMemory(transcriptHash);
        CryptographicOperations.ZeroMemory(confirmation);
        return result;
    }

    internal static bool VerifyServerFinished(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverChallenge,
        ReadOnlySpan<byte> clientResponse,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length != ProofSize)
        {
            return false;
        }

        var transcriptHash = ComputeTranscriptHash(clientHello, serverChallenge, clientResponse);
        var expected = ComputeLabeledProof(psk, transcriptHash, ServerFinishedLabel);
        var valid = CryptographicOperations.FixedTimeEquals(expected, payload);
        CryptographicOperations.ZeroMemory(transcriptHash);
        CryptographicOperations.ZeroMemory(expected);
        return valid;
    }

    internal static byte[] CreateError(PskHandshakeError error) =>
        CreateHandshakeFrame(PskHandshakeMessageType.Error, [(byte)error]);

    internal static byte[] ComputeTrafficTranscript(
        ReadOnlySpan<byte> clientHello,
        ReadOnlySpan<byte> serverChallenge,
        ReadOnlySpan<byte> clientResponse,
        ReadOnlySpan<byte> serverFinished) =>
        ComputeTranscriptHash(clientHello, serverChallenge, clientResponse, serverFinished);

    internal static byte[] CreateHandshakeFrame(
        PskHandshakeMessageType messageType,
        ReadOnlySpan<byte> payload)
    {
        if (payload.Length > ushort.MaxValue)
        {
            throw new ArgumentOutOfRangeException(nameof(payload));
        }

        var frame = new byte[HandshakeHeaderSize + payload.Length];
        Magic.CopyTo(frame, 0);
        frame[4] = Version;
        frame[5] = (byte)messageType;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(6, 2), (ushort)payload.Length);
        payload.CopyTo(frame.AsSpan(HandshakeHeaderSize));

        return frame;
    }

    private static bool IsVersionedRecordType(byte value) =>
        (value & 0x0F) == 1 && (value >> 4) != 0;

    private static bool IsLegacyV1Type(byte value) => value is 0x01 or 0x02 or 0x03 or 0x10 or 0xFF;

    private static byte[] ComputeLabeledProof(
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> transcriptHash,
        ReadOnlySpan<byte> label)
    {
        byte[]? privatePsk = null;
        byte[]? privateTranscript = null;
        byte[]? privateLabel = null;
        byte[]? proofKey = null;
        try
        {
            privatePsk = psk.ToArray();
            privateTranscript = transcriptHash.ToArray();
            privateLabel = label.ToArray();
            proofKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                privatePsk,
                ProofSize,
                privateTranscript,
                privateLabel);
            return HMACSHA256.HashData(proofKey, privateTranscript);
        }
        finally
        {
            ZeroIfPresent(privatePsk);
            ZeroIfPresent(privateTranscript);
            ZeroIfPresent(privateLabel);
            ZeroIfPresent(proofKey);
        }
    }

    private static void ZeroIfPresent(byte[]? value)
    {
        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    private static byte[] ComputeTranscriptHash(ReadOnlySpan<byte> first, ReadOnlySpan<byte> second)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(first);
        hash.AppendData(second);
        return hash.GetHashAndReset();
    }

    private static byte[] ComputeTranscriptHash(
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(first);
        hash.AppendData(second);
        hash.AppendData(third);
        return hash.GetHashAndReset();
    }

    private static byte[] ComputeTranscriptHash(
        ReadOnlySpan<byte> first,
        ReadOnlySpan<byte> second,
        ReadOnlySpan<byte> third,
        ReadOnlySpan<byte> fourth)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(first);
        hash.AppendData(second);
        hash.AppendData(third);
        hash.AppendData(fourth);
        return hash.GetHashAndReset();
    }
}
