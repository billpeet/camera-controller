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
var guests = GuestOptions.Load(simulate);
settings.Validate();
var token = simulate ? Environment.GetEnvironmentVariable("CAMERA_TOKEN") ?? "" : Settings.Token();
using var certificate = simulate ? null : Settings.Certificate();
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Services.AddWindowsService(o => o.ServiceName = "CameraController");
builder.Services.AddRemote(certificate);
if (guests != null)
{
    builder.Services.AddSingleton(guests);
    builder.Services.AddSingleton(new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(7) });
    builder.Services.AddSingleton(simulate && Environment.GetEnvironmentVariable("GUEST_TEST_RELAY") is { } port
        ? Relay.Local(int.Parse(port), Environment.GetEnvironmentVariable("GUEST_TEST_PASSWORD")!)
        : guests.BrokerSid != null ? new Relay(null, null, null, guests)
        : Relay.Cloudflare(guests.TurnId!, guests.TurnSecret!));
    builder.Services.AddSingleton(sp => new GuestBook(guests, sp.GetRequiredService<CameraWorker>(),
        simulate ? null : Path.Combine(AppContext.BaseDirectory, "data")));
    builder.Services.AddHostedService(sp => sp.GetRequiredService<GuestBook>());
}
builder.Services.AddHostedService(sp => new ApprovalPipe(sp.GetRequiredService<Pairing>(),
    sp.GetRequiredService<ILogger<ApprovalPipe>>(), simulate ? settings.Port : null));
// Avoid recording URLs with SignalR access_token query strings.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options =>
{
    options.AddServerHeader = false;
    options.Limits.MaxRequestBodySize = 4096;
    if (guests != null) options.Listen(IPAddress.Loopback, guests.Port);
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
builder.Services.AddSingleton(sp => new Zoom(simulate, sp.GetRequiredService<CameraWorker>()));
var app = builder.Build();
app.UseRouting();
app.UseWebSockets();
if (guests != null)
{
    var book = app.Services.GetRequiredService<GuestBook>();
    var access = new GuestAccess(guests, simulate, book, app.Services.GetRequiredService<HttpClient>());
    app.Use(access.Invoke);
    GuestAccess.Map(app, book);
}
app.UseAuthentication();
settings.Protect(app, token);
app.MapRemote();
var camera = app.Services.GetRequiredService<CameraWorker>();
app.Services.GetRequiredService<Zoom>().Map(app);
app.MapCamera(camera, simulate);
await app.RunAsync();
