using System.IO.Pipes;
using System.Security.Principal;
using System.Text.Json;

namespace CameraController.Server;

record ZoomCommand(string Action, string? Target = null, bool Confirm = false)
{
    public bool Valid()
    {
        bool targeted = Target is { Length: 24 } && Target.All(char.IsAsciiHexDigitLower);
        return Action switch
        {
            "open" or "agenda" => Target == null,
            "startInstant" or "startScheduled" or "confirmStart" or "end" => targeted && Confirm,
            "mute" or "unmute" or "videoOn" or "videoOff" or "speaking" or "singing" or "readMode" => targeted,
            _ => false
        };
    }
}

record Meeting(string Key, string Title, string Date, string Start, string End, string Button);
record ZoomStatus(string State, string? Session = null, bool CanStart = false,
    string? Mic = null, string? Video = null, string? Profile = null, int? Participants = null,
    Meeting[]? Meetings = null, string? LastProfile = null);

// The desktop process owns the pipe. A web client cannot specify a pipe,
// executable, meeting URL, keystroke, window handle or accessibility label.
sealed class Zoom(bool simulation, CameraWorker camera)
{
    readonly SemaphoreSlim gate = new(1);
    readonly ZoomSimulator simulator = new();

    public void Map(WebApplication app)
    {
        app.MapGet("/api/zoom", (CancellationToken ct) => Run(new("status"), ct));
        app.MapPost("/api/zoom", (ZoomCommand request, CancellationToken ct) =>
            request.Valid() ? Run(request, ct) : Task.FromResult(Results.BadRequest()));
        app.MapPost("/internal/update/prepare", async (CancellationToken ct) =>
            await ReserveUpdate(ct) ? Results.NoContent() : Results.Conflict());
    }

    // Keep reservation and command admission under one gate. Camera standby can
    // occur during a meeting because Zoom owns its own capture session.
    internal async Task<bool> ReserveUpdate(CancellationToken ct)
    {
        if (!camera.ReadyForUpdate() || !await gate.WaitAsync(0, ct)) return false;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var state = await Execute(new("status"), timeout.Token);
            return !timeout.IsCancellationRequested &&
                state.State is "disabled" or "unavailable" or "closed" or "desktop" or "locked" &&
                camera.ReadyForUpdate(reserve: true);
        }
        finally { gate.Release(); }
    }

    async Task<IResult> Run(ZoomCommand command, CancellationToken ct)
    {
        var result = await Dispatch(command, ct);
        return result.State is "error" or "busy" ? Results.Conflict(result) : Results.Ok(result);
    }

    internal async Task<ZoomStatus> Dispatch(ZoomCommand command, CancellationToken ct)
    {
        // A button press can wait briefly for another browser's passive status read.
        if (!await gate.WaitAsync(command.Action == "status" ? 0 : 600, ct)) return new("busy");
        try
        {
            ct.ThrowIfCancellationRequested();
            return camera.UpdateReserved ? new("busy") : await Execute(command, ct);
        }
        finally { gate.Release(); }
    }

    async Task<ZoomStatus> Execute(ZoomCommand command, CancellationToken ct)
    {
        try
        {
            return simulation ? simulator.Execute(command) : await Desktop(command, ct);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException
            or OperationCanceledException or JsonException or ArgumentException or InvalidDataException)
        {
            return new("unavailable");
        }
    }

    static async Task<ZoomStatus> Desktop(ZoomCommand command, CancellationToken ct)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "private", "zoom.sid");
        if (!File.Exists(path)) return new("disabled");
        var expected = new SecurityIdentifier(File.ReadAllText(path).Trim());
        return await Exchange("CameraController.Zoom", expected, command, ct);
    }

    internal static async Task<ZoomStatus> Exchange(string name, SecurityIdentifier expected,
        ZoomCommand command, CancellationToken ct)
        => await LocalPipe.Exchange<ZoomStatus>(name, expected, command, TimeSpan.FromSeconds(24), ct);
}

static class LocalPipe
{
    internal static async Task<T> Exchange<T>(string name, SecurityIdentifier expected,
        object command, TimeSpan limit, CancellationToken ct, int connectMs = 500) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(limit);
        var token = timeout.Token;
        await using var pipe = new NamedPipeClientStream(".", name,
            PipeAccessRights.ReadWrite | PipeAccessRights.ReadPermissions, PipeOptions.Asynchronous,
            TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(connectMs, token);
        if (!expected.Equals(pipe.GetAccessControl().GetOwner(typeof(SecurityIdentifier))))
            throw new UnauthorizedAccessException();

        byte[] request = JsonSerializer.SerializeToUtf8Bytes(command, JsonSerializerOptions.Web);
        await pipe.WriteAsync(request, token);
        await pipe.WriteAsync("\n"u8.ToArray(), token);
        byte[] buffer = new byte[65536];
        int length = 0;
        while (length < buffer.Length)
        {
            int count = await pipe.ReadAsync(buffer.AsMemory(length), token);
            if (count == 0) break;
            length += count;
            if (buffer[length - 1] == '\n')
                return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, length), JsonSerializerOptions.Web)
                    ?? throw new InvalidDataException();
        }
        throw new InvalidDataException();
    }
}

// The existing loopback simulator never contacts Zoom or a production pipe.
sealed class ZoomSimulator
{
    static string Id() => Convert.ToHexStringLower(System.Security.Cryptography.RandomNumberGenerator.GetBytes(12));
    readonly Meeting[] meetings = [
        new(Id(), "Morning session", DateTime.Today.ToString("yyyy-MM-dd"), "9:00 AM", "10:00 AM", "Start"),
        new(Id(), "Choir rehearsal", DateTime.Today.AddDays(1).ToString("yyyy-MM-dd"), "5:30 PM", "6:30 PM", "Join")
    ];
    ZoomStatus current = new("desktop", Id(), true);

    public ZoomStatus Execute(ZoomCommand command)
    {
        if (command.Action == "status") return current;
        if (current.State == "desktop" && command.Action == "agenda") return new("agenda", Meetings: meetings);
        if (command.Action == "startScheduled")
        {
            if (current.State != "desktop" || !meetings.Any(m => m.Key == command.Target)) return new("error");
        }
        else if (command.Target != current.Session) return new("error");

        var next = (current.State, command.Action) switch
        {
            ("desktop", "startScheduled" or "startInstant") => new ZoomStatus("preview", Id()),
            ("preview", "confirmStart") => new ZoomStatus("meeting", Id(), Mic: "muted", Video: "off", Profile: "Speaking", Participants: 1),
            ("meeting", "mute" or "unmute") => current with { Mic = command.Action == "mute" ? "muted" : "live" },
            ("meeting", "videoOn" or "videoOff") => current with { Video = command.Action == "videoOn" ? "on" : "off" },
            ("meeting", "speaking" or "singing") => current with { Profile = command.Action == "singing" ? "Singing" : "Speaking" },
            ("meeting", "readMode") => current,
            ("meeting", "end") => new ZoomStatus("desktop", Id(), true),
            _ => null
        };
        if (next == null) return new("error");
        return current = next;
    }
}
