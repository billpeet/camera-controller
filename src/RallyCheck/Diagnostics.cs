using CameraController.Hardware;
using System.Diagnostics;

namespace RallyCheck;

sealed class Report
{
    readonly Lock gate = new();
    readonly Queue<string> recent = new();
    public string FileName { get; }
    public string Mode { get; }

    public Report(bool service)
    {
        Mode = service ? "Windows service" : "Interactive";
        string root = Environment.GetFolderPath(service ? Environment.SpecialFolder.CommonApplicationData :
            Environment.SpecialFolder.LocalApplicationData);
        var directory = Directory.CreateDirectory(Path.Combine(root, "RallyCheck", "Logs"));
        FileName = Path.Combine(directory.FullName, $"RallyCheck-{DateTime.Now:yyyyMMdd-HHmmss}-{Environment.ProcessId}.txt");
        using var process = Process.GetCurrentProcess();
        Log($"{Mode} • session {process.SessionId} • Windows {Environment.OSVersion.Version} • .NET {Environment.Version}");
    }

    public static string Error(Exception e) => $"{e.Message} (0x{e.HResult:X8})";

    public void Log(string message)
    {
        lock (gate)
        {
            var line = $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz}  {message}";
            Console.WriteLine(line);
            if (recent.Count >= 80) recent.Dequeue();
            recent.Enqueue(line);
            try { File.AppendAllText(FileName, line + Environment.NewLine); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"Cannot write report: {e.Message}");
            }
        }
    }

    public string[] Events() { lock (gate) return recent.Reverse().ToArray(); }
}

sealed class CameraMonitor(Report report, string? requestedId) : BackgroundService
{
    readonly SemaphoreSlim driver = new(1);
    public volatile Camera? Selected;
    public volatile string Devices = "Scanning…";
    public volatile string Capabilities = "Waiting for camera";
    string? pinned = requestedId;

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        string last = "";
        long nextProbe = 0;
        while (!token.IsCancellationRequested)
        {
            await driver.WaitAsync(token);
            try
            {
                var devices = DirectShow.List();
                var found = DirectShow.Select(devices, pinned);
                pinned ??= found?.Id;
                Devices = devices.Count == 0 ? "No camera device paths found" : string.Join(", ", devices.Select(c => c.Label));
                if (Selected != found)
                {
                    Selected = found;
                    nextProbe = 0;
                }
                if (found == null)
                    Capabilities = pinned != null ? $"Waiting for camera {pinned}" : "Connect one Rally or specify --device ID";
                string status = $"DirectShow • {Devices} • selected {found?.Label ?? "none"}";
                if (status != last) report.Log(last = status);
                if (found != null && Environment.TickCount64 >= nextProbe)
                {
                    bool ok = Run(found, "probe", 0);
                    nextProbe = ok ? long.MaxValue : Environment.TickCount64 + 10000;
                }
            }
            catch (Exception e)
            {
                Selected = null;
                Capabilities = "Cannot enumerate cameras";
                Devices = Report.Error(e);
                if (Devices != last) report.Log(last = Devices);
            }
            finally { driver.Release(); }
            await Task.Delay(3000, token);
        }
    }

    public bool Command(string id, string command, int slot)
    {
        if (!driver.Wait(0)) { report.Log("Driver busy • retry command"); return false; }
        try
        {
            if (Selected is not { } camera || camera.Id != id)
            {
                report.Log("Camera selection changed • command ignored");
                return false;
            }
            return Run(camera, command, slot);
        }
        finally { driver.Release(); }
    }

    bool Run(Camera camera, string command, int slot)
    {
        var name = slot == 0 ? command : $"{command} {slot}";
        try
        {
            var result = DirectShow.Run(camera, command, slot);
            if (command == "probe") Capabilities = result;
            report.Log($"{name} • {result}");
            return true;
        }
        catch (Exception e)
        {
            var detail = Report.Error(e);
            if (command == "probe") Capabilities = detail;
            report.Log($"{name} FAILED • {detail}");
            return false;
        }
    }
}
