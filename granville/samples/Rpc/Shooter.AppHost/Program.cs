using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;

var builder = DistributedApplication.CreateBuilder(args);


// Configuration. Integration tests override these values through the AppHost environment.
var initialActionServerCount = int.TryParse(
    Environment.GetEnvironmentVariable("InitialActionServerCount"), out var configuredActionServers)
    ? configuredActionServers : 4;
var botCount = int.TryParse(Environment.GetEnvironmentVariable("BotCount"), out var configuredBots)
    ? configuredBots : 1;
var siloCount = int.TryParse(Environment.GetEnvironmentVariable("SiloCount"), out var configuredSilos)
    ? configuredSilos : 1;
var transportType = args.FirstOrDefault(arg => arg.StartsWith("--transport="))?.Replace("--transport=", "") ?? "litenetlib";

// Pass environment from parent if available
var aspnetcoreEnv = Environment.GetEnvironmentVariable("ASPNETCORE_ENVIRONMENT");

// Shooter.Bot is a generic host (Host.CreateApplicationBuilder), so it reads DOTNET_ENVIRONMENT,
// not ASPNETCORE_ENVIRONMENT. Without this it comes up as "Production" under Aspire while the
// ASP.NET services come up as "Development" — and its Development-only dev-certificate bypass
// never activates, so registering with the silo over its HTTPS endpoint fails with UntrustedRoot
// on any host where the ASP.NET dev cert is not in the system trust store (i.e. every Linux host).
var dotnetEnv = Environment.GetEnvironmentVariable("DOTNET_ENVIRONMENT") ?? aspnetcoreEnv;

// Add multiple Orleans silos to test SignalR backplane
var silos = new List<IResourceBuilder<ProjectResource>>();
IResourceBuilder<ProjectResource>? primarySilo = null;

// Helper to find next available port block
static int FindAvailablePortBlock(int startBlock, int blockSize = 10)
{
    int currentBlock = startBlock;
    while (currentBlock < 100) // Limit search to prevent infinite loop
    {
        var basePort = 7070 + (currentBlock * blockSize);
        var portsToCheck = new[] { basePort + 1, basePort + 2, basePort + 3 }; // HTTP, HTTPS, Dashboard
        
        bool allAvailable = true;
        foreach (var port in portsToCheck)
        {
            try
            {
                using var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                listener.Start();
                listener.Stop();
            }
            catch
            {
                allAvailable = false;
                break;
            }
        }
        
        if (allAvailable)
            return currentBlock;
            
        currentBlock++;
    }
    throw new InvalidOperationException($"Could not find available port block starting from block {startBlock}");
}

for (int i = 0; i < siloCount; i++)
{
    var siloPort = 11211 + i;  // Changed from 11111 to avoid conflicts with other apps
    var gatewayPort = 30100 + i;  // Changed from 30000 to avoid conflicts with other apps
    
    // Find next available port block
    var blockIndex = FindAvailablePortBlock(i);
    var basePort = 7070 + (blockIndex * 10);
    var httpPort = basePort + 1;        // 7071, 7081, etc.
    var httpsPort = basePort + 10;      // 7080, 7090, etc. - avoid conflict with ActionServer ports
    var dashboardPort = basePort + 11;  // 7081, 7091, etc. - avoid conflict with ActionServer ports
    var siloName = $"shooter-silo-{i}";
    
    var silo = builder.AddProject<Projects.Shooter_Silo>(siloName)
        .WithHttpEndpoint(httpPort, httpPort, isProxied: false)
        .WithHttpEndpoint(dashboardPort, dashboardPort, name: "orleans-dashboard", isProxied: false)
        .WithEndpoint(gatewayPort, gatewayPort, name: "orleans-gateway", scheme: "tcp", isProxied: false)
        .WithEndpoint(siloPort, siloPort, name: "orleans-silo", scheme: "tcp", isProxied: false)
        .WithEnvironment("Orleans:ClusterId", "shooter-cluster")
        .WithEnvironment("Orleans:ServiceId", "shooter-service")
        .WithEnvironment("Orleans:SiloPort", siloPort.ToString())
        .WithEnvironment("Orleans:GatewayPort", gatewayPort.ToString())
        .WithEnvironment("InitialActionServerCount", initialActionServerCount.ToString())
        .WithEnvironment("ASPNETCORE_HTTP_PORT", httpPort.ToString())
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", builder.Configuration["DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"] ?? "http://localhost:19265");

    // A temporary CI home has no trusted development certificate. Internal sample traffic uses
    // the fixed HTTP endpoint in integration tests; interactive runs retain the HTTPS endpoint.
    if (!string.Equals(aspnetcoreEnv, "IntegrationTest", StringComparison.OrdinalIgnoreCase))
    {
        silo.WithHttpsEndpoint(httpsPort, httpsPort, isProxied: false);
    }
    
    // Configure clustering - all silos need to know about the primary
    if (i == 0)
    {
        // First silo is the primary
        primarySilo = silo;
        silo.WithEnvironment("Orleans:IsPrimarySilo", "true");
    }
    else
    {
        // Other silos connect to the primary
        silo.WithEnvironment("Orleans:PrimarySiloEndpoint", "localhost:11211");
        if (primarySilo != null)
        {
            silo.WaitFor(primarySilo);
        }
    }
    
    if (!string.IsNullOrEmpty(aspnetcoreEnv))
    {
        silo.WithEnvironment("ASPNETCORE_ENVIRONMENT", aspnetcoreEnv);
    }
    
    silos.Add(silo);
}

