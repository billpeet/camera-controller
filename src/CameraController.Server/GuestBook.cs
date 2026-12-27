using System.Net.Mail;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;

namespace CameraController.Server;

record Invitation(string Email, DateTimeOffset Start, DateTimeOffset? End, bool Operator,
    bool Agenda = false, bool Instant = false, bool EndMeeting = false, bool Standby = false);
record Grant(Guid Id, Invitation Invite)
{
    internal bool Current(DateTimeOffset now) => Invite.Start <= now && (Invite.End == null || Invite.End > now);
}
sealed class GuestSession(Grant grant, DateTimeOffset until, HubCallerContext connection)
{
    public readonly Grant Grant = grant;
    public readonly DateTimeOffset Until = until;
    public readonly HubCallerContext Connection = connection;
    public CancellationTokenSource? Control;
    public RelayPeer? Peer;
    public long LastIce;
    public long LastPreview;
    public PreviewFeed? Activated;
    public string? ZoomPreview;
    public int Calls;
    public long Window;
}

sealed class GuestBook : BackgroundService
{
    readonly GuestOptions options;
    readonly CameraWorker camera;
    readonly string? file, log;
    readonly Lock gate = new();
    readonly Dictionary<string, GuestSession> active = [];
    readonly Queue<long> issues = [];
    List<Grant> grants = [];
    GuestSession? controller;
    bool locked;

    sealed record Journal(List<Grant> Grants, bool Locked);
    public GuestBook(GuestOptions options, CameraWorker camera, string? data)
    {
        this.options = options;
        this.camera = camera;
        if (data == null) return;
        file = Path.Combine(data, "invitations.json");
        log = Path.Combine(data, "guest-audit.jsonl");
        if (File.Exists(file))
        {
            var saved = JsonSerializer.Deserialize<Journal>(File.ReadAllText(file))!;
            grants = saved.Grants;
            locked = saved.Locked;
        }
    }

    void Save(List<Grant> next, bool hold)
    {
        if (file != null)
        {
            File.WriteAllText(file + ".tmp", JsonSerializer.Serialize(new Journal(next, hold)));
            File.Move(file + ".tmp", file, true);
        }
        grants = next;
        locked = hold;
    }

