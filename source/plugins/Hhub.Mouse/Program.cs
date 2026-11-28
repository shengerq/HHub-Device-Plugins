using System.Text;
using System.Text.Json;
using Hhub.PluginContracts;
using Hhub.PluginSdk;
using Hhub.V1Plugins;
namespace Hhub.Mouse;

public static class Program
{
    public static async Task Main(string[] args)
    {
        Console.InputEncoding = Encoding.UTF8; Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Contains("--status-worker")) { StatusMonitor.RunWorker(); return; }
        if (args.Contains("--worker"))
        {
            var request = JsonSerializer.Deserialize<WorkerRequest>(Console.ReadLine() ?? "", MouseJson.Wire) ?? throw new InvalidDataException("空工作请求");
            Console.WriteLine(JsonSerializer.Serialize(MouseWorker.Run(request), MouseJson.Wire)); return;
        }
        await S.RunAsync(args, Definition(), () => new MouseBackend());
    }
    internal static ValueDefinition Macro() => S.Object(("id",S.Text(64)),("name",S.Text(50)),("repeat",S.Integer(1,100)),("steps",S.Array(S.Object(("kind",S.Text(8)),("key",S.Text(32)),("delayMs",S.Integer(0,60000))),128)));
    public static PluginDefinition Definition()
    {
        var state = S.Object(("id",S.Text()),("connection",S.Text()),("physicalPid",S.Integer()),("modelPid",S.Integer()),("instanceIds",S.Array(S.Text())),
            ("stage",S.Integer(1,7)),("dpiX",S.Array(S.Integer(50,45000),7)),("dpiY",S.Array(S.Integer(50,45000),7)),("pollingRate",S.Number(nullable:true)),
            ("battery",S.Number(0,100,nullable:true)),("charging",new(){Type="boolean",AllowNull=true}),("capturedAtUtc",S.Text()),("batteryCapturedAtUtc",S.Text(nullable:true)),
            ("activeSlot",S.Integer(0,7) with { AllowNull = true }),("slots",S.Array(S.Object(("index",S.Integer(0,7)),("name",S.Text()),("label",S.Text())),8)),
            ("advanced",S.Map(S.Union(S.Number(),S.Bool()))),("advancedErrors",S.Map(S.Text())),("buttons",S.Map(S.Text())));
        var device = S.Object(("instanceId",S.Text()),("name",S.Text()),("category",S.Text(nullable:true)),("connection",S.Text()),("image",S.Text(nullable:true)),("number",S.Text()),
            ("battery",S.Number(nullable:true)),("overview",S.Array(S.Object(("label",S.Text()),("value",S.Text())))),("currentConfiguration",S.Text(nullable:true)),("configurations",S.Array(S.Text(),32)));
        var metrics = new List<MetricDefinition>();
        foreach(string key in new[]{"status","selectedDevice","activeConfiguration","color","artwork","connectionState","diagnosticPath","dpi","pollingRate","battery","statusReadError"}) metrics.Add(new(key,key,S.Text()));
        foreach(string key in new[]{"hasError","connected"}) metrics.Add(new(key,key,S.Bool()));
        metrics.AddRange([new("state","板载设置",state,MaxAgeSeconds:12),new("devices","设备",S.Array(device)),
            new("batteryStatus","设备电量",S.Object(("deviceId",S.Text()),("capturedAtUtc",S.Text()),
                ("battery",S.Number(0,100)),("charging",S.Bool())),MaxAgeSeconds:BatteryReadback.MaxAgeSeconds),
            new("groups","连接",S.Array(S.Object(("value",S.Text()),("label",S.Text()),("name",S.Text()),("connection",S.Text()),("pid",S.Text())))),
            new("configurations","已保存配置",S.Array(S.Text(),32)),new("macros","宏草稿",S.Array(Macro(),32)),
            new("diagnostics","诊断",S.Array(S.Object(("id",S.Text()),("title",S.Text()),("message",S.Text()),("helpText",S.Text()))))]);
        var dpi = S.Action("setDpi","设置 DPI",false,("dpi",S.Integer(50,45000)),("dpiY",S.Integer(0,45000)),("stage",S.Integer(0,7)));
        dpi = dpi with { Parameters = dpi.Parameters with { OptionalProperties=["dpiY","stage"] } };
        return new() { ShutdownTimeoutSeconds=4,Id="hhub.mouse",Name="鼠标",Version="1.0.4",Kind="device",EntryPoint="Hhub.Mouse.V1.dll",Permissions=["device.read","device.write","settings.write"],Metrics=metrics.ToArray(),
            Actions=[S.Action("refresh","刷新设备"),dpi,S.Action("setPollingRate","设置回报率",false,("hz",S.Integer(125,8000))),S.Action("setStage","选择 DPI 档位",false,("stage",S.Integer(1,7))),
                S.Action("restore","恢复原值备份",true),S.Action("renameDevice","设备名称",false,("name",S.Text(80))),S.Action("exportDiagnostics","导出诊断"),
                S.Action("setSetting","设置设备参数",false,("key",S.Text(64)),("value",S.Union(S.Bool(),S.Number()))),
                S.Action("setButton","设置按键",false,("button",S.Text(32)),("actionType",S.Text(32)),("code",S.Integer(0,65535)),("modifiers",S.Integer(0,255))),
                S.Action("setDpiTable","设置 DPI 档位表",false,("tableX",S.Array(S.Integer(50,45000),6)),("tableY",S.Array(S.Integer(50,45000),6)),("stage",S.Integer(1,6))),
                S.Action("saveConfiguration","保存配置",false,("name",S.Text(80))),S.Action("applyConfiguration","应用配置",false,("name",S.Text(80))),
                S.Action("setColor","显示颜色",false,("color",S.Text(16))),S.Action("saveMacro","保存宏草稿",false,("draft",Macro())),S.Action("openOfficialDriver","打开官方说明")]
        };
    }
}

