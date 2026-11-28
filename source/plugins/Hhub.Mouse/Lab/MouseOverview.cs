using System.Text.Json;

namespace Hhub.Mouse;

internal static class MouseOverview
{
    internal sealed record Row(string Label, string Value, bool Compact);

    private static readonly string[] PerformanceModes =
        ["办公模式", "均衡模式", "火力模式", "超核模式", "竞技超核模式", "狂暴竞技模式"];

    public static Row[] Build(MouseState? state, int? speed, int? wheel)
    {
        if (state is null) return [];
        var rows = new List<Row>();
        JsonElement Setting(string key) => state.Advanced.GetValueOrDefault(key);
        int? Integer(string key) => Setting(key) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out int number)
            ? number : null;
        string? Number(string key, string unit) => Setting(key) is { ValueKind: JsonValueKind.Number } value
            ? value.GetDouble().ToString("0.##") + unit : null;
        string? Switch(string key) => Setting(key).ValueKind switch
        {
            JsonValueKind.True => "开启",
            JsonValueKind.False => "关闭",
            _ => null
        };
        void Add(string label, string? value, bool compact = false)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new(label, value, compact));
        }

        Add("回报率", state.PollingRate is { } rate ? $"{rate} Hz" : null, compact: true);
        int? mode = Integer("performanceMode");
        Add("性能模式", mode is >= 0 and < 6 ? PerformanceModes[mode.Value] : null, compact: true);
        Add("通信协议", Integer("commProtocol") switch { 0 => "高效协议 Turbo", 2 => "初始协议", _ => null }, compact: true);
        Add("按键扫描率", Number("keyScanningRate", " Hz"), compact: true);
        Add("无线射频策略", Integer("wirelessStrategy") switch { 0 => "智能调节", 1 => "满格射频", _ => null }, compact: true);
        int index = state.Stage - 1;
        if (index >= 0 && index < state.DpiX.Length && index < state.DpiY.Length)
        {
            int x = state.DpiX[index], y = state.DpiY[index];
            Add("当前 DPI", x == y ? $"{x} DPI" : $"X {x} / Y {y}", compact: true);
            Add("DPI 档位", $"{state.Stage} / {state.DpiX.Length}");
        }
        Add("板载配置", state.Slots.FirstOrDefault(slot => slot.Index == state.ActiveSlot)?.Name);
        Add("移动同步", Switch("motionSync"));
        Add("直线修正", Switch("linearCorrection"));
        Add("波浪修正", Switch("waveCorrection"));
        Add("光学引擎静默高度", Number("opticalHeight", " mm"), compact: true);
        Add("按下去抖延迟", Number("debounceDown", " ms"), compact: true);
        Add("抬起去抖延迟", Number("debounceUp", " ms"), compact: true);
        Add("玻璃追踪技术", Switch("glassMode"), compact: true);
        Add("传感器角度", Number("sensorAngle", "°"), compact: true);
        Add("Windows 指针速度", speed?.ToString());
        Add("Windows 滚轮速度", wheel is -1 ? "滚动整页" : wheel is int lines ? $"滚动 {lines} 行" : null);
        Add("进入休眠等待时间", Integer("sleepMinutes") switch { 0 => "关闭", int minutes => $"{minutes} 分钟", _ => null }, compact: true);
        Add("低电量指示灯", Switch("lowBatteryLed"));
        return rows.ToArray();
    }
}
