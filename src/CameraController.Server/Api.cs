using System.Reflection;
using Microsoft.AspNetCore.SignalR;

namespace CameraController.Server;

record Direction(int Pan, int Tilt);
record ZoomInput(int Value);
record SaveInput(int ConfirmSlot);

sealed class CameraHub(CameraWorker worker) : Hub
{
    public Snapshot GetState() => worker.State;

    public async Task<string?> StartPreview(PreviewOffer offer)
    {
        StopPreview();
        if (offer == null || worker.Preview is not { } feed || Context.GetHttpContext() is not { } http) return null;
        var result = await WebRtcPeer.Open(feed, offer, http);
        if (result == null) return null;
        Context.Items[nameof(WebRtcPeer)] = result.Value.Peer;
        return result.Value.Answer;
    }

    public void StopPreview()
    {
        if (Context.Items.Remove(nameof(WebRtcPeer), out var value)) (value as WebRtcPeer)?.Dispose();
    }
    Task<Reply> Run(Command c) => worker.Submit(c, Context.ConnectionId, Context.ConnectionAborted);
    public Task<Reply> Activate() => Run(new("activate"));
    public Task<Reply> Release() => Run(new("release"));
    public Task<Reply> StartMove(int pan, int tilt) => Run(new("move", Pan: pan, Tilt: tilt));
    public bool KeepAlive() => worker.Renew(Context.ConnectionId);
    public Task<Reply> StopMove() => Run(new("stop"));
    public Task<Reply> Nudge(int pan, int tilt) => Run(new("nudge", Pan: pan, Tilt: tilt));
    public Task<Reply> SetZoom(int value) => Run(new("zoom", value));
    public Task<Reply> GoHome() => Run(new("home"));
    public Task<Reply> RecallPreset(int slot) => Run(new("recall", slot));
    public Task<Reply> SavePreset(int slot, int confirmSlot) => Run(new("save", slot, ConfirmSlot: confirmSlot));
    public override Task OnDisconnectedAsync(Exception? exception)
    {
        worker.Disconnect(Context.ConnectionId);
        StopPreview();
        return base.OnDisconnectedAsync(exception);
    }
}

sealed class Broadcast(CameraWorker worker, IHubContext<CameraHub> hub) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken token)
    {
        await foreach (var state in worker.Updates.ReadAllAsync(token))
            await hub.Clients.All.SendAsync("StateChanged", state, token);
    }
}

static class Api
{
    public static void MapCamera(this WebApplication app, CameraWorker worker, bool simulation)
    {
        async Task<IResult> Run(Command command, CancellationToken token)
        {
            var reply = await worker.Submit(command, cancellation: token);
            return Results.Json(reply, statusCode: reply.Status);
        }

        var version = typeof(Api).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];
        app.MapGet("/health", () => Results.Ok(new
        {
            running = true, version, simulation, connected = worker.State.Connected, updateReady = worker.ReadyForUpdate()
        }));
        var updates = simulation ? null : Path.Combine(AppContext.BaseDirectory, "updates");
        app.MapGet("/api/updates", () => UpdateStatus.Read(updates, version, DateTimeOffset.UtcNow));
        app.MapPost("/internal/update/prepare", () =>
            worker.ReadyForUpdate(reserve: true) ? Results.NoContent() : Results.Conflict());
        var api = app.MapGroup("/api/camera");
        api.MapGet("", () => worker.State);
        api.MapGet("/preview", async (HttpContext context) =>
        {
            if (worker.Preview is not { } feed) { context.Response.StatusCode = 409; return; }
            await feed.Stream(context, app.Lifetime.ApplicationStopping);
        });
        api.MapPost("/activate", (CancellationToken t) => Run(new("activate"), t));
        api.MapPost("/release", (CancellationToken t) => Run(new("release"), t));
        api.MapPost("/nudge", (Direction d, CancellationToken t) => Run(new("nudge", Pan: d.Pan, Tilt: d.Tilt), t));
        api.MapPost("/stop", (CancellationToken t) => Run(new("stop"), t));
        api.MapPost("/zoom", (ZoomInput z, CancellationToken t) => Run(new("zoom", z.Value), t));
        api.MapPost("/home", (CancellationToken t) => Run(new("home"), t));
        api.MapPost("/presets/{slot:int}/recall", (int slot, CancellationToken t) => Run(new("recall", slot), t));
        api.MapPost("/presets/{slot:int}/save", (int slot, SaveInput body, CancellationToken t) =>
            Run(new("save", slot, ConfirmSlot: body.ConfirmSlot), t));
        app.MapHub<CameraHub>("/hubs/camera", options =>
        {
            options.CloseOnAuthenticationExpiration = true;
            options.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.WebSockets;
        });
    }
}
