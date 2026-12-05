using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json.Serialization;

namespace VisionCell.Cam2Inspection;

public sealed record CameraControlValue(
    [property: JsonPropertyName("value")] int Value,
    [property: JsonPropertyName("mode")] int Mode);

public sealed record CameraControlSetting(string Name, string Label, int Value, int Mode,
    int Minimum, int Maximum, int Step, int Modes)
{
    public bool Accepts(CameraControlValue setting) => setting.Mode is 1 or 2 && (Modes & setting.Mode) != 0 &&
        (setting.Mode == 1 || setting.Value >= Minimum && setting.Value <= Maximum &&
            (Step <= 0 || ((long)setting.Value - Minimum) % Step == 0));
}

[SupportedOSPlatform("windows")]
public static partial class DirectShowCameras
{
    private static readonly Guid DeviceEnumerator = new("62be5d10-60eb-11d0-bd3b-00a0c911ce86");
    private static readonly Guid VideoInputCategory = new("860bb310-5d01-11d0-bd3b-00a0c911ce86");
    private static readonly Guid FilterInterface = new("56a86895-0ad4-11ce-b03a-0020af0ba770");
    private static readonly Guid ProductNameKey = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2");
    private static readonly Guid RemovableKey = new("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c");

    private static readonly Dictionary<string, (bool Camera, int Property, string Label)> ControlIds = new(StringComparer.Ordinal)
    {
        ["focus"] = (true, 6, "초점"), ["exposure"] = (true, 4, "노출"),
        ["gain"] = (false, 9, "게인"), ["brightness"] = (false, 0, "밝기"),
        ["white_balance"] = (false, 7, "화이트밸런스"),
        ["contrast"] = (false, 1, "대비"), ["hue"] = (false, 2, "색조"),
        ["saturation"] = (false, 3, "채도"), ["sharpness"] = (false, 4, "선명도"),
        ["gamma"] = (false, 5, "감마"), ["color_enable"] = (false, 6, "컬러"),
        ["backlight_compensation"] = (false, 8, "역광 보정"), ["iris"] = (true, 5, "조리개")
    };
    private static readonly HashSet<string> UpperControlIds = ["focus", "exposure", "gain", "brightness", "white_balance"];


    public static IReadOnlyList<CameraDevice> List()
    {
        var devices = new List<CameraDevice>();
        Visit((index, moniker, id) =>
        {
            var (busName, external) = ReadUsbProperties(id);
            devices.Add(new CameraDevice(index, id, ReadFriendlyName(moniker) ?? $"카메라 {index}", busName, external));
            return false;
        });
        return devices;
    }

    public static void Restore(CameraDevice selected, IReadOnlyDictionary<string, CameraControlValue> values) =>
        Restore(selected, values, required: null);

    /// <summary>
    /// 저장된 영상 설정을 적용합니다. required가 null이면 모든 항목이 반드시 적용되어야 하고,
    /// 값이 있으면 그 항목만 실패 시 예외를 내고 나머지는 건너뛴 뒤 이름을 돌려줍니다.
    /// </summary>
    public static IReadOnlyList<string> Restore(CameraDevice selected, IReadOnlyDictionary<string, CameraControlValue> values,
        IReadOnlySet<string>? required)
    {
        var skipped = new List<string>();
        if (values.Count == 0)
            return skipped;
        if (values.Keys.FirstOrDefault(name => !ControlIds.ContainsKey(name)) is { } unknown)
        {
            if (required is null || required.Contains(unknown))
                throw new IOException($"지원하지 않는 카메라 설정: {unknown}");
        }
        bool Fail(string name, string message)
        {
            if (required is null || required.Contains(name))
                throw new IOException(message);
            skipped.Add(name);
            return false;
        }
        WithDriver(selected, (camera, video) =>
        {
                var pending = new List<(string Name, int Property, Driver Driver, CameraControlValue Setting)>();
                foreach (var (name, control) in ControlIds)
                {
                    if (!values.TryGetValue(name, out var setting))
                        continue;
                    Driver? driver = control.Camera ? camera : video;
                    if (driver is null || driver.Range(control.Property, out int minimum, out int maximum,
                            out int step, out int defaultValue, out int modes) < 0 ||
                        setting.Mode is not (1 or 2) || (modes & setting.Mode) == 0 ||
                        setting.Mode == 2 && !Accepts(setting.Value, minimum, maximum, step))
                    {
                        Fail(name, $"카메라 설정의 지원 범위 또는 모드를 확인하세요: {name}");
                        continue;
                    }
                    if (driver.Read(control.Property, out int currentValue, out int currentMode) < 0)
                    {
                        Fail(name, $"카메라의 현재 설정을 읽을 수 없습니다: {name}");
                        continue;
                    }
                    if (currentMode != setting.Mode)
                    {
                        int modeValue = setting.Mode == 2 && Accepts(currentValue, minimum, maximum, step) ? currentValue : defaultValue;
                        if (driver.Write(control.Property, modeValue, setting.Mode) < 0)
                        {
                            Fail(name, $"카메라 설정 모드를 적용하지 못했습니다: {name}");
                            continue;
                        }
                    }
                    pending.Add((name, control.Property, driver, setting));
                }
                foreach (var (name, property, driver, setting) in pending.ToArray())
                {
                    if (setting.Mode == 2 && (driver.Read(property, out int actual, out int mode) < 0 || mode != 2 ||
                            actual != setting.Value && driver.Write(property, setting.Value, setting.Mode) < 0))
                    {
                        Fail(name, $"카메라 수동 설정값을 적용하지 못했습니다: {name}");
                        pending.RemoveAll(item => item.Name == name);
                    }
                }
                Thread.Sleep(200);
                foreach (var (name, property, driver, setting) in pending)
                {
                    if (driver.Read(property, out int actual, out int mode) < 0 ||
                        mode != setting.Mode || setting.Mode == 2 && actual != setting.Value)
                        Fail(name, $"카메라 설정값을 적용한 뒤 확인하지 못했습니다: {name}");
                }
        });
        if (required is not null)
            skipped.AddRange(values.Keys.Where(name => !ControlIds.ContainsKey(name)));
        return skipped.Distinct(StringComparer.Ordinal).ToArray();
    }

