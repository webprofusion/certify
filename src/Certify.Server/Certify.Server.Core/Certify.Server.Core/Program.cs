using System.Runtime.InteropServices;
using Certify.Server.Core;

ServiceProcessDiagnostics.RegisterGlobalExceptionHandlers("Certify.Server.Core");

var builder = WebApplication.CreateBuilder(args);

// Hosted services start in registration order, so CoreManagerStartupService is registered first:
// CertifyManager initializes before the other hosted services and before Kestrel opens its listener,
// while running inside the host start lifecycle so Windows SCM does not time out waiting for DB retries.
builder.Services.AddHostedService<CoreManagerStartupService>();

if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
{
    builder.Services.AddCertifySystemd()
                .AddHostedService<AgentBackgroundService>();
}
else if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
{
    builder.Services.AddWindowsService()
                    .AddHostedService<AgentBackgroundService>();
}

builder.Configuration.AddJsonFile("appsettings-core.json", optional: true, reloadOnChange: true);

if (builder.Environment.IsDevelopment())
{
    builder.Configuration.AddJsonFile("appsettings-core.Development.json", optional: true, reloadOnChange: true);
}

var serviceConfig = Certify.SharedUtils.ServiceConfigManager.GetAppServiceConfig();

// The service listens on exactly one transport, selected by "Transport" in serviceconfig.json:
// http by default, or the local named pipe, in which case http is not published at all. Named pipes
// are windows only, so a named pipe selection on any other platform falls back to http.
var namedPipeSelected = Certify.Shared.NamedPipeConnection.IsNamedPipeTransport(serviceConfig);

var endpointLog = new List<string>();

if (namedPipeSelected && !OperatingSystem.IsWindows())
{
    namedPipeSelected = false;
    endpointLog.Add("WARNING: the named pipe transport is only available on Windows, falling back to the http endpoint.");
}

// note there is no UseUrls call on the named pipe path, and ConfigureNamedPipeEndpoint additionally
// discards any http endpoint declared under Kestrel:Endpoints. The platform check is repeated here
// so the analyzer can see the windows only call is guarded.
if (namedPipeSelected && OperatingSystem.IsWindows())
{
    var namedPipeName = ServiceEndpointHosting.ConfigureNamedPipeEndpoint(builder);

    endpointLog.Add($"Service transport is the local named pipe \\\\.\\pipe\\{namedPipeName}. The http endpoint is not published.");
}
else if (serviceConfig.Host != null && serviceConfig.Port != 0)
{
    builder.WebHost.UseUrls($"http://{serviceConfig.Host}:{serviceConfig.Port}");
}
else
{
    // set default host and port
    builder.WebHost.UseUrls("http://localhost:9696");
}

builder.AddServiceDefaults();

var startup = new Startup(builder.Configuration);

foreach (var msg in endpointLog)
{
    startup.Log(msg);
}

await startup.ConfigureServices(builder.Services);

await using var app = builder.Build();

app.MapDefaultEndpoints();

startup.Configure(app, builder.Environment);

app.Start();

startup.Log($"Core service started {string.Join(";", app.Urls)}");

app.WaitForShutdown();

/// <summary>
/// Declare program as partial for reference in tests: https://learn.microsoft.com/en-us/aspnet/core/test/integration-tests?view=aspnetcore-8.0
/// </summary>
public partial class Program { }
