using CameraController.Hardware;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace CameraController.Server;

sealed class UnsupportedCaptureFormatException(Exception? cause = null)
    : Exception("Unsupported shared camera format.", cause);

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

    public async Task StartAsync(Func<string?, Task<MediaFrameReaderStartStatus>> start, CancellationToken token)
    {
        var result = await start(MediaEncodingSubtypes.Bgra8);
        if (result == MediaFrameReaderStartStatus.OutputFormatNotSupported)
        {
            // Windows can refuse its BGRA converter when another app chose the stream.
            // Read that same stream without requesting a change to the device format.
            ThrowIfFailed();
            token.ThrowIfCancellationRequested();
            result = await start(null);
        }
        ThrowIfFailed();
        if (result == MediaFrameReaderStartStatus.OutputFormatNotSupported) throw new UnsupportedCaptureFormatException();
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
    int validating;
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
        await startup.StartAsync(async subtype =>
        {
            if (subtype == null)
            {
                CloseReader();
                logger.LogInformation("BGRA preview unavailable, trying shared native {Format}", source.CurrentFormat?.Subtype);
            }
            reader = await (subtype == null ? capture.CreateFrameReaderAsync(source)
                : capture.CreateFrameReaderAsync(source, subtype)).AsTask(token);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnFrame;
            return await reader.StartAsync().AsTask(token);
        }, token);
    }

    void OnFailed(MediaCapture sender, MediaCaptureFailedEventArgs args) => startup.CaptureFailed(args.Code);

    static ValueTask<SoftwareBitmap> ReadFrame(MediaFrameReference frame)
    {
        if (frame.VideoMediaFrame?.SoftwareBitmap is { } bitmap) return new(bitmap);
        if (frame.BufferMediaFrame?.Buffer is { } buffer &&
            frame.Format.Subtype.Equals("MJPG", StringComparison.OrdinalIgnoreCase))
            return ReadJpeg(buffer);
        throw new UnsupportedCaptureFormatException();
    }

    internal static async ValueTask<SoftwareBitmap> ReadJpeg(IBuffer buffer)
    {
        // The shared MJPG buffer belongs to the frame server. Copy it before
        // the first await so the capture callback can release its reference.
        using var stream = new MemoryStream(buffer.ToArray(), writable: false).AsRandomAccessStream();
        try
        {
            var decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.JpegDecoderId, stream);
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            throw new UnsupportedCaptureFormatException(e);
        }
    }

    async Task ValidateFirstFrame(ValueTask<SoftwareBitmap> pending)
    {
        try
        {
            using var first = await pending;
            using var check = PreviewFeed.ConvertIfNeeded(first);
            Interlocked.Exchange(ref lastFrame, Environment.TickCount64);
            startup.FrameArrived();
        }
        catch (Exception e) { startup.Fail(e); }
    }

    void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            if (frame == null) return;
            // Validate one frame before reporting activation, even with no viewers.
            if (Interlocked.Read(ref lastFrame) == 0)
            {
                if (Interlocked.Exchange(ref validating, 1) == 0)
                    _ = ValidateFirstFrame(ReadFrame(frame));
                return;
            }
            Interlocked.Exchange(ref lastFrame, Environment.TickCount64);
            Preview.Offer(() => ReadFrame(frame));
        }
        catch (Exception e)
        {
            if (Interlocked.Read(ref lastFrame) == 0) startup.Fail(e);
        }
    }

    void CloseReader()
    {
        if (reader == null) return;
        reader.FrameArrived -= OnFrame;
        reader.Dispose();
        reader = null;
    }

    public void Dispose()
    {
        capture.Failed -= OnFailed;
        Preview.Dispose();
        try { CloseReader(); }
        finally { capture.Dispose(); }
    }
}
