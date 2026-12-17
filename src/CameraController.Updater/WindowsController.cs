using Microsoft.Win32;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.ServiceProcess;
using System.Text.Json;

namespace CameraController.Updater;

sealed class WindowsController : IController, IDisposable
{
    readonly ServiceController service = new("CameraController");
    readonly HttpClient local;
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(40);
    record Health(bool Running, bool Simulation, string Version, bool? UpdateReady, bool Connected);
    string? requireCameraAfter;

    public WindowsController(string root)
    {
        var image = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\CameraController",
            "ImagePath", null) as string;
        if (!string.Equals(image, "\"" + Path.Combine(root, Installation.Files[0]) + "\"", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Unexpected service path.");
        string credentials = Path.Combine(root, "private");
        using var settings = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(credentials, "settings.json")));
        int port = settings.RootElement.GetProperty("Port").GetInt32();
        byte[] certificate = File.ReadAllBytes(Path.Combine(root, "server.cer"));
        local = new HttpClient(new HttpClientHandler
        {
            UseProxy = false, AllowAutoRedirect = false, UseCookies = false,
            ServerCertificateCustomValidationCallback = (_, cert, _, _) => cert != null &&
                cert.NotBefore <= DateTime.Now && cert.NotAfter > DateTime.Now && cert.RawData.AsSpan().SequenceEqual(certificate)
        })
        {
            BaseAddress = new Uri($"https://127.0.0.1:{port}"),
            Timeout = TimeSpan.FromSeconds(4),
            MaxResponseContentBufferSize = 1024 * 1024
        };
        local.DefaultRequestHeaders.Authorization = new("Bearer", File.ReadAllText(Path.Combine(credentials, "token.txt")).Trim());
    }

    public bool PairingOpen
    {
        get
        {
            var processes = Process.GetProcessesByName("CameraController.Pair");
            foreach (var process in processes) process.Dispose();
            return processes.Length != 0;
        }
    }

    async Task<Health> Probe(string version)
    {
        var health = await local.GetFromJsonAsync<Health>("health");
        if (health is not { Running: true, Simulation: false, UpdateReady: not null } || health.Version != version)
            throw new InvalidDataException("Unexpected service version or health response.");
        return health;
    }

    public async Task<bool> Ready(string version)
    {
        service.Refresh();
        if (service.Status != ServiceControllerStatus.Running) return false;
        var health = await Probe(version);
        if (health.Connected) requireCameraAfter = version;
        return health.UpdateReady == true;
    }

    public async Task<bool> Reserve()
    {
        using var response = await local.PostAsync("internal/update/prepare", null);
        return response.StatusCode == HttpStatusCode.NoContent && !PairingOpen;
    }

    public void Stop()
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.StartPending)
            service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        if (service.Status is not (ServiceControllerStatus.StopPending or ServiceControllerStatus.Stopped))
            service.Stop(stopDependentServices: false);
        service.WaitForStatus(ServiceControllerStatus.Stopped, Timeout);
    }

    public async Task StartAndCheck(string version)
    {
        service.Refresh();
        if (service.Status == ServiceControllerStatus.Stopped) service.Start();
        service.WaitForStatus(ServiceControllerStatus.Running, Timeout);
        var wait = Stopwatch.StartNew();
        while (wait.Elapsed < Timeout)
        {
            await Task.Delay(750);
            service.Refresh();
            if (service.Status != ServiceControllerStatus.Running) break;
            try
            {
                var health = await Probe(version);
                if (requireCameraAfter != null && version != requireCameraAfter && !health.Connected) continue;
                var page = await local.GetStringAsync("/");
                if (page.Contains("<html", StringComparison.OrdinalIgnoreCase)) return;
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException) { }
        }
        throw new InvalidOperationException($"Service {version} failed its startup checks.");
    }

    public void Dispose()
    {
        local.Dispose();
        service.Dispose();
    }
}
