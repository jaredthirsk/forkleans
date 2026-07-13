// Copyright (c) Granville. All rights reserved.
// Licensed under the MIT License.

using System.Net;
using System.Security.Cryptography;

namespace Granville.Rpc.Security.Transport;

internal enum PskConnectionMode
{
    AwaitingFirstFrame,
    Handshaking,
    Established,
    PassThrough,
    Failed,
    Closed
}

internal enum PskHandshakePhase
{
    None,
    ClientHelloSent,
    ServerLookupPending,
    ServerChallengeSent,
    ClientResponseSent,
    ServerFinishedSending,
    Complete,
    Failed
}

internal sealed class PskConnectionState : IDisposable
{
    private readonly object _lifetimeSync = new();
    private readonly List<byte[]> _pendingEncryptedRecords = [];
    private bool _lifetimeStopped;
    private bool _lifetimeDisposed;
    private bool _disposed;
    private byte[]? _psk;
    private byte[]? _clientNonce;
    private byte[]? _serverNonce;
    private byte[]? _clientHello;
    private byte[]? _serverChallenge;
    private byte[]? _clientResponse;

    internal PskConnectionState(
        string key,
        long generation,
        IPEndPoint remoteEndpoint,
        string connectionId)
    {
        Key = key;
        Generation = generation;
        RemoteEndpoint = remoteEndpoint;
        ConnectionId = connectionId;
        Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        Lifetime = new CancellationTokenSource();
    }

    internal object SyncRoot { get; } = new();
    internal object DispatchSync { get; } = new();
    internal string Key { get; }
    internal long Generation { get; }
    internal IPEndPoint RemoteEndpoint { get; }
    internal string ConnectionId { get; set; }
    internal PskConnectionMode Mode { get; set; } = PskConnectionMode.AwaitingFirstFrame;
    internal PskHandshakePhase Phase { get; set; }
    internal bool LogicalConnectionRaised { get; set; }
    internal string Identity { get; set; } = string.Empty;
    internal RpcUserIdentity? AuthenticatedUser { get; set; }
    internal byte[]? Psk => _psk;
    internal byte[]? ClientNonce => _clientNonce;
    internal byte[]? ServerNonce => _serverNonce;
    internal byte[]? ClientHello => _clientHello;
    internal byte[]? ServerChallenge => _serverChallenge;
    internal byte[]? ClientResponse => _clientResponse;
    internal PskSession? Session { get; set; }
    internal TaskCompletionSource<bool> Completion { get; }
    internal CancellationTokenSource Lifetime { get; }

    internal void SetPsk(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _psk, value);
    internal void SetClientNonce(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _clientNonce, value);
    internal void SetServerNonce(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _serverNonce, value);
    internal void SetClientHello(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _clientHello, value);
    internal void SetServerChallenge(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _serverChallenge, value);
    internal void SetClientResponse(ReadOnlySpan<byte> value) => ReplaceSensitive(ref _clientResponse, value);

    internal void ClearHandshakeMaterial()
    {
        ClearSensitive(ref _psk);
        ClearSensitive(ref _clientNonce);
        ClearSensitive(ref _serverNonce);
        ClearSensitive(ref _clientHello);
        ClearSensitive(ref _serverChallenge);
        ClearSensitive(ref _clientResponse);
    }

    internal bool TryQueuePendingEncryptedRecord(ReadOnlySpan<byte> record)
    {
        const int maxPendingRecords = 16;
        if (_pendingEncryptedRecords.Count >= maxPendingRecords)
        {
            return false;
        }

        _pendingEncryptedRecords.Add(record.ToArray());
        return true;
    }

    internal byte[][] DrainPendingEncryptedRecords()
    {
        var records = _pendingEncryptedRecords.ToArray();
        _pendingEncryptedRecords.Clear();
        return records;
    }

    internal void ClearPendingEncryptedRecords()
    {
        foreach (var record in _pendingEncryptedRecords)
        {
            CryptographicOperations.ZeroMemory(record);
        }

        _pendingEncryptedRecords.Clear();
    }

    internal void StopLifetime()
    {
        lock (_lifetimeSync)
        {
            if (_lifetimeStopped || _lifetimeDisposed)
            {
                return;
            }

            _lifetimeStopped = true;
            try
            {
                Lifetime.Cancel();
            }
            catch (AggregateException)
            {
                // Cancellation callback failures must not interrupt authenticated state
                // transitions or prevent cryptographic material from being disposed.
            }
        }
    }

    private static void ReplaceSensitive(ref byte[]? destination, ReadOnlySpan<byte> value)
    {
        ClearSensitive(ref destination);
        destination = value.ToArray();
    }

    private static void ClearSensitive(ref byte[]? value)
    {
        if (value is not null)
        {
            CryptographicOperations.ZeroMemory(value);
            value = null;
        }
    }

    public void Dispose()
    {
        lock (DispatchSync)
        {
            PskSession? session;
            lock (SyncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Mode = PskConnectionMode.Closed;
                session = Session;
                Session = null;
                ClearHandshakeMaterial();
                ClearPendingEncryptedRecords();
            }

            try
            {
                StopLifetime();
            }
            finally
            {
                try
                {
                    lock (_lifetimeSync)
                    {
                        if (!_lifetimeDisposed)
                        {
                            _lifetimeDisposed = true;
                            Lifetime.Dispose();
                        }
                    }
                }
                finally
                {
                    session?.Dispose();
                }
            }
        }
    }
}
