using CameraController.Hardware;
using Microsoft.AspNetCore.Authentication;
using System.Text;
using System.Threading.Channels;
using Windows.Graphics.Imaging;

namespace CameraController.Server;

interface IPreviewPeer : IDisposable
{
    bool Connected { get; }
    void Send(uint duration, byte[] frame);
}

// One feed per activation. The capture callback never waits for JPEG or network I/O.
sealed class PreviewFeed(ILogger logger) : IDisposable
{
    readonly CancellationTokenSource stopped = new();
    readonly HashSet<Channel<byte[]>> viewers = [];
    readonly Lock gate = new();
    bool encoding;
    long nextJpeg, nextVideo;
    readonly HashSet<IPreviewPeer> peers = [];
    Vp8Preview? vp8;
    int needsKeyFrame;

    public bool Join(IPreviewPeer peer)
    {
        lock (gate) return !stopped.IsCancellationRequested && peers.Add(peer);
    }

    public void Leave(IPreviewPeer peer)
    {
        lock (gate)
        {
            peers.Remove(peer);
            if (!encoding && peers.Count == 0) ReleaseEncoder();
        }
    }

    void ReleaseEncoder()
    {
        vp8?.Dispose();
        vp8 = null;
    }

    public void RequestKeyFrame() => Interlocked.Exchange(ref needsKeyFrame, 1);

    public void Offer(Func<ValueTask<SoftwareBitmap>> acquire)
    {
        bool jpeg;
        IPreviewPeer[] receivers;
        lock (gate)
        {
            if (encoding || stopped.IsCancellationRequested) return;
            long now = Environment.TickCount64;
            jpeg = viewers.Count != 0 && now >= nextJpeg;
            receivers = now >= nextVideo && peers.Count != 0 ? peers.Where(p => p.Connected).ToArray() : [];
            if (!jpeg && receivers.Length == 0) return;
            encoding = true;
            if (jpeg) nextJpeg = now + 100;
            if (receivers.Length != 0) nextVideo = Math.Max(now + 20, nextVideo + 50);
        }

        // Take ownership of the bitmap or copy compressed data before the
        // capture callback returns. Only one decode/encode can be in flight.
        try
        {
            var pending = acquire();
            _ = Task.Run(() => Encode(pending, jpeg, receivers));
            return;
        }
        catch (Exception ex) { Failed(ex); }
        FinishFrame();
    }

    void FinishFrame()
    {
        lock (gate)
        {
            encoding = false;
            if (peers.Count == 0 || stopped.IsCancellationRequested) ReleaseEncoder();
        }
    }

    // Keep the fast path for the usual BGRA reader. Convert shared native
    // frames just once for both encoders, after applying the viewer rate limits.
    internal static SoftwareBitmap? ConvertIfNeeded(SoftwareBitmap source)
    {
        if (source.BitmapPixelFormat == BitmapPixelFormat.Bgra8) return null;
        try { return SoftwareBitmap.Convert(source, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore); }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or System.Runtime.InteropServices.COMException)
        {
            throw new UnsupportedCaptureFormatException(e);
        }
    }

    async Task Encode(ValueTask<SoftwareBitmap> pending, bool sendJpeg, IPreviewPeer[] receivers)
    {
        try
        {
            using (var source = await pending)
            using (var converted = ConvertIfNeeded(source))
            {
                var bitmap = converted ?? source;
                if (sendJpeg)
                {
                    var jpeg = await PreviewJpeg.Encode(bitmap, stopped.Token);
                    lock (gate)
                    {
                        if (!stopped.IsCancellationRequested)
                            foreach (var viewer in viewers) viewer.Writer.TryWrite(jpeg);
                    }
                }
                if (receivers.Length != 0 && !stopped.IsCancellationRequested)
                {
                    if (vp8 == null || !vp8.Matches(bitmap))
                    {
                        ReleaseEncoder();
                        vp8 = new Vp8Preview(bitmap);
                    }
                    var video = await vp8.Encode(bitmap, Interlocked.Exchange(ref needsKeyFrame, 0) != 0, stopped.Token);
                    foreach (var peer in receivers)
                    {
                        if (stopped.IsCancellationRequested) break;
                        try { peer.Send(video.Duration, video.Data); }
                        catch (Exception) { peer.Dispose(); }
                    }
                }
            }
        }
        catch (OperationCanceledException) when (stopped.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (receivers.Length == 0) Failed(ex);
            else
            {
                logger.LogWarning(ex, "WebRTC encoder failed, releasing viewers for MJPEG fallback");
                foreach (var peer in receivers) peer.Dispose();
                ReleaseEncoder();
            }
        }
        finally { FinishFrame(); }
    }

    void Failed(Exception ex)
    {
        lock (gate) nextJpeg = nextVideo = Environment.TickCount64 + 2000;
        logger.LogWarning(ex, "Could not produce preview frame");
    }

    public async Task Stream(HttpContext context, CancellationToken shutdown)
    {
        var response = context.Response;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(
            context.RequestAborted, shutdown, stopped.Token);
        if (context.User.Identity?.IsAuthenticated == true &&
            (await context.AuthenticateAsync()).Properties?.ExpiresUtc is { } expires)
        {
            var remaining = expires - DateTimeOffset.UtcNow;
            if (remaining <= TimeSpan.Zero) { response.StatusCode = 401; return; }
            lifetime.CancelAfter(remaining);
        }

        var frames = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(1)
        {
            SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest
        });
        lock (gate)
        {
            if (stopped.IsCancellationRequested) { response.StatusCode = 409; return; }
            viewers.Add(frames);
        }
        response.ContentType = "multipart/x-mixed-replace; boundary=rally-frame";
        response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        var token = lifetime.Token;
        try
        {
            await foreach (var jpeg in frames.Reader.ReadAllAsync(token))
            {
                token.ThrowIfCancellationRequested();
                var header = Encoding.ASCII.GetBytes($"--rally-frame\r\nContent-Type: image/jpeg\r\nContent-Length: {jpeg.Length}\r\n\r\n");
                await response.Body.WriteAsync(header, token);
                await response.Body.WriteAsync(jpeg, token);
                await response.Body.WriteAsync("\r\n"u8.ToArray(), token);
                await response.Body.FlushAsync(token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally { lock (gate) viewers.Remove(frames); }
    }

    public void Dispose()
    {
        stopped.Cancel();
        IPreviewPeer[] closing;
        lock (gate) closing = peers.ToArray();
        foreach (var peer in closing) peer.Dispose();
    }
}
