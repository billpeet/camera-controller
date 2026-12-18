using CameraController.Hardware;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace CameraController.Server;

// MediaCapture.Failed can arrive before StartAsync returns Success. Keep the
// original failure even if the reader never produces a FrameArrived event.
sealed class CaptureStartup
{
    readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Exception? failure;
    public bool Failed => Volatile.Read(ref failure) != null;

    public void FrameArrived() => ready.TrySetResult();

    public void CaptureFailed(uint code) => Fail(
        new System.Runtime.InteropServices.COMException("Windows camera capture failed.", unchecked((int)code)));

    public void Fail(Exception error)
    {
        Interlocked.CompareExchange(ref failure, error, null);
        ready.TrySetResult();
    }

    void ThrowIfFailed()
    {
        if (Volatile.Read(ref failure) is { } error) throw error;
    }

    public async Task WaitAsync(MediaFrameReaderStartStatus result, CancellationToken token)
    {
        ThrowIfFailed();
        if (result != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException($"Camera activation failed: {result}");
        await ready.Task.WaitAsync(token);
        ThrowIfFailed();
        // Leave time for the lens to come out of its parked position.
        await Task.Delay(1500, token);
        ThrowIfFailed();
    }
}

// An idle Rally parks and can acknowledge controls without applying them.
// Hold a shared stream only while an operator has explicitly activated it.
sealed class CameraSession(ILogger logger) : IDisposable
{
    public PreviewFeed Preview { get; } = new(logger);
    readonly MediaCapture capture = new();
    readonly CaptureStartup startup = new();
    MediaFrameReader? reader;
    long lastFrame;

    public bool Live => !startup.Failed && Environment.TickCount64 - Interlocked.Read(ref lastFrame) < 6000;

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
        capture.Failed += OnFailed;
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
        await startup.WaitAsync(result, token);
    }

    void OnFailed(MediaCapture sender, MediaCaptureFailedEventArgs args) => startup.CaptureFailed(args.Code);

    void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            if (frame == null) return;
            Interlocked.Exchange(ref lastFrame, Environment.TickCount64);
            startup.FrameArrived();
            Preview.Offer(() => frame.VideoMediaFrame?.SoftwareBitmap);
        }
        catch (Exception e)
        {
            if (Interlocked.Read(ref lastFrame) == 0) startup.Fail(e);
        }
    }

    public void Dispose()
    {
        capture.Failed -= OnFailed;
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
