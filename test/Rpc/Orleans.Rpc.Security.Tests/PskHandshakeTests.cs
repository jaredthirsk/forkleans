// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Diagnostics;
using System.Net;
using System.Security.Authentication;
using Granville.Rpc;
using Granville.Rpc.Security.Transport;
using Xunit;

namespace Orleans.Rpc.Security.Tests;

public sealed class PskHandshakeTests
{
    [Fact]
    public async Task MutualHandshake_EstablishesExactlyOnce_AndEncryptsBothDirections()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41101), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        var serverEstablished = 0;
        var clientEstablished = 0;
        byte[]? serverPayload = null;
        byte[]? clientPayload = null;
        server.ConnectionEstablished += (_, _) => serverEstablished++;
        client.ConnectionEstablished += (_, _) => clientEstablished++;
        server.DataReceived += (_, args) => serverPayload = args.Data.ToArray();
        client.DataReceived += (_, args) => clientPayload = args.Data.ToArray();

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 1, 2, 3, 4 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);
        await server.SendToConnectionAsync(
            "conn-A",
            new byte[] { 5, 6, 7 },
            RpcDeliveryMode.ReliableOrdered,
            CancellationToken.None);

        Assert.Equal(1, serverEstablished);
        Assert.Equal(1, clientEstablished);
        Assert.Equal(new byte[] { 1, 2, 3, 4 }, serverPayload);
        Assert.Equal(new byte[] { 5, 6, 7 }, clientPayload);
        var records = network.CapturedFrames.Where(frame => frame.Data.Span[0] == PskProtocol.EncryptedRecordType).ToArray();
        Assert.Equal(2, records.Length);
        Assert.Equal(4 + PskSession.RecordOverhead, records[0].Data.Length);
        Assert.Equal(3 + PskSession.RecordOverhead, records[1].Data.Length);
    }

    [Fact]
    public async Task RecordSentReentrantlyFromClientAdmission_IsDeliveredAfterServerAdmission()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41112), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        var serverEvents = new List<string>();
        Task eagerSend = Task.CompletedTask;
        server.ConnectionEstablished += (_, _) => serverEvents.Add("established");
        server.DataReceived += (_, _) => serverEvents.Add("data");
        client.ConnectionEstablished += (_, _) =>
        {
            eagerSend = client.SendAsync(
                PskTestUtilities.ServerEndpoint,
                new byte[] { 0xA5 },
                RpcDeliveryMode.Unreliable,
                CancellationToken.None);
        };

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await eagerSend;

        Assert.Equal(new[] { "established", "data" }, serverEvents);
    }

    [Fact]
    public async Task WrongPsk_FailsPromptlyWithAuthenticationException_AndAdmitsNeitherEndpoint()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41102), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient, PskTestUtilities.WrongKey);
        var serverEstablished = 0;
        var clientEstablished = 0;
        server.ConnectionEstablished += (_, _) => serverEstablished++;
        client.ConnectionEstablished += (_, _) => clientEstablished++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Wrong-key failure took {stopwatch.Elapsed}.");
        Assert.Equal(0, serverEstablished);
        Assert.Equal(0, clientEstablished);
    }

    [Fact]
    public async Task UnknownIdentity_ReturnsGenericAuthenticationFailurePromptly()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(
            network,
            (_, _) => Task.FromResult<byte[]?>(null));
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41103), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var exception = await Assert.ThrowsAsync<AuthenticationException>(() =>
            client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None));

        Assert.DoesNotContain("player-one", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("identity", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ModifiedServerProof_IsRejectedBeforeClientResponseOrAdmission()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        network.HoldNext(frame => PskTestUtilities.IsHandshake(frame, PskHandshakeMessageType.ServerChallenge));
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41104), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        var clientEstablished = 0;
        client.ConnectionEstablished += (_, _) => clientEstablished++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectTask = client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var challenge = Assert.Single(network.HeldFrames);
        var mutated = challenge.CopyData();
        mutated[^1] ^= 0x80;
        network.Replay(challenge, mutated);
        network.DropHeld(challenge);

        await Assert.ThrowsAsync<AuthenticationException>(() => connectTask);
        Assert.Equal(0, clientEstablished);
        Assert.DoesNotContain(
            network.CapturedFrames,
            frame => frame.Direction == CapturedFrameDirection.ClientToServer &&
                     PskTestUtilities.IsHandshake(frame, PskHandshakeMessageType.ClientResponse));
    }

    [Fact]
    public async Task ReplayedPriorHandshake_CannotAuthenticateFreshConnectionOrRaiseDuplicateEvents()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClientA = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41105), "conn-A");
        using var clientA = PskTestUtilities.CreateClient(rawClientA);
        var serverEstablished = 0;
        var clientEstablished = 0;
        server.ConnectionEstablished += (_, _) => serverEstablished++;
        clientA.ConnectionEstablished += (_, _) => clientEstablished++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await clientA.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var oldHello = PskTestUtilities.SingleFrame(
            network,
            CapturedFrameDirection.ClientToServer,
            PskHandshakeMessageType.ClientHello,
            "conn-A");
        var oldResponse = PskTestUtilities.SingleFrame(
            network,
            CapturedFrameDirection.ClientToServer,
            PskHandshakeMessageType.ClientResponse,
            "conn-A");
        var oldFinished = PskTestUtilities.SingleFrame(
            network,
            CapturedFrameDirection.ServerToClient,
            PskHandshakeMessageType.ServerFinished,
            "conn-A");

        network.Replay(oldFinished);
        var rawClientB = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41106), "conn-B");
        await rawClientB.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        network.InjectToServer("conn-B", oldHello.Data);
        network.InjectToServer("conn-B", oldResponse.Data);

        Assert.Equal(1, serverEstablished);
        Assert.Equal(1, clientEstablished);
    }

    [Fact]
    public async Task ConcurrentHandshakes_CompleteInReverseOrderWithoutCrossTalk()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint)
        {
            AutoDeliver = false
        };
        using var server = PskTestUtilities.CreateServer(network);
        var rawClientA = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41107), "conn-A");
        var rawClientB = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41108), "conn-B");
        using var clientA = PskTestUtilities.CreateClient(rawClientA, identity: "player-A");
        using var clientB = PskTestUtilities.CreateClient(rawClientB, identity: "player-B");
        var serverConnections = new List<string>();
        server.ConnectionEstablished += (_, args) => serverConnections.Add(args.ConnectionId);

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectA = clientA.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectB = clientB.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);

        Release(network, "conn-B", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientHello);
        Release(network, "conn-A", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientHello);
        Release(network, "conn-A", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerChallenge);
        Release(network, "conn-B", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerChallenge);
        Release(network, "conn-B", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientResponse);
        Release(network, "conn-A", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientResponse);
        Release(network, "conn-A", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerFinished);
        Release(network, "conn-B", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerFinished);

        await Task.WhenAll(connectA, connectB);
        Assert.Equal(new[] { "conn-B", "conn-A" }, serverConnections);
    }

    [Fact]
    public async Task CrossConnectionClientProof_FailsOnlyTargetConnection()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint)
        {
            AutoDeliver = false
        };
        using var server = PskTestUtilities.CreateServer(network);
        var rawClientA = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41109), "conn-A");
        var rawClientB = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41110), "conn-B");
        using var clientA = PskTestUtilities.CreateClient(rawClientA, identity: "player-A");
        using var clientB = PskTestUtilities.CreateClient(rawClientB, identity: "player-B");

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectA = clientA.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectB = clientB.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        Release(network, "conn-A", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientHello);
        Release(network, "conn-B", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientHello);
        Release(network, "conn-A", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerChallenge);

        var responseA = network.HeldFrames.Single(frame =>
            frame.ServerConnectionId == "conn-A" &&
            PskTestUtilities.IsHandshake(frame, PskHandshakeMessageType.ClientResponse));
        network.InjectToServer("conn-B", responseA.Data);
        Release(network, "conn-A", CapturedFrameDirection.ClientToServer, PskHandshakeMessageType.ClientResponse);
        Release(network, "conn-A", CapturedFrameDirection.ServerToClient, PskHandshakeMessageType.ServerFinished);

        await connectA;
        network.CloseConnection("conn-B");
        await Assert.ThrowsAsync<AuthenticationException>(() => connectB);
    }

    [Fact]
    public async Task LateLookupAfterCloseAndEndpointReuse_CannotResurrectOldConnection()
    {
        var firstLookup = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(
            network,
            (identity, _) => identity == "first" ? firstLookup.Task : Task.FromResult<byte[]?>(PskTestUtilities.Key));
        var reusedEndpoint = new IPEndPoint(IPAddress.Loopback, 41111);
        var rawClientA = network.CreateClient(reusedEndpoint, "conn-A");
        using var clientA = PskTestUtilities.CreateClient(rawClientA, identity: "first");
        var establishedIds = new List<string>();
        var replacementPayloads = 0;
        server.ConnectionEstablished += (_, args) => establishedIds.Add(args.ConnectionId);
        server.DataReceived += (_, _) => replacementPayloads++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        var connectA = clientA.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        Assert.True(await WaitUntilAsync(() => firstLookup.Task.Status == TaskStatus.WaitingForActivation));
        network.CloseConnection("conn-A");
        await Assert.ThrowsAsync<AuthenticationException>(() => connectA);

        var rawClientB = network.CreateClient(reusedEndpoint, "conn-B");
        using var clientB = PskTestUtilities.CreateClient(rawClientB, identity: "second");
        await clientB.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        network.RaiseServerConnectionClosed("conn-A");
        await clientB.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 1 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);
        firstLookup.SetResult(PskTestUtilities.Key);
        await Task.Yield();

        Assert.Equal(new[] { "conn-B" }, establishedIds);
        Assert.Equal(1, replacementPayloads);
        Assert.DoesNotContain(
            network.CapturedFrames,
            frame => frame.ServerConnectionId == "conn-A" &&
                     PskTestUtilities.IsHandshake(frame, PskHandshakeMessageType.ServerChallenge));
    }

    [Fact]
    public async Task ReusedConnectionId_RejectsStaleCloseFromPriorEndpoint()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var oldEndpoint = new IPEndPoint(IPAddress.Loopback, 41113);
        var rawClientA = network.CreateClient(oldEndpoint, "conn-reused");
        using var clientA = PskTestUtilities.CreateClient(rawClientA, identity: "first");
        var payloads = new List<byte[]>();
        server.DataReceived += (_, args) => payloads.Add(args.Data.ToArray());

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await clientA.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        network.CloseConnection("conn-reused");

        var rawClientB = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41114), "conn-reused");
        using var clientB = PskTestUtilities.CreateClient(rawClientB, identity: "second");
        await clientB.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);

        network.Server.RaiseConnectionClosed(oldEndpoint, "conn-reused");
        await clientB.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 0xB6 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);

        Assert.Single(payloads);
        Assert.Equal(new byte[] { 0xB6 }, payloads[0]);
    }

    [Fact]
    public async Task ReplacingAdmittedConnection_RaisesOneLogicalCloseBeforeDiscardingState()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var clientEndpoint = new IPEndPoint(IPAddress.Loopback, 41115);
        var rawClient = network.CreateClient(clientEndpoint, "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        var established = new List<string>();
        var closed = new List<string>();
        server.ConnectionEstablished += (_, args) => established.Add(args.ConnectionId);
        server.ConnectionClosed += (_, args) => closed.Add(args.ConnectionId);

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);

        network.Server.RaiseConnectionEstablished(clientEndpoint, "conn-B");
        network.Server.RaiseConnectionClosed(clientEndpoint, "conn-A");

        Assert.Equal(new[] { "conn-A" }, established);
        Assert.Equal(new[] { "conn-A" }, closed);
    }

    private static void Release(
        CapturingRpcTransportNetwork network,
        string connectionId,
        CapturedFrameDirection direction,
        PskHandshakeMessageType type) =>
        network.ReleaseNext(frame =>
            frame.ServerConnectionId == connectionId &&
            frame.Direction == direction &&
            PskTestUtilities.IsHandshake(frame, type));

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate)
    {
        for (var i = 0; i < 100; i++)
        {
            if (predicate())
            {
                return true;
            }

            await Task.Yield();
        }

        return predicate();
    }
}
