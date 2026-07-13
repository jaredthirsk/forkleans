#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Granville.Rpc.Configuration;
using Granville.Rpc.Hosting;
using Granville.Rpc.Protocol;
using Granville.Rpc.TestGrainInterfaces;
using Granville.Rpc.TestGrains;
using Granville.Rpc.Transport.LiteNetLib;
using Granville.Rpc.Transport;
using Granville.Rpc.Security;
using Granville.Rpc.Security.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Serialization.Invocation;
using Xunit;

namespace Granville.Rpc.Tests;

internal sealed class DenySelectedObserverSubscriptionFilter : IRpcAuthorizationFilter
{
    public static ConcurrentDictionary<GrainId, byte> DeniedGrains { get; } = new();

    public Task<AuthorizationResult> AuthorizeAsync(
        RpcAuthorizationContext context,
        CancellationToken cancellationToken = default)
        => Task.FromResult(
            context.Method.Name == nameof(IObserverTestGrain.Subscribe)
                && DeniedGrains.ContainsKey(context.GrainId)
                    ? AuthorizationResult.Fail("Denied by observer registration test filter")
                    : AuthorizationResult.Success());
}

public sealed class ObserverTests : IAsyncLifetime
{
    private const int ServerPort = 12111;
    private IHost? _server;
    private readonly List<IHost> _clients = new();
    private readonly ConcurrentQueue<RpcDeliveryMode> _observerSendModes = new();

