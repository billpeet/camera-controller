using System.Threading.Channels;
using CameraController.Hardware;

namespace CameraController.Server;

record Command(string Action, int Value = 0, int Pan = 0, int Tilt = 0, int? ConfirmSlot = null)
{
    public bool Motion => Action is "nudge" or "move";

    public string? Validate(Reading? reading) => Action switch
    {
        "move" or "nudge" when Pan is < -1 or > 1 || Tilt is < -1 or > 1 || (Pan == 0 && Tilt == 0)
            => "Use -1, 0 or 1 for each axis and a nonzero direction.",
        "save" or "recall" when Value is < 1 or > 8 => "Preset must be 1–8.",
        "save" when ConfirmSlot != Value => "Confirm the slot to overwrite.",
        "zoom" when reading != null && !reading.Range.Supports(Value) => "Outside the supported zoom range or step.",
        "move" or "nudge" or "home" or "zoom" or "save" or "recall" or "stop" or "activate" or "release" => null,
        _ => "Unknown action."
    };
}

record Snapshot(long Revision, string? Id, string? Name, bool Connected, Reading? Position,
    DateTimeOffset? MeasuredAt, bool Moving, string? Error, bool Active = false, string? HomeStatus = null);
record Reply(int Status, string Message)
{
    public static readonly Reply Accepted = new(200, "Driver accepted the command.");
    public static readonly Reply Offline = new(503, "Camera offline.");
    public static readonly Reply Busy = new(409, "Camera busy.");
}

