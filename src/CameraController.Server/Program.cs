using System.Net;
using CameraController.Server;
using Microsoft.Extensions.Hosting.WindowsServices;

if (args is ["--initialize", ..])
{
    Settings.Initialize(args);
    return;
}
bool simulate = args is ["--simulate", ..];
if (simulate && WindowsServiceHelpers.IsWindowsService()) throw new InvalidOperationException("Simulation is console-only.");
if (!simulate && args.Length != 0) throw new ArgumentException("Expected no arguments or --simulate [port].");

var settings = simulate ? new Settings(args.Length > 1 ? int.Parse(args[1]) : 52743, null, null) : Settings.Load();
settings.Validate();
var token = simulate ? Environment.GetEnvironmentVariable("CAMERA_TOKEN") ?? "" : Settings.Token();
using var certificate = simulate ? null : Settings.Certificate();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "CameraController");
builder.Services.AddRemote(certificate);
builder.Services.AddHostedService(sp => new ApprovalPipe(sp.GetRequiredService<Pairing>(),
    sp.GetRequiredService<ILogger<ApprovalPipe>>(), simulate ? settings.Port : null));
// Avoid recording URLs with SignalR access_token query strings.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 4096;
    options.Listen(settings.Network == null ? IPAddress.Loopback : IPAddress.Any, settings.Port, listen =>
    {
        if (certificate != null) listen.UseHttps(certificate);
    });
});
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4096);
builder.Services.AddSingleton(provider =>
{
    var logger = provider.GetRequiredService<ILogger<PreviewFeed>>();
    return new CameraWorker(simulate ? new SimulatedDriver(logger) : new WindowsDriver(logger),
        settings.Device, provider.GetRequiredService<ILogger<CameraWorker>>());
});
builder.Services.AddHostedService(sp => sp.GetRequiredService<CameraWorker>());
builder.Services.AddHostedService<Broadcast>();
var app = builder.Build();
app.UseWebSockets();
app.UseAuthentication();
settings.Protect(app, token);
app.MapRemote();
var camera = app.Services.GetRequiredService<CameraWorker>();
new Zoom(simulate, camera).Map(app);
app.MapCamera(camera, simulate);
await app.RunAsync();
