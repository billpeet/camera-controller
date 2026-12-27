using System.IO.Pipes;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using CameraController.Hardware;
using CameraController.Server;
using Microsoft.Extensions.Logging.Abstractions;
using Windows.Graphics.Imaging;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

static async Task Wait(Func<bool> condition, string test, int timeout = 4500)
{
    long deadline = Environment.TickCount64 + timeout;
    while (!condition())
    {
        if (Environment.TickCount64 > deadline) throw new Exception("FAIL " + test);
        await Task.Delay(20);
    }
    Console.WriteLine("PASS " + test);
}

// Replay both orderings of the Windows failure callback relative to StartAsync.
foreach (var early in new[] { true, false })
{
    var startup = new CaptureStartup();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(1));
    if (early) startup.CaptureFailed(0xC00D3704);
    var wait = startup.StartAsync(_ => Task.FromResult(MediaFrameReaderStartStatus.Success), deadline.Token);
    if (!early) startup.CaptureFailed(0xC00D3704);
    startup.FrameArrived();
    try { await wait; throw new Exception("Failed camera started"); }
    catch (System.Runtime.InteropServices.COMException e) when (e.HResult == unchecked((int)0xC00D3704)) { }
}
Console.WriteLine("PASS Windows capture failure before and after reader start");

var fallback = new CaptureStartup();
var attempts = new List<string?>();
using (var limit = new CancellationTokenSource(TimeSpan.FromSeconds(4)))
{
    await fallback.StartAsync(subtype =>
    {
        attempts.Add(subtype);
        if (subtype == MediaEncodingSubtypes.Bgra8)
            return Task.FromResult(MediaFrameReaderStartStatus.OutputFormatNotSupported);
        fallback.FrameArrived();
        return Task.FromResult(MediaFrameReaderStartStatus.Success);
    }, limit.Token);
}
if (!attempts.SequenceEqual([MediaEncodingSubtypes.Bgra8, null]))
    throw new Exception("Expected one shared native retry after BGRA rejection");
foreach (var format in new[] { BitmapPixelFormat.Nv12, BitmapPixelFormat.Yuy2 })
{
    using var native = new SoftwareBitmap(format, 64, 48);
    using var converted = PreviewFeed.ConvertIfNeeded(native);
    if (converted?.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || PreviewFeed.ConvertIfNeeded(converted) != null ||
        (await PreviewJpeg.Encode(converted, default)).Length == 0)
        throw new Exception("Could not encode native frame");
    using var encoder = new Vp8Preview(converted);
    if ((await encoder.Encode(converted, true, default)).Data.Length == 0)
        throw new Exception("Could not stream native frame");
}
Console.WriteLine("PASS shared native reader fallback, JPEG and VP8 conversion");

// A meeting app can own MJPG. WinRT then exposes BufferMediaFrame only.
using (var source = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 64, 48))
{
    var compressed = await PreviewJpeg.Encode(source, default);
    var pending = CameraSession.ReadJpeg(compressed.AsBuffer());
    // The frame server can recycle the capture buffer as soon as the callback returns.
    Array.Clear(compressed);
    using var decoded = await pending;
    if (decoded.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || decoded.PixelWidth != 64 ||
        decoded.PixelHeight != 48 || (await PreviewJpeg.Encode(decoded, default)).Length == 0)
        throw new Exception("MJPG buffer did not yield a usable preview");
    using var encoder = new Vp8Preview(decoded);
    if ((await encoder.Encode(decoded, true, default)).Data.Length == 0)
        throw new Exception("MJPG buffer did not yield a WebRTC frame");
    try
    {
        using var invalid = await CameraSession.ReadJpeg(compressed.AsBuffer());
        throw new Exception("Invalid camera JPEG accepted");
    }
    catch (UnsupportedCaptureFormatException) { }
}
Console.WriteLine("PASS shared MJPG buffer lifetime, JPEG and VP8 conversion, invalid frame rejection");

