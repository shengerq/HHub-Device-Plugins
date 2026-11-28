using System.Text;
using System.Text.Json;
using Hhub.Mouse;
using Hhub.PluginContracts;
using Hhub.PluginSdk;

Console.InputEncoding = new UTF8Encoding(false);
Console.OutputEncoding = new UTF8Encoding(false);
if (args is ["--status-worker"])
{
    Environment.ExitCode = StatusMonitor.RunWorker();
    return;
}
if (args is ["--worker"])
{
    var request = JsonSerializer.Deserialize<WorkerRequest>(Console.ReadLine() ?? "", MouseJson.Wire)
        ?? throw new InvalidDataException("mouse.request-empty");
    Console.WriteLine(JsonSerializer.Serialize(MouseWorker.Run(request), MouseJson.Wire));
    return;
}
if (args is not ["--hhub-plugin-v1"]) return;
string directory = Path.GetDirectoryName(typeof(Program).Assembly.Location)!;
var manifest = PluginApi.Read<PluginDefinition>(File.ReadAllText(Path.Combine(directory, "plugin.json")));
await PluginApplication.RunAsync(manifest, new LabMouseBackend(), Console.In, Console.Out);
