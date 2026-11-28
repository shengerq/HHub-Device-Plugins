using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Hhub.Mouse;

// All hardware work runs in a short-lived worker. The parent serializes requests
// and kills/waits for a stuck native call before permitting another operation.
public sealed class MouseController(IRapooTransport transport, MouseGroup group, string[] aliases, string backupRoot)
{
    private const int SlotCount = 8;
    private const int LegacySlot = 0;
    private int? _slot;
    private IRapooTransport io => new SlotTransport(transport, _slot ?? LegacySlot);

    private sealed class SlotTransport(IRapooTransport inner, int slot) : IRapooTransport
    {
        private byte Bank(byte bank) => bank is 6 or 8 ? (byte)(bank + 4 * (slot - LegacySlot)) : bank;
        public byte[] Read(byte bank, byte address, int length) => inner.Read(Bank(bank), address, length);
        public void Write(byte bank, byte address, byte[] value) => inner.Write(Bank(bank), address, value);
        public byte[]? Telemetry() => inner.Telemetry();
        public void Dispose() { }
    }

    public int ModelPid { get; private set; }
    public string BackupPath => Path.Combine(backupRoot, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(group.Id.ToUpperInvariant())))[..24]
        + (_slot is null or LegacySlot ? "" : $"-slot-{_slot.Value + 1}") + ".json");

    private int? ReadActiveSlot()
    {
        byte index = transport.Read(1, 0x0c, 1)[0];
        return index < SlotCount ? index : null;
    }

    private MouseSlot[] ReadSlots()
    {
        var slots = new List<MouseSlot>();
        for (int index = 0; index < SlotCount; index++)
            if (ReadSlot(index) is { } slot) slots.Add(slot);
        return slots.ToArray();
    }

    private MouseSlot? ReadSlot(int index)
    {
        // VT_nrf54L config names are UTF-8 at slot base + 1004.
        byte[] bytes = transport.Read((byte)(9 + 4 * index), 0xec, 16);
        if (bytes[0] is 0 or 255) return null;
        int end = Array.IndexOf(bytes, (byte)0);
        string name = Encoding.UTF8.GetString(bytes.AsSpan(0, end < 0 ? bytes.Length : end)).Trim();
        return name.Length > 0 && !name.Any(char.IsControl) ? new(index, name) : null;
    }
    private void VerifyModel()
    {
        var model = io.Read(0, 4, 2);
        ModelPid = model[0] | (model[1] << 8);
        if (!Targets.DirectPids.Contains(ModelPid)) throw new InvalidOperationException($"设备型号寄存器为 {ModelPid:X4}，未确认是 VT3S MAX；本版不会写入此设备。");
    }

    private bool _readBattery = true;

    public MouseState ReadState(bool includeAdvanced = true, MouseSlot[]? knownSlots = null)
    {
        VerifyModel();
        _slot = ReadActiveSlot();
        if (_slot is null) throw new InvalidDataException("未能确认鼠标当前板载配置");
        var slots = knownSlots ?? ReadSlots();
        var (x, y, stage) = ReadDpi();
        int? rate = RapooProtocol.DecodeRate(io.Read(8, 0x80, 1)[0]);
        var telemetry = _readBattery && io.Telemetry() is { } bytes ? RapooProtocol.Status(bytes) : null;
        var state = new MouseState(group.Id, group.Connection, group.Pid, ModelPid, aliases, stage, x, y, rate,
            telemetry?.Battery, telemetry?.Charging, DateTimeOffset.UtcNow);
        var result = state with
        {
            ActiveSlot = _slot, Slots = slots,
            BatteryCapturedAtUtc = telemetry?.Battery is null ? null : DateTimeOffset.UtcNow
        };
        if (includeAdvanced) result = RapooSettings.Read(io, result);
        if (ReadActiveSlot() != _slot) throw new IOException("读取期间板载配置已切换，请重试");
        return result;
    }

    private (int[] X, int[] Y, int Stage) ReadDpi()
    {
        var registers = RapooSettings.TryReadBlock(io, 8, 0x96, 3);
        int count = (registers?[0] ?? io.Read(8, 0x96, 1)[0]) + 1;
        if (count is < 1 or > 7) throw new InvalidDataException("DPI 档位数超出本版协议范围");
        int stage = (registers?[2] ?? io.Read(8, 0x98, 1)[0]) + 1;
        var x = RapooProtocol.Table(io.Read(8, 0x88, count * 2));
        var y = RapooProtocol.Table(io.Read(8, 0xc8, count * 2));
        if (stage < 1 || stage > count || x.Any(v => v < 50) || y.Any(v => v < 50)) throw new InvalidDataException("DPI 表或当前档位无效，请导出诊断");
        return (x, y, stage);
    }
    private void SaveBackup(MouseState state)
    {
        Directory.CreateDirectory(backupRoot);
        if (File.Exists(BackupPath))
        {
            var existing = JsonSerializer.Deserialize<MouseBackup>(File.ReadAllText(BackupPath), MouseJson.Wire);
            if (existing is null || existing.DeviceId != group.Id || existing.ModelPid != state.ModelPid)
                throw new InvalidDataException("原值备份身份不一致，请导出诊断后检查备份文件");
            return;
        }
        var block = RapooSettings.TryReadBlock(io, 8, 0xdc, RapooProtocol.Rates.Length);
        var performance = RapooProtocol.Rates.Select(RapooProtocol.PerformanceAddress)
            .ToDictionary(address => address, address => block?[address - 0xdc] ?? io.Read(8, address, 1)[0]);
        var backup = new MouseBackup(group.Id, group.Pid, ModelPid, state.Stage, state.DpiX, state.DpiY,
            io.Read(8, 0x80, 1)[0], performance, DateTimeOffset.UtcNow);
        string temporary = BackupPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(backup, MouseJson.File));
        File.Move(temporary, BackupPath, false);
    }
    public MouseState Execute(WorkerRequest request)
    {
        _readBattery = request.ReadBattery;
        if (request.ConfirmedState is { } confirmed && request.Command is ("setButton" or "setSetting" or "setDpiTable" or "setPollingRate"))
            return ChangeConfirmedSetting(request, confirmed);
        if (request.Command == "selectOnboardConfiguration")
        {
            VerifyModel();
            int index = request.Values?.GetProperty("slot").GetInt32() ?? -1;
            var selection = transport.Read(1, 0x0c, 2);
            if (selection[0] >= SlotCount) throw new InvalidDataException("未能确认鼠标当前板载配置");
            if (request.ExpectedSlot is int expected && expected != selection[0]) throw new IOException("板载配置已切换，请重新读取");
            if (index is < 0 or >= SlotCount || ReadSlot(index) is not { } targetSlot)
                throw new InvalidOperationException("找不到该板载配置");
            var knownSlots = request.ConfirmedState is { } snapshot && snapshot.Id == group.Id && snapshot.ModelPid == ModelPid
                ? snapshot.Slots.Where(slot => slot.Index != index).Append(targetSlot).OrderBy(slot => slot.Index).ToArray() : null;
            if (selection[0] == index) return ReadState(knownSlots: knownSlots);
            if (ReadActiveSlot() != selection[0]) throw new IOException("板载配置已切换，请重试");
            transport.Write(1, 0x0c, [(byte)index, (byte)index]);
            try
            {
                if (ReadActiveSlot() != index) throw new IOException("板载配置切换未获得设备确认");
                var afterSwitch = ReadState(knownSlots: knownSlots);
                if (afterSwitch.ActiveSlot != index) throw new IOException("板载配置已再次切换");
                return afterSwitch;
            }
            catch
            {
                if (ReadActiveSlot() == index)
                {
                    transport.Write(1, 0x0c, selection);
                    if (ReadActiveSlot() != selection[0]) throw new IOException("无法恢复原板载配置，请在官方驱动中确认");
                }
                throw;
            }
        }
        if (request.Command == "readSummary") return ReadState(includeAdvanced: false);
        var before = ReadState();
        if (request.ExpectedSlot is int expectedSlot && expectedSlot != before.ActiveSlot)
            throw new IOException("板载配置已切换，请重新读取");
        if (request.Command == "refresh") return before;
        if (request.Command == "applyConfiguration")
        {
            var configuration = request.Values?.Deserialize<MouseConfiguration>(MouseJson.Wire)
                ?? throw new ArgumentException("缺少已保存的鼠标配置");
            if (configuration.DeviceId != before.Id || configuration.ModelPid != before.ModelPid)
                throw new InvalidOperationException("配置与当前设备不匹配");
            configuration.Validate();
            SaveBackup(before);
            WriteDpiTable(before, configuration.DpiX, configuration.DpiY, configuration.Stage);
            if (configuration.PollingRate is { } rate && before.PollingRate != rate) WritePollingRate(rate);
            var configured = ReadState();
            if (!configuration.Matches(configured))
                throw new IOException("配置回读不一致，部分设置可能已写入。请刷新查看设备状态，原值备份已保留。");
            return configured;
        }
        if(request.Command is "setSetting" or "setButton" or "setDpiTable")return Extended(request,before);
        if (request.Command is not ("setDpi" or "setPollingRate" or "setStage" or "restore")) throw new ArgumentException("未知鼠标命令");
        int stage = request.Stage == 0 ? before.Stage : request.Stage;
        if (request.Command is "setDpi" or "setStage")
        {
            if (stage < 1 || stage > before.DpiX.Length) throw new ArgumentException("DPI 档位不存在");
            if (request.Command == "setDpi") { RapooProtocol.ValidateDpi(request.Dpi); RapooProtocol.ValidateDpi(request.DpiY == 0 ? request.Dpi : request.DpiY); }
        }
        if (request.Command == "setPollingRate") _ = RapooProtocol.EncodeRate(request.Hz);
        if (request.Command == "restore" && !File.Exists(BackupPath)) throw new InvalidOperationException("当前设备没有本插件保存的原值备份");
        if (request.Command != "restore") SaveBackup(before);
        var expectedX = before.DpiX.ToArray(); var expectedY = before.DpiY.ToArray();
        if (request.Command == "setDpi")
        {
            int index = stage - 1;
            expectedX[index] = request.Dpi; expectedY[index] = request.DpiY == 0 ? request.Dpi : request.DpiY;
            if (before.DpiX[index] != expectedX[index]) io.Write(8, (byte)(0x88 + index * 2), RapooProtocol.Words([expectedX[index]]));
            if (before.DpiY[index] != expectedY[index]) io.Write(8, (byte)(0xc8 + index * 2), RapooProtocol.Words([expectedY[index]]));
        }
        if (request.Command is "setDpi" or "setStage")
        {
            if (stage != before.Stage) io.Write(8, 0x98, [(byte)(stage - 1)]);
        }
        else if (request.Command == "setPollingRate")
        {
            WritePollingRate(request.Hz);
        }
        else if (request.Command == "restore")
        {
            _=LoadRegisters(); // Validate the complete sidecar before any restore write.
            var backup = JsonSerializer.Deserialize<MouseBackup>(File.ReadAllText(BackupPath), MouseJson.Wire) ?? throw new InvalidDataException("原值备份为空");
            if (backup.DeviceId != group.Id || backup.ModelPid != before.ModelPid || backup.DpiX.Length is <1 or >7
                || backup.DpiY.Length != backup.DpiX.Length || backup.Stage < 1 || backup.Stage > backup.DpiX.Length
                || backup.DpiX.Concat(backup.DpiY).Any(dpi => dpi is < 50 or > 65535)
                || backup.Performance.Count != 7 || backup.Performance.Keys.Any(address => address is < 0xdc or > 0xe2))
                throw new InvalidOperationException("备份与设备或当前档位数不一致，未执行恢复");
            expectedX = backup.DpiX; expectedY = backup.DpiY; stage = backup.Stage;
            io.Write(8, 0x88, RapooProtocol.Words(expectedX));
            io.Write(8, 0xc8, RapooProtocol.Words(expectedY));
            if(before.DpiX.Length!=expectedX.Length)io.Write(8,0x96,[(byte)(expectedX.Length-1)]);
            io.Write(8, 0x98, [(byte)(stage - 1)]);
            foreach (var (address, code) in backup.Performance)
            {
                if (address is < 0xdc or > 0xe2) throw new InvalidDataException("备份包含非法性能寄存器");
                io.Write(8, address, [code]);
            }
            io.Write(8, 0x80, [backup.RateCode]);
            RestoreRegisters();
        }
        var after = ReadState();
        if (!after.DpiX.SequenceEqual(expectedX) || !after.DpiY.SequenceEqual(expectedY)
            || after.Stage != stage
            || (request.Command is "setDpi" or "setStage" && after.PollingRate != before.PollingRate)
            || (request.Command == "setPollingRate" && after.PollingRate != request.Hz))
            throw new IOException("最终设置回读不一致。部分操作可能已生效，请刷新设备状态；原值备份已保留。");
        if (request.Command == "restore")
        {
            var backup = JsonSerializer.Deserialize<MouseBackup>(File.ReadAllText(BackupPath), MouseJson.Wire)!;
            if (io.Read(8, 0x80, 1)[0] != backup.RateCode) throw new IOException("恢复后的回报率校验失败");
        }
        return after;
    }

    private MouseState ChangeConfirmedSetting(WorkerRequest request, MouseState confirmed)
    {
        VerifyModel();
        _slot = ReadActiveSlot();
        if (_slot is null || _slot != request.ExpectedSlot || _slot != confirmed.ActiveSlot
            || ModelPid != confirmed.ModelPid || !group.Id.Equals(confirmed.Id, StringComparison.OrdinalIgnoreCase))
            throw new IOException("鼠标或板载配置已变更，请重新读取");
        var result = request.Command switch
        {
            "setButton" => ChangeConfirmedButton(request, confirmed),
            "setSetting" => ChangeConfirmedAdvanced(request, confirmed),
            "setDpiTable" => ChangeConfirmedDpi(request, confirmed),
            "setPollingRate" => ChangeConfirmedPolling(request, confirmed),
            _ => throw new InvalidOperationException("未知设置")
        };
        if (_slot != confirmed.ActiveSlot || ReadActiveSlot() != confirmed.ActiveSlot)
            throw new IOException("设置回读期间板载配置已切换");
        return result with { CapturedAtUtc = DateTimeOffset.UtcNow };
    }

    private void BackupConfirmedChange(MouseState confirmed)
    {
        var backupState = File.Exists(BackupPath) ? confirmed : ReadState(includeAdvanced: false, knownSlots: confirmed.Slots);
        if (ReadActiveSlot() != confirmed.ActiveSlot || _slot != confirmed.ActiveSlot)
            throw new IOException("板载配置已切换，请重新读取");
        SaveBackup(backupState);
    }

    private MouseState ChangeConfirmedButton(WorkerRequest request, MouseState confirmed)
    {
        var values = request.Values ?? throw new ArgumentException("缺少按键映射");
        string button = values.GetProperty("button").GetString() ?? "";
        if (!RapooSettings.ButtonAddresses.TryGetValue(button, out byte address)
            || !confirmed.Buttons.TryGetValue(button, out string? originalCode))
            throw new InvalidOperationException("此物理按键尚无已确认映射端点");
        byte[] original = io.Read(6, address, 4);
        if (!Convert.ToHexString(original).Equals(originalCode, StringComparison.OrdinalIgnoreCase))
            throw new IOException("按键映射已变更，请重新读取");
        byte[] desired = RapooSettings.ButtonAction(values);
        if (original.SequenceEqual(desired)) return confirmed;
        BackupConfirmedChange(confirmed);
        Remember(6, address, original);
        io.Write(6, address, desired);
        if (!io.Read(6, address, 4).SequenceEqual(desired))
            throw new IOException("按键映射回读未确认");
        var buttons = new Dictionary<string, string>(confirmed.Buttons) { [button] = Convert.ToHexString(desired) };
        return confirmed with { Buttons = buttons };
    }

    private MouseState ChangeConfirmedDpi(WorkerRequest request, MouseState confirmed)
    {
        var values = request.Values ?? throw new ArgumentException("缺少 DPI 档位");
        int[] x = values.GetProperty("tableX").Deserialize<int[]>() ?? [];
        int[] y = values.GetProperty("tableY").Deserialize<int[]>() ?? [];
        int stage = values.GetProperty("stage").GetInt32();
        if (x.Length is < 1 or > 7 || x.Length != y.Length || stage < 1 || stage > x.Length)
            throw new ArgumentException("DPI 档位数为 1–7，当前档位必须有效");
        foreach (int dpi in x.Concat(y)) RapooProtocol.ValidateDpi(dpi);
        var original = ReadDpi();
        if (!Matches(original, confirmed.DpiX, confirmed.DpiY, confirmed.Stage))
            throw new IOException("DPI 档位已变更，请重新读取");
        if (Matches(original, x, y, stage)) return confirmed;
        BackupConfirmedChange(confirmed);
        WriteDpiTable(confirmed, x, y, stage);
        if (!Matches(ReadDpi(), x, y, stage)) throw new IOException("DPI 档位回读未确认");
        return confirmed with { DpiX = x, DpiY = y, Stage = stage };

        static bool Matches((int[] X, int[] Y, int Stage) dpi, int[] x, int[] y, int stage) =>
            dpi.Stage == stage && dpi.X.SequenceEqual(x) && dpi.Y.SequenceEqual(y);
    }

    private MouseState ChangeConfirmedPolling(WorkerRequest request, MouseState confirmed)
    {
        _ = RapooProtocol.EncodeRate(request.Hz);
        int? original = RapooProtocol.DecodeRate(io.Read(8, 0x80, 1)[0]);
        if (original != confirmed.PollingRate) throw new IOException("回报率已变更，请重新读取");
        if (original == request.Hz) return confirmed;
        BackupConfirmedChange(confirmed);
        WritePollingRate(request.Hz);
        int? current = RapooProtocol.DecodeRate(io.Read(8, 0x80, 1)[0]);
        if (current != request.Hz) throw new IOException("回报率回读未确认");
        var advanced = new Dictionary<string, JsonElement>(confirmed.Advanced)
        {
            ["performanceMode"] = JsonSerializer.SerializeToElement(
                RapooSettings.Decode("performanceMode", io.Read(8, RapooProtocol.PerformanceAddress(request.Hz), 1)))
        };
        return confirmed with { PollingRate = current, Advanced = advanced };
    }

    private MouseState ChangeConfirmedAdvanced(WorkerRequest request, MouseState confirmed)
    {
        var values = request.Values ?? throw new ArgumentException("缺少参数值");
        string key = values.GetProperty("key").GetString() ?? "";
        if (!confirmed.Advanced.TryGetValue(key, out var previous)) throw new IOException("设备参数未读取");
        var spec = RapooSettings.Spec(key, confirmed.PollingRate);
        if (key == "performanceMode" && RapooProtocol.DecodeRate(io.Read(8, 0x80, 1)[0]) != confirmed.PollingRate)
            throw new IOException("回报率已变更，请重新读取");
        byte[] original = io.Read(spec.Bank, spec.Address, spec.Length);
        if (!JsonElement.DeepEquals(previous, JsonSerializer.SerializeToElement(RapooSettings.Decode(key, original))))
            throw new IOException("设备参数已变更，请重新读取");
        byte[] desired = RapooSettings.Encode(key, values.GetProperty("value"), original);
        if (key == "performanceMode" && !RapooProtocol.SupportsPerformanceMode(confirmed.PollingRate ?? 0, desired[0]))
            throw new InvalidOperationException("此回报率不支持该性能模式");
        if (desired.SequenceEqual(original)) return confirmed;
        BackupConfirmedChange(confirmed);
        Remember(spec.Bank, spec.Address, original);
        io.Write(spec.Bank, spec.Address, desired);
        byte[] actual = io.Read(spec.Bank, spec.Address, spec.Length);
        if (!actual.SequenceEqual(desired)) throw new IOException("设备参数回读未确认");
        if (key == "commProtocol") return ReadState(knownSlots: confirmed.Slots);
        var advanced = new Dictionary<string, JsonElement>(confirmed.Advanced);
        advanced[key] = JsonSerializer.SerializeToElement(RapooSettings.Decode(key, actual));
        foreach (var shared in RapooSettings.Definitions.Where(other => other.Key != key
            && other.Bank == spec.Bank && other.Address == spec.Address && other.Length == spec.Length))
        {
            try { advanced[shared.Key] = JsonSerializer.SerializeToElement(RapooSettings.Decode(shared.Key, actual)); }
            catch (InvalidDataException) { advanced.Remove(shared.Key); }
        }
        return confirmed with { Advanced = advanced };
    }
    private string RegisterBackupPath=>BackupPath+".registers.json";
    private Dictionary<string,byte[]> LoadRegisters()
    {
        var registers=File.Exists(RegisterBackupPath)?JsonSerializer.Deserialize<Dictionary<string,byte[]>>(File.ReadAllText(RegisterBackupPath),MouseJson.Wire)??throw new InvalidDataException("扩展备份为空"):[];
        foreach(var(key,data)in registers){var parts=key.Split(':');if(parts.Length!=2||!byte.TryParse(parts[0],System.Globalization.NumberStyles.HexNumber,null,out var bank)||!byte.TryParse(parts[1],System.Globalization.NumberStyles.HexNumber,null,out var address)||!RapooSettings.AllowedBackup(bank,address,data.Length))throw new InvalidDataException("扩展备份寄存器无效");}
        return registers;
    }
    private void Remember(byte bank,byte address,byte[] original)
    {
        if(!RapooSettings.AllowedBackup(bank,address,original.Length))throw new InvalidOperationException("不允许备份此寄存器");
        var registers=LoadRegisters();string key=$"{bank:X2}:{address:X2}";
        if(registers.ContainsKey(key))return;
        registers[key]=original;File.WriteAllText(RegisterBackupPath+".tmp",JsonSerializer.Serialize(registers,MouseJson.File));File.Move(RegisterBackupPath+".tmp",RegisterBackupPath,true);
    }
    private void RestoreRegisters()
    {
        var registers=LoadRegisters();
        foreach(var(key,data)in registers)
        {
            var parts=key.Split(':');byte bank=Convert.ToByte(parts[0],16),address=Convert.ToByte(parts[1],16);
            if(!io.Read(bank,address,data.Length).SequenceEqual(data))io.Write(bank,address,data);
            if(!io.Read(bank,address,data.Length).SequenceEqual(data))throw new IOException("扩展原值恢复回读不一致："+key);
        }
    }
    private MouseState Extended(WorkerRequest request,MouseState before)
    {
        var values=request.Values??throw new ArgumentException("缺少配置参数");
        if(request.Command=="setSetting")
        {
            string key=values.GetProperty("key").GetString()??"";
            if(!before.Advanced.ContainsKey(key))throw new InvalidOperationException("该项未获得有效设备读数："+before.AdvancedErrors.GetValueOrDefault(key,key));
            var spec=RapooSettings.Spec(key,before.PollingRate);var original=io.Read(spec.Bank,spec.Address,spec.Length);
            var desired=RapooSettings.Encode(key,values.GetProperty("value"),original);
            if (key == "performanceMode" && !RapooProtocol.SupportsPerformanceMode(before.PollingRate ?? 0, desired[0]))
                throw new InvalidOperationException("此回报率不支持该性能模式");
            SaveBackup(before);Remember(spec.Bank,spec.Address,original);
            if(!original.SequenceEqual(desired))io.Write(spec.Bank,spec.Address,desired);
            var after=ReadState();
            var expected=JsonSerializer.SerializeToElement(RapooSettings.Decode(key,desired));
            if(!after.Advanced.TryGetValue(key,out var actual)||actual.ToString()!=expected.ToString())throw new IOException("设置最终回读未确认");
            return after;
        }
        if(request.Command=="setButton")
        {
            string button=values.GetProperty("button").GetString()??"";
            if(!RapooSettings.ButtonAddresses.TryGetValue(button,out byte address)||!before.Buttons.ContainsKey(button))throw new InvalidOperationException("此物理按键尚无已确认映射端点");
            byte[] desired=RapooSettings.ButtonAction(values),original=io.Read(6,address,4);
            SaveBackup(before);Remember(6,address,original);if(!original.SequenceEqual(desired))io.Write(6,address,desired);
            var after=ReadState();if(after.Buttons.GetValueOrDefault(button)!=Convert.ToHexString(desired))throw new IOException("按键映射最终回读不一致");return after;
        }
        int[] x=values.GetProperty("tableX").Deserialize<int[]>()??[],y=values.GetProperty("tableY").Deserialize<int[]>()??[];
        int stage=values.GetProperty("stage").GetInt32();
        if(x.Length is <1 or >7||x.Length!=y.Length||stage<1||stage>x.Length)throw new ArgumentException("DPI 档位数为 1–7，当前档位必须有效");
        foreach(int dpi in x.Concat(y))RapooProtocol.ValidateDpi(dpi);
        SaveBackup(before);
        WriteDpiTable(before, x, y, stage);
        var result=ReadState();if(!result.DpiX.SequenceEqual(x)||!result.DpiY.SequenceEqual(y)||result.Stage!=stage)throw new IOException("DPI 档位表最终回读不一致");return result;
    }
    private void WriteDpiTable(MouseState before, int[] x, int[] y, int stage)
    {
        if (!before.DpiX.SequenceEqual(x)) io.Write(8, 0x88, RapooProtocol.Words(x));
        if (!before.DpiY.SequenceEqual(y)) io.Write(8, 0xc8, RapooProtocol.Words(y));
        if (before.DpiX.Length != x.Length) io.Write(8, 0x96, [(byte)(x.Length - 1)]);
        if (before.Stage != stage || before.DpiX.Length != x.Length) io.Write(8, 0x98, [(byte)(stage - 1)]);
    }
    private void WritePollingRate(int hz)
    {
        byte rate = RapooProtocol.EncodeRate(hz);
        byte address = RapooProtocol.PerformanceAddress(hz);
        byte code = io.Read(8, address, 1)[0];
        if (!RapooProtocol.SupportsPerformanceMode(hz, code))
        {
            code = RapooProtocol.PerformanceCode(hz);
            io.Write(8, address, [code]);
        }
        if (io.Read(8, 0x80, 1)[0] != rate) io.Write(8, 0x80, [rate]);
        if (io.Read(8, address, 1)[0] != code) throw new IOException("性能模式回读不一致");
    }
}

