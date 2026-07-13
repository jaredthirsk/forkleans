// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace Granville.Rpc.Security.Transport;

internal enum PskDecryptResult
{
    Success,
    InvalidRecord,
    Replay,
    AuthenticationFailed
}

/// <summary>
/// Established, directional cryptographic state for one mutually authenticated PSK session.
/// The cached AES-GCM instances and caller-owned buffers keep the steady-state record path
/// allocation-free.
/// </summary>
internal sealed class PskSession : IDisposable
{
    private static readonly byte[] ClientTrafficKeyLabel = "Granville.Rpc.PSK.v2/client-traffic-key"u8.ToArray();
    private static readonly byte[] ServerTrafficKeyLabel = "Granville.Rpc.PSK.v2/server-traffic-key"u8.ToArray();
    private static readonly byte[] ClientNonceBaseLabel = "Granville.Rpc.PSK.v2/client-nonce-base"u8.ToArray();
    private static readonly byte[] ServerNonceBaseLabel = "Granville.Rpc.PSK.v2/server-nonce-base"u8.ToArray();

    internal const int NonceSize = 12;
    internal const int TagSize = 16;
    internal const int KeySize = 32;
    internal const int SequenceSize = 8;
    internal const int RecordHeaderSize = 1 + SequenceSize;
    internal const int RecordOverhead = RecordHeaderSize + TagSize;

    private readonly object _sendLock = new();
    private readonly object _receiveLock = new();
    private readonly byte[] _encryptKey;
    private readonly byte[] _decryptKey;
    private readonly byte[] _encryptNonceBase;
    private readonly byte[] _decryptNonceBase;
    private readonly ulong[] _replayBitmap;
    private readonly int _replayWindowSize;
    private readonly AesGcm _encryptor;
    private readonly AesGcm _decryptor;

    private ulong _sendSequence;
    private ulong _highestReceivedSequence;
    private bool _disposed;

    internal string Identity { get; }
    internal RpcUserIdentity? AuthenticatedUser { get; }

    internal PskSession(
        string identity,
        RpcUserIdentity? authenticatedUser,
        ReadOnlySpan<byte> psk,
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> transcriptHash,
        bool isServer,
        int replayWindowSize)
    {
        ArgumentNullException.ThrowIfNull(identity);
        if (psk.Length < 16)
        {
            throw new ArgumentException("PSK must be at least 16 bytes.", nameof(psk));
        }

        if (clientNonce.Length != PskProtocol.NonceSize || serverNonce.Length != PskProtocol.NonceSize)
        {
            throw new ArgumentException("Handshake nonce length is invalid.");
        }

        if (transcriptHash.Length != 32)
        {
            throw new ArgumentException("Transcript hash must be SHA-256 sized.", nameof(transcriptHash));
        }

        if (replayWindowSize is < 1 or > 4096)
        {
            throw new ArgumentOutOfRangeException(nameof(replayWindowSize), "Replay window must be between 1 and 4096 packets.");
        }

        Identity = identity;
        AuthenticatedUser = authenticatedUser;
        _replayWindowSize = replayWindowSize;
        _replayBitmap = new ulong[(replayWindowSize + 63) / 64];

        byte[]? privatePsk = null;
        byte[]? privateClientNonce = null;
        byte[]? privateServerNonce = null;
        byte[]? salt = null;
        byte[]? clientKey = null;
        byte[]? serverKey = null;
        byte[]? clientNonceBase = null;
        byte[]? serverNonceBase = null;
        var completed = false;
        AesGcm? createdEncryptor = null;
        AesGcm? createdDecryptor = null;
        try
        {
            privatePsk = psk.ToArray();
            privateClientNonce = clientNonce.ToArray();
            privateServerNonce = serverNonce.ToArray();
            salt = BuildSessionSalt(privateClientNonce, privateServerNonce, transcriptHash);

            clientKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, privatePsk, KeySize, salt, ClientTrafficKeyLabel);
            serverKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, privatePsk, KeySize, salt, ServerTrafficKeyLabel);
            clientNonceBase = HKDF.DeriveKey(HashAlgorithmName.SHA256, privatePsk, NonceSize, salt, ClientNonceBaseLabel);
            serverNonceBase = HKDF.DeriveKey(HashAlgorithmName.SHA256, privatePsk, NonceSize, salt, ServerNonceBaseLabel);