var cloudPipe = "GuestCloudTest" + Guid.NewGuid().ToString("N");
var cloudScript = Path.GetFullPath("../../../../../GuestCloud.ps1", AppContext.BaseDirectory);
using (var helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
{
    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
    ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", cloudScript, cloudPipe },
    UseShellExecute = false, CreateNoWindow = true
})!)
{
    try
    {
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        async Task<string> Check(int ttl)
        {
            using var reply = await LocalPipe.Exchange<System.Text.Json.JsonDocument>(cloudPipe, user.User!,
                new { ttl }, TimeSpan.FromSeconds(20), default, connectMs: 15000);
            return reply.RootElement.GetRawText();
        }
        if (!(await Check(0)).Contains("test-key") || !(await Check(120)).Contains("test-relay") ||
            await Check(59) != "{}" || await Check(7216) != "{}")
            throw new Exception("Unexpected guest cloud response");
        Console.WriteLine("PASS local Cloudflare helper, key retrieval and bounded TURN lifetime");
    }
    finally { if (!helper.HasExited) helper.Kill(); }
}

// Use an isolated pipe and a fake toolbar to exercise the Windows PowerShell boundary.
var pipeName = "ZoomTest" + Guid.NewGuid().ToString("N");
var script = Path.GetFullPath("../../../../../ZoomDesktop.ps1", AppContext.BaseDirectory);
using (var helper = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
{
    FileName = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe"),
    ArgumentList = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File", script, pipeName },
    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
})!)
{
    try
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        if (await helper.StandardOutput.ReadLineAsync(timeout.Token) != "Ready") throw new Exception("Zoom test pipe failed");
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        var status = await Zoom.Exchange(pipeName, user.User!, new("status"), timeout.Token);
        if (status is not { State: "meeting", Participants: 12, Profile: "Singing", Mic: "live" })
            throw new Exception("Invalid desktop response");
        var stale = await Zoom.Exchange(pipeName, user.User!, new("end", new string('f',24), true), timeout.Token);
        if (stale.State != "error") throw new Exception("Accepted stale Zoom command");
        await helper.WaitForExitAsync(timeout.Token);
        if (helper.ExitCode != 0) throw new Exception("Zoom test helper failed");
        Console.WriteLine("PASS Zoom named pipe ownership, desktop status and stale target");
    }
    finally { if (!helper.HasExited) helper.Kill(); }
}

var reports = Directory.CreateTempSubdirectory();
try
{
    var now = DateTimeOffset.UtcNow;
    var schedule = Path.Combine(reports.FullName, "schedule.txt");
    var journal = Path.Combine(reports.FullName, "status.json");
    UpdateStatus Read(int minutes = 0) => UpdateStatus.Read(reports.FullName, "1.2.0", now.AddMinutes(minutes));
    if (Read() is not { Automatic: false, Status: "Disabled" }) throw new Exception("Expected manual installation");
    File.WriteAllText(schedule, "enabled\r\n");
    if (Read() is not { Automatic: true, Status: "Pending" }) throw new Exception("Missing first check");
    File.WriteAllText(journal, System.Text.Json.JsonSerializer.Serialize(new
    {
        status = "WaitingForIdle", checkedUtc = now, installed = "1.1.0", latest = "1.3.0",
        error = "Private information", pending = new { target = "1.3.0" }
    }));
    if (Read() is not { Installed: "1.2.0", Status: "WaitingForIdle", Latest: "1.3.0", Automatic: true } ||
        Read().CheckedUtc != now || Read(46).Status != "Stale") throw new Exception("Incorrect status projection");
    File.WriteAllText(schedule, "disabled");
    if (Read() is not { Automatic: false, Status: "Disabled" }) throw new Exception("Old check overrode disabled schedule");
    File.Delete(schedule);
    if (Read().Automatic != null) throw new Exception("Assumed schedule for a legacy updater");
    File.WriteAllText(journal, """{"status":"RolledBack","quarantined":"1.3.0","latest":"private information"}""");
    if (Read() is not { Status: "RolledBack", Quarantined: "1.3.0", Latest: null }) throw new Exception("Unsafe rollback data");
    File.WriteAllText(journal, "{");
    if (Read().Status != "Unknown") throw new Exception("Invalid journal");
    using var locked = File.Open(journal, FileMode.Open, FileAccess.Read, FileShare.None);
    if (Read().Status != "Unknown") throw new Exception("Locked journal");
    Console.WriteLine("PASS update reporting, disabled and legacy schedules, stale, invalid and locked journals");
}
finally { reports.Delete(true); }