// One hardware thread. No unbounded command backlog and no network I/O inside a move.
sealed class CameraWorker(IDriver driver, string? deviceId, ILogger<CameraWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    sealed class Request(Command command, string? owner, CancellationToken cancellation)
    {
        public Command Command { get; } = command;
        public string? Owner { get; } = owner;
        public CancellationToken Cancellation { get; } = cancellation;
        public long Created { get; } = Environment.TickCount64;
        public TaskCompletionSource<Reply> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<Reply> Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Stopping;
        public long Until;
    }

    readonly object gate = new();
    readonly TimeProvider time = clock ?? TimeProvider.System;
    long idleSince = (clock ?? TimeProvider.System).GetTimestamp();
    long? preparing;

    bool Preparing => preparing is long start && time.GetElapsedTime(start) < TimeSpan.FromSeconds(45);
    public bool UpdateReserved { get { lock (gate) return Preparing; } }

    // Reserve standby under the same lock that admits commands. A crashed
    // updater cannot block camera use indefinitely.
    public bool ReadyForUpdate(bool reserve = false)
    {
        lock (gate)
        {
            if (Preparing || current != null || state.Active || state.Moving ||
                time.GetElapsedTime(idleSince) < TimeSpan.FromMinutes(5)) return false;
            if (reserve) preparing = time.GetTimestamp();
            return true;
        }
    }
    readonly Channel<Snapshot> updates = Channel.CreateBounded<Snapshot>(
        new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });
    public ChannelReader<Snapshot> Updates => updates.Reader;
    volatile Snapshot state = new(0, deviceId, null, false, null, null, false, "Discovering camera.");
    public Snapshot State => state;
    public PreviewFeed? Preview => state.Active ? driver.Preview : null;
    Request? current;
    Camera? camera;
    string? pinned = deviceId;
    bool stopRequired;
    long fastPollUntil;
    long releaseAt;
    long viewingUntil;

    // Extend an existing activation only. Never start capture or renew motion.
    public void Watching() => Interlocked.Exchange(ref viewingUntil, Environment.TickCount64 + 5000);
    const int LeaseMs = 500;
    const int HardwareStreamUnavailable = unchecked((int)0xC00D3704); // MF_E_HW_MFT_FAILED_START_STREAMING
    record HomeCheck(Reading Before, long Due, bool Retried);
    HomeCheck? home;

    public Task<Reply> Submit(Command command, string? owner = null, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            if (Preparing) return Task.FromResult(Reply.Busy);
            if (command.Validate(state.Position) is string error) return Task.FromResult(new Reply(400, error));
            if (command.Action == "move" && owner == null) return Task.FromResult(new Reply(400, "Connection required."));
            if (current != null)
            {
                if (command.Action != "stop" || !current.Command.Motion) return Task.FromResult(Reply.Busy);
                current.Stopping = true;
                Monitor.PulseAll(gate);
                return current.Finished.Task;
            }
            if (!state.Connected) return Task.FromResult(Reply.Offline);
            if (command.Action is "save" or "recall" or "home" && state.Position?.Presets != true)
                return Task.FromResult(new Reply(422, "Logitech preset controls unavailable."));
            current = new Request(command, owner, cancellation);
            Monitor.PulseAll(gate);
            return current.Result.Task;
        }
    }

    public bool Renew(string connection)
    {
        lock (gate)
        {
            long now = Environment.TickCount64;
            if (current is not { Command.Action: "move", Stopping: false } r ||
                r.Owner != connection || r.Until <= now) return false;
            r.Until = now + LeaseMs;
            return true;
        }
    }

    public void Disconnect(string connection)
    {
        lock (gate)
        {
            if (current?.Owner == connection && current.Command.Motion)
            {
                current.Stopping = true;
                Monitor.PulseAll(gate);
            }
        }
    }

    void Publish(Snapshot next)
    {
        lock (gate)
        {
            if (state.Active && !next.Active) idleSince = time.GetTimestamp();
            state = next with { Revision = state.Revision + 1 };
        }
        updates.Writer.TryWrite(state);
    }

    void Offline(string reason)
    {
        Release();
        if (state.Error != reason || state.Connected) logger.LogWarning("Camera unavailable: {Reason}", reason);
        Publish(new(state.Revision, pinned, null, false, null, null, false, reason));
        camera = null;
    }

    void Release()
    {
        home = null;
        releaseAt = 0;
        Interlocked.Exchange(ref viewingUntil, 0);
        try { driver.Release(); }
        catch (Exception e) { logger.LogWarning(e, "Camera release failed"); }
    }

    // Rally sometimes acknowledges Home but stays at the preset. Observe the
    // actual axes, retry once after five seconds, then report what changed.
    string? ObserveHome(Camera found, Reading reading, CancellationToken shutdown)
    {
        if (home == null) return driver.Active ? state.HomeStatus : null;
        if (reading.Pan != home.Before.Pan || reading.Tilt != home.Before.Tilt || reading.Zoom != home.Before.Zoom)
        {
            home = null;
            return "changed";
        }
        if (Environment.TickCount64 < home.Due) return state.HomeStatus;
        if (home.Retried)
        {
            home = null;
            return "unchanged";
        }
        lock (gate)
        {
            if (current != null || shutdown.IsCancellationRequested) return state.HomeStatus;
        }
        logger.LogWarning("No change after Home, retrying once");
        driver.Apply(found, new("home"), () => { });
        home = new(reading, Environment.TickCount64 + 5000, true);
        fastPollUntil = home.Due + 1000;
        return "retrying";
    }

    void Poll(CancellationToken shutdown)
    {
        try
        {
            if (releaseAt != 0 && (!driver.Active ||
                Environment.TickCount64 >= Math.Max(releaseAt, Interlocked.Read(ref viewingUntil)))) Release();
            var list = driver.Discover();
            var found = DirectShow.Select(list, pinned);
            if (found == null)
            {
                Offline(pinned == null && list.Count > 1 ? "Multiple Rally devices. Configure a device ID." : "Waiting for Rally.");
                return;
            }
            pinned ??= found.Id;
            if (stopRequired)
            {
                driver.Apply(found, new("stop"), () => { });
                stopRequired = false;
            }
            var reading = driver.Read(found);
            var homeStatus = ObserveHome(found, reading, shutdown);
            if (!state.Connected) logger.LogInformation("Connected to {Camera}", found.Label);
            camera = found;
            Publish(new(state.Revision, found.Id, found.Name, true, reading, DateTimeOffset.UtcNow, false, null, driver.Active, homeStatus));
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "Camera probe failed");
            Offline($"Probe failed (0x{e.HResult:X8}). Retrying.");
        }
    }

    void WaitForStop(Request request, CancellationToken shutdown)
    {
        lock (gate)
        {
            bool held = request.Command.Action == "move";
            request.Until = Environment.TickCount64 + (held ? LeaseMs : 100);
            Publish(state with { Moving = true });
            if (held) request.Result.TrySetResult(Reply.Accepted);
            while (!request.Stopping && !shutdown.IsCancellationRequested && !request.Cancellation.IsCancellationRequested)
            {
                long remaining = request.Until - Environment.TickCount64;
                if (remaining <= 0) break;
                Monitor.Wait(gate, (int)remaining);
            }
        }
    }

    void Handle(Request request, CancellationToken shutdown)
    {
        var command = request.Command;
        var response = Reply.Accepted;
        try
        {
            if (camera == null) response = Reply.Offline;
            else if (command.Action != "stop" && (request.Stopping || request.Cancellation.IsCancellationRequested ||
                shutdown.IsCancellationRequested || Environment.TickCount64 - request.Created > 500))
                response = new(409, "Cancelled or stale command.");
            else if (command.Action == "activate")
            {
                driver.Activate(camera);
                releaseAt = Environment.TickCount64 + 60000;
                Publish(state with { Active = true });
                response = new(200, "Camera active.");
            }
            else if (command.Action == "release")
            {
                Release();
                Publish(state with { Active = false, HomeStatus = null });
                response = new(200, "Camera released.");
            }
            else if (command.Action != "stop" && !driver.Active)
                response = new(409, "Activate the camera before controlling it.");
            else
            {
                home = null;
                if (state.HomeStatus != null) Publish(state with { HomeStatus = null });
                var before = command.Action == "home" ? driver.Read(camera) : null;
                if (command.Motion || command.Action == "stop") stopRequired = true;
                driver.Apply(camera, command, () => WaitForStop(request, shutdown));
                if (before != null)
                {
                    home = new(before, Environment.TickCount64 + 5000, false);
                    Publish(state with { HomeStatus = "observing" });
                }
                stopRequired = false;
                if (driver.Active) releaseAt = Environment.TickCount64 + 60000;
                fastPollUntil = Environment.TickCount64 + 7000;
            }
        }
        catch (Exception e) when (command.Action == "activate" &&
            (e.HResult == HardwareStreamUnavailable || e is UnsupportedCaptureFormatException or OperationCanceledException or TimeoutException))
        {
            // Only the video stream failed. Let the next normal probe determine
            // whether the camera itself disconnected. Never cycle meeting video here.
            logger.LogWarning(e, "Camera preview startup failed (0x{Code:X8})", e.HResult);
            Release();
            Publish(state with { Active = false, HomeStatus = null });
            response = e switch
            {
                UnsupportedCaptureFormatException => new(409, "Cannot share this video format. Pause Zoom video, activate here, then resume Zoom video."),
                { HResult: HardwareStreamUnavailable } => new(409, "Camera sharing unavailable. If using Zoom, pause video, activate here, then resume Zoom video."),
                _ => new(504, "Camera startup timed out. Check the camera connection and try again.")
            };
        }
        catch (Exception e)
        {
            logger.LogError(e, "Camera command {Action} failed", command.Action);
            response = new(502, $"Driver rejected {command.Action} (0x{e.HResult:X8}).");
            Offline(response.Message);
        }
        finally
        {
            if (state.Moving) Publish(state with { Moving = false });
            lock (gate)
            {
                idleSince = time.GetTimestamp();
                current = null;
                request.Result.TrySetResult(response);
                request.Finished.TrySetResult(response);
            }
        }
    }

    protected override Task ExecuteAsync(CancellationToken shutdown) => Task.Factory.StartNew(() =>
    {
        using var wake = shutdown.Register(() => { lock (gate) Monitor.PulseAll(gate); });
        long next = 0;
        while (!shutdown.IsCancellationRequested)
        {
            Request? request;
            lock (gate)
            {
                int delay = (int)Math.Clamp(next - Environment.TickCount64, 0, 3000);
                if (current == null && delay > 0 && !shutdown.IsCancellationRequested) Monitor.Wait(gate, delay);
                request = current;
            }
            if (request != null) Handle(request, shutdown);
            if (shutdown.IsCancellationRequested) break;
            Poll(shutdown);
            next = Environment.TickCount64 + (Environment.TickCount64 < fastPollUntil ? 500 : 3000);
        }
        lock (gate)
        {
            current?.Result.TrySetResult(Reply.Offline);
            current?.Finished.TrySetResult(Reply.Offline);
        }
        Release();
        updates.Writer.TryComplete();
    }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
}
