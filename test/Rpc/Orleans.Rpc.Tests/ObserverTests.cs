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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Runtime;
using Orleans.Serialization;
using Xunit;

namespace Granville.Rpc.Tests;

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
                rpc.AddAssemblyContaining<ObserverTestGrain>()
                    .AddAssemblyContaining<IObserverTestGrain>();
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
        await WaitUntilAsync(() => !registry.IsRegistered(reference.GetGrainId()));
        Assert.True(logs.Contains(LogLevel.Error, "does not exactly match")
            || logs.Contains(LogLevel.Error, "registered as"));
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
        Action<ILoggingBuilder>? configureLogging = null)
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
                rpc.Services.AddSerializer(serializer => serializer.AddAssembly(typeof(IObserverTestGrain).Assembly));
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

    private sealed class WrongObserver : IGrainObserver
    {
    }

    public interface IInvalidObserver : IGrainObserver
    {
        Task InvalidCallback();
    }

    public sealed class InvalidObserver : IInvalidObserver
    {
        public Task InvalidCallback() => Task.CompletedTask;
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
