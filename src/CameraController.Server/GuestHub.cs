using Microsoft.AspNetCore.SignalR;

namespace CameraController.Server;

// Only this hub is mapped through the external listener. No raw camera API,
// pairing, preset writes, update operations or client-supplied Zoom pipe names.
sealed class GuestHub(GuestBook book, CameraWorker camera, Zoom zoom, Relay relay, HttpClient http) : Hub
{
    string Id => Context.ConnectionId;
    public override Task OnConnectedAsync()
    {
        if (Context.GetHttpContext()?.Items[typeof(Admission)] is not Admission admission ||
            !book.Join(Context, admission)) Context.Abort();
        return base.OnConnectedAsync();
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        book.Leave(Id);
        return base.OnDisconnectedAsync(exception);
    }

    public object Session(bool? take) => book.Status(Id, take);
    Task<Reply> Run(Command command) => camera.Submit(command, Id, book.Authorize(Id, command.Action));
    public async Task<Reply> Activate()
    {
        var token = book.Authorize(Id, "activate");
        var reply = await camera.Submit(new("activate"), Id, token);
        if (reply.Status == 200) book.Completed(Id, token, "activate");
        return reply;
    }
    public Task<Reply> Release() => Run(new("release"));
    public Task<Reply> StartMove(int pan, int tilt) => Run(new("move", Pan: pan, Tilt: tilt));
    public bool KeepAlive() => !book.Authorize(Id, "renew").IsCancellationRequested && camera.Renew(Id);
    public Task<Reply> StopMove() => Run(new("stop"));
    public Task<Reply> Nudge(int pan, int tilt) => Run(new("nudge", Pan: pan, Tilt: tilt));
    public Task<Reply> SetZoom(int value) => Run(new("zoom", value));
    public Task<Reply> GoHome() => Run(new("home"));
    public Task<Reply> RecallPreset(int slot) => Run(new("recall", slot));

    public async Task<ZoomStatus> Meeting(ZoomCommand command)
    {
        if (command.Action != "status" && !command.Valid()) throw new HubException("Invalid command.");
        var token = book.Authorize(Id, command.Action, command.Target);
        var result = await zoom.Dispatch(command, token);
        book.Completed(Id, token, command.Action, result);
        return result;
    }

    public async Task<object> Ice()
    {
        var browser = await relay.Credentials(http, Context.ConnectionAborted, book.Media(Id, true));
        string[] urls = relay.IsLocal ? [browser.Url + "?transport=udp"] :
            ["turn:turn.cloudflare.com:3478?transport=udp", "turns:turn.cloudflare.com:443?transport=tcp"];
        return new { urls, browser.Username, browser.Credential };
    }

    public async Task<string> Watch(PreviewOffer offer, string address, int port)
    {
        if (offer?.Sdp() is not { } sdp || !relay.Allowed(address, port) || camera.Preview is not { } feed)
            throw new HubException("Invalid preview.");
        int ttl = book.Media(Id, false);
        var token = Context.ConnectionAborted;
        for (int attempt = 0; ; attempt++)
        {
            var credentials = await relay.Credentials(http, token, ttl);
            var peer = new RelayPeer(feed, credentials, relay.IsLocal);
            try
            {
                book.SetPeer(Id, peer);
                return await peer.Start(offer.Payload, sdp, address, port, token);
            }
            catch (TimeoutException) when (attempt == 0) { peer.Dispose(); }
            catch { peer.Dispose(); throw; }
        }
    }
    public void StopPreview() => book.SetPeer(Id, null);
}
