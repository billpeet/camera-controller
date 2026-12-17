using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace CameraController.Hardware;

static class PreviewJpeg
{
    public static async Task<byte[]> Encode(SoftwareBitmap bitmap, CancellationToken token)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.JpegEncoderId, stream).AsTask(token);
        encoder.SetSoftwareBitmap(bitmap);
        if (bitmap.PixelWidth > 960)
        {
            encoder.BitmapTransform.ScaledWidth = 960;
            encoder.BitmapTransform.ScaledHeight = (uint)(960L * bitmap.PixelHeight / bitmap.PixelWidth);
        }
        await encoder.FlushAsync().AsTask(token);
        stream.Seek(0);
        using var data = new DataReader(stream.GetInputStreamAt(0));
        var bytes = new byte[checked((int)stream.Size)];
        await data.LoadAsync((uint)bytes.Length).AsTask(token);
        data.ReadBytes(bytes);
        return bytes;
    }
}
