using CameraController.Hardware;
using System.Runtime.InteropServices;
using Windows.Graphics.Imaging;

int passed = 0;
void Check(bool ok, string test)
{
    if (!ok) throw new Exception(test);
    Console.WriteLine("PASS " + test);
    passed++;
}

var a = new Camera("Logi Rally Camera", "USB#A");
var b = new Camera("Logitech Rally", "USB#B");
var other = new Camera("Integrated camera", "USB#C");
Check(DirectShow.Select([other], null) == null, "Never default to an unrelated camera");
Check(DirectShow.Select([other, a], null) == a, "Find single Rally");
Check(DirectShow.Select([a, b], null) == null, "Refuse ambiguous default");
Check(DirectShow.Select([a, b], b.Id.ToLowerInvariant()) == b, "Explicit ID");
Check(DirectShow.Select([a], b.Id) == null, "No fallback on disconnect");
Check(Marshal.SizeOf<KsNode>() == 32, "KSP_NODE wire layout");
Check(Ptz.ZoomTarget(100, 100, 400, 5, -1) == 100, "Zoom lower limit");
Check(Ptz.ZoomTarget(395, 100, 400, 5, 1) == 400, "Zoom upper limit");
Check(Ptz.ZoomTarget(200, 100, 400, 5, 1) == 215, "Zoom aligned to step");
Check(Ptz.PresetCode("save", 1) == 4 && Ptz.PresetCode("save", 8) == 11, "Save selectors");
Check(Ptz.PresetCode("recall", 1) == 12 && Ptz.PresetCode("recall", 8) == 19, "Recall selectors");
foreach (int slot in new[] { 0, 9 })
{
    try { Ptz.PresetCode("save", slot); throw new Exception("Accepted invalid slot"); }
    catch (ArgumentOutOfRangeException) { Check(true, "Reject slot " + slot); }
}

using var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, 1920, 1080, BitmapAlphaMode.Ignore);
var data = await PreviewJpeg.Encode(bitmap, CancellationToken.None);
Check(data.Length > 1000 && data[0] == 0xff && data[1] == 0xd8, "Synthetic WinRT frame to JPEG");
Console.WriteLine($"{passed} checks passed");
