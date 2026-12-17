using CameraController.Hardware;
using Windows.Devices.Enumeration;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using System.Threading.Channels;

namespace RallyCheck;

sealed class Preview(CameraMonitor cameras, Report report) : BackgroundService
{
    // After a service start, try shared video for 90 seconds even without a browser.
    long until;
    public volatile byte[]? Jpeg;
    public volatile string Status = "Off";
    public bool Requested => Interlocked.Read(ref until) > Environment.TickCount64;

    public void Start(int seconds = 20) => Interlocked.Exchange(ref until, Environment.TickCount64 + seconds * 1000L);
    public void Stop() => Interlocked.Exchange(ref until, 0);
    public void Renew()
    {
        long old = Interlocked.Read(ref until);
        long now = Environment.TickCount64;
        if (old > now && old < now + 20000) Interlocked.CompareExchange(ref until, now + 20000, old);
    }

    void SetStatus(string value)
    {
        if (Status == value) return;
        Status = value;
        report.Log("Preview • " + value);
    }

    protected override async Task ExecuteAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            if (Requested && cameras.Selected is { } camera)
            {
                try { await Capture(camera, token); }
                catch (Exception e) when (!token.IsCancellationRequested)
                {
                    Jpeg = null;
                    SetStatus($"Failed • {Report.Error(e)} • retrying");
                    await Task.Delay(4000, token);
                }
                finally { Jpeg = null; }
            }
            else SetStatus(Requested ? "Waiting for camera" : "Off");
            await Task.Delay(300, token);
        }
    }

    async Task Capture(Camera camera, CancellationToken token)
    {
        SetStatus($"Opening {camera.Label} • SharedReadOnly");
        var devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture).AsTask(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        var input = devices.SingleOrDefault(d => d.Id.Equals(camera.Path, StringComparison.OrdinalIgnoreCase));
        if (input == null)
        {
            // Media Foundation and DirectShow may enumerate different interface class GUIDs.
            string key = camera.Path.Split("#{")[0];
            input = devices.SingleOrDefault(d => d.Id.Split("#{")[0].Equals(key, StringComparison.OrdinalIgnoreCase));
        }
        if (input == null)
            throw new InvalidOperationException("No matching WinRT video input. Visible devices: " +
                string.Join(", ", devices.Select(d => d.Name)));

        using var capture = new MediaCapture();
        await capture.InitializeAsync(new MediaCaptureInitializationSettings
        {
            VideoDeviceId = input.Id,
            SharingMode = MediaCaptureSharingMode.SharedReadOnly,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.Video
        }).AsTask(token).WaitAsync(TimeSpan.FromSeconds(12), token);

        var source = capture.FrameSources.Values
            .Where(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
            .OrderByDescending(s => s.Info.MediaStreamType == MediaStreamType.VideoPreview)
            .FirstOrDefault() ?? throw new InvalidOperationException("No colour frame source");
        var format = source.CurrentFormat;
        report.Log($"Video source • {source.Info.MediaStreamType} • {format?.Subtype} " +
            $"{format?.VideoFormat?.Width}×{format?.VideoFormat?.Height}");
        using var reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8)
            .AsTask(token).WaitAsync(TimeSpan.FromSeconds(10), token);
        reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        var arrived = Channel.CreateBounded<bool>(1);
        void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
        {
            arrived.Writer.TryWrite(true);
        }

        reader.FrameArrived += OnFrame;
        try
        {
            var result = await reader.StartAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(10), token);
            if (result != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException($"Reader start: {result}");
            int count = 0;
            long last = Environment.TickCount64;
            while (Requested && cameras.Selected == camera && !token.IsCancellationRequested)
            {
                if (Environment.TickCount64 - last > 6000) throw new TimeoutException("No usable frames for 6 seconds");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(500);
                try { await arrived.Reader.ReadAsync(timeout.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested) { continue; }
                using var frame = reader.TryAcquireLatestFrame();
                using var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
                if (bitmap == null) continue;
                var bytes = await PreviewJpeg.Encode(bitmap, token);
                if (bytes.Length < 2 || bytes[0] != 0xff || bytes[1] != 0xd8)
                    throw new InvalidOperationException("JPEG encoding failed");
                last = Environment.TickCount64;
                Jpeg = bytes;
                count++;
                Status = $"Live • {bitmap.PixelWidth}×{bitmap.PixelHeight} • {count} preview frames";
                if (count == 1 || count % 100 == 0) report.Log(Status);
                if (count == 1) cameras.Command(camera.Id, "probe", 0);
                await Task.Delay(120, token);
            }
            report.Log($"Preview finished • {count} frames");
        }
        finally
        {
            reader.FrameArrived -= OnFrame;
            Jpeg = null;
            await reader.StopAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3));
        }
    }
}
