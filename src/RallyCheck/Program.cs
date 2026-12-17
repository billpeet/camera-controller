using System.Diagnostics;
using System.Net;
using System.Reflection;
using Microsoft.Extensions.Hosting.WindowsServices;
using RallyCheck;

const string host = "127.0.0.1:52741";
const string url = "http://" + host;
bool service = WindowsServiceHelpers.IsWindowsService();
string? device = null;
bool launch = !service;
for (int i = 0; i < args.Length; i++)
{
    if (args[i] == "--device" && i + 1 < args.Length && args[i + 1].Length == 12 && args[i + 1].All(Uri.IsHexDigit))
        device = args[++i].ToUpperInvariant();
    else if (args[i] == "--no-browser") launch = false;
    else
    {
        Console.WriteLine("RallyCheck.exe [--device 12_HEX_DIGITS] [--no-browser]");
        return 2;
    }
}

var report = new Report(service);
var monitor = new CameraMonitor(report, device);
var preview = new Preview(monitor, report);
if (service) preview.Start(90);

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 52741));
builder.Services.AddWindowsService(o => o.ServiceName = "RallyCheck");
builder.Services.AddHostedService(_ => monitor);
builder.Services.AddHostedService(_ => preview);
using var page = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream("RallyCheck.Dashboard.html")!);
var html = page.ReadToEnd();
var app = builder.Build();
app.Use(async (ctx, next) =>
{
    // Local diagnostics only. Require same-origin fetches and reject DNS rebinding.
    var request = ctx.Request;
    if (request.Host.Value != host ||
        (request.Headers.Origin.Count != 0 && request.Headers.Origin != url) ||
        (request.Path != "/" && request.Headers["X-RallyCheck"] != "1"))
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    ctx.Response.Headers.CacheControl = "no-store";
    ctx.Response.Headers.ContentSecurityPolicy = "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src blob:; frame-ancestors 'none'; base-uri 'none'";
    await next();
});
app.MapGet("/", () => Results.Content(html, "text/html; charset=utf-8"));
app.MapGet("/state", () =>
{
    var selected = monitor.Selected;
    return Results.Json(new
    {
        report.Mode, report.FileName, monitor.Devices, monitor.Capabilities,
        camera = selected?.Label, id = selected?.Id, preview.Status, preview.Requested, events = report.Events()
    });
});
app.MapGet("/frame", () => preview.Jpeg is { } jpeg ? Results.Bytes(jpeg, "image/jpeg") : Results.NoContent());
app.MapGet("/report", () => Results.Bytes(File.ReadAllBytes(report.FileName), "text/plain", Path.GetFileName(report.FileName)));
app.MapPost("/preview/{action}", (string action) =>
{
    switch (action)
    {
        case "start": preview.Start(); break;
        case "renew": preview.Renew(); break;
        case "stop": preview.Stop(); break;
        default: return Results.BadRequest();
    }
    return Results.Ok();
});
app.MapPost("/camera/{id}/{action}/{slot:int}", (string id, string action, int slot, HttpRequest request) =>
{
    if (action is "save" or "recall")
    {
        if (slot is < 1 or > 8) return Results.BadRequest();
        if (action == "save" && request.Headers["X-Confirm-Slot"] != slot.ToString()) return Results.BadRequest();
    }
    else if (slot != 0 || action is not ("left" or "right" or "up" or "down" or "stop" or "in" or "out" or "home" or "probe"))
        return Results.BadRequest();
    return monitor.Command(id, action, slot) ? Results.Ok() : Results.Conflict();
});
app.MapPost("/mark/{label}", (string label) =>
{
    if (label is not ("meeting-open" or "meeting-closed" or "both-live" or "video-conflict" or "motion-ok" or "motion-failed"))
        return Results.BadRequest();
    report.Log($"Operator • {label}");
    return Results.Ok();
});

try
{
    await app.StartAsync();
    report.Log($"Open {url}/ • report {report.FileName}");
    if (launch)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception e) { report.Log($"Open the URL manually • {e.Message}"); }
    }
    await app.WaitForShutdownAsync();
    return 0;
}
catch (Exception e)
{
    report.Log($"Startup failed • {e.GetBaseException().Message} • check for another instance at {url}/");
    return 1;
}
finally { await app.DisposeAsync(); }
