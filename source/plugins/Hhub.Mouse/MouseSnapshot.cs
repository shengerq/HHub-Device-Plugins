using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Hhub.Mouse;

public static class MouseSnapshot
{
    public static Dictionary<string, object?> Values(WorkerReply last, string? selected, IReadOnlyDictionary<string, string> names, string? diagnosticPath = null,MousePreferences? preferences=null,StatusSample? sample=null)
    {
        var now = DateTimeOffset.UtcNow;
        var state = last.State;
        StatusSample? fromState = state?.BatteryCapturedAtUtc is { } captured
            ? new(state.Id,captured,state.Battery,state.Charging == true) : null;
        StatusSample? battery = BatteryReadback.IsFresh(sample,selected,now) ? sample : null;
        if (BatteryReadback.IsFresh(fromState,selected,now) &&
            (battery is null || fromState!.CapturedAtUtc > battery.CapturedAtUtc)) battery = fromState;
        if (state is not null && now - state.CapturedAtUtc > TimeSpan.FromSeconds(12)) state = null;
        if (state is not null)
            state = state with { Battery=battery?.Battery, Charging=battery?.Charging, BatteryCapturedAtUtc=battery?.CapturedAtUtc };
        string Name(MouseGroup group) => names.GetValueOrDefault(group.Id)
            ?? (Targets.DirectPids.Contains(group.Pid) || state?.Id == group.Id ? "雷柏 VT3S MAX" : "雷柏接收器（型号待确认）");
        var devices = new List<object>();
        string Color(string id)=>preferences?.Colors.GetValueOrDefault(id) is { } color&&MousePreferences.ColorNames.Contains(color)?color:"white";
        string Artwork(string color)
        {
            string png = $"assets/vt3s-max-{color}.png";
            return File.Exists(Path.Combine(Path.GetDirectoryName(typeof(MouseSnapshot).Assembly.Location)!,png))
                ? png : $"assets/vt3s-max-{color}.svg";
        }
        string[] configurations = state?.Slots.Select(slot => slot.Label).ToArray() ?? [];
        string? confirmedName = state?.Slots.FirstOrDefault(slot => slot.Index == state.ActiveSlot)?.Label;
        foreach (var group in last.Groups)
        {
            bool known = Targets.DirectPids.Contains(group.Pid) || state?.Id == group.Id;
            string serial = new[] { group.Control.Serial, group.Feature.Serial }.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
            string number = $"24AE:{group.Pid:X4} · " + (serial.Length > 0 ? "SN " + serial : group.Id.Split('\\').Last());
            string[] aliases = (last.Endpoints ?? []).Where(e => e.PhysicalId.Equals(group.Id, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.Ancestors.TakeWhile(id => !id.Equals(group.Id, StringComparison.OrdinalIgnoreCase)).Append(group.Id))
                .Concat(new[] { group.Id, group.Control.InstanceId, group.Feature.InstanceId }).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            var current = state?.Id == group.Id ? state : null;
            var overview = new List<object>();
            if (current is not null)
            {
                int index = current.Stage - 1;
                string dpi = current.DpiX[index] == current.DpiY[index]
                    ? current.DpiX[index].ToString() : $"{current.DpiX[index]} / {current.DpiY[index]}";
                overview.Add(new { label = "DPI", value = dpi });
                overview.Add(new { label = "当前档位", value = $"{current.Stage} / {current.DpiX.Length}" });
                AddOverview(overview, current);
            }
            else if (group.Id == selected) overview.Add(new { label = "设备状态", value = "硬件读数暂不可用" });
            foreach (string id in aliases)
                devices.Add(new { instanceId = id, name = Name(group), category = known ? "鼠标" : null,
                    connection = group.Connection == "有线" ? "USB 有线" : "2.4 GHz 无线",
                    image = known ? Artwork(Color(group.Id)) : null, number,
                    battery = battery?.DeviceId.Equals(group.Id,StringComparison.OrdinalIgnoreCase) == true ? battery.Battery : null, overview,
                    currentConfiguration = current is null ? null : confirmedName,
                    configurations = current is null ? [] : configurations });
        }
        return new()
        {
            ["status"] = last.Message, ["hasError"] = !last.Success, ["backgroundActivity"] = false,
            ["groups"] = last.Groups.Select(g => new { value = g.Id, label = Name(g) + " · " + g.Connection, name = Name(g), connection = g.Connection, pid = g.Pid.ToString("X4") }).ToArray(),
            ["selectedDevice"] = selected, ["state"] = state, ["connected"] = state is not null,
            ["configurations"] = configurations,
            ["activeConfiguration"] = confirmedName,
            ["color"] = selected is null?"white":Color(selected),["artwork"]=Artwork(selected is null?"white":Color(selected)),
            ["macros"]=preferences?.Macros??[],
            ["connectionState"] = state is not null?"已连接":last.Groups.Length>0?"设备已发现 · 状态未确认":"未检测到设备",
            ["diagnosticPath"] = diagnosticPath, ["devices"] = devices,
            ["dpi"] = state is null ? "—" : $"{state.DpiX[state.Stage - 1]} / {state.DpiY[state.Stage - 1]}",
            ["pollingRate"] = state?.PollingRate is { } hz ? hz + " Hz（设置值）" : "—",
            ["battery"] = battery?.Battery is { } level ? level + "%" : "—",
            ["batteryStatus"] = battery,
            ["diagnostics"] = last.Success ? Array.Empty<object>() : [(object)new { id = "mouse.communication", title = "鼠标通信未确认", message = last.Message, helpText = "在鼠标页面刷新或导出诊断。名称和图片识别不依赖此次控制读取。" }]
        };
    }

    private static void AddOverview(List<object> rows, MouseState state)
    {
        void Add(string label, string value) => rows.Add(new { label, value });
        void Number(string key, string label, string suffix = "")
        {
            if (state.Advanced.TryGetValue(key,out var item) && item.TryGetDouble(out var value))
                Add(label,value.ToString("0.##",CultureInfo.InvariantCulture)+suffix);
        }
        void Choice(string key, string label, Func<int,string?> format)
        {
            if (state.Advanced.TryGetValue(key,out var item) && item.TryGetInt32(out var code) && format(code) is { } value)
                Add(label,value);
        }
        void Switch(string key, string label)
        {
            if (state.Advanced.TryGetValue(key,out var item) && item.ValueKind is JsonValueKind.True or JsonValueKind.False)
                Add(label,item.GetBoolean()?"开启":"关闭");
        }
        if (state.PollingRate is { } rate) Add("回报率",$"{rate} Hz");
        Choice("performanceMode","性能模式",code=>code switch {0=>"办公模式",1=>"均衡模式",2=>"火力模式",3=>"超核模式",4=>"竞技超核模式",5=>"狂暴竞技模式",_=>null});
        Choice("commProtocol","通讯协议",code=>code switch {0=>"高效协议 Turbo",2=>"初始协议",_=>null});
        Number("keyScanningRate","按键扫描率"," Hz");
        Choice("wirelessStrategy","无线射频策略",code=>code switch {0=>"智能调节",1=>"满格射频",_=>null});
        Switch("motionSync","移动同步");
        Switch("linearCorrection","直线修正");
        Switch("waveCorrection","波浪修正");
        Number("opticalHeight","光学引擎静默高度"," mm");
        Number("debounceDown","按下去抖延迟"," ms");
        Number("debounceUp","抬起去抖延迟"," ms");
        Switch("glassMode","玻璃追踪技术");
        Number("sensorAngle","传感器角度","°");
        if (SystemParametersInfo(0x70,0,out uint speed,0)) Add("指针速度（Windows）",speed.ToString());
        if (SystemParametersInfo(0x68,0,out uint lines,0))
            Add("滚轮速度（Windows）",lines==uint.MaxValue?"每次一屏":$"每次 {lines} 行");
        Choice("sleepMinutes","进入休眠等待时长",minutes=>minutes==0?"关闭":$"{minutes} 分钟");
    }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SystemParametersInfo(uint action,uint parameter,out uint value,uint flags);
}
