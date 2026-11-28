// SPDX-License-Identifier: GPL-3.0-only
// Win32 HID transport adapted from the FerrisPulse HID/Rapoo implementation.
// Reworked for per-instance handles and worker-process lifetime isolation.
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Hhub.Mouse;

public static class HidNative
{
    private static Guid HidGuid = new("4d1e55b2-f16f-11cf-88cb-001111000030");
    [StructLayout(LayoutKind.Sequential)] private struct InterfaceData { public int Size; public Guid Class; public int Flags; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct DeviceInfo { public int Size; public Guid Class; public uint DevInst; public IntPtr Reserved; }
    [StructLayout(LayoutKind.Sequential)] private struct Attributes { public int Size; public ushort Vid, Pid, Version; }
    [StructLayout(LayoutKind.Sequential)] private struct Caps
    {
        public ushort Usage, Page, Input, Output, Feature;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)] public ushort[] Reserved;
        public ushort LinkNodes, InputButtons, InputValues, InputIndices, OutputButtons, OutputValues, OutputIndices, FeatureButtons, FeatureValues, FeatureIndices;
    }
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr SetupDiGetClassDevs(ref Guid guid, IntPtr enumerator, IntPtr hwnd, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)] private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr info, ref Guid guid, uint index, ref InterfaceData data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref InterfaceData data, IntPtr detail, uint size, out uint needed, ref DeviceInfo info);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref DeviceInfo info, StringBuilder id, uint size, out uint needed);
    [DllImport("setupapi.dll")] private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Locate_DevNodeW(out uint node, string id, uint flags);
    [DllImport("cfgmgr32.dll")] private static extern uint CM_Get_Parent(out uint parent, uint node, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] private static extern uint CM_Get_Device_IDW(uint node, StringBuilder id, uint length, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetAttributes(SafeFileHandle handle, ref Attributes attributes);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetPreparsedData(SafeFileHandle handle, out IntPtr data);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr data, out Caps caps);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetProductString(SafeFileHandle handle, byte[] buffer, int length);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetSerialNumberString(SafeFileHandle handle, byte[] buffer, int length);
    [DllImport("hid.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    internal static extern bool HidD_SetOutputReport(SafeFileHandle handle, byte[] data, int length);
    [DllImport("hid.dll", SetLastError = true)] internal static extern bool HidD_GetFeature(SafeFileHandle handle, byte[] data, int length);

    public static SafeFileHandle Open(string path, uint access, bool asynchronous = false)
    {
        var handle = CreateFile(path, access, 3, IntPtr.Zero, 3, asynchronous ? 0x40000000u : 0u, IntPtr.Zero);
        if (!handle.IsInvalid) return handle;
        int error = Marshal.GetLastWin32Error(); handle.Dispose();
        throw new IOException("无法打开 HID 端点（" + error + "）：" + new Win32Exception(error).Message);
    }
    private static string[] Ancestors(uint node)
    {
        var result = new List<string>();
        for (int i = 0; i < 20; i++)
        {
            var id = new StringBuilder(1024);
            if (CM_Get_Device_IDW(node, id, 1024, 0) != 0) break;
            result.Add(id.ToString());
            if (CM_Get_Parent(out node, node, 0) != 0) break;
        }
        return result.ToArray();
    }
    public static string? PhysicalId(string instance)
    {
        if (CM_Locate_DevNodeW(out uint node, instance, 0) != 0) return null;
        return Physical(Ancestors(node));
    }
    private static string? Physical(string[] ancestors) => ancestors.FirstOrDefault(id => id.StartsWith("USB\\VID_24AE&PID_", StringComparison.OrdinalIgnoreCase)
        && !id.Split('\\')[1].Contains("&MI_", StringComparison.OrdinalIgnoreCase));

    public static HidEndpoint[] Enumerate(List<string> trace, Func<int, bool>? includeStrings = null)
    {
        var result = new List<HidEndpoint>();
        IntPtr set = SetupDiGetClassDevs(ref HidGuid, IntPtr.Zero, IntPtr.Zero, 0x12);
        if (set == new IntPtr(-1)) throw new Win32Exception(Marshal.GetLastWin32Error());
        try
        {
            for (uint index = 0; ; index++)
            {
                var data = new InterfaceData { Size = Marshal.SizeOf<InterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref HidGuid, index, ref data))
                {
                    if (Marshal.GetLastWin32Error() != 259) trace.Add("SetupDiEnumDeviceInterfaces: " + Marshal.GetLastWin32Error());
                    break;
                }
                var info = new DeviceInfo { Size = Marshal.SizeOf<DeviceInfo>() };
                SetupDiGetDeviceInterfaceDetail(set, ref data, IntPtr.Zero, 0, out uint needed, ref info);
                if (needed is < 8 or > 65536) continue;
                IntPtr buffer = Marshal.AllocHGlobal((int)needed);
                try
                {
                    Marshal.WriteInt32(buffer, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetail(set, ref data, buffer, needed, out _, ref info)) continue;
                    string path = Marshal.PtrToStringUni(buffer + 4) ?? "";
                    if (!path.Contains("vid_24ae", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        using var handle = Open(path, 0);
                        var attr = new Attributes { Size = Marshal.SizeOf<Attributes>() };
                        if (!HidD_GetAttributes(handle, ref attr) || attr.Vid != 0x24ae) continue;
                        if (!HidD_GetPreparsedData(handle, out IntPtr preparsed)) continue;
                        Caps caps;
                        try { if (HidP_GetCaps(preparsed, out caps) < 0) continue; }
                        finally { HidD_FreePreparsedData(preparsed); }
                        var id = new StringBuilder(1024);
                        if (!SetupDiGetDeviceInstanceId(set, ref info, id, 1024, out _)) continue;
                        string[] ancestors = Ancestors(info.DevInst);
                        string? physical = Physical(ancestors);
                        // No VID/PID-only fallback: ambiguous topology remains diagnostic-only.
                        string ReadString(bool serial)
                        {
                            byte[] text = new byte[512];
                            bool ok = serial ? HidD_GetSerialNumberString(handle, text, text.Length) : HidD_GetProductString(handle, text, text.Length);
                            return ok ? Encoding.Unicode.GetString(text).TrimEnd('\0') : "";
                        }
                        bool readStrings = includeStrings?.Invoke(attr.Pid) ?? true;
                        result.Add(new(path, id.ToString(), physical ?? id.ToString(), ancestors, attr.Vid, attr.Pid, caps.Page, caps.Usage,
                            caps.Input, caps.Output, caps.Feature, readStrings ? ReadString(false) : "", readStrings ? ReadString(true) : "", attr.Version));
                    }
                    catch (Exception ex) { trace.Add("枚举 " + path + ": " + ex.Message); }
                }
                finally { Marshal.FreeHGlobal(buffer); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
        return result.ToArray();
    }
}

public sealed record HidEndpoint(string Path, string InstanceId, string PhysicalId, string[] Ancestors,
    int Vid, int Pid, int UsagePage, int Usage, int InputLength, int OutputLength, int FeatureLength,
    string Product, string Serial, int Version);
