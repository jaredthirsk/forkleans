using HelloRpc.Contracts;
using Granville.Rpc;
using Granville.Rpc.Hosting;
using Granville.Rpc.Transport.LiteNetLib;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Orleans.Serialization;
using Orleans.Serialization.Configuration;

// This is the whole server: one direct UDP endpoint and one ordinary Orleans-style grain.
var builder = Host.CreateApplicationBuilder(args);
builder.UseOrleansRpc(rpc =>
{
    rpc.ConfigureEndpoint(40000);
    rpc.UseLiteNetLib();
    rpc.AddAssemblyContaining<IHelloGrain>();
    rpc.AddAssemblyContaining<HelloGrain>();
    rpc.Services.AddSingleton<ITypeNameFilter, HelloRpcTypeFilter>();
    rpc.Services.Configure<TypeManifestOptions>(options => options.AllowedTypes.Add("GrainRef"));
});

using var host = builder.Build();
await host.StartAsync();
Console.WriteLine("HelloRpc server listening on UDP 40000 (Ctrl+C shuts it down cleanly).");

// Bootstrap passes this switch so the acceptance run can finish without killing the process.
if (int.TryParse(args.SkipWhile(a => a != "--exit-after-ms").Skip(1).FirstOrDefault(), out var delay))
{
    _ = Task.Delay(delay).ContinueWith(_ => host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication());
}

try
{
    await host.WaitForShutdownAsync();
}
finally
{
    await host.StopAsync();
}

public sealed class HelloGrain : Grain, IHelloGrain
{
    public Task<string> SayHello(string name) => Task.FromResult($"Hello, {name}! (reliable)");

    public Task SendPulse(IHelloObserver observer, int pulse)
    {
        observer.OnPulse($"pulse {pulse} (unreliable method)");
        return Task.CompletedTask;
    }
}
