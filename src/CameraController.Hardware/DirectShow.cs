using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;

namespace CameraController.Hardware;

record Camera(string Name, string Path)
{
    public string Id => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.ToUpperInvariant())))[..12];
    public bool IsRally => Name.Contains("Rally", StringComparison.OrdinalIgnoreCase);
    public string Label => $"{Name} [{Id}]";
}

static class DirectShow
{
    static readonly Guid DeviceEnumerator = new("62BE5D10-60EB-11D0-BD3B-00A0C911CE86");
    static readonly Guid VideoInputs = new("860BB310-5D01-11D0-BD3B-00A0C911CE86");

    public static Camera? Select(IEnumerable<Camera> cameras, string? id)
    {
        var matches = cameras.Where(c => id == null ? c.IsRally : c.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    // Monikers and the bound filter stay on the calling thread for one operation.
    public static List<Camera> List()
    {
        var result = new List<Camera>();
        Visit((camera, _) => { result.Add(camera); return false; });
        return result;
    }

    public static string Run(Camera target, string command, int slot = 0) =>
        WithCamera(target, ptz => ptz.Execute(command, slot));

    public static T WithCamera<T>(Camera target, Func<Ptz, T> operation)
    {
        T result = default!;
        bool found = false;
        Visit((camera, moniker) =>
        {
            if (!camera.Path.Equals(target.Path, StringComparison.OrdinalIgnoreCase)) return false;
            var iid = new Guid("56A86895-0AD4-11CE-B03A-0020AF0BA770"); // IBaseFilter
            moniker.BindToObject(null!, null!, ref iid, out var filter);
            try { result = operation(new Ptz(filter)); found = true; }
            finally { Marshal.ReleaseComObject(filter); }
            return true;
        });
        return found ? result : throw new InvalidOperationException("Camera disconnected. Scan again.");
    }

    static void Visit(Func<Camera, IMoniker, bool> visitor)
    {
        var devices = (ICreateDevEnum)Activator.CreateInstance(Type.GetTypeFromCLSID(DeviceEnumerator, true)!)!;
        try
        {
            var category = VideoInputs;
            int hr = devices.CreateClassEnumerator(ref category, out var list, 0);
            Marshal.ThrowExceptionForHR(hr);
            if (hr != 0) return;
            try
            {
                var entry = new IMoniker[1];
                while ((hr = list.Next(1, entry, IntPtr.Zero)) == 0)
                {
                    var moniker = entry[0];
                    try
                    {
                        Camera? camera;
                        try { camera = Describe(moniker); }
                        catch (COMException) { continue; } // Some virtual filters expose no bag.
                        if (camera != null && visitor(camera, moniker)) return;
                    }
                    finally { Marshal.ReleaseComObject(moniker); }
                }
                Marshal.ThrowExceptionForHR(hr);
            }
            finally { Marshal.ReleaseComObject(list); }
        }
        finally { Marshal.ReleaseComObject(devices); }
    }

    static Camera? Describe(IMoniker moniker)
    {
        var iid = typeof(IPropertyBag).GUID;
        moniker.BindToStorage(null!, null!, ref iid, out var storage);
        try
        {
            var bag = (IPropertyBag)storage;
            if (bag.Read("FriendlyName", out var name, 0) < 0 || bag.Read("DevicePath", out var path, 0) < 0 ||
                path is not string p || string.IsNullOrWhiteSpace(p)) return null;
            return new Camera(name.ToString() ?? "Unknown", p);
        }
        finally { Marshal.ReleaseComObject(storage); }
    }
}

[ComImport, Guid("29840822-5B84-11D0-BD3B-00A0C911CE86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ICreateDevEnum
{
    [PreserveSig] int CreateClassEnumerator(ref Guid category, out IEnumMoniker list, int flags);
}

[ComImport, Guid("55272A00-42CB-11CE-8135-00AA004BB851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IPropertyBag
{
    [PreserveSig] int Read([MarshalAs(UnmanagedType.LPWStr)] string name,
        [MarshalAs(UnmanagedType.Struct)] out object value, nint errorLog);
}

[ComImport, Guid("C6E13370-30AC-11D0-A18C-00A0C9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAMCameraControl
{
    [PreserveSig] int GetRange(int property, out int min, out int max, out int step, out int defaultValue, out int flags);
    [PreserveSig] int Set(int property, int value, int flags);
    [PreserveSig] int Get(int property, out int value, out int flags);
}

[ComImport, Guid("720D4AC0-7533-11D0-A5D6-28DB04C10000"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IKsTopologyInfo
{
    // Slots before get_NumNodes in vidcap.h. Never invoked.
    void GetNumCategories();
    void GetCategory();
    void GetNumConnections();
    void GetConnectionInfo();
    void GetNodeName();
    [PreserveSig] int GetNumNodes(out uint count);
    [PreserveSig] int GetNodeType(uint index, out Guid type);
}

[StructLayout(LayoutKind.Sequential)]
struct KsNode
{
    public Guid Set;
    public uint Property, Flags, Node, Reserved;
}

[ComImport, Guid("28F54685-06FD-11D2-B27A-00A0C9223196"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IKsControl
{
    [PreserveSig] int KsProperty(ref KsNode property, uint size, nint data, uint length, out uint returned);
}