    public static IReadOnlyDictionary<string, CameraControlValue> Snapshot(CameraDevice selected) =>
        ReadSettings(selected, upperOnly: true).ToDictionary(item => item.Name, item => new CameraControlValue(item.Value, item.Mode));

    public static IReadOnlyList<CameraControlSetting> ReadSettings(CameraDevice selected, bool upperOnly = false)
    {
        var values = new List<CameraControlSetting>();
        WithDriver(selected, (camera, video) =>
        {
            foreach (var (name, control) in ControlIds)
            {
                if (upperOnly && !UpperControlIds.Contains(name))
                    continue;
                var driver = control.Camera ? camera : video;
                if (driver is null || driver.Range(control.Property, out int min, out int max, out int step, out _, out int modes) < 0 ||
                    driver.Read(control.Property, out int value, out int mode) < 0 ||
                    mode is not (1 or 2) || (modes & mode) == 0 || mode == 2 && !Accepts(value, min, max, step))
                    continue;
                values.Add(new CameraControlSetting(name, control.Label, value, mode, min, max, step, modes));
            }
        });
        return values;
    }

    private static void WithDriver(CameraDevice selected, Action<Driver?, Driver?> use)
    {
        bool found = Visit((index, moniker, id) =>
        {
            if (index != selected.Index)
                return false;
            if (!string.Equals(id, selected.Id, StringComparison.OrdinalIgnoreCase))
                throw new IOException("카메라 순서가 바뀌었습니다. 장치를 다시 검색하세요.");
            Guid iid = FilterInterface;
            moniker.BindToObject(null!, null!, ref iid, out object filter);
            try
            {
                var camera = filter is ICameraControl controls ? new Driver(controls.GetRange, controls.Set, controls.Get) : null;
                var video = filter is IVideoProcAmp amp ? new Driver(amp.GetRange, amp.Set, amp.Get) : null;
                use(camera, video);
            }
            finally { Marshal.ReleaseComObject(filter); }
            return true;
        });
        if (!found)
            throw new IOException($"DirectShow 카메라 번호 {selected.Index}를 찾을 수 없습니다.");
    }

    private static bool Accepts(int value, int minimum, int maximum, int step) =>
        value >= minimum && value <= maximum && (step <= 0 || ((long)value - minimum) % step == 0);

    private static bool Visit(Func<int, IMoniker, string, bool> visitor)
    {
        var type = Type.GetTypeFromCLSID(DeviceEnumerator, throwOnError: true)!;
        var provider = (ICreateDeviceEnumerator)Activator.CreateInstance(type)!;
        IEnumMoniker? enumerator = null;
        IBindCtx? context = null;
        try
        {
            Guid category = VideoInputCategory;
            int result = provider.CreateClassEnumerator(ref category, out enumerator, 0);
            Marshal.ThrowExceptionForHR(result);
            if (result != 0 || enumerator is null)
                return false;
            Marshal.ThrowExceptionForHR(CreateBindCtx(0, out context));
            var item = new IMoniker[1];
            for (int index = 0; index < 10; index++)
            {
                result = enumerator.Next(1, item, IntPtr.Zero);
                Marshal.ThrowExceptionForHR(result);
                if (result != 0)
                    break;
                var moniker = item[0];
                try
                {
                    moniker.GetDisplayName(context, null, out string id);
                    if (string.IsNullOrEmpty(id))
                        throw new IOException("DirectShow 카메라 식별자를 읽을 수 없습니다.");
                    if (visitor(index, moniker, id))
                        return true;
                }
                finally
                {
                    Marshal.ReleaseComObject(moniker);
                }
            }
            return false;
        }
        finally
        {
            if (context is not null)
                Marshal.ReleaseComObject(context);
            if (enumerator is not null)
                Marshal.ReleaseComObject(enumerator);
            Marshal.ReleaseComObject(provider);
        }
    }

