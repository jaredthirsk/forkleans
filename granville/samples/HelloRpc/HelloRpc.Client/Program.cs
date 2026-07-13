using HelloRpc.Contracts;
using Granville.Rpc;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport.LiteNetLib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans;
using Orleans.Serialization;
using Orleans.Serialization.Configuration;

// Normal RPC registration keeps Orleans-shaped services behind the keyed "rpc" boundary.
var builder = Host.CreateApplicationBuilder(args);
builder.UseOrleansRpcClient(rpc =>
{
    rpc.ConnectTo("127.0.0.1", 40000);
    rpc.UseLiteNetLib();
    rpc.Services.AddSerializer(s => s.AddAssembly(typeof(IHelloGrain).Assembly));
    rpc.Services.AddSingleton<ITypeNameFilter, HelloRpcTypeFilter>();
    rpc.Services.Configure<TypeManifestOptions>(options => options.AllowedTypes.Add("GrainRef"));
});

using var host = builder.Build();
await host.StartAsync();
var rpcFactory = host.Services.GetRequiredRpcGrainFactory(); // selects the keyed RPC factory
var grain = rpcFactory.GetGrain<IHelloGrain>("front-door");
var observer = new ConsoleObserver();
var observerReference = rpcFactory.CreateObjectReference<IHelloObserver>(observer);

Console.WriteLine(await grain.SayHello("developer"));
await grain.SendPulse(observerReference, 1);
await observer.Received.Task.WaitAsync(TimeSpan.FromSeconds(5));

// Always deregister object references and stop the host: UDP sockets and callback routes close
// deterministically, which matters in tests and when embedding RPC beside Orleans.
rpcFactory.DeleteObjectReference<IHelloObserver>(observerReference);
await host.StopAsync();

sealed class ConsoleObserver : IHelloObserver
{
    public TaskCompletionSource Received { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void OnPulse(string message)
    {
        Console.WriteLine($"Observer callback: {message}");
        Received.TrySetResult();
    }
}
