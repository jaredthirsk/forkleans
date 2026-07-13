// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Security.Authentication;
using Granville.Rpc;
using Granville.Rpc.Security.Configuration;
using Granville.Rpc.Security.Transport;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Orleans.Rpc.Security.Tests;

public sealed class PskAdmissionTests
{
    [Fact]
    public async Task PlaintextClient_IsNotAdmittedByDefault_AndPublicSendsFailClosed()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41001), "conn-A");
        var established = 0;
        var delivered = 0;
        server.ConnectionEstablished += (_, _) => established++;
        server.DataReceived += (_, _) => delivered++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 0x77, 0x01, 0x02 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);

        Assert.Equal(0, established);
        Assert.Equal(0, delivered);
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.SendAsync(
            rawClient.LocalEndpoint,
            new byte[] { 1 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None));
        await Assert.ThrowsAsync<InvalidOperationException>(() => server.SendToConnectionAsync(
            "conn-A",
            new byte[] { 1 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None));
    }

    [Fact]
    public async Task ClientPublicSend_FailsWhileHandshakeIsPending()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint)
        {
            AutoDeliver = false
        };
        using var server = PskTestUtilities.CreateServer(network);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41002), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient);
        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);

        var connectTask = client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        Assert.Single(network.HeldFrames);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 1, 2, 3 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None));

        network.CloseConnection("conn-A");
        await Assert.ThrowsAsync<AuthenticationException>(() => connectTask);
    }

    [Fact]
    public async Task AllowUnencrypted_ExplicitlyAdmitsPlaintext_AndLogsInsecureWarnings()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        var logger = new ListLogger<PskEncryptedTransport>();
        using var server = PskTestUtilities.CreateServer(network, allowUnencrypted: true, logger: logger);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41003), "conn-A");
        var established = 0;
        byte[]? delivered = null;
        server.ConnectionEstablished += (_, _) => established++;
        server.DataReceived += (_, args) => delivered = args.Data.ToArray();

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 0x77, 0x10 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);

        Assert.Equal(1, established);
        Assert.Equal(new byte[] { 0x77, 0x10 }, delivered);
        Assert.True(logger.Entries.Count(entry => entry.Message.Contains("INSECURE", StringComparison.Ordinal)) >= 2);
    }

    [Fact]
    public async Task AllowUnencrypted_ClientWithoutCredentials_SelectsPlaintextLocally()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network, allowUnencrypted: true);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41004), "conn-A");
        var logger = new ListLogger<PskEncryptedTransport>();
        using var client = PskTestUtilities.CreateClient(
            rawClient,
            key: null,
            identity: null,
            allowUnencrypted: true,
            logger: logger);
        byte[]? delivered = null;
        server.DataReceived += (_, args) => delivered = args.Data.ToArray();

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await client.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 0x70, 0x71 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);

        Assert.Equal(new byte[] { 0x70, 0x71 }, delivered);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("INSECURE", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MalformedPskTraffic_CannotDowngradeToPlaintext_WhenMixedModeIsEnabled()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network, allowUnencrypted: true);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41005), "conn-A");
        var established = 0;
        var delivered = 0;
        server.ConnectionEstablished += (_, _) => established++;
        server.DataReceived += (_, _) => delivered++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await rawClient.SendAsync(
            PskTestUtilities.ServerEndpoint,
            "GRPS"u8.ToArray(),
            RpcDeliveryMode.ReliableOrdered,
            CancellationToken.None);
        await rawClient.SendAsync(
            PskTestUtilities.ServerEndpoint,
            new byte[] { 0x70, 0x71 },
            RpcDeliveryMode.Unreliable,
            CancellationToken.None);

        Assert.Equal(0, established);
        Assert.Equal(0, delivered);
    }

    [Fact]
    public async Task FailedSecureHandshake_CannotFallBackToPlaintext_InMixedMode()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        using var server = PskTestUtilities.CreateServer(network, allowUnencrypted: true);
        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41006), "conn-A");
        using var client = PskTestUtilities.CreateClient(rawClient, PskTestUtilities.WrongKey, allowUnencrypted: true);
        var serverEstablished = 0;
        var clientEstablished = 0;
        var serverDelivered = 0;
        var clientDelivered = 0;
        server.ConnectionEstablished += (_, _) => serverEstablished++;
        client.ConnectionEstablished += (_, _) => clientEstablished++;
        server.DataReceived += (_, _) => serverDelivered++;
        client.DataReceived += (_, _) => clientDelivered++;

        await server.StartAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None);
        await Assert.ThrowsAsync<AuthenticationException>(() =>
            client.ConnectAsync(PskTestUtilities.ServerEndpoint, CancellationToken.None));
        network.InjectToServer("conn-A", new byte[] { 0x72, 0x73 });
        network.InjectToClient("conn-A", new byte[] { 0x72, 0x73 });

        Assert.Equal(0, serverEstablished);
        Assert.Equal(0, clientEstablished);
        Assert.Equal(0, serverDelivered);
        Assert.Equal(0, clientDelivered);
    }

    [Fact]
    public void InvalidRoleConfiguration_FailsBeforePhysicalConnection()
    {
        using var network = new CapturingRpcTransportNetwork(PskTestUtilities.ServerEndpoint);
        Assert.Throws<InvalidOperationException>(() => new PskEncryptedTransport(
            network.Server,
            Options.Create(new DtlsPskOptions { IsServer = true }),
            NullLogger<PskEncryptedTransport>.Instance));

        var rawClient = network.CreateClient(new IPEndPoint(IPAddress.Loopback, 41007), "conn-A");
        Assert.Throws<InvalidOperationException>(() => new PskEncryptedTransport(
            rawClient,
            Options.Create(new DtlsPskOptions { IsServer = false }),
            NullLogger<PskEncryptedTransport>.Instance));
    }
}
