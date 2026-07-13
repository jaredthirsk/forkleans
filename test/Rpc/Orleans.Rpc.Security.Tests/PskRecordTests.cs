// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using Granville.Rpc;
using Granville.Rpc.Security.Transport;
using Xunit;

namespace Orleans.Rpc.Security.Tests;

public sealed class PskRecordTests
{
    [Fact]
    public void RecordLayout_HasTwentyFiveByteOverhead_AndNoTransmittedNonce()
    {
        using var pair = SessionPair.Create();
        var plaintext = new byte[100];
        var first = Encrypt(pair.Client, plaintext);
        var second = Encrypt(pair.Client, plaintext);

        Assert.Equal(125, first.Length);
        Assert.Equal(PskProtocol.EncryptedRecordType, first[0]);
        Assert.NotEqual(first, second);
        Assert.Equal(PskSession.RecordHeaderSize + plaintext.Length + PskSession.TagSize, first.Length);
    }

    [Fact]
    public void ExactRecordReplay_IsRejectedAndPlaintextIsNotReturnedTwice()
    {
        using var pair = SessionPair.Create();
        var record = Encrypt(pair.Client, new byte[] { 1, 2, 3 });

        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, record, out var first));
        Assert.Equal(new byte[] { 1, 2, 3 }, first);
        Assert.Equal(PskDecryptResult.Replay, Decrypt(pair.Server, record, out var replay));
        Assert.Empty(replay);
    }

    [Fact]
    public void SequenceHeaderMutation_FailsAuthentication_WithoutAdvancingReplayWindow()
    {
        using var pair = SessionPair.Create();
        var record = Encrypt(pair.Client, new byte[] { 9, 8, 7 });
        var mutated = record.ToArray();
        mutated.AsSpan(1, PskSession.SequenceSize).Fill(0x7F);

        Assert.Equal(PskDecryptResult.AuthenticationFailed, Decrypt(pair.Server, mutated, out _));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, record, out var plaintext));
        Assert.Equal(new byte[] { 9, 8, 7 }, plaintext);
    }

    [Theory]
    [InlineData(9)]
    [InlineData(24)]
    public void CiphertextOrTagTampering_IsRejected(int byteIndex)
    {
        using var pair = SessionPair.Create();
        var record = Encrypt(pair.Client, new byte[] { 1, 2, 3, 4 });
        record[byteIndex] ^= 0x01;

        Assert.Equal(PskDecryptResult.AuthenticationFailed, Decrypt(pair.Server, record, out var plaintext));
        Assert.Empty(plaintext);
    }

    [Fact]
    public void ReplayWindow_AcceptsInWindowReordering_ButRejectsDuplicatesAndTooOldRecords()
    {
        using (var reordered = SessionPair.Create(replayWindowSize: 4))
        {
            var records = Enumerable.Range(1, 3)
                .Select(value => Encrypt(reordered.Client, new[] { (byte)value }))
                .ToArray();

            Assert.Equal(PskDecryptResult.Success, Decrypt(reordered.Server, records[2], out var third));
            Assert.Equal(PskDecryptResult.Success, Decrypt(reordered.Server, records[0], out var first));
            Assert.Equal(PskDecryptResult.Success, Decrypt(reordered.Server, records[1], out var second));
            Assert.Equal(new byte[] { 3 }, third);
            Assert.Equal(new byte[] { 1 }, first);
            Assert.Equal(new byte[] { 2 }, second);
            Assert.Equal(PskDecryptResult.Replay, Decrypt(reordered.Server, records[0], out _));
        }

        using (var tooOld = SessionPair.Create(replayWindowSize: 4))
        {
            var records = Enumerable.Range(1, 6)
                .Select(value => Encrypt(tooOld.Client, new[] { (byte)value }))
                .ToArray();

            Assert.Equal(PskDecryptResult.Success, Decrypt(tooOld.Server, records[5], out _));
            Assert.Equal(PskDecryptResult.Success, Decrypt(tooOld.Server, records[2], out _));
            Assert.Equal(PskDecryptResult.Replay, Decrypt(tooOld.Server, records[1], out _));
        }
    }

    [Fact]
    public void ReplayWindow_ShiftsCorrectlyAcrossMultipleBitmapWords()
    {
        using var pair = SessionPair.Create(replayWindowSize: 130);
        var records = Enumerable.Range(1, 131)
            .Select(value => Encrypt(pair.Client, new[] { (byte)value }))
            .ToArray();

        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, records[129], out _));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, records[65], out _));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, records[0], out _));
        Assert.Equal(PskDecryptResult.Replay, Decrypt(pair.Server, records[65], out _));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, records[130], out _));
        Assert.Equal(PskDecryptResult.Replay, Decrypt(pair.Server, records[0], out _));
    }

    [Fact]
    public void ForgedHighSequence_DoesNotMoveWindowPastValidLowRecord()
    {
        using var pair = SessionPair.Create(replayWindowSize: 8);
        var first = Encrypt(pair.Client, new byte[] { 0x42 });
        var forged = first.ToArray();
        forged.AsSpan(1, PskSession.SequenceSize).Fill(0xFE);

        Assert.Equal(PskDecryptResult.AuthenticationFailed, Decrypt(pair.Server, forged, out _));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, first, out var plaintext));
        Assert.Equal(new byte[] { 0x42 }, plaintext);
    }

    [Fact]
    public void DirectionalKeysAndNonceBases_ProduceDifferentRecordsAtSameSequence()
    {
        using var pair = SessionPair.Create();
        var payload = new byte[] { 3, 1, 4, 1, 5 };
        var clientRecord = Encrypt(pair.Client, payload);
        var serverRecord = Encrypt(pair.Server, payload);

        Assert.NotEqual(clientRecord, serverRecord);
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Server, clientRecord, out var atServer));
        Assert.Equal(PskDecryptResult.Success, Decrypt(pair.Client, serverRecord, out var atClient));
        Assert.Equal(payload, atServer);
        Assert.Equal(payload, atClient);
    }

    [Fact]
    public void SequenceExhaustion_FailsInsteadOfReusingNonce()
    {
        using var pair = SessionPair.Create();
        typeof(PskSession)
            .GetField("_sendSequence", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(pair.Client, ulong.MaxValue);

        var destination = new byte[PskSession.GetRecordSize(1)];
        Assert.Throws<CryptographicException>(() => pair.Client.Encrypt(new byte[] { 1 }, destination));
    }

    [Fact]
    public void SessionCopiesApplicationPsk_AndZeroesPrivateTrafficMaterialOnDispose()
    {
        var applicationPsk = PskTestUtilities.Key.ToArray();
        var expected = applicationPsk.ToArray();
        var pair = SessionPair.Create(applicationPsk: applicationPsk);
        var sensitiveFields = new[] { "_encryptKey", "_decryptKey", "_encryptNonceBase", "_decryptNonceBase" }
            .Select(name => (byte[])typeof(PskSession)
                .GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(pair.Client)!)
            .ToArray();

        pair.Dispose();

        Assert.Equal(expected, applicationPsk);
        Assert.All(sensitiveFields, bytes => Assert.All(bytes, value => Assert.Equal(0, value)));
    }

    [Fact]
    public async Task TransportDropsReplayedRecordAndPostAuthenticationPlaintext()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41201), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        var payloads = new List<byte[]>();
        server.DataReceived += (_, args) => payloads.Add(args.Data.ToArray());

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 1, 2, 3 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);
        var record = network.CapturedFrames.Last(frame =>
            frame.Direction == CapturedFrameDirection.ClientToServer &&
            frame.Data.Span[0] == PskProtocol.EncryptedRecordType);

        network.Replay(record);
        network.InjectToServer("conn-A", new byte[] { 0x70, 0x71 });

        Assert.Single(payloads);
        Assert.Equal(new byte[] { 1, 2, 3 }, payloads[0]);
    }

    private static byte[] Encrypt(PskSession session, ReadOnlySpan<byte> plaintext)
    {
        var record = new byte[PskSession.GetRecordSize(plaintext.Length)];
        var written = session.Encrypt(plaintext, record);
        Assert.Equal(record.Length, written);
        return record;
    }

    private static PskDecryptResult Decrypt(PskSession session, byte[] record, out byte[] plaintext)
    {
        var buffer = new byte[Math.Max(0, PskSession.GetPlaintextSize(record.Length))];
        var result = session.TryDecrypt(record, buffer, out var written);
        plaintext = buffer.AsSpan(0, written).ToArray();
        return result;
    }

    private sealed class SessionPair : IDisposable
    {
        private SessionPair(PskSession client, PskSession server)
        {
            Client = client;
            Server = server;
        }

        internal PskSession Client { get; }
        internal PskSession Server { get; }

        internal static SessionPair Create(int replayWindowSize = 256, byte[]? applicationPsk = null)
        {
            var psk = applicationPsk ?? PskTestUtilities.Key;
            var clientNonce = Enumerable.Range(1, PskProtocol.NonceSize).Select(value => (byte)value).ToArray();
            var serverNonce = Enumerable.Range(65, PskProtocol.NonceSize).Select(value => (byte)value).ToArray();
            var transcript = SHA256.HashData("test transcript"u8);
            var client = new PskSession(
                "test",
                authenticatedUser: null,
                psk,
                clientNonce,
                serverNonce,
                transcript,
                isServer: false,
                replayWindowSize);
            var server = new PskSession(
                "test",
                authenticatedUser: null,
                psk,
                clientNonce,
                serverNonce,
                transcript,
                isServer: true,
                replayWindowSize);
            return new SessionPair(client, server);
        }

        public void Dispose()
        {
            Client.Dispose();
            Server.Dispose();
        }
    }
}