    void Audit(string action, Grant? grant)
    {
        if (log == null) return;
        try
        {
            if (File.Exists(log) && new FileInfo(log).Length > 2_000_000) File.Move(log, log + ".previous", true);
            File.AppendAllText(log, JsonSerializer.Serialize(new { utc = DateTimeOffset.UtcNow, action,
                grant = grant?.Id, email = grant?.Invite.Email }) + Environment.NewLine);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { Console.Error.WriteLine("Could not write guest audit."); }
    }

    public IResult Report()
    {
        lock (gate) return Results.Ok(new
        {
            url = $"https://{options.Host}/", locked, grants = grants.Where(g => g.Invite.End == null ||
                g.Invite.End > DateTimeOffset.UtcNow).Select(g => new { g.Id, g.Invite,
                    online = active.Values.Count(s => s.Grant.Id == g.Id), controlling = controller?.Grant.Id == g.Id }).ToArray()
        });
    }

    public IResult Add(Invitation invite)
    {
        var now = DateTimeOffset.UtcNow;
        if (invite.Email is not { Length: > 2 and <= 254 } || !MailAddress.TryCreate(invite.Email, out var mail) ||
            mail.Address != invite.Email || !mail.Host.Contains('.') || invite.Start == default ||
            invite.End <= now || invite.End <= invite.Start ||
            (!invite.Operator && (invite.Agenda || invite.Instant || invite.EndMeeting || invite.Standby)))
            return Results.BadRequest("Check email, dates and permissions.");
        lock (gate)
        {
            var keep = grants.Where(g => g.Invite.End == null || g.Invite.End > now).ToList();
            if (keep.Count >= 100 || keep.Any(g => g.Invite.Email.Equals(invite.Email, StringComparison.OrdinalIgnoreCase)))
                return Results.Conflict("Revoke the existing invitation first or free an invitation slot.");
            var grant = new Grant(Guid.NewGuid(), invite);
            keep.Add(grant);
            Save(keep, locked);
            Audit("invite", grant);
            return Results.NoContent();
        }
    }

    public IResult Revoke(Guid? id)
    {
        lock (gate)
        {
            var removed = grants.Where(g => id == null || g.Id == id).ToArray();
            Save(grants.Except(removed).ToList(), locked);
            foreach (var s in active.Values.Where(s => id == null || s.Grant.Id == id).ToArray()) Close(s);
            foreach (var g in removed) Audit("revoke", g);
            return Results.NoContent();
        }
    }

    public Admission? Admit(string email, DateTimeOffset expiry)
    {
        lock (gate)
        {
            var grant = grants.FirstOrDefault(g => g.Current(DateTimeOffset.UtcNow) &&
                g.Invite.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            return grant == null ? null : new(grant.Id, grant.Invite.End < expiry ? grant.Invite.End.Value : expiry);
        }
    }

    public bool Join(HubCallerContext connection, Admission admission)
    {
        lock (gate)
        {
            var now = DateTimeOffset.UtcNow;
            var grant = grants.FirstOrDefault(g => g.Id == admission.Id && g.Current(now));
            if (grant == null || now >= admission.Until || active.Count >= 3) return false;
            active.Add(connection.ConnectionId, new(grant, admission.Until, connection));
            Audit("join", grant);
            return true;
        }
    }

    GuestSession Current(string id)
    {
        if (!active.TryGetValue(id, out var session) || !session.Grant.Current(DateTimeOffset.UtcNow) ||
            session.Until <= DateTimeOffset.UtcNow || session.Connection.ConnectionAborted.IsCancellationRequested)
            throw new HubException("Session ended.");
        var now = Environment.TickCount64;
        if (now - session.Window >= 1000) { session.Window = now; session.Calls = 0; }
        if (++session.Calls > 30) throw new HubException("Slow down.");
        return session;
    }

    public object Status(string id, bool? take = null)
    {
        lock (gate)
        {
            var s = Current(id);
            if (take == true && !locked && controller == null && s.Grant.Invite.Operator)
            {
                controller = s;
                s.Control = CancellationTokenSource.CreateLinkedTokenSource(s.Connection.ConnectionAborted);
                Audit("take", s.Grant);
            }
            if (take == false && controller == s) DropControl(s);
            if (controller == s && s.Activated != null && s.Activated == camera.Preview && s.Peer?.Connected == true)
                camera.Watching();
            return new { s.Grant.Invite, s.Until, controlling = controller == s,
                available = controller == null && !locked, locked, camera = camera.State with
                { Id = null, Error = camera.State.Error == null ? null : "Camera unavailable." } };
        }
    }

    public IResult LockControls(bool hold)
    {
        lock (gate)
        {
            Save(grants, hold);
            if (hold && controller != null) DropControl(controller);
            Audit(hold ? "lock" : "unlock", null);
            return Results.NoContent();
        }
    }

    void DropControl(GuestSession s)
    {
        controller = null;
        s.Control!.Cancel();
        s.Control.Dispose();
        s.Control = null;
        s.Activated = null;
        s.ZoomPreview = null;
        camera.Disconnect(s.Connection.ConnectionId);
        Audit("release-control", s.Grant);
    }

    public void Completed(string id, CancellationToken token, string action, ZoomStatus? result = null)
    {
        lock (gate)
        {
            token.ThrowIfCancellationRequested();
            if (controller?.Connection.ConnectionId != id) return;
            if (action == "activate") controller.Activated = camera.Preview;
            if (action is "startScheduled" or "startInstant")
                controller.ZoomPreview = result?.State == "preview" ? result.Session : null;
        }
    }

    public CancellationToken Authorize(string id, string action, string? target = null)
    {
        lock (gate)
        {
            var s = Current(id);
            var p = s.Grant.Invite;
            if (s != controller || !(action switch
            {
                "agenda" or "startScheduled" => p.Agenda,
                "startInstant" => p.Instant,
                "confirmStart" => target != null && target == s.ZoomPreview && (p.Instant || p.Agenda),
                "end" => p.EndMeeting,
                "release" => p.Standby,
                "status" or "mute" or "unmute" or "videoOn" or "videoOff" or "speaking" or "singing" or
                "readMode" or "move" or "activate" or "zoom" or "stop" or "home" or "nudge" or "recall" or "renew" => true,
                _ => false
            })) throw new HubException("Control not granted.");
            if (action is not ("status" or "renew")) Audit(action, s.Grant);
            return s.Control!.Token;
        }
    }

    public int Media(string id, bool credentials)
    {
        lock (gate)
        {
            var s = Current(id);
            long now = Environment.TickCount64;
            while (issues.TryPeek(out var at) && now - at >= 60000) issues.Dequeue();
            ref long last = ref (credentials ? ref s.LastIce : ref s.LastPreview);
            if (issues.Count >= 30 || last != 0 && now - last < 2500 || camera.Preview == null)
                throw new HubException("Preview unavailable.");
            issues.Enqueue(now);
            last = now;
            return Math.Clamp((int)(s.Until - DateTimeOffset.UtcNow).TotalSeconds + 15, 60, 7215);
        }
    }

    public void SetPeer(string id, RelayPeer? peer)
    {
        lock (gate)
        {
            var s = Current(id);
            s.Peer?.Dispose();
            s.Peer = peer;
        }
    }

    public void Leave(string id)
    {
        lock (gate) if (active.TryGetValue(id, out var s)) Close(s);
    }
    void Close(GuestSession s)
    {
        active.Remove(s.Connection.ConnectionId);
        if (controller == s) DropControl(s);
        s.Connection.Abort();
        s.Peer?.Dispose();
        Audit("disconnect", s.Grant);
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        while (await timer.WaitForNextTickAsync(token))
        {
            lock (gate)
            {
                foreach (var session in active.Values.ToArray())
                    if (session.Until <= DateTimeOffset.UtcNow || !session.Grant.Current(DateTimeOffset.UtcNow))
                        Close(session);
            }
        }
    }
}
