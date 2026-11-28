using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Hhub.Mouse;

internal static class WindowsMouseSettings
{
    private const uint GetSpeed = 0x0070;
    private const uint SetSpeed = 0x0071;
    private const uint GetWheelLines = 0x0068;
    private const uint SetWheelLines = 0x0069;
    private const uint SaveAndNotify = 0x0003;

    public static int? PointerSpeed => Read(GetSpeed);
    public static int? WheelLines => Read(GetWheelLines);

    public static void SetPointerSpeed(int value)
    {
        if (value is < 1 or > 20) throw new ArgumentOutOfRangeException(nameof(value));
        if (PointerSpeed != value && !Set(SetSpeed, 0, value, SaveAndNotify))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    public static void SetScrollLines(int value)
    {
        if (value is < -1 or > 100) throw new ArgumentOutOfRangeException(nameof(value));
        if (WheelLines != value && !Set(SetWheelLines, unchecked((uint)value), 0, SaveAndNotify))
            throw new Win32Exception(Marshal.GetLastWin32Error());
    }

    private static int? Read(uint action) => Get(action, 0, out int value, 0) ? value : null;

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Get(uint action, uint argument, out int value, uint flags);

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Set(uint action, uint argument, nint value, uint flags);
}