// Add action servers with replicas - they depend on the silos being ready
// Running initial instances to cover a grid of zones
// Create individual instances with specific RPC ports to avoid conflicts
var actionServers = new List<IResourceBuilder<ProjectResource>>();
for (int i = 0; i < initialActionServerCount; i++)
{
    var rpcPort = 12000 + i;
    var httpPort = 7072 + i;  // ActionServers need specific ports 7072-7075
    // Distribute action servers across silos using round-robin
    var targetSilo = silos[i % silos.Count];
    
    var server = builder.AddProject<Projects.Shooter_ActionServer>($"shooter-actionserver-{i}")
        .WithHttpEndpoint(httpPort, httpPort, isProxied: false)  // Bind to specific port
        .WithEnvironment("Orleans__SiloUrl", targetSilo.GetEndpoint("http"))
        .WithEnvironment("Orleans__GatewayEndpoint", targetSilo.GetEndpoint("orleans-gateway"))
        .WithEnvironment("Orleans__ClusterId", "shooter-cluster")
        .WithEnvironment("Orleans__ServiceId", "shooter-service")
        .WithEnvironment("RPC_PORT", rpcPort.ToString())
        .WithEnvironment("ASPIRE_INSTANCE_ID", i.ToString()) // Help identify instances
        .WithEnvironment("ENABLE_PHASER_VIEW", "true") // Use environment variable instead
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", builder.Configuration["DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"] ?? "http://localhost:19265")
        .WithArgs($"--transport={transportType} --phaser-view")
        .WithReference(targetSilo)
        .WaitFor(targetSilo);
    
    // Pass environment from parent if available
    if (!string.IsNullOrEmpty(aspnetcoreEnv))
    {
        server.WithEnvironment("ASPNETCORE_ENVIRONMENT", aspnetcoreEnv);
    }
    
    actionServers.Add(server);
    // Aspire will automatically assign unique HTTP endpoints
}

// Add the Blazor client - it depends on the primary silo being ready
// Client can connect to any silo through the gateway
// Bind to 0.0.0.0 to make it accessible from both Windows and WSL
var client = builder.AddProject<Projects.Shooter_Client>("shooter-client")
    .WithHttpEndpoint(5200, 5200, name: "http", isProxied: false)
    .WithEnvironment("ASPNETCORE_URLS", "http://0.0.0.0:5200")
    .WithEnvironment("SiloUrl", primarySilo!.GetEndpoint("http"))
    .WithEnvironment("RpcTransport", transportType)
    .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", builder.Configuration["DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"] ?? "http://localhost:19265")
    .WithReference(primarySilo!)
    .WaitFor(primarySilo!);

if (!string.IsNullOrEmpty(aspnetcoreEnv))
{
    client.WithEnvironment("ASPNETCORE_ENVIRONMENT", aspnetcoreEnv);
}

// Add bot instances for testing - wait for at least one action server to be ready
for (int i = 0; i < botCount; i++)
{
    // Distribute bots across silos
    var targetSilo = silos[i % silos.Count];
    
    var bot = builder.AddProject<Projects.Shooter_Bot>($"shooter-bot-{i}")
        .WithEnvironment("SiloUrl", targetSilo.GetEndpoint("http"))
        .WithEnvironment("RpcTransport", transportType)
        .WithEnvironment("TestMode", "true")
        .WithEnvironment("ASPIRE_INSTANCE_ID", i.ToString())
        .WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", builder.Configuration["DOTNET_DASHBOARD_OTLP_ENDPOINT_URL"] ?? "http://localhost:19265")
        .WithReference(targetSilo)
        .WaitFor(targetSilo);

    if (!string.IsNullOrEmpty(dotnetEnv))
    {
        bot.WithEnvironment("DOTNET_ENVIRONMENT", dotnetEnv);
    }

    // Wait for at least the first action server
    if (actionServers.Count > 0)
    {
        bot.WaitFor(actionServers[0]);
    }
}

var app = builder.Build();

// Improve graceful shutdown handling
Console.CancelKeyPress += (sender, e) =>
{
    Console.WriteLine("\n🔄 Graceful shutdown initiated... Press Ctrl+C again to force quit.");
    e.Cancel = true; // Prevent immediate termination
    
    // Trigger graceful shutdown
    var cts = new CancellationTokenSource();
    cts.CancelAfter(TimeSpan.FromSeconds(30)); // 30 second timeout for graceful shutdown
    
    _ = Task.Run(async () =>
    {
        try
        {
            await app.StopAsync(cts.Token);
            Console.WriteLine("✅ Graceful shutdown completed.");
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine("⚠️ Graceful shutdown timed out. Forcing exit.");
        }
        Environment.Exit(0);
    });
};

app.Run();