public static class MouseWorker
{
    public static WorkerReply Run(WorkerRequest request)
    {
        List<string> trace = []; MouseGroup[] groups = []; HidEndpoint[] endpoints = []; MouseController? controller = null;
        try
        {
            endpoints = HidNative.Enumerate(trace, includeStrings: Targets.Candidate);
            groups = Targets.Group(endpoints);
            if (request.Command == "enumerate") return new(true, "已枚举端点（未发送厂商报文）", groups, null, trace.ToArray(), Endpoints: endpoints);
            if (request.Command == "refresh" && string.IsNullOrWhiteSpace(request.Target) && groups.Length != 1)
                return new(true, groups.Length == 0 ? "未找到完整的 VT3S MAX 控制端点；连接后刷新或导出诊断。" : "检测到多个连接，请选择设备后读取。", groups, null, trace.ToArray(), Endpoints: endpoints);
            var group = Targets.Select(groups, request.Target, request.Target is null ? null : HidNative.PhysicalId(request.Target));
            using var transport = new RapooTransport(group, trace);
            string[] aliases = endpoints.Where(e => e.PhysicalId.Equals(group.Id, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.Ancestors.TakeWhile(id => !id.Equals(group.Id, StringComparison.OrdinalIgnoreCase)).Append(group.Id))
                .Where(id => id.Contains("VID_24AE", StringComparison.OrdinalIgnoreCase)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            controller = new(transport, group, aliases, Path.Combine(MouseJson.DataRoot, "backups"));
            var state = controller.Execute(request);
            return new(true, request.Command is "refresh" or "readSummary" ? "已读取设备状态" : "已回读确认：" + request.Command,
                groups, state, trace.ToArray(), File.Exists(controller.BackupPath) ? controller.BackupPath : null, endpoints);
        }
        catch (Exception ex)
        {
            trace.Add(ex.ToString());
            return new(false, ex.Message, groups, null, trace.ToArray(), controller is not null && File.Exists(controller.BackupPath) ? controller.BackupPath : null, endpoints);
        }
    }
}