    public async Task InitializeAsync()
    {
        _ = typeof(ObserverTestGrain).Assembly;
        _ = typeof(IObserverTestGrain).Assembly;

        _server = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging => logging.ClearProviders().SetMinimumLevel(LogLevel.Warning))
            .UseOrleansRpcStandalone(rpc =>
            {
                rpc.ConfigureEndpoint(ServerPort);
                rpc.UseLiteNetLib();
                rpc.Services.Configure<RpcServerOptions>(options =>
                    options.MaxObserverRegistrationsPerConnection = 4);
                rpc.AddAssemblyContaining<ObserverTestGrain>()
                    .AddAssemblyContaining<IObserverTestGrain>();
                rpc.Services.AddRpcAuthorization(options => options.EnableAuthorization = true);
                rpc.Services.AddRpcAuthorizationFilter<DenySelectedObserverSubscriptionFilter>();
                rpc.Services.AddSingleton<IRpcTransportFactory>(_ =>
                    new ObserverRecordingTransportFactory(
                        new LiteNetLibTransportFactory(isServer: true),
                        _observerSendModes));
            })
            .Build();
        await _server.StartAsync();
    }

    public async Task DisposeAsync()
    {
        foreach (var client in _clients)
        {
            await client.StopAsync();
            client.Dispose();
        }

        if (_server is not null)
        {
            await _server.StopAsync();
            _server.Dispose();
        }
    }

    [Fact]
    public async Task Subscribe_Receives_Server_Pushed_Callbacks_In_Order()
    {
        var (host, client) = await StartClientAsync("observer-order");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("shared");

        await grain.Subscribe(reference);
        await grain.NotifyMany(10, 4);

        await observer.WaitForCountAsync(4);
        Assert.Equal(new[] { 10, 11, 12, 13 }, observer.Values);
        Assert.Single(host.Services.GetRequiredService<RpcObserverDirectory>().GetLiveObserverIds());
    }

    [Fact]
    public async Task Unsubscribe_And_Delete_Stop_Delivery()
    {
        var (_, client) = await StartClientAsync("observer-delete");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("shared");

        await grain.Subscribe(reference);
        await grain.Notify(1);
        await observer.WaitForCountAsync(1);

        await grain.Unsubscribe(reference);
        await grain.Notify(2);
        await Task.Delay(200);
        Assert.Equal(new[] { 1 }, observer.Values);

        client.DeleteObjectReference<IObserverTestObserver>(reference);
        Assert.Throws<ArgumentException>(() => client.DeleteObjectReference<IObserverTestObserver>(reference));
        await grain.Notify(3);
        await Task.Delay(200);
        Assert.Equal(new[] { 1 }, observer.Values);
    }

    [Fact]
    public async Task Two_Clients_Receive_Independent_Callbacks()
    {
        var (_, client1) = await StartClientAsync("observer-one");
        var (_, client2) = await StartClientAsync("observer-two");
        var observer1 = new RecordingObserver();
        var observer2 = new RecordingObserver();
        var reference1 = client1.CreateObjectReference<IObserverTestObserver>(observer1);
        var reference2 = client2.CreateObjectReference<IObserverTestObserver>(observer2);
        var grain1 = client1.GetGrain<IObserverTestGrain>("shared");
        var grain2 = client2.GetGrain<IObserverTestGrain>("shared");

        await grain1.Subscribe(reference1);
        await grain2.Subscribe(reference2);
        await grain1.Notify(42);

        await Task.WhenAll(observer1.WaitForCountAsync(1), observer2.WaitForCountAsync(1));
        Assert.Equal(new[] { 42 }, observer1.Values);
        Assert.Equal(new[] { 42 }, observer2.Values);
        Assert.NotEqual(reference1.GetGrainId(), reference2.GetGrainId());
    }

    [Fact]
    public async Task Disconnected_Client_Is_Removed_Without_Stalling_Remaining_Observer()
    {
        var (host1, client1) = await StartClientAsync("observer-dead");
        var (_, client2) = await StartClientAsync("observer-live");
        var deadObserver = new RecordingObserver();
        var liveObserver = new RecordingObserver();
        var deadReference = client1.CreateObjectReference<IObserverTestObserver>(deadObserver);
        var liveReference = client2.CreateObjectReference<IObserverTestObserver>(liveObserver);
        var grain = client2.GetGrain<IObserverTestGrain>("dead-cleanup");

        await client1.GetGrain<IObserverTestGrain>("dead-cleanup").Subscribe(deadReference);
        await grain.Subscribe(liveReference);
        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.Count == 2);

        await StopClientAsync(host1);
        await WaitUntilAsync(() => !registry.IsRegistered(deadReference.GetGrainId()));
        Assert.True(registry.IsRegistered(liveReference.GetGrainId()));

        await grain.Notify(7).WaitAsync(TimeSpan.FromSeconds(2));
        await liveObserver.WaitForCountAsync(1);
        Assert.Equal(new[] { 7 }, liveObserver.Values);
        Assert.Empty(deadObserver.Values);
    }

    [Fact]
    public async Task Delete_Removes_Addressability_Even_When_Grain_Retains_Stale_Subscription()
    {
        var (_, client) = await StartClientAsync("observer-local-delete");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("delete-stale");
        await grain.Subscribe(reference);

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.IsRegistered(reference.GetGrainId()));
        client.DeleteObjectReference<IObserverTestObserver>(reference);
        await WaitUntilAsync(() => !registry.IsRegistered(reference.GetGrainId()));

        Assert.Equal(1, await grain.GetSubscriptionCount());
        await grain.Notify(99).WaitAsync(TimeSpan.FromSeconds(2));
        await Task.Delay(200);
        Assert.Empty(observer.Values);
    }

    [Fact]
    public async Task Unknown_And_Mismatched_Object_Ids_Are_Rejected_Loudly()
    {
        var logs = new CapturingLoggerProvider();
        var (_, client) = await StartClientAsync(
            "observer-reject",
            configureLogging: logging => logging.AddProvider(logs));
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("reject");
        await grain.Subscribe(reference);

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.TryGetConnection(reference.GetGrainId(), out _));
        Assert.True(registry.TryGetConnection(reference.GetGrainId(), out var connection));

        var unknownId = RpcObserverId.Create("observer-reject");
        await registry.SendAsync(connection!, new RpcObserverRequest
        {
            ObserverId = unknownId,
            InterfaceType = Assert.IsAssignableFrom<GrainReference>(reference).InterfaceType,
            InvokablePayload = Array.Empty<byte>()
        }, RpcDeliveryMode.ReliableOrdered);
        await WaitUntilAsync(() => logs.Contains(LogLevel.Error, unknownId.ToString()));
        Assert.True(registry.IsRegistered(reference.GetGrainId()));

        await registry.SendAsync(connection!, new RpcObserverRequest
        {
            ObserverId = reference.GetGrainId(),
            InterfaceType = GrainInterfaceType.Create("rpc.observer.mismatch"),
            InvokablePayload = Array.Empty<byte>()
        }, RpcDeliveryMode.ReliableOrdered);
        await Task.Delay(200);
        Assert.True(registry.IsRegistered(reference.GetGrainId()));
        Assert.True(logs.Contains(LogLevel.Error, "does not exactly match")
            || logs.Contains(LogLevel.Error, "registered as"));
        Assert.Empty(observer.Values);
    }

    [Fact]
    public async Task Lying_Invokable_Cannot_Invoke_A_NonObserver_Method()
    {
        var (host, client) = await StartClientAsync("observer-lying-invokable");
        var observer = new LyingInvokableTarget();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("lying-invokable");
        await grain.Subscribe(reference);

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.TryGetConnection(reference.GetGrainId(), out _));
        Assert.True(registry.TryGetConnection(reference.GetGrainId(), out var connection));

        var payload = host.Services.GetRequiredService<RpcSerializationSessionFactory>()
            .SerializeWithIsolatedSession<object>(
                host.Services.GetRequiredService<Serializer>(),
                new LyingObserverInvokable());
        await registry.SendAsync(connection!, new RpcObserverRequest
        {
            ObserverId = reference.GetGrainId(),
            InterfaceType = Assert.IsAssignableFrom<GrainReference>(reference).InterfaceType,
            InvokablePayload = payload
        }, RpcDeliveryMode.ReliableOrdered);

        await Task.Delay(300);
        Assert.False(observer.NonObserverMethodCalled);
        Assert.Empty(observer.Values);
    }

    [Fact]
    public async Task Reconnect_Replays_Live_Object_Id_Without_Resubscribing()
    {
        var (host, client) = await StartClientAsync("observer-reconnect", options =>
        {
            options.Reconnection.InitialDelayMs = 50;
            options.Reconnection.MaxDelayMs = 200;
            options.Reconnection.MaxAttempts = 30;
        });
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("reconnect");
        await grain.Subscribe(reference);
        await grain.Notify(1);
        await observer.WaitForCountAsync(1);

        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<IRpcClient>().ConnectionStateChanged += (_, args) =>
        {
            if (args.NewState == RpcConnectionState.Connected && args.IsReconnection)
            {
                reconnected.TrySetResult();
            }
        };

        var outsideClient = host.Services.GetRequiredService<OutsideRpcClient>();
        var transportsField = typeof(OutsideRpcClient).GetField("_transports", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var transports = Assert.IsType<ConcurrentDictionary<string, IRpcTransport>>(transportsField.GetValue(outsideClient));
        await Assert.Single(transports.Values).StopAsync(CancellationToken.None);
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.IsRegistered(reference.GetGrainId()));
        Assert.Equal(1, await grain.GetSubscriptionCount());
        await grain.Notify(2);
        await observer.WaitForCountAsync(2);
        Assert.Equal(new[] { 1, 2 }, observer.Values);
    }

    [Fact]
    public async Task Delete_During_Reconnect_Handshake_Does_Not_Resurrect_The_Route()
    {
        var (host, client) = await StartClientAsync("observer-delete-handshake", options =>
        {
            options.Reconnection.InitialDelayMs = 25;
            options.Reconnection.MaxDelayMs = 100;
            options.Reconnection.MaxAttempts = 30;
        });
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("delete-handshake");
        await grain.Subscribe(reference);

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.TryGetConnection(reference.GetGrainId(), out _));
        Assert.True(registry.TryGetConnection(reference.GetGrainId(), out var initialConnection));

        var manifestProvider = host.Services.GetRequiredKeyedService<MultiServerManifestProvider>("rpc");
        var updateLock = Assert.IsType<SemaphoreSlim>(
            typeof(MultiServerManifestProvider)
                .GetField("_updateLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manifestProvider));
        await updateLock.WaitAsync();
        try
        {
            await GetClientTransport(host).StopAsync(CancellationToken.None);
            await WaitUntilAsync(() =>
                registry.TryGetConnection(reference.GetGrainId(), out var replacement)
                && !ReferenceEquals(initialConnection, replacement));

            client.DeleteObjectReference<IObserverTestObserver>(reference);
        }
        finally
        {
            updateLock.Release();
        }

        await WaitUntilAsync(
            () => !registry.IsRegistered(reference.GetGrainId()),
            timeoutMs: 2_000);
    }

    [Fact]
    public async Task Superseded_Physical_Connection_Cannot_Replay_A_Late_Callback()
    {
        var transportFactory = new LateReplayTransportFactory();
        var (host, client) = await StartClientAsync(
            "observer-stale-physical",
            options =>
            {
                options.Reconnection.InitialDelayMs = 25;
                options.Reconnection.MaxDelayMs = 100;
                options.Reconnection.MaxAttempts = 30;
            },
            transportFactory: transportFactory);
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("stale-physical");
        await grain.Subscribe(reference);
        await grain.Notify(1);
        await observer.WaitForCountAsync(1);

        var oldTransport = Assert.Single(transportFactory.Created);
        Assert.True(oldTransport.HasCapturedObserverCallback);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.Services.GetRequiredService<IRpcClient>().ConnectionStateChanged += (_, args) =>
        {
            if (args.NewState == RpcConnectionState.Connected && args.IsReconnection)
            {
                reconnected.TrySetResult();
            }
        };

        await oldTransport.StopAsync(CancellationToken.None);
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));
        oldTransport.ReplayCapturedObserverCallback();
        await Task.Delay(300);

        Assert.Equal(new[] { 1 }, observer.Values);
    }

    [Fact]
    public async Task Superseded_Physical_Connection_Cannot_Complete_A_Replacement_Handshake()
    {
        var transportFactory = new DelayedHandshakeAckTransportFactory();
        var (host, client) = await StartClientAsync(
            "observer-stale-handshake-ack",
            options =>
            {
                options.Reconnection.InitialDelayMs = 25;
                options.Reconnection.MaxDelayMs = 100;
                options.Reconnection.MaxAttempts = 30;
            },
            transportFactory: transportFactory);
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("stale-handshake-ack");
        await grain.Subscribe(reference);

        var oldTransport = Assert.Single(transportFactory.Created);
        Assert.True(oldTransport.HasCapturedHandshakeAck);
        var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rpcClient = host.Services.GetRequiredService<IRpcClient>();
        rpcClient.ConnectionStateChanged += (_, args) =>
        {
            if (args.NewState == RpcConnectionState.Connected && args.IsReconnection)
            {
                reconnected.TrySetResult();
            }
        };

        await oldTransport.StopAsync(CancellationToken.None);
        await WaitUntilAsync(() => transportFactory.Created.Length == 2
            && transportFactory.Created[1].HasHeldHandshakeAck);
        var replacementTransport = transportFactory.Created[1];

        // The retained old delegate models a delayed/replayed packet from a physical
        // connection which has already been superseded. It must not complete the replacement
        // attempt or admit callbacks on the old connection.
        oldTransport.ReplayCapturedHandshakeAck();
        await Task.Delay(200);
        Assert.False(reconnected.Task.IsCompleted);
        Assert.Equal(
            RpcConnectionState.Reconnecting,
            Assert.Single(rpcClient.GetConnectionStates().Values));

        replacementTransport.ReleaseHeldHandshakeAck();
        await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(15));

        await grain.Notify(1);
        await observer.WaitForCountAsync(1);
        Assert.Equal(new[] { 1 }, observer.Values);
    }

    [Fact]
    public async Task Reconnect_Callback_Is_Admitted_While_Manifest_Update_Is_Still_Completing()
    {
        var (host, client) = await StartClientAsync("observer-ack-gate", options =>
        {
            options.Reconnection.InitialDelayMs = 25;
            options.Reconnection.MaxDelayMs = 100;
            options.Reconnection.MaxAttempts = 30;
        });
        var (_, notifierClient) = await StartClientAsync("observer-ack-notifier");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("ack-gate");
        var notifier = notifierClient.GetGrain<IObserverTestGrain>("ack-gate");
        await grain.Subscribe(reference);
        await grain.Notify(1);
        await observer.WaitForCountAsync(1);

        var registry = GetServerRegistry();
        Assert.True(registry.TryGetConnection(reference.GetGrainId(), out var initialConnection));
        var manifestProvider = host.Services.GetRequiredKeyedService<MultiServerManifestProvider>("rpc");
        var updateLock = Assert.IsType<SemaphoreSlim>(
            typeof(MultiServerManifestProvider)
                .GetField("_updateLock", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(manifestProvider));
        await updateLock.WaitAsync();
        try
        {
            await GetClientTransport(host).StopAsync(CancellationToken.None);
            await WaitUntilAsync(() =>
                registry.TryGetConnection(reference.GetGrainId(), out var replacement)
                && !ReferenceEquals(initialConnection, replacement));

            await notifier.Notify(2);
            await observer.WaitForCountAsync(2).WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(new[] { 1, 2 }, observer.Values);
        }
        finally
        {
            updateLock.Release();
        }
    }

    [Fact]
    public async Task Callback_Queue_Is_Bounded_And_Does_Not_Hold_Grain_Turn()
    {
        var logs = new CapturingLoggerProvider();
        var (_, client) = await StartClientAsync(
            "observer-overflow",
            options => options.MaxPendingObserverCallbacks = 2,
            logging => logging.AddProvider(logs));
        using var observer = new BlockingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("overflow");
        await grain.Subscribe(reference);

        await grain.NotifyMany(1, 8).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(observer.Entered.Wait(TimeSpan.FromSeconds(5)));
        await WaitUntilAsync(() => logs.Contains(LogLevel.Error, "queue") && logs.Contains(LogLevel.Error, "full"));

        observer.Release.Set();
        await WaitUntilAsync(() => observer.Values.Count > 0);
        Assert.InRange(observer.Values.Count, 1, 2);

        await grain.Notify(99);
        await WaitUntilAsync(() => observer.Values.Contains(99), timeoutMs: 2_000);
    }

    [Fact]
    public async Task Observer_Add_Control_Cannot_Allocate_A_Server_Registration()
    {
        var (host, _) = await StartClientAsync("observer-control-add");
        var observerId = RpcObserverId.Create("observer-control-add");

        await SendObserverRegistrationAsync(host, observerId, remove: false);
        await Task.Delay(200);

        Assert.False(GetServerRegistry().IsRegistered(observerId));
    }

    [Fact]
    public async Task Authorization_Denial_Does_Not_Register_Observer_Arguments()
    {
        var (_, client) = await StartClientAsync("observer-auth-denied");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("denied-registration");
        var grainId = grain.GetGrainId();
        DenySelectedObserverSubscriptionFilter.DeniedGrains[grainId] = 0;

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.Subscribe(reference));
            Assert.Contains("Authorization denied", exception.Message);
            Assert.False(GetServerRegistry().IsRegistered(reference.GetGrainId()));
        }
        finally
        {
            DenySelectedObserverSubscriptionFilter.DeniedGrains.TryRemove(grainId, out _);
        }
    }

    [Fact]
    public void Observer_Registrations_Are_Capped_Per_Connection()
    {
        var registry = GetServerRegistry();
        var connection = registry.CreateConnectionProbe();
        var clientId = "observer-cap";
        for (var index = 0; index < 4; index++)
        {
            registry.Register(RpcObserverId.Create(clientId), connection, clientId);
        }

        var exception = Assert.Throws<TargetInvocationException>(() =>
            registry.Register(RpcObserverId.Create(clientId), connection, clientId));
        Assert.IsType<InvalidOperationException>(exception.InnerException);
        Assert.Contains("limit", exception.InnerException!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(4, registry.Count);

        registry.RemoveConnection(connection);
    }

    [Fact]
    public async Task Blocked_Callback_Does_Not_Block_A_Later_Serial_Grain_Turn()
    {
        // A callback issued from Notify must be fire-and-forget from the server activation's
        // perspective. Hold the client callback indefinitely, then make a second request to
        // the same (non-reentrant) grain: it would deadlock behind Notify if observer delivery
        // awaited client execution or queue capacity while holding the WP1.5 turn.
        var (_, client) = await StartClientAsync("observer-turn-deadlock");
        using var observer = new BlockingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("turn-deadlock");
        await grain.Subscribe(reference);

        await grain.Notify(1).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(observer.Entered.Wait(TimeSpan.FromSeconds(5)), "The observer callback did not start.");

        // GetSubscriptionCount queues behind Notify in the grain's serial-turn queue. It must
        // still complete while the callback remains blocked on the client.
        Assert.Equal(1, await grain.GetSubscriptionCount().WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task Delete_Prevents_New_Admission_And_Does_Not_Wait_For_A_Dequeued_Callback()
    {
        var (host, client) = await StartClientAsync("observer-delete-race");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var directory = host.Services.GetRequiredService<RpcObserverDirectory>();
        Assert.True(directory.TryGet(reference.GetGrainId(), out var entry, out _));

        using var invokable = new InvokeGatedInvokable();
        Assert.Equal(
            RpcObserverDirectory.Entry.ObserverEnqueueResult.Accepted,
            entry!.TryEnqueue(invokable));
        Assert.True(invokable.InvokeEntered.Wait(TimeSpan.FromSeconds(5)));

        client.DeleteObjectReference<IObserverTestObserver>(reference);
        Assert.Equal(
            RpcObserverDirectory.Entry.ObserverEnqueueResult.Stopped,
            entry.TryEnqueue(new LyingObserverInvokable()));

        invokable.AllowInvokeToComplete.Set();
        await invokable.Disposed.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(invokable.CompletedAfterDeleteReturned);
    }

    [Fact]
    public async Task Client_Stop_Is_Not_Blocked_By_A_NonReturning_Observer_Callback()
    {
        var (host, client) = await StartClientAsync("observer-stop-blocked");
        using var observer = new BlockingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("stop-blocked");
        await grain.Subscribe(reference);
        await grain.Notify(1);
        Assert.True(observer.Entered.Wait(TimeSpan.FromSeconds(5)));

        try
        {
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            observer.Release.Set();
        }
    }

    [Fact]
    public async Task Target_Collected_After_Admission_Sends_A_Stale_Route_Rejection()
    {
        var transportFactory = new LateReplayTransportFactory();
        var (host, client) = await StartClientAsync(
            "observer-collected-after-admission",
            options => options.MaxPendingObserverCallbacks = 4,
            transportFactory: transportFactory);
        using var observer = new BlockingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("collected-after-admission");
        await grain.Subscribe(reference);
        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.IsRegistered(reference.GetGrainId()));

        // Capture and replay the first real server callback after it has started. The replay
        // passes normal receive-side admission while the weak target is live, then becomes the
        // exact post-admission weak-target transition which must remove the server route.
        await grain.Notify(1);
        Assert.True(observer.Entered.Wait(TimeSpan.FromSeconds(5)));
        var transport = Assert.Single(transportFactory.Created);
        Assert.True(transport.HasCapturedObserverCallback);
        var directory = host.Services.GetRequiredService<RpcObserverDirectory>();
        Assert.True(directory.TryGet(reference.GetGrainId(), out var entry, out _));
        var entryType = typeof(RpcObserverDirectory.Entry);
        var queueLock = entryType.GetField("_queueLock", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(entry)!;
        var queue = Assert.IsAssignableFrom<System.Collections.ICollection>(
            entryType.GetField("_queue", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(entry));
        transport.ReplayCapturedObserverCallback();
        await WaitUntilAsync(() =>
        {
            lock (queueLock)
            {
                return queue.Count == 1;
            }
        });

        var weakTarget = Assert.IsType<WeakReference<IGrainObserver>>(
            typeof(RpcObserverDirectory.Entry)
                .GetField("_target", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(entry));
        weakTarget.SetTarget(null!);
        observer.Release.Set();

        // Inspect the directory directly: TryGet would remove a dead target itself and therefore
        // mask the queue-worker regression this test is intended to cover.
        await WaitUntilAsync(() => directory.Count == 0, timeoutMs: 2_000);
        await WaitUntilAsync(
            () => !registry.IsRegistered(reference.GetGrainId()),
            timeoutMs: 2_000);
        Assert.False(directory.TryGet(reference.GetGrainId(), out _, out _));
    }

    [Fact]
    public void ReRegistration_Replaces_The_Old_Route_And_Stale_Close_Cannot_Remove_It()
    {
        // Model a duplicate re-registration during reconnect. The replacement must own the id
        // atomically before the stale connection's close cleanup runs; otherwise connection
        // churn either leaks the old reverse-set entry or tears down the newly restored route.
        var registry = GetServerRegistry();
        var observerId = RpcObserverId.Create("observer-reconnect-churn");
        var oldConnection = registry.CreateConnectionProbe();
        var replacementConnection = registry.CreateConnectionProbe();

        registry.Register(observerId, oldConnection, "observer-reconnect-churn");
        registry.Register(observerId, replacementConnection, "observer-reconnect-churn");
        registry.RemoveConnection(oldConnection);

        Assert.True(registry.TryGetConnection(observerId, out var routedConnection));
        Assert.Same(replacementConnection, routedConnection);
        Assert.Equal(1, registry.Count);

        registry.RemoveConnection(replacementConnection);
        Assert.False(registry.IsRegistered(observerId));
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task Callback_Exception_Does_Not_Poison_Observer_Queue()
    {
        var (_, client) = await StartClientAsync("observer-throws");
        var observer = new ThrowOnceObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("throws");
        await grain.Subscribe(reference);

        await grain.NotifyMany(1, 2);
        await observer.WaitForAttemptsAsync(2);
        Assert.Equal(new[] { 1, 2 }, observer.Attempts);
    }

    [Fact]
    public async Task Awaited_Task_Observer_Method_Completes_The_Grain_Call()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-task");
        var observer = new RoundTripObserver();
        var reference = client.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = client.GetGrain<IObserverRoundTripTestGrain>("roundtrip-task");

        await grain.AwaitTask(reference, 17).WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(new[] { 17 }, observer.Acknowledgements);
    }

    [Fact]
    public async Task Awaited_TaskOfT_Observer_Method_Returns_Its_Value()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-result");
        var observer = new RoundTripObserver();
        var reference = client.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = client.GetGrain<IObserverRoundTripTestGrain>("roundtrip-result");

        var result = await grain.AwaitEcho(reference, "observer-result").WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal("observer-result", result);
        GC.KeepAlive(observer);
    }

    [Fact]
    public async Task Awaited_ValueTask_Observer_Methods_Complete_And_Return_Values()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-valuetask");
        var observer = new RoundTripObserver { EchoPrefix = "value:" };
        var reference = client.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = client.GetGrain<IObserverRoundTripTestGrain>("roundtrip-valuetask");

        await grain.AwaitValueTask(reference, 23).WaitAsync(TimeSpan.FromSeconds(2));
        var result = await grain.AwaitValueTaskEcho(reference, "task").WaitAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(new[] { 23 }, observer.Acknowledgements);
        Assert.Equal("value:task", result);
    }

    [Fact]
    public async Task Awaited_Observer_Exception_Propagates_To_The_Grain()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-exception");
        var observer = new RoundTripObserver { ThrowOnCallback = true };
        var reference = client.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = client.GetGrain<IObserverRoundTripTestGrain>("roundtrip-exception");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => grain.AwaitThrow(reference, "client observer failure"));
        Assert.Contains("client observer failure", exception.Message);
    }

    [Fact]
    public async Task OneWay_Task_Observer_Method_Does_Not_Wait_For_A_Response()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-oneway");
        using var observer = new BlockingRoundTripObserver();
        var reference = client.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = client.GetGrain<IObserverRoundTripTestGrain>("roundtrip-oneway");

        var invocation = grain.AwaitOneWay(reference, 9);
        try
        {
            Assert.True(observer.OneWayEntered.Wait(TimeSpan.FromSeconds(5)), "The one-way observer callback did not start.");
            await invocation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            observer.ReleaseOneWay.Set();
        }
    }

    [Fact]
    public async Task Void_Observer_Method_Remains_Fire_And_Forget()
    {
        var (_, client) = await StartClientAsync("observer-roundtrip-void");
        using var observer = new BlockingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("roundtrip-void");
        await grain.Subscribe(reference);

        var invocation = grain.Notify(9);
        try
        {
            Assert.True(observer.Entered.Wait(TimeSpan.FromSeconds(5)), "The void observer callback did not start.");
            await invocation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        finally
        {
            observer.Release.Set();
        }
    }

    [Fact]
    public async Task Awaited_Observer_Callback_To_A_Disconnected_Client_Faults_Clearly()
    {
        var (deadHost, deadClient) = await StartClientAsync("observer-roundtrip-dead");
        var (_, liveClient) = await StartClientAsync("observer-roundtrip-live");
        var observer = new RoundTripObserver();
        var reference = deadClient.CreateObjectReference<IObserverRoundTripTestObserver>(observer);
        var grain = liveClient.GetGrain<IObserverRoundTripTestGrain>("roundtrip-dead");
        await deadClient.GetGrain<IObserverRoundTripTestGrain>("roundtrip-dead").Subscribe(reference);

        var registry = GetServerRegistry();
        await WaitUntilAsync(() => registry.IsRegistered(reference.GetGrainId()));
        await StopClientAsync(deadHost);
        await WaitUntilAsync(() => !registry.IsRegistered(reference.GetGrainId()));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => grain.AwaitFirstSubscribedTask(1));
        Assert.Contains("not registered or has disconnected", exception.Message);
    }

    [Fact]
    public async Task Two_Clients_Awaited_Observer_Callbacks_Do_Not_Cross_Talk()
    {
        var (_, client1) = await StartClientAsync("observer-roundtrip-one");
        var (_, client2) = await StartClientAsync("observer-roundtrip-two");
        var observer1 = new RoundTripObserver { EchoPrefix = "first:" };
        var observer2 = new RoundTripObserver { EchoPrefix = "second:" };
        var reference1 = client1.CreateObjectReference<IObserverRoundTripTestObserver>(observer1);
        var reference2 = client2.CreateObjectReference<IObserverRoundTripTestObserver>(observer2);
        var grain1 = client1.GetGrain<IObserverRoundTripTestGrain>("roundtrip-two-clients");
        var grain2 = client2.GetGrain<IObserverRoundTripTestGrain>("roundtrip-two-clients");

        var results = await Task.WhenAll(
            grain1.AwaitEcho(reference1, "one"),
            grain2.AwaitEcho(reference2, "two"));

        Assert.Equal(new[] { "first:one", "second:two" }, results);
    }

    [Fact]
    public async Task Observer_RpcMethod_Selects_Server_Transport_Delivery_Mode()
    {
        var (_, client) = await StartClientAsync("observer-modes");
        var observer = new RecordingObserver();
        var reference = client.CreateObjectReference<IObserverTestObserver>(observer);
        var grain = client.GetGrain<IObserverTestGrain>("modes");
        await grain.Subscribe(reference);
        _observerSendModes.Clear();

        await grain.NotifyWithDeliveryModes(3);
        await observer.WaitForCountAsync(3);

        Assert.Equal(
            new[] { RpcDeliveryMode.Unreliable, RpcDeliveryMode.Reliable, RpcDeliveryMode.ReliableOrdered },
            _observerSendModes.ToArray());
    }

    [Fact]
    public async Task Create_Delete_Validation_And_Address_Shape_Match_Observer_Contract()
    {
        var (_, client) = await StartClientAsync("observer-address");
        var (_, foreignClient) = await StartClientAsync("observer-foreign");
        var observer = new RecordingObserver();
        var reference1 = client.CreateObjectReference<IObserverTestObserver>(observer);
        var reference2 = client.CreateObjectReference<IObserverTestObserver>(observer);
        var id1 = reference1.GetGrainId();
        var id2 = reference2.GetGrainId();

        Assert.NotEqual(id1, id2);
        Assert.Equal(GrainTypePrefix.ClientGrainType, id1.Type);
        Assert.True(RpcObserverId.TryParse(id1, out var clientId, out var scope));
        Assert.Equal("observer-address", clientId);
        Assert.NotEmpty(scope);
        Assert.Throws<ArgumentException>(() => client.CreateObjectReference<IObserverTestObserver>(new WrongObserver()));
        Assert.Throws<ArgumentException>(() => client.CreateObjectReference<IObserverTestObserver>(reference1));
        Assert.Throws<ArgumentException>(() => client.CreateObjectReference<IObserverTestObserver>(new ObserverGrainImplementation()));
        Assert.Throws<NotSupportedException>(() => client.CreateObjectReference<IInvalidObserver>(new InvalidObserver()));
        Assert.Throws<ArgumentException>(() => client.DeleteObjectReference<IObserverTestObserver>(observer));

        var foreignReference = foreignClient.CreateObjectReference<IObserverTestObserver>(new RecordingObserver());
        Assert.Throws<ArgumentException>(() => client.DeleteObjectReference<IObserverTestObserver>(foreignReference));

        client.DeleteObjectReference<IObserverTestObserver>(reference1);
        client.DeleteObjectReference<IObserverTestObserver>(reference2);
        Assert.Throws<ArgumentException>(() => client.DeleteObjectReference<IObserverTestObserver>(reference1));
    }

    [Fact]
    public void MaxPendingObserverCallbacks_Must_Be_Positive()
    {
        var validator = new RpcClientOptionsValidator(
            Microsoft.Extensions.Options.Options.Create(new RpcClientOptions
            {
                ClientId = "valid",
                MaxPendingObserverCallbacks = 0
            }));

        var exception = Assert.Throws<OrleansConfigurationException>(validator.ValidateConfiguration);
        Assert.Contains(nameof(RpcClientOptions.MaxPendingObserverCallbacks), exception.Message);
    }

    private async Task<(IHost Host, IClusterClient Client)> StartClientAsync(
        string clientId,
        Action<RpcClientOptions>? configure = null,
        Action<ILoggingBuilder>? configureLogging = null,
        IRpcTransportFactory? transportFactory = null)
    {
        var host = Host.CreateDefaultBuilder()
            .ConfigureLogging(logging =>
            {
                logging.ClearProviders().SetMinimumLevel(LogLevel.Warning);
                configureLogging?.Invoke(logging);
            })
            .UseOrleansRpcClientStandalone(rpc =>
            {
                rpc.ConnectTo("127.0.0.1", ServerPort);
                rpc.UseLiteNetLib();
                if (transportFactory is not null)
                {
                    rpc.Services.AddSingleton(transportFactory);
                }
                rpc.Services.AddSerializer(serializer => serializer.AddAssembly(typeof(IObserverTestGrain).Assembly));
                rpc.Services.AddSerializer(serializer => serializer.AddAssembly(typeof(ObserverTests).Assembly));
                rpc.Services.Configure<RpcClientOptions>(options =>
                {
                    options.ClientId = clientId;
                    configure?.Invoke(options);
                });
            })
            .Build();
        _clients.Add(host);
        await host.StartAsync();
        return (host, host.Services.GetRequiredService<IClusterClient>());
    }

    private async Task StopClientAsync(IHost host)
    {
        _clients.Remove(host);
        await host.StopAsync();
        host.Dispose();
    }

    private ServerObserverRegistryProbe GetServerRegistry() => new(_server!.Services);

    private static Task SendObserverRegistrationAsync(IHost host, GrainId observerId, bool remove)
    {
        var serializer = host.Services.GetRequiredService<RpcMessageSerializer>();
        var data = serializer.SerializeMessage(new RpcObserverRegistration
        {
            ObserverIds = new[] { observerId },
            Remove = remove
        });

        return GetClientConnection(host).SendAsync(data, RpcDeliveryMode.ReliableOrdered, CancellationToken.None);
    }

    private static RpcConnection GetClientConnection(IHost host)
    {
        var outsideClient = host.Services.GetRequiredService<OutsideRpcClient>();
        var manager = Assert.IsType<RpcConnectionManager>(
            typeof(OutsideRpcClient)
                .GetField("_connectionManager", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(outsideClient));
        return Assert.Single(manager.GetAllConnections().Values);
    }

    private static IRpcTransport GetClientTransport(IHost host)
    {
        var outsideClient = host.Services.GetRequiredService<OutsideRpcClient>();
        var transports = Assert.IsType<ConcurrentDictionary<string, IRpcTransport>>(
            typeof(OutsideRpcClient)
                .GetField("_transports", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(outsideClient));
        return Assert.Single(transports.Values);
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 10_000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(20);
        }

        Assert.True(condition(), "Condition was not satisfied before timeout.");
    }

    private sealed class RecordingObserver : IObserverTestObserver
    {
        private readonly ConcurrentQueue<int> _values = new();
        private readonly SemaphoreSlim _received = new(0);

        public int[] Values => _values.ToArray();

        public void OnNext(int value)
        {
            _values.Enqueue(value);
            _received.Release();
        }

        public void OnUnreliable(int value) => OnNext(value);

        public void OnReliable(int value) => OnNext(value);

        public async Task WaitForCountAsync(int count)
        {
            while (_values.Count < count)
            {
                await _received.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class RoundTripObserver : IObserverRoundTripTestObserver
    {
        private readonly ConcurrentQueue<int> _acknowledgements = new();

        public IReadOnlyCollection<int> Acknowledgements => _acknowledgements.ToArray();
        public bool ThrowOnCallback { get; init; }
        public string EchoPrefix { get; init; } = string.Empty;

        public Task Acknowledge(int value)
        {
            _acknowledgements.Enqueue(value);
            return Task.CompletedTask;
        }

        public Task<string> Echo(string value) => Task.FromResult(EchoPrefix + value);

        public Task Throw(string message)
            => ThrowOnCallback
                ? Task.FromException(new InvalidOperationException(message))
                : Task.CompletedTask;

        public Task OneWay(int value) => Task.CompletedTask;

        public ValueTask ValueTaskAcknowledge(int value)
        {
            _acknowledgements.Enqueue(value);
            return ValueTask.CompletedTask;
        }

        public ValueTask<string> ValueTaskEcho(string value) => ValueTask.FromResult(EchoPrefix + value);
    }

    private sealed class BlockingRoundTripObserver : IObserverRoundTripTestObserver, IDisposable
    {
        public ManualResetEventSlim OneWayEntered { get; } = new();
        public ManualResetEventSlim ReleaseOneWay { get; } = new();

        public Task Acknowledge(int value) => Task.CompletedTask;
        public Task<string> Echo(string value) => Task.FromResult(value);
        public Task Throw(string message) => Task.CompletedTask;

        public Task OneWay(int value)
        {
            OneWayEntered.Set();
            ReleaseOneWay.Wait(TimeSpan.FromSeconds(10));
            return Task.CompletedTask;
        }

        public ValueTask ValueTaskAcknowledge(int value) => ValueTask.CompletedTask;
        public ValueTask<string> ValueTaskEcho(string value) => ValueTask.FromResult(value);

        public void Dispose()
        {
            ReleaseOneWay.Set();
            OneWayEntered.Dispose();
            ReleaseOneWay.Dispose();
        }
    }

    private sealed class WrongObserver : IGrainObserver
    {
    }

    public interface IInvalidObserver : IGrainObserver
    {
        IAsyncEnumerable<int> InvalidCallback();
    }

    public sealed class InvalidObserver : IInvalidObserver
    {
        public async IAsyncEnumerable<int> InvalidCallback()
        {
            yield return 1;
            await Task.CompletedTask;
        }
    }

    private sealed class ObserverGrainImplementation : Grain, IObserverTestObserver
    {
        public void OnNext(int value) { }
        public void OnUnreliable(int value) { }
        public void OnReliable(int value) { }
    }

    private sealed class BlockingObserver : IObserverTestObserver, IDisposable
    {
        private readonly ConcurrentQueue<int> _values = new();
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        public IReadOnlyCollection<int> Values => _values.ToArray();

        public void OnNext(int value)
        {
            Entered.Set();
            Release.Wait(TimeSpan.FromSeconds(10));
            _values.Enqueue(value);
        }

        public void OnUnreliable(int value) => OnNext(value);
        public void OnReliable(int value) => OnNext(value);

        public void Dispose()
        {
            Release.Set();
            Entered.Dispose();
            Release.Dispose();
        }
    }

    private sealed class ThrowOnceObserver : IObserverTestObserver
    {
        private readonly ConcurrentQueue<int> _attempts = new();
        private readonly SemaphoreSlim _attempted = new(0);
        public int[] Attempts => _attempts.ToArray();

        public void OnNext(int value)
        {
            _attempts.Enqueue(value);
            _attempted.Release();
            if (value == 1)
            {
                throw new InvalidOperationException("expected callback failure");
            }
        }

        public void OnUnreliable(int value) => OnNext(value);
        public void OnReliable(int value) => OnNext(value);

        public async Task WaitForAttemptsAsync(int count)
        {
            while (_attempts.Count < count)
            {
                await _attempted.WaitAsync(TimeSpan.FromSeconds(10));
            }
        }
    }

    private sealed class LyingInvokableTarget : IObserverTestObserver
    {
        private readonly ConcurrentQueue<int> _values = new();
        public int[] Values => _values.ToArray();
        public bool NonObserverMethodCalled { get; private set; }
        public void OnNext(int value) => _values.Enqueue(value);
        public void OnUnreliable(int value) => OnNext(value);
        public void OnReliable(int value) => OnNext(value);
        public void InvokeNonObserverMethod() => NonObserverMethodCalled = true;
    }

    [GenerateSerializer]
    public sealed class LyingObserverInvokable : IInvokable
    {
        [NonSerialized]
        private ITargetHolder? _target;
        public object? GetTarget() => _target?.GetTarget();
        public void SetTarget(ITargetHolder holder) => _target = holder;
        public ValueTask<Response> Invoke()
        {
            var target = _target?.GetTarget() as LyingInvokableTarget
                ?? throw new InvalidOperationException("The lying invokable was not bound to its expected test target.");
            target.InvokeNonObserverMethod();
            return new ValueTask<Response>(Response.Completed);
        }

        public int GetArgumentCount() => 0;
        public object? GetArgument(int index) => throw new ArgumentOutOfRangeException(nameof(index));
        public void SetArgument(int index, object value) => throw new ArgumentOutOfRangeException(nameof(index));
        public string GetMethodName() => nameof(IObserverTestObserver.OnNext);
        public string GetInterfaceName() => typeof(IObserverTestObserver).FullName!;
        public string GetActivityName() => $"{GetInterfaceName()}.{GetMethodName()}";
        public MethodInfo GetMethod() => typeof(IObserverTestObserver).GetMethod(nameof(IObserverTestObserver.OnNext))!;
        public Type GetInterfaceType() => typeof(IObserverTestObserver);
        public TimeSpan? GetDefaultResponseTimeout() => null;
        public void Dispose() { }
    }

    private sealed class InvokeGatedInvokable : IInvokable
    {
        public ManualResetEventSlim InvokeEntered { get; } = new();
        public ManualResetEventSlim AllowInvokeToComplete { get; } = new();
        public Task Disposed => _disposed.Task;
        public bool CompletedAfterDeleteReturned { get; private set; }
        private readonly TaskCompletionSource _disposed = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public object? GetTarget() => null;
        public void SetTarget(ITargetHolder holder) { }

        public ValueTask<Response> Invoke()
        {
            InvokeEntered.Set();
            AllowInvokeToComplete.Wait(TimeSpan.FromSeconds(5));
            CompletedAfterDeleteReturned = true;
            return new ValueTask<Response>(Response.Completed);
        }

        public int GetArgumentCount() => 0;
        public object? GetArgument(int index) => throw new ArgumentOutOfRangeException(nameof(index));
        public void SetArgument(int index, object value) => throw new ArgumentOutOfRangeException(nameof(index));
        public string GetMethodName() => nameof(IObserverTestObserver.OnNext);
        public string GetInterfaceName() => typeof(IObserverTestObserver).FullName!;
        public string GetActivityName() => $"{GetInterfaceName()}.{GetMethodName()}";
        public MethodInfo GetMethod() => typeof(IObserverTestObserver).GetMethod(nameof(IObserverTestObserver.OnNext))!;
        public Type GetInterfaceType() => typeof(IObserverTestObserver);
        public TimeSpan? GetDefaultResponseTimeout() => null;

        public void Dispose()
        {
            _disposed.TrySetResult();
            InvokeEntered.Dispose();
            AllowInvokeToComplete.Dispose();
        }
    }

    private sealed class CapturingLoggerProvider : ILoggerProvider
    {
        private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();

        public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);
        public void Dispose() { }

        public bool Contains(LogLevel minimumLevel, string text)
            => _entries.Any(entry => entry.Level >= minimumLevel
                && entry.Message.Contains(text, StringComparison.OrdinalIgnoreCase));

        private sealed class CapturingLogger : ILogger
        {
            private readonly ConcurrentQueue<(LogLevel Level, string Message)> _entries;
            public CapturingLogger(ConcurrentQueue<(LogLevel Level, string Message)> entries) => _entries = entries;
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => _entries.Enqueue((logLevel, formatter(state, exception)));
        }
    }

    private sealed class ObserverRecordingTransportFactory : IRpcTransportFactory
    {
        private readonly IRpcTransportFactory _inner;
        private readonly ConcurrentQueue<RpcDeliveryMode> _modes;

        public ObserverRecordingTransportFactory(IRpcTransportFactory inner, ConcurrentQueue<RpcDeliveryMode> modes)
        {
            _inner = inner;
            _modes = modes;
        }

        public IRpcTransport CreateTransport(IServiceProvider serviceProvider)
            => new ObserverRecordingTransport(_inner.CreateTransport(serviceProvider), _modes);
    }

    private sealed class ObserverRecordingTransport : IRpcTransport
    {
        private readonly IRpcTransport _inner;
        private readonly ConcurrentQueue<RpcDeliveryMode> _modes;

        public ObserverRecordingTransport(IRpcTransport inner, ConcurrentQueue<RpcDeliveryMode> modes)
        {
            _inner = inner;
            _modes = modes;
        }

        public event EventHandler<RpcDataReceivedEventArgs>? DataReceived
        {
            add => _inner.DataReceived += value;
            remove => _inner.DataReceived -= value;
        }

        public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished
        {
            add => _inner.ConnectionEstablished += value;
            remove => _inner.ConnectionEstablished -= value;
        }

        public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
            => _inner.StartAsync(endpoint, cancellationToken);
        public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
            => _inner.ConnectAsync(remoteEndpoint, cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => _inner.StopAsync(cancellationToken);
        public Task SendAsync(IPEndPoint endpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
            => _inner.SendAsync(endpoint, data, mode, token);

        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
        {
            if (data.Length > 0 && data.Span[0] == (byte)RpcMessageType.ObserverRequest)
            {
                _modes.Enqueue(mode);
            }

            return _inner.SendToConnectionAsync(connectionId, data, mode, token);
        }

        public void Dispose() => _inner.Dispose();
    }

    private sealed class LateReplayTransportFactory : IRpcTransportFactory
    {
        private readonly ConcurrentQueue<LateReplayTransport> _created = new();
        public LateReplayTransport[] Created => _created.ToArray();

        public IRpcTransport CreateTransport(IServiceProvider serviceProvider)
        {
            var result = new LateReplayTransport(new LiteNetLibTransportFactory(isServer: false).CreateTransport(serviceProvider));
            _created.Enqueue(result);
            return result;
        }
    }

    private sealed class LateReplayTransport : IRpcTransport
    {
        private readonly IRpcTransport _inner;
        private EventHandler<RpcDataReceivedEventArgs>? _dataReceived;
        private (EventHandler<RpcDataReceivedEventArgs> Handler, RpcDataReceivedEventArgs Args)? _captured;

        public LateReplayTransport(IRpcTransport inner)
        {
            _inner = inner;
            _inner.DataReceived += OnDataReceived;
        }

        public bool HasCapturedObserverCallback => _captured.HasValue;
        public event EventHandler<RpcDataReceivedEventArgs>? DataReceived
        {
            add => _dataReceived += value;
            remove => _dataReceived -= value;
        }
        public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished
        {
            add => _inner.ConnectionEstablished += value;
            remove => _inner.ConnectionEstablished -= value;
        }
        public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        private void OnDataReceived(object? sender, RpcDataReceivedEventArgs args)
        {
            var handler = _dataReceived;
            if (handler is not null
                && args.Data.Length > 0
                && args.Data.Span[0] == (byte)RpcMessageType.ObserverRequest)
            {
                // Transport receive buffers can be reused after the original handler returns.
                // Replay an owned copy so a test failure represents stale-connection routing,
                // not a corrupted pooled buffer.
                _captured = (handler, new RpcDataReceivedEventArgs(args.RemoteEndPoint, args.Data.ToArray()));
            }

            handler?.Invoke(this, args);
        }

        public void ReplayCapturedObserverCallback()
        {
            var captured = _captured ?? throw new InvalidOperationException("No observer callback was captured.");
            captured.Handler(this, captured.Args);
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
            => _inner.StartAsync(endpoint, cancellationToken);
        public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
            => _inner.ConnectAsync(remoteEndpoint, cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => _inner.StopAsync(cancellationToken);
        public Task SendAsync(IPEndPoint endpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
            => _inner.SendAsync(endpoint, data, mode, token);
        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
            => _inner.SendToConnectionAsync(connectionId, data, mode, token);
        public void Dispose()
        {
            _inner.DataReceived -= OnDataReceived;
            _inner.Dispose();
        }
    }

    private sealed class DelayedHandshakeAckTransportFactory : IRpcTransportFactory
    {
        private readonly ConcurrentQueue<DelayedHandshakeAckTransport> _created = new();
        private int _creationCount;
        public DelayedHandshakeAckTransport[] Created => _created.ToArray();

        public IRpcTransport CreateTransport(IServiceProvider serviceProvider)
        {
            // The initial connection must establish normally. Every replacement ack is held so
            // the test can replay an old ack while that replacement attempt is pending.
            var holdHandshakeAck = Interlocked.Increment(ref _creationCount) > 1;
            var result = new DelayedHandshakeAckTransport(
                new LiteNetLibTransportFactory(isServer: false).CreateTransport(serviceProvider),
                holdHandshakeAck);
            _created.Enqueue(result);
            return result;
        }
    }

    private sealed class DelayedHandshakeAckTransport : IRpcTransport
    {
        private readonly IRpcTransport _inner;
        private readonly bool _holdHandshakeAck;
        private readonly object _captureLock = new();
        private EventHandler<RpcDataReceivedEventArgs>? _dataReceived;
        private CapturedData? _capturedHandshakeAck;
        private int _heldAckReleased;

        public DelayedHandshakeAckTransport(IRpcTransport inner, bool holdHandshakeAck)
        {
            _inner = inner;
            _holdHandshakeAck = holdHandshakeAck;
            _inner.DataReceived += OnDataReceived;
        }

        public bool HasCapturedHandshakeAck
        {
            get
            {
                lock (_captureLock)
                {
                    return _capturedHandshakeAck is not null;
                }
            }
        }

        public bool HasHeldHandshakeAck => _holdHandshakeAck && HasCapturedHandshakeAck;

        public event EventHandler<RpcDataReceivedEventArgs>? DataReceived
        {
            add => _dataReceived += value;
            remove => _dataReceived -= value;
        }
        public event EventHandler<RpcConnectionEventArgs>? ConnectionEstablished
        {
            add => _inner.ConnectionEstablished += value;
            remove => _inner.ConnectionEstablished -= value;
        }
        public event EventHandler<RpcConnectionEventArgs>? ConnectionClosed
        {
            add => _inner.ConnectionClosed += value;
            remove => _inner.ConnectionClosed -= value;
        }

        private void OnDataReceived(object? sender, RpcDataReceivedEventArgs args)
        {
            var handler = _dataReceived;
            if (handler is not null
                && args.Data.Length > 0
                && args.Data.Span[0] == (byte)RpcMessageType.HandshakeAck)
            {
                var captured = new CapturedData(
                    handler,
                    new RpcDataReceivedEventArgs(args.RemoteEndPoint, args.Data.ToArray()));
                lock (_captureLock)
                {
                    _capturedHandshakeAck = captured;
                }

                if (_holdHandshakeAck)
                {
                    return;
                }
            }

            handler?.Invoke(this, args);
        }

        public void ReplayCapturedHandshakeAck()
        {
            var captured = GetCapturedHandshakeAck();
            captured.Handler(this, captured.Args);
        }

        public void ReleaseHeldHandshakeAck()
        {
            if (!_holdHandshakeAck)
            {
                throw new InvalidOperationException("This transport does not hold handshake acknowledgments.");
            }

            if (Interlocked.Exchange(ref _heldAckReleased, 1) != 0)
            {
                throw new InvalidOperationException("The held handshake acknowledgment was already released.");
            }

            var captured = GetCapturedHandshakeAck();
            captured.Handler(this, captured.Args);
        }

        private CapturedData GetCapturedHandshakeAck()
        {
            lock (_captureLock)
            {
                return _capturedHandshakeAck
                    ?? throw new InvalidOperationException("No handshake acknowledgment was captured.");
            }
        }

        public Task StartAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
            => _inner.StartAsync(endpoint, cancellationToken);
        public Task ConnectAsync(IPEndPoint remoteEndpoint, CancellationToken cancellationToken)
            => _inner.ConnectAsync(remoteEndpoint, cancellationToken);
        public Task StopAsync(CancellationToken cancellationToken) => _inner.StopAsync(cancellationToken);
        public Task SendAsync(IPEndPoint endpoint, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
            => _inner.SendAsync(endpoint, data, mode, token);
        public Task SendToConnectionAsync(string connectionId, ReadOnlyMemory<byte> data, RpcDeliveryMode mode, CancellationToken token)
            => _inner.SendToConnectionAsync(connectionId, data, mode, token);
        public void Dispose()
        {
            _inner.DataReceived -= OnDataReceived;
            _inner.Dispose();
        }

        private sealed record CapturedData(
            EventHandler<RpcDataReceivedEventArgs> Handler,
            RpcDataReceivedEventArgs Args);
    }

    private sealed class ServerObserverRegistryProbe
    {
        private readonly object _registry;
        private readonly Type _registryType;

        public ServerObserverRegistryProbe(IServiceProvider services)
        {
            _registryType = typeof(IRpcServerLifecycle).Assembly.GetType("Granville.Rpc.RpcObserverRegistry", throwOnError: true)!;
            _registry = services.GetRequiredService(_registryType);
        }

        public int Count => (int)_registryType.GetProperty("Count", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(_registry)!;

        public bool IsRegistered(GrainId observerId)
            => (bool)_registryType.GetMethod("IsRegistered", BindingFlags.Instance | BindingFlags.NonPublic)!
                .Invoke(_registry, new object[] { observerId })!;

        public bool TryGetConnection(GrainId observerId, out object? connection)
        {
            var arguments = new object?[] { observerId, null };
            var result = (bool)_registryType.GetMethod("TryGetConnection")!.Invoke(_registry, arguments)!;
            connection = arguments[1];
            return result;
        }

        public Task SendAsync(object connection, RpcObserverRequest request, RpcDeliveryMode deliveryMode)
            => (Task)connection.GetType().GetMethod("SendObserverAsync")!
                .Invoke(connection, new object[] { request, deliveryMode })!;

        public object CreateConnectionProbe()
            => System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(
                _registryType.Assembly.GetType("Granville.Rpc.RpcConnection", throwOnError: true)!);

        public void Register(GrainId observerId, object connection, string clientId)
            => _registryType.GetMethod("Register")!.Invoke(_registry, new[] { (object)observerId, connection, clientId });

        public void RemoveConnection(object connection)
            => _registryType.GetMethod("RemoveConnection")!.Invoke(_registry, new[] { connection });
    }
}
