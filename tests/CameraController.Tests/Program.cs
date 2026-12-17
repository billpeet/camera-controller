using System.IO.Pipes;
using System.Text;
using CameraController.Hardware;
using CameraController.Server;
using Microsoft.Extensions.Logging.Abstractions;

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
if (!worker.ReadyForUpdate(true) || (await worker.Submit(new("activate"))).Status != 409)
    throw new Exception("Activation was not excluded during update preparation");
clock.Advance(46);
await Send(new("activate"));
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
    public void Activate(Camera camera) => Active = true;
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
