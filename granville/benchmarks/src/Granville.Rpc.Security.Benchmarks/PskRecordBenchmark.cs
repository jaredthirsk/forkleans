// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using BenchmarkDotNet.Attributes;
using Granville.Rpc.Security.Transport;

namespace Granville.Rpc.Security.Benchmarks;

/// <summary>
/// Measures one client-to-server record encryption and decryption on the old and current paths.
/// The legacy implementation below is benchmark-only and intentionally preserves the former
/// per-packet AES-GCM construction, random/transmitted nonce, and byte-array allocations.
/// </summary>
[MemoryDiagnoser]
public class PskRecordBenchmark
{
    private const int ReplayWindowSize = 256;

    private byte[] _payload = null!;
    private byte[] _currentRecord = null!;
    private byte[] _currentPlaintext = null!;
    private PskSession _currentSender = null!;
    private PskSession _currentReceiver = null!;
    private LegacyPskRecordSession _legacySender = null!;
    private LegacyPskRecordSession _legacyReceiver = null!;

    [Params(256)]
    public int PayloadSize { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _payload = new byte[PayloadSize];
        for (var i = 0; i < _payload.Length; i++)
        {
            _payload[i] = unchecked((byte)((i * 31) + 17));
        }

        var psk = new byte[32];
        var clientNonce = new byte[PskProtocol.NonceSize];
        var serverNonce = new byte[PskProtocol.NonceSize];
        var transcriptHash = new byte[32];
        FillDeterministically(psk, seed: 0x11);
        FillDeterministically(clientNonce, seed: 0x42);
        FillDeterministically(serverNonce, seed: 0x73);
        FillDeterministically(transcriptHash, seed: 0xA4);

        _currentSender = new PskSession(
            "benchmark-client",
            authenticatedUser: null,
            psk,
            clientNonce,
            serverNonce,
            transcriptHash,
            isServer: false,
            ReplayWindowSize);
        _currentReceiver = new PskSession(
            "benchmark-client",
            authenticatedUser: null,
            psk,
            clientNonce,
            serverNonce,
            transcriptHash,
            isServer: true,
            ReplayWindowSize);
        _currentRecord = new byte[PskSession.GetRecordSize(PayloadSize)];
        _currentPlaintext = new byte[PayloadSize];

        // The former implementation derived both directional keys from one 16-byte challenge.
        // Use a fixed challenge so setup is repeatable; it is outside the measured packet loop.
        var legacyChallenge = clientNonce.AsSpan(0, LegacyPskRecordSession.ChallengeSize).ToArray();
        _legacySender = new LegacyPskRecordSession(psk, legacyChallenge, isServer: false);
        _legacyReceiver = new LegacyPskRecordSession(psk, legacyChallenge, isServer: true);

        if (LegacyPskRecordSession.RecordOverhead != 37 || PskSession.RecordOverhead != 25)
        {
            throw new InvalidOperationException(
                $"Unexpected record overhead: legacy={LegacyPskRecordSession.RecordOverhead}, " +
                $"current={PskSession.RecordOverhead}.");
        }

        CryptographicOperations.ZeroMemory(psk);
        CryptographicOperations.ZeroMemory(clientNonce);
        CryptographicOperations.ZeroMemory(serverNonce);
        CryptographicOperations.ZeroMemory(transcriptHash);
        CryptographicOperations.ZeroMemory(legacyChallenge);
    }

    [Benchmark(Baseline = true, Description = "Legacy: per-packet AesGcm + arrays")]
    public int LegacyEncryptDecrypt()
    {
        var record = _legacySender.Encrypt(_payload);
        var plaintext = _legacyReceiver.Decrypt(record);
        return plaintext[0] ^ plaintext[^1] ^ record[^1];
    }

    [Benchmark(Description = "Current: cached AesGcm + spans")]
    public int CurrentEncryptDecrypt()
    {
        var recordLength = _currentSender.Encrypt(_payload, _currentRecord);
        var result = _currentReceiver.TryDecrypt(
            _currentRecord.AsSpan(0, recordLength),
            _currentPlaintext,
            out var plaintextLength);
        if (result != PskDecryptResult.Success || plaintextLength != _payload.Length)
        {
            throw new CryptographicException(
                $"Production record roundtrip failed: {result}, plaintext length {plaintextLength}.");
        }

        return _currentPlaintext[0] ^
            _currentPlaintext[plaintextLength - 1] ^
            _currentRecord[recordLength - 1];
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _currentSender?.Dispose();
        _currentReceiver?.Dispose();
        _legacySender?.Dispose();
        _legacyReceiver?.Dispose();
        if (_currentPlaintext is not null)
        {
            CryptographicOperations.ZeroMemory(_currentPlaintext);
        }
    }

