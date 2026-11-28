using System.Diagnostics;
namespace Hhub.Mouse;

internal static class MouseProcess
{
    // Both the standalone development executable and the shared host can run
    // native HID workers. Always select this plugin assembly when using the host.
    public static void SelectEntry(ProcessStartInfo info)
    {
        string assembly = typeof(MouseService).Assembly.Location;
        if (!string.Equals(Path.GetFileNameWithoutExtension(info.FileName), Path.GetFileNameWithoutExtension(assembly), StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(assembly);
    }
}