    private static string? ReadFriendlyName(IMoniker moniker)
    {
        object? storage = null;
        try
        {
            Guid iid = typeof(IPropertyBag).GUID;
            moniker.BindToStorage(null!, null!, ref iid, out storage);
            return ((IPropertyBag)storage).Read("FriendlyName", out object value, IntPtr.Zero) >= 0 ? value as string : null;
        }
        catch (COMException)
        {
            return null;
        }
        finally
        {
            if (storage is not null)
                Marshal.ReleaseComObject(storage);
        }
    }

    [GeneratedRegex(@"(usb#[^#]+#[^#]+)#\{", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PnpPattern();

    private static (string? BusName, bool? External) ReadUsbProperties(string id)
    {
        var match = PnpPattern().Match(id);
        if (!match.Success)
            return (null, null);
        string instance = match.Groups[1].Value.Replace('#', '\\');
        if (CM_Locate_DevNode(out uint node, instance, 0) != 0)
            return (null, null);
        uint[] nodes = instance.Split('\\')[1].Contains("&mi_", StringComparison.OrdinalIgnoreCase) &&
            CM_Get_Parent(out uint parent, node, 0) == 0 ? [parent, node] : [node];
        string? name = null;
        bool? external = null;
        foreach (uint current in nodes)
        {
            if (name is null && ReadProperty(current, ProductNameKey, 0x12) is { Length: > 0 } product)
                name = Encoding.Unicode.GetString(product).TrimEnd('\0');
            if (external is null && ReadProperty(current, RemovableKey, 0x11) is { Length: > 0 } local)
                external = local[0] == 0;
        }
        return (name, external);
    }

    private static byte[]? ReadProperty(uint node, Guid format, uint expectedType)
    {
        var key = new PropertyKey { Format = format, Id = 4 };
        var buffer = new byte[2048];
        uint length = (uint)buffer.Length;
        return CM_Get_DevNode_Property(node, ref key, out uint type, buffer, ref length, 0) == 0 &&
            type == expectedType && length <= buffer.Length ? buffer[..(int)length] : null;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid Format;
        public uint Id;
    }

    [DllImport("ole32.dll")]
    private static extern int CreateBindCtx(uint reserved, out IBindCtx context);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Locate_DevNodeW", CharSet = CharSet.Unicode)]
    private static extern uint CM_Locate_DevNode(out uint node, string instance, uint flags);
    [DllImport("cfgmgr32.dll")]
    private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", EntryPoint = "CM_Get_DevNode_PropertyW")]
    private static extern uint CM_Get_DevNode_Property(uint node, ref PropertyKey key, out uint type,
        [Out] byte[] buffer, ref uint length, uint flags);

    [ComImport, Guid("29840822-5b84-11d0-bd3b-00a0c911ce86"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICreateDeviceEnumerator
    {
        [PreserveSig]
        int CreateClassEnumerator(ref Guid category, out IEnumMoniker? enumerator, uint flags);
    }

    [ComImport, Guid("55272a00-42cb-11ce-8135-00aa004bb851"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyBag
    {
        [PreserveSig]
        int Read([MarshalAs(UnmanagedType.LPWStr)] string property, [MarshalAs(UnmanagedType.Struct)] out object value, IntPtr errorLog);
    }

    private delegate int GetRange(int property, out int min, out int max, out int step, out int defaultValue, out int modes);
    private delegate int SetValue(int property, int value, int mode);
    private delegate int GetValue(int property, out int value, out int mode);
    private sealed record Driver(GetRange Range, SetValue Write, GetValue Read);

    [ComImport, Guid("c6e13370-30ac-11d0-a18c-00a0c9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICameraControl
    {
        [PreserveSig] int GetRange(int property, out int min, out int max, out int step, out int defaultValue, out int modes);
        [PreserveSig] int Set(int property, int value, int mode);
        [PreserveSig] int Get(int property, out int value, out int mode);
    }

    [ComImport, Guid("c6e13360-30ac-11d0-a18c-00a0c9118956"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVideoProcAmp
    {
        [PreserveSig] int GetRange(int property, out int min, out int max, out int step, out int defaultValue, out int modes);
        [PreserveSig] int Set(int property, int value, int mode);
        [PreserveSig] int Get(int property, out int value, out int mode);
    }
}
