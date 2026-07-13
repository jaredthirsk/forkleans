// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Collections.Concurrent;
using System.Net;
using Granville.Rpc.Security.Configuration;
using Granville.Rpc.Security.Transport;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Orleans.Rpc.Security.Tests;

internal static class PskTestUtilities
{
    internal static readonly byte[] Key = Enumerable.Range(1, 32).Select(value => (byte)value).ToArray();
    internal static readonly byte[] WrongKey = Enumerable.Range(33, 32).Select(value => (byte)value).ToArray();
    internal static readonly IPEndPoint ServerEndpoint = new(IPAddress.Loopback, 41000);

    internal static PskEncryptedTransport CreateServer(
        CapturingRpcTransportNetwork network,
        Func<string, CancellationToken, Task<byte[]?>>? lookup = null,
        bool allowUnencrypted = false,
        int replayWindowSize = 256,
        ILogger<PskEncryptedTransport>? logger = null)
    {
        return new PskEncryptedTransport(
            network.Server,
            Options.Create(new DtlsPskOptions
            {
                IsServer = true,
                AllowUnencrypted = allowUnencrypted,
                ReplayWindowSize = replayWindowSize,
                HandshakeTimeoutMs = 2_000,
                PskLookup = lookup ?? ((_, _) => Task.FromResult<byte[]?>(Key))
            }),
            logger ?? NullLogger<PskEncryptedTransport>.Instance);
    }

    internal static PskEncryptedTransport CreateClient(
        CapturingRpcTransport inner,
        byte[]? key = null,
        string? identity = "player-one",
        bool allowUnencrypted = false,
        int replayWindowSize = 256,
        ILogger<PskEncryptedTransport>? logger = null)
    {
        return new PskEncryptedTransport(
            inner,
            Options.Create(new DtlsPskOptions
            {
                IsServer = false,
                AllowUnencrypted = allowUnencrypted,
                ReplayWindowSize = replayWindowSize,
                HandshakeTimeoutMs = 2_000,
                PskIdentity = identity,
                PskKey = key ?? (identity is null ? null : Key)
            }),
            logger ?? NullLogger<PskEncryptedTransport>.Instance);
    }

    internal static bool IsHandshake(CapturedRpcFrame frame, PskHandshakeMessageType type) =>
        PskProtocol.TryParseHandshakeFrame(frame.Data.Span, out var actual, out _, out _) && actual == type;

    internal static CapturedRpcFrame SingleFrame(
        CapturingRpcTransportNetwork network,
        CapturedFrameDirection direction,
        PskHandshakeMessageType type,
        string? connectionId = null) =>
        network.CapturedFrames.Single(frame =>
            frame.Direction == direction &&
            (connectionId is null || frame.ServerConnectionId == connectionId) &&
            IsHandshake(frame, type));
}

internal sealed class ListLogger<T> : ILogger<T>
{
    private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToArray();

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter) =>
        _entries.Enqueue((logLevel, formatter(state, exception)));
}
