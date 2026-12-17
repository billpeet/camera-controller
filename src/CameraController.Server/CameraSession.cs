using CameraController.Hardware;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace CameraController.Server;

// An idle Rally parks and can acknowledge controls without applying them.
// Hold a shared stream only while an operator has explicitly activated it.
sealed class CameraSession(ILogger logger) : IDisposable
{
    public PreviewFeed Preview { get; } = new(logger);
    readonly MediaCapture capture = new();
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    MediaFrameReader? reader;
    long lastFrame;

    public bool Live => Environment.TickCount64 - Interlocked.Read(ref lastFrame) < 6000;

    public static async Task<CameraSession> Open(Camera camera, ILogger logger)
    {
        var session = new CameraSession(logger);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            await session.Start(camera, timeout.Token);
            return session;
        }
        catch
        {
            session.Dispose();
            throw;
        }
    }

    async Task Start(Camera camera, CancellationToken token)
    {
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(token);
        var input = devices.SingleOrDefault(d => d.Id.Equals(camera.Path, StringComparison.OrdinalIgnoreCase))
            ?? devices.Single(d => d.Id.Split("#{")[0].Equals(camera.Path.Split("#{")[0], StringComparison.OrdinalIgnoreCase));
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = input.Id,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.Video
        }).AsTask(token);
        var source = capture.FrameSources.Values.First(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8).AsTask(token);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        reader.FrameArrived += OnFrame;
        var result = await reader.StartAsync().AsTask(token);
        if (result != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException($"Camera activation failed: {result}");
        await ready.Task.WaitAsync(token);
        // Leave time for the lens to come out of its parked position.
        await Task.Delay(1500, token);
    }

    void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            if (frame == null) return;
            Interlocked.Exchange(ref lastFrame, Environment.TickCount64);
            ready.TrySetResult();
            Preview.Offer(() => frame.VideoMediaFrame?.SoftwareBitmap);
        }
        catch (Exception e) { ready.TrySetException(e); }
    }

    public void Dispose()
    {
        Preview.Dispose();
        try
        {
            if (reader != null)
            {
                reader.FrameArrived -= OnFrame;
                reader.Dispose();
            }
        }
        finally { capture.Dispose(); }
    }
}
