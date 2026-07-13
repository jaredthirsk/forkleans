using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Serialization;
using Orleans.Reminders;
using Shooter.Silo;
using Shooter.Silo.Configuration;
using Shooter.Silo.Controllers;
using Shooter.ServiceDefaults;
using System.Net;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using UFX.Orleans.SignalRBackplane;

var builder = WebApplication.CreateBuilder(args);

builder.AddServiceDefaults();

// Configure file logging - DON'T clear providers to keep OpenTelemetry logging
// builder.Logging.ClearProviders(); // Commented out to preserve structured logging to Aspire
builder.Logging.AddConsole();
var logFileName = "../logs/silo.log";
builder.Logging.AddProvider(new FileLoggerProvider(logFileName));

// Add console redirection for stdout and stderr
var consoleLogFileName = logFileName.Replace(".log", "-console.log");
var consoleLogDir = Path.GetDirectoryName(consoleLogFileName);
if (!string.IsNullOrEmpty(consoleLogDir))
{
    Directory.CreateDirectory(consoleLogDir);
}
var consoleWriter = new StreamWriter(consoleLogFileName, append: true) { AutoFlush = true };
var consoleLock = new object();

// Store original console outputs for restoration
var originalOut = Console.Out;
var originalError = Console.Error;

// Redirect console outputs
Console.SetOut(new ConsoleRedirector(originalOut, consoleWriter, "OUT", consoleLock));
Console.SetError(new ConsoleRedirector(originalError, consoleWriter, "ERR", consoleLock));

// Register for cleanup on shutdown
builder.Services.AddSingleton(consoleWriter);
builder.Services.AddHostedService<ConsoleRedirectorCleanupService>();

Console.WriteLine($"Silo logging to: {logFileName}");
Console.WriteLine($"Console output logging to: {consoleLogFileName}");

// Set up unhandled exception handlers to ensure they're captured
AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
{
    var ex = args.ExceptionObject as Exception;
    Console.Error.WriteLine($"Unhandled exception in AppDomain: {ex}");
};

TaskScheduler.UnobservedTaskException += (sender, args) =>
{
    Console.Error.WriteLine($"Unobserved task exception: {args.Exception}");
    args.SetObserved(); // Prevent process termination
};

// Add services
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Add Blazor Server support for monitoring dashboard
builder.Services.AddRazorPages();
builder.Services.AddServerSideBlazor();

// Add Dashboard Chat Service
builder.Services.AddSingleton<Shooter.Silo.Services.DashboardChatService>();

builder.Services.AddHealthChecks()
    .AddCheck<Shooter.Silo.HealthChecks.OrleansHealthCheck>("orleans", tags: new[] { "ready" });

// Add SignalR - Orleans backplane will be configured in the silo builder
builder.Services.AddSignalR();

// Add metrics health check  
builder.Services.AddMetricsHealthCheck("Silo");
builder.Services.AddHttpClient();

// Configure GameSettings
builder.Services.Configure<GameSettings>(builder.Configuration.GetSection("GameSettings"));

// Add ActionServer management service
builder.Services.AddSingleton<Shooter.Silo.Services.ActionServerManager>();
builder.Services.AddHostedService<Shooter.Silo.Services.ActionServerManager>(provider => 
    provider.GetRequiredService<Shooter.Silo.Services.ActionServerManager>());

// Add SiloManager for managing additional silo instances
builder.Services.AddSingleton<Shooter.Silo.Services.SiloManager>();
builder.Services.AddHostedService<Shooter.Silo.Services.SiloManager>(provider => 
    provider.GetRequiredService<Shooter.Silo.Services.SiloManager>());

// Add Silo registration service for multi-silo discovery
builder.Services.AddHostedService<Shooter.Silo.Services.SiloRegistrationService>();

// Add CORS to allow client to call API and SignalR
builder.Services.AddCors(options =>
{
    options.AddPolicy("GameClients", policy =>
    {
        policy.WithOrigins(
                "http://localhost:5000",
                "https://localhost:5001",
                "http://localhost:5173",  // Vite dev server
                "https://localhost:5173"
              )
              .AllowAnyMethod()
              .AllowAnyHeader()
              .AllowCredentials(); // Required for SignalR
    });
});