var clock = new TestClock();
var pairing = new Pairing(clock);
var first = pairing.Start()!;
var second = pairing.Start()!;
if (first.Code.Length != 6 || first.Code == second.Code || first.Ticket == second.Ticket ||
    pairing.Approve("bad") || pairing.Poll(first.Code) != Pairing.Status.Expired ||
    !pairing.Approve(second.Code) || pairing.Approve(second.Code) ||
    pairing.Poll(first.Ticket) != Pairing.Status.Waiting ||
    pairing.Poll(second.Ticket) != Pairing.Status.Approved ||
    pairing.Poll(second.Ticket) != Pairing.Status.Expired)
    throw new Exception("Pairing isolation or replay check failed");
var approved = pairing.Start()!;
pairing.Approve(approved.Code);
clock.Advance(300);
if (pairing.Approve(first.Code) || pairing.Poll(approved.Ticket) != Pairing.Status.Expired)
    throw new Exception("Expired request survived");
for (var i = 0; i < 128; i++) if (pairing.Start() == null) throw new Exception("Early pairing limit");
if (pairing.Start() != null) throw new Exception("Unbounded pairing requests");
clock.Advance(301);
if (pairing.Start() == null) throw new Exception("Expired pairing requests not pruned");
Console.WriteLine("PASS concurrent pairing, ticket isolation, expiry, replay and capacity recovery");

using (var approvals = new ApprovalPipe(pairing, NullLogger<ApprovalPipe>.Instance, Environment.ProcessId))
{
    await approvals.StartAsync(default);
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(8));
    for (int i = 0; i < 6; i++)
    {
        var request = pairing.Start()!;
        using var pipe = new NamedPipeClientStream(".", $"CameraController.Simulation.{Environment.ProcessId}",
            PipeAccessRights.ReadWrite, PipeOptions.Asynchronous,
            System.Security.Principal.TokenImpersonationLevel.Identification, HandleInheritability.None);
        await pipe.ConnectAsync(limit.Token);
        bool valid = i % 2 == 0;
        await pipe.WriteAsync(Encoding.ASCII.GetBytes(valid ? request.Code : "------"), limit.Token);
        await Task.Delay(100, limit.Token);
        var result = new byte[1];
        await pipe.ReadExactlyAsync(result, limit.Token);
        if (result[0] != (valid ? 1 : 0) ||
            pairing.Poll(request.Ticket) != (valid ? Pairing.Status.Approved : Pairing.Status.Waiting))
            throw new Exception("Approval pipe result mismatch");
    }
    await approvals.StopAsync(limit.Token);
    Console.WriteLine("PASS slow desktop reads and repeated approvals and rejections");
}

var driver = new UnreliableDriver();
using var worker = new CameraWorker(driver, null, NullLogger<CameraWorker>.Instance, clock);
await worker.StartAsync(default);
async Task Send(Command c)
{
    var result = await worker.Submit(c, "client").WaitAsync(TimeSpan.FromSeconds(2));
    if (result.Status != 200) throw new Exception(result.Message);
}
await Wait(() => worker.State.Connected, "Discovery");
clock.Advance(299);
if (worker.ReadyForUpdate(true)) throw new Exception("Early reservation");
clock.Advance(1);
var zoom = new Zoom(true, worker);
var home = await zoom.Dispatch(new("status"), default);
var preview = await zoom.Dispatch(new("startInstant", home.Session, true), default);
if (preview.State != "preview" || await zoom.ReserveUpdate(default)) throw new Exception("Update during Zoom preview");
var live = await zoom.Dispatch(new("confirmStart", preview.Session, true), default);
if (live.State != "meeting" || await zoom.ReserveUpdate(default)) throw new Exception("Update during Zoom meeting");
var ended = await zoom.Dispatch(new("end", live.Session, true), default);
if (!await zoom.ReserveUpdate(default) ||
    (await zoom.Dispatch(new("startInstant", ended.Session, true), default)).State != "busy" ||
    (await worker.Submit(new("activate"))).Status != 409)
    throw new Exception("Activation was not excluded during update preparation");