            if (isServer)
            {
                _encryptKey = serverKey;
                _decryptKey = clientKey;
                _encryptNonceBase = serverNonceBase;
                _decryptNonceBase = clientNonceBase;
            }
            else
            {
                _encryptKey = clientKey;
                _decryptKey = serverKey;
                _encryptNonceBase = clientNonceBase;
                _decryptNonceBase = serverNonceBase;
            }

            createdEncryptor = new AesGcm(_encryptKey, TagSize);
            createdDecryptor = new AesGcm(_decryptKey, TagSize);
            _encryptor = createdEncryptor;
            _decryptor = createdDecryptor;
            completed = true;
        }
        finally
        {
            ZeroIfPresent(privatePsk);
            ZeroIfPresent(privateClientNonce);
            ZeroIfPresent(privateServerNonce);
            ZeroIfPresent(salt);
            if (!completed)
            {
                createdEncryptor?.Dispose();
                createdDecryptor?.Dispose();
                ZeroIfPresent(clientKey);
                ZeroIfPresent(serverKey);
                ZeroIfPresent(clientNonceBase);
                ZeroIfPresent(serverNonceBase);
            }
        }
    }

    internal static int GetRecordSize(int plaintextLength)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(plaintextLength);
        return checked(RecordOverhead + plaintextLength);
    }

    internal static int GetPlaintextSize(int recordLength) =>
        recordLength >= RecordOverhead ? recordLength - RecordOverhead : -1;

    internal int Encrypt(ReadOnlySpan<byte> plaintext, Span<byte> destination)
    {
        if (destination.Length < GetRecordSize(plaintext.Length))
        {
            throw new ArgumentException("Destination is too small for the encrypted record.", nameof(destination));
        }

        lock (_sendLock)
        {
            ThrowIfDisposed();
            if (_sendSequence == ulong.MaxValue)
            {
                throw new CryptographicException("PSK record sequence exhausted; establish a new session before sending more data.");
            }

            var sequence = ++_sendSequence;
            var record = destination[..GetRecordSize(plaintext.Length)];
            record[0] = PskProtocol.EncryptedRecordType;
            BinaryPrimitives.WriteUInt64BigEndian(record.Slice(1, SequenceSize), sequence);

            Span<byte> nonce = stackalloc byte[NonceSize];
            CreateNonce(_encryptNonceBase, sequence, nonce);
            var ciphertext = record.Slice(RecordHeaderSize, plaintext.Length);
            var tag = record.Slice(RecordHeaderSize + plaintext.Length, TagSize);
            try
            {
                _encryptor.Encrypt(nonce, plaintext, ciphertext, tag, record[..RecordHeaderSize]);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(nonce);
            }

            return record.Length;
        }
    }

    internal PskDecryptResult TryDecrypt(
        ReadOnlySpan<byte> record,
        Span<byte> plaintext,
        out int plaintextLength)
    {
        plaintextLength = 0;
        var expectedPlaintextLength = GetPlaintextSize(record.Length);
        if (expectedPlaintextLength < 0 ||
            plaintext.Length < expectedPlaintextLength ||
            record[0] != PskProtocol.EncryptedRecordType)
        {
            return PskDecryptResult.InvalidRecord;
        }

        var sequence = BinaryPrimitives.ReadUInt64BigEndian(record.Slice(1, SequenceSize));
        if (sequence == 0)
        {
            return PskDecryptResult.InvalidRecord;
        }

        lock (_receiveLock)
        {
            ThrowIfDisposed();
            if (IsReplay(sequence))
            {
                return PskDecryptResult.Replay;
            }

            Span<byte> nonce = stackalloc byte[NonceSize];
            CreateNonce(_decryptNonceBase, sequence, nonce);
            var ciphertext = record.Slice(RecordHeaderSize, expectedPlaintextLength);
            var tag = record[^TagSize..];

            try
            {
                _decryptor.Decrypt(
                    nonce,
                    ciphertext,
                    tag,
                    plaintext[..expectedPlaintextLength],
                    record[..RecordHeaderSize]);
            }
            catch (CryptographicException)
            {
                if (expectedPlaintextLength > 0)
                {
                    CryptographicOperations.ZeroMemory(plaintext[..expectedPlaintextLength]);
                }

                return PskDecryptResult.AuthenticationFailed;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(nonce);
            }

            AcceptSequence(sequence);
            plaintextLength = expectedPlaintextLength;
            return PskDecryptResult.Success;
        }
    }

    private bool IsReplay(ulong sequence)
    {
        if (_highestReceivedSequence == 0 || sequence > _highestReceivedSequence)
        {
            return false;
        }

        var distance = _highestReceivedSequence - sequence;
        if (distance >= (ulong)_replayWindowSize)
        {
            return true;
        }

        var word = (int)(distance / 64);
        var bit = (int)(distance % 64);
        return (_replayBitmap[word] & (1UL << bit)) != 0;
    }

    private void AcceptSequence(ulong sequence)
    {
        if (_highestReceivedSequence == 0)
        {
            _highestReceivedSequence = sequence;
            _replayBitmap[0] = 1;
            return;
        }

        if (sequence > _highestReceivedSequence)
        {
            var advance = sequence - _highestReceivedSequence;
            ShiftReplayWindow(advance);
            _highestReceivedSequence = sequence;
            _replayBitmap[0] |= 1;
            return;
        }

        var distance = _highestReceivedSequence - sequence;
        _replayBitmap[(int)(distance / 64)] |= 1UL << (int)(distance % 64);
    }

    private void ShiftReplayWindow(ulong advance)
    {
        if (advance >= (ulong)_replayWindowSize)
        {
            Array.Clear(_replayBitmap);
            return;
        }

        var wordShift = (int)(advance / 64);
        var bitShift = (int)(advance % 64);
        for (var destinationWord = _replayBitmap.Length - 1; destinationWord >= 0; destinationWord--)
        {
            var sourceWord = destinationWord - wordShift;
            ulong value = 0;
            if (sourceWord >= 0)
            {
                value = _replayBitmap[sourceWord] << bitShift;
                if (bitShift != 0 && sourceWord > 0)
                {
                    value |= _replayBitmap[sourceWord - 1] >> (64 - bitShift);
                }
            }

            _replayBitmap[destinationWord] = value;
        }

        var unusedBits = (_replayBitmap.Length * 64) - _replayWindowSize;
        if (unusedBits > 0)
        {
            _replayBitmap[^1] &= ulong.MaxValue >> unusedBits;
        }
    }

    private static void CreateNonce(ReadOnlySpan<byte> nonceBase, ulong sequence, Span<byte> nonce)
    {
        nonceBase.CopyTo(nonce);
        Span<byte> paddedSequence = stackalloc byte[NonceSize];
        paddedSequence.Clear();
        BinaryPrimitives.WriteUInt64BigEndian(paddedSequence[4..], sequence);
        for (var i = 0; i < NonceSize; i++)
        {
            nonce[i] ^= paddedSequence[i];
        }

        CryptographicOperations.ZeroMemory(paddedSequence);
    }

    private static byte[] BuildSessionSalt(
        ReadOnlySpan<byte> clientNonce,
        ReadOnlySpan<byte> serverNonce,
        ReadOnlySpan<byte> transcriptHash)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData("Granville.Rpc.PSK.v2/session"u8);
        hash.AppendData(clientNonce);
        hash.AppendData(serverNonce);
        hash.AppendData(transcriptHash);
        return hash.GetHashAndReset();
    }

    private static void ZeroIfPresent(byte[]? value)
    {
        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
        }
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        lock (_sendLock)
        {
            lock (_receiveLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _encryptor.Dispose();
                _decryptor.Dispose();
                CryptographicOperations.ZeroMemory(_encryptKey);
                CryptographicOperations.ZeroMemory(_decryptKey);
                CryptographicOperations.ZeroMemory(_encryptNonceBase);
                CryptographicOperations.ZeroMemory(_decryptNonceBase);
                Array.Clear(_replayBitmap);
            }
        }
    }
}
