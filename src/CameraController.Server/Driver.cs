using CameraController.Hardware;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;

namespace CameraController.Server;

interface IDriver
{
    bool Active { get; }
    PreviewFeed? Preview { get; }
    void Activate(Camera camera);
    void Release();
    IReadOnlyList<Camera> Discover();
    Reading Read(Camera camera);
    void Apply(Camera camera, Command command, Action waitForStop);
}

sealed class WindowsDriver(ILogger<PreviewFeed> logger) : IDriver
{
    volatile CameraSession? session;
    public PreviewFeed? Preview => session?.Preview;
    public bool Active => session?.Live == true;
    public void Activate(Camera camera)
    {
        if (Active) return;
        Release();
        session = CameraSession.Open(camera, logger).GetAwaiter().GetResult();
    }
    public void Release() => Interlocked.Exchange(ref session, null)?.Dispose();
    public IReadOnlyList<Camera> Discover() => DirectShow.List().Where(c => c.IsRally).ToList();
    public Reading Read(Camera camera) => DirectShow.WithCamera(camera, ptz => ptz.Measure());

    public void Apply(Camera camera, Command command, Action waitForStop) =>
        DirectShow.WithCamera(camera, ptz =>
        {
            switch (command.Action)
            {
                case "move": case "nudge": ptz.Move(command.Pan, command.Tilt, waitForStop); break;
                case "zoom": ptz.SetZoom(command.Value); break;
                case "stop": case "home": case "recall": case "save": ptz.Execute(command.Action, command.Value); break;
                default: throw new ArgumentException("Unknown action");
            }
            return true;
        });
}

// Opt-in only. Never enumerate physical devices in simulation mode.
sealed class SimulatedDriver(ILogger<PreviewFeed> logger) : IDriver
{
    public void Activate() => Activate(Device);
    volatile PreviewFeed? preview;
    Timer? timer;
    public PreviewFeed? Preview => preview;
    public bool Active => preview != null;

    public void Activate(Camera camera)
    {
        if (Active) return;
        var feed = new PreviewFeed(logger);
        preview = feed;
        timer = new Timer(_ => feed.Offer(() => new(TestPattern())), null, 0, 40);
    }

    public void Release()
    {
        timer?.Dispose();
        Interlocked.Exchange(ref preview, null)?.Dispose();
    }

    // Colour bars and a moving marker exercise the same encoder as real frames.
    static SoftwareBitmap TestPattern()
    {
        const int width = 640, height = 360;
        uint[] colours = [0xffd7dadd, 0xffefcb63, 0xff69d7d6, 0xff72c693, 0xffc083c6, 0xffe56863, 0xff5476c4, 0xff20242b];
        var pixels = new byte[width * height * 4];
        var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(pixels);
        int marker = (int)(Environment.TickCount64 / 10 % width);
        for (int x = 0; x < width; x++) values[x] = colours[x / 80];
        for (int y = 1; y < 300; y++) values[..width].CopyTo(values[(y * width)..]);
        for (int y = 300; y < height; y++)
            values.Slice(y * width, width).Fill(0xff181c21);
        for (int y = 324; y < 336; y++)
            values.Slice(y * width + marker, Math.Min(24, width - marker)).Fill(0xff76efd0);
        return SoftwareBitmap.CreateCopyFromBuffer(pixels.AsBuffer(), BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
    }
    static readonly Camera Device = new("Simulated Rally", "simulation");
    readonly Reading home = new(0, 0, 100, new(100, 1500, 1, 100), true);
    readonly Dictionary<int, Reading> slots = new();
    Reading? position;
    public IReadOnlyList<Camera> Discover() => [Device];
    public Reading Read(Camera camera) => position ?? home;
    public void Apply(Camera camera, Command command, Action waitForStop)
    {
        var current = Read(camera);
        switch (command.Action)
        {
            case "move": case "nudge":
                waitForStop();
                position = current with { Pan = current.Pan + command.Pan, Tilt = current.Tilt + command.Tilt };
                break;
            case "zoom": position = current with { Zoom = command.Value }; break;
            case "save": slots[command.Value] = current; break;
            case "recall": position = slots.GetValueOrDefault(command.Value, home); break;
            case "home": position = home; break;
        }
    }
}