clock.Advance(46);
// The Windows frame server can reject a shared stream while PTZ still responds.
driver.ActivationFailure = new System.Runtime.InteropServices.COMException("Capture failed", unchecked((int)0xC00D3704));
var blocked = await worker.Submit(new("activate"));
if (blocked.Status != 409 || !blocked.Message.Contains("Zoom") || !worker.State.Connected ||
    worker.State.Active || worker.Preview != null || (await worker.Submit(new("home"))).Status != 409)
    throw new Exception($"Shared capture conflict misreported: {blocked}");
// Replay a format rejection from StartAsync, including its actual exception type.
var rejected = new CaptureStartup();
try
{
    await rejected.StartAsync(_ => Task.FromResult(MediaFrameReaderStartStatus.OutputFormatNotSupported), default);
    throw new Exception("Expected format rejection");
}
catch (UnsupportedCaptureFormatException e) { driver.ActivationFailure = e; }
var unsupported = await worker.Submit(new("activate"));
if (unsupported.Status != 409 || !unsupported.Message.Contains("format") || !unsupported.Message.Contains("Zoom") ||
    !worker.State.Connected || worker.State.Active || worker.Preview != null)
    throw new Exception($"Unsupported format misreported: {unsupported}");
Console.WriteLine("PASS unsupported format keeps camera connected for retry");
driver.ActivationFailure = new TaskCanceledException();
var timedOut = await worker.Submit(new("activate"));
if (timedOut.Status != 504 || !timedOut.Message.Contains("timed out") || !worker.State.Connected || worker.State.Active)
    throw new Exception($"Camera startup timeout misreported: {timedOut}");
driver.ActivationFailure = null;
await Send(new("activate"));
Console.WriteLine("PASS camera sharing conflict, startup timeout and successful retry");
clock.Advance(310);
if (worker.ReadyForUpdate(true)) throw new Exception("Active camera allowed an update");
await Send(new("release"));
if (worker.ReadyForUpdate()) throw new Exception("Standby must restart the idle timer");
Console.WriteLine("PASS idle threshold, maintenance reservation, expiry and activation exclusion");
await Send(new("activate"));
await Send(new("home"));
await Wait(() => driver.Homes == 2 && worker.State.HomeStatus == "retrying", "Retry after no observed movement", 6500);
await Wait(() => driver.Homes == 2 && worker.State.HomeStatus == "unchanged", "Only one retry", 6500);
await Send(new("home"));
await Send(new("stop"));
await Task.Delay(5700);
await Wait(() => driver.Homes == 3 && worker.State.HomeStatus == null, "Stop cancels pending retry");
driver.Connected = false;
await Wait(() => !worker.State.Connected && !driver.Active, "Release after unplug");
if ((await worker.Submit(new("activate"))).Status != 503) throw new Exception("Unplugged camera accepted activation");
driver.Connected = true;
await Wait(() => worker.State.Connected && !worker.State.Active, "Reconnect without opening stream");
await Send(new("activate"));
await Send(new("move", Pan: 1));
await worker.StopAsync(default);
await Wait(() => !driver.Active && driver.Stopped, "Shutdown during motion stops and releases camera");

sealed class TestClock : TimeProvider
{
    long ticks;
    public override long GetTimestamp() => ticks;
    public void Advance(int seconds) => ticks += seconds * TimestampFrequency;
}

sealed class UnreliableDriver : IDriver
{
    public PreviewFeed? Preview => null;
    public volatile bool Connected = true;
    public volatile bool Stopped;
    public volatile int Homes;
    public bool Active { get; private set; }
    public Exception? ActivationFailure;
    public void Activate(Camera camera)
    {
        if (ActivationFailure != null) throw ActivationFailure;
        Active = true;
    }
    public void Release() => Active = false;
    public IReadOnlyList<Camera> Discover() => Connected ? [new Camera("Test Rally", "test")] : [];
    public Reading Read(Camera camera) => new(1, 1, 500, new(100, 1500, 1, 100), true);
    public void Apply(Camera camera, Command command, Action waitForStop)
    {
        if (command.Action == "home") Homes++;
        if (command.Motion)
        {
            waitForStop();
            Stopped = true;
        }
    }
}
