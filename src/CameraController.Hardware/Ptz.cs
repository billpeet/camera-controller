using System.Runtime.InteropServices;

namespace CameraController.Hardware;

record ZoomRange(int Min, int Max, int Step, int Default)
{
    public bool Supports(int value) => value >= Min && value <= Max && Step > 0 && ((long)value - Min) % Step == 0;
}
record Reading(int? Pan, int? Tilt, int Zoom, ZoomRange Range, bool Presets);

sealed class Ptz(object filter)
{
    // KSPROPERTY_CAMERACONTROL values from ksmedia.h.
    const int Zoom = 3, PanRelative = 10, TiltRelative = 11;
    static readonly Guid DeviceSpecific = new("941C7AC0-C559-11D0-8A2B-00A0C9255AC1");
    static readonly Guid Peripheral = new("FFE52D21-8030-4E2C-82D9-F587D00540BD");
    static readonly Guid VideoPipe = new("49E40215-F434-47FE-B158-0E885023E51B");
    static readonly uint NodeSize = (uint)Marshal.SizeOf<KsNode>();
    IAMCameraControl Control => (IAMCameraControl)filter;

    ZoomRange Range()
    {
        Check(Control.GetRange(Zoom, out var min, out var max, out var step, out var def, out _), "Zoom range");
        return new(min, max, step, def);
    }

    public Reading Measure()
    {
        int? Axis(int property) => Control.Get(property, out int value, out _) >= 0 ? value : null;
        Check(Control.Get(Zoom, out int zoom, out _), "Read zoom");
        bool presets;
        try { Query(Peripheral, 2, out _); presets = true; }
        catch (Exception e) when (e is COMException or NotSupportedException or InvalidCastException) { presets = false; }
        return new(Axis(0), Axis(1), zoom, Range(), presets);
    }

    public void SetZoom(int value)
    {
        if (!Range().Supports(value)) throw new ArgumentOutOfRangeException(nameof(value));
        Check(Control.Set(Zoom, value, 2), "Set zoom");
    }

    // Keep the same COM filter on one thread through both start and stop.
    public void Move(int pan, int tilt, Action wait)
    {
        try
        {
            if (pan != 0) Check(Control.Set(PanRelative, pan, 0), "Start pan");
            if (tilt != 0) Check(Control.Set(TiltRelative, tilt, 0), "Start tilt");
            wait();
        }
        finally { Stop(); }
    }

    public string Execute(string command, int slot) => command switch
    {
        "probe" => Probe(),
        "left" => Pulse(PanRelative, -1),
        "right" => Pulse(PanRelative, 1),
        "up" => Pulse(TiltRelative, 1),
        "down" => Pulse(TiltRelative, -1),
        "stop" => Stop(),
        "in" => ChangeZoom(1),
        "out" => ChangeZoom(-1),
        "home" => Write(Peripheral, 2, 3),
        "save" or "recall" => Write(Peripheral, 2, PresetCode(command, slot)),
        _ => throw new ArgumentException("Unknown command")
    };

    internal static int PresetCode(string action, int slot) => slot is >= 1 and <= 8
        ? action switch { "save" => 3 + slot, "recall" => 11 + slot, _ => throw new ArgumentException() }
        : throw new ArgumentOutOfRangeException(nameof(slot));

    static string Try(Func<string> read)
    {
        try { return read(); }
        catch (Exception e) { return $"unavailable (0x{e.HResult:X8})"; }
    }

    string Read(int property)
    {
        Check(Control.Get(property, out var current, out _), "Get");
        return current.ToString();
    }

    string Probe()
    {
        string range = Try(() =>
        {
            Check(Control.GetRange(Zoom, out int min, out int max, out int step, out int def, out _), "Zoom range");
            return $"{min}–{max}, step {step}, default {def}";
        });
        return $"Zoom {Try(() => Read(Zoom))} • range {range}\n" +
               $"Absolute pan {Try(() => Read(0))} • tilt {Try(() => Read(1))}\n" +
               $"Relative pan read {Try(() => Read(PanRelative))} • tilt read {Try(() => Read(TiltRelative))}\n" +
               $"Logitech presets {Try(() => Describe(Peripheral, 2))} • video pipe {Try(() => Describe(VideoPipe, 6))}";
    }