// Configure Orleans
builder.Host.UseOrleans(siloBuilder =>
{
    // Read Orleans configuration from environment/config
    var siloPort = builder.Configuration.GetValue<int>("Orleans:SiloPort", 11111);
    var gatewayPort = builder.Configuration.GetValue<int>("Orleans:GatewayPort", 30000);
    var clusterId = builder.Configuration.GetValue<string>("Orleans:ClusterId", "dev");
    var serviceId = builder.Configuration.GetValue<string>("Orleans:ServiceId", "ShooterDemo");
    var isPrimarySilo = builder.Configuration.GetValue<bool>("Orleans:IsPrimarySilo", true);
    var primarySiloEndpoint = builder.Configuration.GetValue<string>("Orleans:PrimarySiloEndpoint", $"localhost:{siloPort}");
    
    // Parse primary silo endpoint
    var primaryParts = primarySiloEndpoint.Split(':');
    var primaryHost = primaryParts[0];
    var primaryPort = int.Parse(primaryParts.Length > 1 ? primaryParts[1] : "11111");
    var primaryIp = primaryHost == "localhost" ? IPAddress.Loopback : IPAddress.Parse(primaryHost);
    
    Console.WriteLine($"Configuring Orleans Silo: Port={siloPort}, Gateway={gatewayPort}, Primary={isPrimarySilo}, Cluster={clusterId}");
    
    siloBuilder
        .UseLocalhostClustering(
            siloPort: siloPort,
            gatewayPort: gatewayPort,
            primarySiloEndpoint: new IPEndPoint(primaryIp, primaryPort))
        .Configure<ClusterOptions>(options =>
        {
            options.ClusterId = clusterId;
            options.ServiceId = serviceId;
        })
        .Configure<EndpointOptions>(options =>
        {
            options.AdvertisedIPAddress = IPAddress.Loopback;
            options.SiloPort = siloPort;
            options.GatewayPort = gatewayPort;
            // Explicitly bind gateway to listen on all interfaces for client connections
            options.GatewayListeningEndpoint = new IPEndPoint(IPAddress.Any, gatewayPort);
            options.SiloListeningEndpoint = new IPEndPoint(IPAddress.Any, siloPort);
        })
        // Memory storage using Microsoft.Orleans.Persistence.Memory package
        .AddMemoryGrainStorage("worldStore")
        .AddMemoryGrainStorage("playerStore")
        .AddMemoryGrainStorage("statsStore")
        .AddMemoryGrainStorage("sessionStore")
        // UFX SignalR backplane storage
        .AddMemoryGrainStorage(UFX.Orleans.SignalRBackplane.Constants.StorageName)
        .UseInMemoryReminderService()
        .AddSignalRBackplane()
        ;
        
        // Orleans Dashboard is currently disabled due to compatibility issues with Orleans 9.1.2
        // The dashboard package (8.2.0) is looking for GrainTimerCreationOptions.set_DueTime which doesn't exist in Orleans 9.x
        // TODO: Re-enable when a compatible version is available
        /*
        .UseDashboard(options =>
        {
            options.HostSelf = true;
            
            // Calculate dashboard port based on silo instance
            // Each silo gets a block of 10 ports: silo-0 uses 7070-7079, silo-1 uses 7080-7089, etc.
            // HTTP is at basePort+1, HTTPS at basePort+2, Dashboard at basePort+3
            var siloHttpPort = builder.Configuration.GetValue<int?>("ASPNETCORE_HTTP_PORT") ?? 7071;
            var siloIndex = (siloHttpPort - 7071) / 10; // 7071->0, 7081->1, etc.
            var basePort = 7070 + (siloIndex * 10);
            var dashboardPort = basePort + 3; // Dashboard is at basePort + 3
            
            // Check if port is available and find next available block if not
            dashboardPort = FindAvailablePort(dashboardPort, 10);
            options.Port = dashboardPort;
            
            Console.WriteLine($"Orleans Dashboard will be available at http://localhost:{dashboardPort}/");
        });
        */
});

// Add WorldManagerGrain initializer after Orleans is configured to ensure proper startup order
builder.Services.AddHostedService<Shooter.Silo.Services.WorldManagerInitializer>();

// TODO: Configure RPC client so Silo can communicate with ActionServers
// For now, commenting out complex RPC client configuration to fix build
// The main issues (missing storage provider) are fixed above

// Configure to use the ObjectCopier for types without specific copiers (development only)
builder.Services.Configure<Orleans.Serialization.Configuration.TypeManifestOptions>(options =>
{
    options.AllowAllTypes = true; // Allow all types for development
});

// Add trace logging for Orleans type discovery and grain registration
builder.Logging.AddFilter("Orleans.Metadata", LogLevel.Trace);
builder.Logging.AddFilter("Orleans.Runtime.Catalog", LogLevel.Trace);
builder.Logging.AddFilter("Orleans.Runtime.Placement", LogLevel.Trace);

// Force load grain assembly to ensure it's available for discovery
var grainAssembly = typeof(Shooter.Silo.Grains.WorldManagerGrain).Assembly;
Console.WriteLine($"Loaded grain assembly: {grainAssembly.FullName}");
foreach (var type in grainAssembly.GetTypes())
{
    if (type.IsClass && !type.IsAbstract && typeof(Orleans.Grain).IsAssignableFrom(type))
    {
        Console.WriteLine($"Found grain implementation: {type.FullName}");
    }
}

var app = builder.Build();

app.MapDefaultEndpoints();

// Map health checks with specific routes
// Note: MapDefaultEndpoints() may already map /health, so we'll use different paths
app.MapHealthChecks("/healthz");
app.MapHealthChecks("/ready", new Microsoft.AspNetCore.Diagnostics.HealthChecks.HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});

// Configure pipeline
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
}

if (!app.Environment.IsEnvironment("IntegrationTest"))
{
    app.UseHttpsRedirection();
}
app.UseCors("GameClients"); // Enable CORS with our policy
app.UseAuthorization();

// Add Blazor Server routing
app.UseStaticFiles();
app.UseRouting();
app.MapRazorPages();
app.MapBlazorHub();
app.MapFallbackToPage("/_Host");

app.MapControllers();

// Map SignalR hub
app.MapHub<Shooter.Silo.Hubs.GameHub>("/gamehub");

// Add a simple endpoint to check if Orleans is ready
app.MapGet("/orleans-ready", (Orleans.IGrainFactory grainFactory) =>
{
    return Results.Ok(new { Ready = true });
});

app.Run();

// Service to cleanup console redirection on shutdown
public class ConsoleRedirectorCleanupService : IHostedService
{
    private readonly StreamWriter _consoleWriter;
    private readonly ILogger<ConsoleRedirectorCleanupService> _logger;

    public ConsoleRedirectorCleanupService(StreamWriter consoleWriter, ILogger<ConsoleRedirectorCleanupService> logger)
    {
        _consoleWriter = consoleWriter;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("Cleaning up console redirection...");
        
        try
        {
            // Flush and close the console writer
            _consoleWriter.Flush();
            _consoleWriter.Close();
            _consoleWriter.Dispose();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during console redirection cleanup");
        }
        
        return Task.CompletedTask;
    }
}
