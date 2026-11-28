using System.Text.Json;

namespace Hhub.Mouse;

public static class MouseJson
{
    public static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    public static readonly JsonSerializerOptions File = new(Wire) { WriteIndented = true };
    public static string DataRoot => Environment.GetEnvironmentVariable("HHUB_PLUGIN_DATA") ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hhub.Mouse");
}

public sealed record MouseGroup(string Id, int Pid, string Connection, HidEndpoint Control, HidEndpoint Feature, HidEndpoint? Status)
{
    public string Label => (Targets.DirectPids.Contains(Pid) ? "雷柏 VT3S MAX" : "雷柏候选接收器") + " · " + Connection + " · " + Pid.ToString("X4") + " · " + Id.Split('\\').Last();
}
public sealed record MouseState(string Id, string Connection, int PhysicalPid, int ModelPid, string[] InstanceIds,
    int Stage, int[] DpiX, int[] DpiY, int? PollingRate, int? Battery, bool? Charging, DateTimeOffset CapturedAtUtc)
{
    public int? ActiveSlot { get; init; }
    public MouseSlot[] Slots { get; init; } = [];
    public Dictionary<string, JsonElement> Advanced { get; init; } = [];
    public Dictionary<string, string> AdvancedErrors { get; init; } = [];
    public Dictionary<string, string> Buttons { get; init; } = [];
    public DateTimeOffset? BatteryCapturedAtUtc { get; init; }
}
public sealed record MouseSlot(int Index, string Name)
{
    public string Label => $"配置 {Index + 1} · {Name}";
}
public sealed record WorkerRequest(string Command, string? Target, int Dpi = 0, int DpiY = 0, int Stage = 0, int Hz = 0,
    JsonElement? Values = null, int? ExpectedSlot = null, bool ReadBattery = true, MouseState? ConfirmedState = null);
public sealed record WorkerReply(bool Success, string Message, MouseGroup[] Groups, MouseState? State, string[] Trace, string? BackupPath = null, HidEndpoint[]? Endpoints = null);
public sealed record MouseBackup(string DeviceId, int PhysicalPid, int ModelPid, int Stage, int[] DpiX, int[] DpiY,
    byte RateCode, Dictionary<byte, byte> Performance, DateTimeOffset SavedAtUtc);

public static class Targets
{
    public static readonly int[] DirectPids = [0x1421, 0x4621];
    public static readonly int[] ReceiverPids = [0x14ff, 0x1500, 0x1501];
    public static bool Candidate(int pid) => DirectPids.Contains(pid) || ReceiverPids.Contains(pid);
    public static MouseGroup[] Group(IEnumerable<HidEndpoint> endpoints) => endpoints
        .Where(e => e.Vid == 0x24ae && Candidate(e.Pid) && e.UsagePage == 0xff00)
        .GroupBy(e => e.PhysicalId, StringComparer.OrdinalIgnoreCase)
        .Select(group =>
        {
            var controls = group.Where(e => e.Usage == 14 && e.OutputLength == 33).ToArray();
            var features = group.Where(e => e.Usage == 15 && e.FeatureLength == 33).ToArray();
            if (controls.Length != 1 || features.Length != 1 || controls[0].Pid != features[0].Pid) return null;
            var statuses = group.Where(e => e.Usage == 2 && e.InputLength is >=9 and <=65).ToArray();
            int pid = controls[0].Pid;
            return new MouseGroup(group.Key, pid, pid == 0x4621 ? "有线" : "2.4", controls[0], features[0], statuses.Length == 1 ? statuses[0] : null);
        }).OfType<MouseGroup>().OrderBy(g => g.Id, StringComparer.OrdinalIgnoreCase).ToArray();

    public static MouseGroup Select(MouseGroup[] groups, string? target, string? physicalTarget = null)
    {
        if (string.IsNullOrWhiteSpace(target))
            return groups.Length == 1 ? groups[0] : throw new InvalidOperationException(groups.Length == 0
                ? "未找到 VT3S MAX 的完整控制端点。请连接鼠标后刷新，或导出诊断。" : "检测到多个连接，请先选择具体设备／连接方式。");
        var matches = groups.Where(g => g.Id.Equals(target, StringComparison.OrdinalIgnoreCase)
            || g.Id.Equals(physicalTarget, StringComparison.OrdinalIgnoreCase)
            || new[] { g.Control, g.Feature, g.Status }.OfType<HidEndpoint>().Any(e => e.InstanceId.Equals(target, StringComparison.OrdinalIgnoreCase))).ToArray();
        return matches.Length == 1 ? matches[0] : throw new InvalidOperationException("目标设备已断开或身份不明确，请重新选择设备；没有改用其他鼠标。");
    }
}
