using System.Runtime.InteropServices.WindowsRuntime;
using SIPSorceryMedia.Encoders.Codecs;
using vpxmd;
using Windows.Graphics.Imaging;
using Windows.Media;

namespace CameraController.Server;

// Accessed serially by the feed's single encoder task. Reconfigure on a
// shared-source format change, such as a meeting app selecting 720p.
sealed class Vp8Preview : IDisposable
{
    readonly Vp8Codec codec = new();
    readonly VideoFrame output;
    readonly byte[] pixels;
    readonly int width;
    readonly int height;
    long keyTime;
    long previous;

    public Vp8Preview(SoftwareBitmap source)
    {
        width = source.PixelWidth;
        height = source.PixelHeight;
        double scale = Math.Min(1, Math.Min(1280.0 / width, 720.0 / height));
        int w = (int)(width * scale) & ~1, h = (int)(height * scale) & ~1;
        output = new VideoFrame(BitmapPixelFormat.Nv12, w, h);
        pixels = new byte[w * h * 3 / 2];
        codec.InitialiseEncoder((uint)w, (uint)h, 1800);
    }

    public bool Matches(SoftwareBitmap frame) => frame.PixelWidth == width && frame.PixelHeight == height;

    public async Task<(uint Duration, byte[] Data)> Encode(SoftwareBitmap frame, bool keyFrame, CancellationToken token)
    {
        using var input = VideoFrame.CreateWithSoftwareBitmap(frame);
        await input.CopyToAsync(output).AsTask(token);
        output.SoftwareBitmap.CopyToBuffer(pixels.AsBuffer());
        long now = Environment.TickCount64;
        var duration = previous == 0 ? 4500u : (uint)Math.Clamp((now - previous) * 90, 90, 90000);
        if (keyFrame || previous == 0 || now - keyTime >= 2000) keyTime = now;
        previous = now;
        var encoded = codec.Encode(pixels, VpxImgFmt.VPX_IMG_FMT_NV12, keyTime == now);
        return (duration, encoded);
    }

    public void Dispose()
    {
        output.Dispose();
        codec.Dispose();
    }
}
