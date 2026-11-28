using System.Text.Json;
namespace Hhub.Mouse;

public sealed record MacroStep(string Kind,string Key,int DelayMs);
public sealed record MacroDraft(string Id,string Name,int Repeat,MacroStep[] Steps);
public sealed record MouseConfiguration(string Name, string DeviceId, int ModelPid, int Stage,
    int[] DpiX, int[] DpiY, int? PollingRate)
{
    public bool Matches(MouseState state) => DeviceId == state.Id && ModelPid == state.ModelPid
        && Stage == state.Stage && DpiX.SequenceEqual(state.DpiX) && DpiY.SequenceEqual(state.DpiY)
        && (PollingRate is null || PollingRate == state.PollingRate);

    public void Validate()
    {
        if (DpiX.Length is < 1 or > 6 || DpiX.Length != DpiY.Length || Stage < 1 || Stage > DpiX.Length)
            throw new ArgumentException("配置中的 DPI 档位表无效");
        foreach (int dpi in DpiX.Concat(DpiY)) RapooProtocol.ValidateDpi(dpi);
        if (PollingRate is { } rate) _ = RapooProtocol.EncodeRate(rate);
    }
}

public sealed record MousePreferences
{
    public Dictionary<string,string> Colors{get;init;}=[];
    public MacroDraft[] Macros{get;init;}=[];
    public MouseConfiguration[] Configurations { get; init; } = [];
    public Dictionary<string, string> SelectedConfigurations { get; init; } = [];
    public static readonly string[] ColorNames=["black","white","yellow","pink"];
    public static MousePreferences Load()
    {
        try{return JsonSerializer.Deserialize<MousePreferences>(File.ReadAllText(Path.Combine(MouseJson.DataRoot,"preferences.json")),MouseJson.Wire)??new();}
        catch(Exception ex)when(ex is IOException or JsonException){return new();}
    }
    public void Save()
    {
        string file=Path.Combine(MouseJson.DataRoot,"preferences.json");
        File.WriteAllText(file+".tmp",JsonSerializer.Serialize(this,MouseJson.File));File.Move(file+".tmp",file,true);
    }
    public MousePreferences WithMacro(JsonElement values)
    {
        var draft=values.GetProperty("draft").Deserialize<MacroDraft>(MouseJson.Wire)??throw new ArgumentException("宏草稿为空");
        if(string.IsNullOrWhiteSpace(draft.Name)||draft.Name.Length>50||draft.Id.Length>64||draft.Repeat is <1 or >100||draft.Steps.Length is <1 or >128)
            throw new ArgumentException("宏需有名称、1–128 个步骤和 1–100 次循环");
        foreach(var step in draft.Steps)
            if(step.Kind is not("down" or "up" or "wait")||step.DelayMs is <0 or >60000||step.Key.Length>32)throw new ArgumentException("宏步骤无效");
        if(Macros.Length>=32&&!Macros.Any(m=>m.Id==draft.Id))throw new ArgumentException("最多保存 32 个宏草稿");
        return this with{Macros=Macros.Where(m=>m.Id!=draft.Id).Append(draft).ToArray()};
    }
}
