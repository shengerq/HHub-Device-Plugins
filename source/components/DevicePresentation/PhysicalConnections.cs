using System.Text.Json;

namespace Hhub.DevicePresentation;

internal static class PhysicalConnections
{
    internal static void Publish(string dataDirectory, IReadOnlyDictionary<string, string[]> connections)
    {
        string path = Path.Combine(dataDirectory, "device-connections.json");
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string contents = JsonSerializer.Serialize(connections);
            if (File.Exists(path) && File.ReadAllText(path) == contents) return;
            Directory.CreateDirectory(dataDirectory);
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { System.Diagnostics.Trace.WriteLine(error); }
        finally
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Trace.WriteLine(error); }
        }
    }
}