    private static void FillDeterministically(Span<byte> destination, byte seed)
    {
        for (var i = 0; i < destination.Length; i++)
        {
            destination[i] = unchecked((byte)(seed + (i * 13)));
        }
    }

    /// <summary>
    /// Faithful copy of the pre-WP5.1 successful record hot path. This type is not product code.
    /// </summary>
    private sealed class LegacyPskRecordSession : IDisposable
    {
        internal const int ChallengeSize = 16;
        internal const int NonceSize = 12;
        internal const int TagSize = 16;
        internal const int KeySize = 32;
        internal const int SequenceSize = 8;
        internal const int RecordOverhead = 1 + SequenceSize + NonceSize + TagSize;

        private const byte EncryptedMessageType = 0x10;

        private readonly byte[] _encryptKey;
        private readonly byte[] _decryptKey;
        private long _sendSequence;
        private long _receiveSequence;

        internal LegacyPskRecordSession(
            ReadOnlySpan<byte> psk,
            ReadOnlySpan<byte> challenge,
            bool isServer)
        {
            var privatePsk = psk.ToArray();
            var privateChallenge = challenge.ToArray();
            var serverToClientInfo = Encoding.UTF8.GetBytes("server_to_client");
            var clientToServerInfo = Encoding.UTF8.GetBytes("client_to_server");

            var serverToClientKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                privatePsk,
                KeySize,
                privateChallenge,
                serverToClientInfo);
            var clientToServerKey = HKDF.DeriveKey(
                HashAlgorithmName.SHA256,
                privatePsk,
                KeySize,
                privateChallenge,
                clientToServerInfo);

            if (isServer)
            {
                _encryptKey = serverToClientKey;
                _decryptKey = clientToServerKey;
            }
            else
            {
                _encryptKey = clientToServerKey;
                _decryptKey = serverToClientKey;
            }

            CryptographicOperations.ZeroMemory(privatePsk);
            CryptographicOperations.ZeroMemory(privateChallenge);
            CryptographicOperations.ZeroMemory(serverToClientInfo);
            CryptographicOperations.ZeroMemory(clientToServerInfo);
        }

        internal byte[] Encrypt(ReadOnlySpan<byte> plaintext)
        {
            var sequence = Interlocked.Increment(ref _sendSequence);
            var nonce = GenerateNonce(sequence);
            var output = new byte[RecordOverhead + plaintext.Length];
            var outputSpan = output.AsSpan();

            outputSpan[0] = EncryptedMessageType;
            BinaryPrimitives.WriteInt64LittleEndian(outputSpan.Slice(1, SequenceSize), sequence);
            nonce.CopyTo(outputSpan.Slice(1 + SequenceSize, NonceSize));

            using var aes = new AesGcm(_encryptKey, TagSize);
            var ciphertext = outputSpan.Slice(1 + SequenceSize + NonceSize, plaintext.Length);
            var tag = outputSpan.Slice(1 + SequenceSize + NonceSize + plaintext.Length, TagSize);
            aes.Encrypt(nonce, plaintext, ciphertext, tag);
            return output;
        }

        internal byte[] Decrypt(ReadOnlySpan<byte> record)
        {
            if (record.Length < RecordOverhead || record[0] != EncryptedMessageType)
            {
                throw new CryptographicException("Legacy benchmark received an invalid record.");
            }

            var sequence = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(1, SequenceSize));
            var nonce = record.Slice(1 + SequenceSize, NonceSize);
            var encryptedData = record.Slice(
                1 + SequenceSize + NonceSize,
                record.Length - RecordOverhead);
            var tag = record[^TagSize..];
            var lastReceived = Interlocked.Read(ref _receiveSequence);
            if (sequence < lastReceived - 100)
            {
                throw new CryptographicException("Legacy benchmark record fell outside its replay window.");
            }

            var plaintext = new byte[encryptedData.Length];
            using var aes = new AesGcm(_decryptKey, TagSize);
            aes.Decrypt(nonce, encryptedData, tag, plaintext);
            Interlocked.Exchange(ref _receiveSequence, Math.Max(sequence, lastReceived));
            return plaintext;
        }

        public void Dispose()
        {
            CryptographicOperations.ZeroMemory(_encryptKey);
            CryptographicOperations.ZeroMemory(_decryptKey);
        }

        private static byte[] GenerateNonce(long sequence)
        {
            var nonce = new byte[NonceSize];
            BinaryPrimitives.WriteInt64LittleEndian(nonce.AsSpan(0, sizeof(long)), sequence);
            RandomNumberGenerator.Fill(nonce.AsSpan(sizeof(long), NonceSize - sizeof(long)));
            return nonce;
        }
    }
}