internal sealed class MouseBackend : IPluginBackend, IPluginTelemetryBackend, IPluginActionBackend
{
    private readonly FileStream _lease;
    private readonly MouseService _service;
    private readonly Task _poll;
    private long _sequence;
    public MouseBackend()
    {
        S.ImportLegacy("Hhub.Mouse","preferences.json","names.json","backups");
        Directory.CreateDirectory(MouseJson.DataRoot);
        _lease = new(Path.Combine(MouseJson.DataRoot,"session.lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None);
        try { _service = new(); _service.ExecuteAsync(new("refresh",null)).GetAwaiter().GetResult(); _poll=_service.PollAsync(); }
        catch { _lease.Dispose(); throw; }
    }
    public bool BackgroundActivity => false;
    public Task<PluginTarget[]> DiscoverAsync()
    {
        var last = _service.Last;
        var targets = new List<PluginTarget> { new("mouse.inventory","鼠标设备清单","device","local",true,Scope:"inventory") };
        foreach(var group in last.Groups)
        {
            var aliases = (last.Endpoints??[]).Where(endpoint=>endpoint.PhysicalId.Equals(group.Id,StringComparison.OrdinalIgnoreCase))
                .SelectMany(endpoint=>endpoint.Ancestors.TakeWhile(id=>!id.Equals(group.Id,StringComparison.OrdinalIgnoreCase)))
                .Concat(new[]{group.Control.InstanceId,group.Feature.InstanceId}).Where(id=>!id.Equals(group.Id,StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(64).ToArray();
            targets.Add(new(group.Id,group.Label,"device",group.Connection,true,Aliases:aliases));
        }
        return Task.FromResult(targets.ToArray());
    }
    public Task<Dictionary<string,JsonElement>> ReadAsync(string targetId) => Task.FromResult(new Dictionary<string,JsonElement>());
    public Task WriteAsync(string targetId,string capabilityId,JsonElement value) => throw new InvalidOperationException("使用已声明的设备操作");
    public Task<TelemetrySnapshot> SampleAsync(string targetId)
    {
        var values = _service.SnapshotValues(); var now=DateTimeOffset.UtcNow;
        return Task.FromResult(new TelemetrySnapshot(targetId,++_sequence,Program.Definition().Metrics.ToDictionary(metric=>metric.Id,metric=>
        {
            object? value = values.GetValueOrDefault(metric.Id);
            var captured = value switch { MouseState state => state.CapturedAtUtc, StatusSample sample => sample.CapturedAtUtc, _ => now };
            return S.Sample(value,captured);
        })));
    }
    public async Task<PluginActionResult> InvokeAsync(string targetId,string actionId,JsonElement parameters)
    {
        string? target=targetId=="mouse.inventory"?null:targetId;
        if(target is null && actionId is not ("refresh" or "exportDiagnostics" or "saveMacro" or "openOfficialDriver")) throw new InvalidOperationException("请明确选择设备，未自动改用其他鼠标");
        string Text(string key)=>parameters.GetProperty(key).GetString()!;
        switch(actionId)
        {
            case "exportDiagnostics":_service.ExportDefault();return new();
            case "renameDevice":_service.Rename(target,Text("name"));return new();
            case "setColor":case "saveMacro":_service.LocalSetting(actionId,target,parameters);return new();
            case "saveConfiguration":_service.SaveConfiguration(target!,Text("name"));return new();
            case "applyConfiguration":var applied=await _service.ApplyConfigurationAsync(target!,Text("name"));if(!applied.Success)throw new IOException(applied.Message);return new();
            case "openOfficialDriver":System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("https://www.rapoo.cn/downloadcenter/?model=VT3s%20MAX"){UseShellExecute=true});return new();
        }
        int Number(string key)=>parameters.TryGetProperty(key,out var value)?value.GetInt32():0;
        var result=await _service.ExecuteAsync(new(actionId,target,Number("dpi"),Number("dpiY"),Number("stage"),Number("hz"),parameters));
        if(!result.Success)throw new IOException(result.Message);
        return new();
    }
    public async ValueTask DisposeAsync() { _service.Dispose(); await _poll.ConfigureAwait(false); _lease.Dispose(); }
}
