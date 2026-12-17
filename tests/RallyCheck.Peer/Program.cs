using CameraController.Hardware;
using System.Diagnostics;

using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

// A second consumer, in a separate process, with normal conferencing-app
// capture permissions. Never opens audio, joins a call or stores images.
if (args.Length != 2 || args[1] is not ("probe" or "capture"))
{
    Console.Error.WriteLine("RallyCheck.Peer CAMERA_ID probe|capture");
    return 2;
}
void Log(string message) => Console.WriteLine($"{DateTimeOffset.Now:O} {message}");
try
{
    var camera = DirectShow.Select(DirectShow.List(), args[0]) ?? throw new Exception("No matching camera");
    Log($"{camera.Label} session {Process.GetCurrentProcess().SessionId}");
    if (args[1] == "probe")
    {
        Log(DirectShow.Run(camera, "probe"));
        return 0;
    }
    using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(45));
    var token = limit.Token;
    var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(token);
    var input = devices.SingleOrDefault(d => d.Id.Equals(camera.Path, StringComparison.OrdinalIgnoreCase))
        ?? devices.Single(d => d.Id.Split("#{")[0].Equals(camera.Path.Split("#{")[0], StringComparison.OrdinalIgnoreCase));
    using var capture = new MediaCapture();
    await capture.InitializeAsync(new MediaCaptureInitializationSettings
    {
        VideoDeviceId = input.Id,
        StreamingCaptureMode = StreamingCaptureMode.Video,
        SharingMode = MediaCaptureSharingMode.ExclusiveControl,
        MemoryPreference = MediaCaptureMemoryPreference.Cpu
    }).AsTask(token);
    var source = capture.FrameSources.Values.First(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
    var hd = source.SupportedFormats.Where(f => f.VideoFormat?.Width == 1280 && f.VideoFormat.Height == 720)
        .OrderByDescending(f => (double)f.FrameRate.Numerator / f.FrameRate.Denominator).FirstOrDefault();
    if (hd != null) await source.SetFormatAsync(hd).AsTask(token);
    var format = source.CurrentFormat;
    Log($"ExclusiveControl {format.Subtype} {format.VideoFormat.Width}x{format.VideoFormat.Height} {format.FrameRate.Numerator}/{format.FrameRate.Denominator}");
    using var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8).AsTask(token);
    int count = 0;
    reader.FrameArrived += (sender, _) =>
    {
        using var frame = sender.TryAcquireLatestFrame();
        using var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (bitmap != null) Interlocked.Increment(ref count);
    };
    var result = await reader.StartAsync().AsTask(token);
    if (result != MediaFrameReaderStartStatus.Success) throw new Exception($"Start failed: {result}");
    int previous = 0, stalls = 0;
    for (int i = 0; i < 20; i++)
    {
        await Task.Delay(1000, token);
        int current = Volatile.Read(ref count);
        if (current == previous) stalls++;
        Log($"Frames {current} (+{current - previous})");
        previous = current;
    }
    await reader.StopAsync().AsTask(token);
    Log($"Finished with {stalls} empty one-second intervals");
    return stalls == 0 ? 0 : 1;
}
catch (Exception e)
{
    Log($"FAILED 0x{e.HResult:X8} {e}");
    return 1;
}