    string Pulse(int property, int direction)
    {
        var motor = Control;
        try
        {
            Check(motor.Set(property, direction, 0), "Start motion");
            Thread.Sleep(100);
        }
        finally
        {
            int hr = motor.Set(property, 0, 0);
            if (hr < 0) Check(motor.Set(property, 0, 0), "STOP FAILED");
        }
        return "100 ms pulse and stop accepted";
    }

    string Stop()
    {
        int pan = Control.Set(PanRelative, 0, 0);
        int tilt = Control.Set(TiltRelative, 0, 0);
        if (pan < 0) pan = Control.Set(PanRelative, 0, 0);
        if (tilt < 0) tilt = Control.Set(TiltRelative, 0, 0);
        Check(pan, "Pan stop");
        Check(tilt, "Tilt stop");
        return "Both stops accepted";
    }

    internal static int ZoomTarget(int value, int min, int max, int step, int direction)
    {
        if (min > max || step <= 0 || value < min || value > max)
            throw new InvalidOperationException("Invalid zoom range or current position");
        long steps = ((long)max - min) / step;
        long index = ((long)value - min) / step;
        return checked((int)(min + Math.Clamp(index + direction * Math.Max(1, steps / 20), 0, steps) * step));
    }

    string ChangeZoom(int direction)
    {
        Check(Control.GetRange(Zoom, out var min, out var max, out var step, out _, out _), "Zoom range");
        Check(Control.Get(Zoom, out var current, out _), "Read zoom");
        int target = ZoomTarget(current, min, max, step, direction);
        if (current == target) return $"Zoom at limit ({current})";
        Check(Control.Set(Zoom, target, 2), "Set manual zoom");
        return $"Zoom {current} → {target}, readback {Try(() => Read(Zoom))}";
    }

    uint Find(Guid set)
    {
        var topology = (IKsTopologyInfo)filter;
        var ks = (IKsControl)filter;
        Check(topology.GetNumNodes(out var count), "Node count");
        for (uint index = 0; index < count; index++)
        {
            if (topology.GetNodeType(index, out var type) < 0 || type != DeviceSpecific) continue;
            var query = new KsNode { Set = set, Node = index, Flags = 0x10000100 }; // TOPOLOGY | SETSUPPORT
            if (ks.KsProperty(ref query, NodeSize, 0, 0, out _) == 0) return index;
        }
        throw new NotSupportedException("Logitech extension unit not found");
    }

    // A zero-length KS GET returns the driver-defined control size. The Rally
    // reports one byte for preset commands and two for its video-pipe zoom.
    KsNode Query(Guid set, uint selector, out uint length)
    {
        var query = new KsNode { Set = set, Node = Find(set), Property = selector, Flags = 0x10000001 };
        int hr = ((IKsControl)filter).KsProperty(ref query, NodeSize, 0, 0, out length);
        if (hr != unchecked((int)0x800700EA)) Check(hr, "Read extension size"); // ERROR_MORE_DATA
        if (length is not (1 or 2 or 4)) throw new NotSupportedException($"Unsupported extension size {length}");
        return query;
    }

    string Describe(Guid set, uint selector)
    {
        var query = Query(set, selector, out var length);
        return $"node {query.Node} ({length} B)";
    }

    string Write(Guid set, uint selector, int value)
    {
        var request = Query(set, selector, out var length);
        request.Flags = 0x10000002;
        var data = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(data, value);
            Check(((IKsControl)filter).KsProperty(ref request, NodeSize, data, length, out _), $"Node {request.Node} write ({length} B)");
            return $"Command accepted by node {request.Node} ({length} B)";
        }
        finally { Marshal.FreeHGlobal(data); }
    }

    static void Check(int hr, string operation)
    {
        if (hr < 0) throw new COMException($"{operation} failed", hr);
    }
}
