using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Hhub.DevicePresentation;
using Hhub.PluginContracts;
using Hhub.PluginSdk;

namespace Hhub.Mouse;

internal sealed class LabMouseBackend : IPluginBackend
{
    private readonly MouseService _service = new(observeBattery: false);
    private readonly bool _overviewOnly = Environment.GetEnvironmentVariable("HHUB_PLUGIN_OVERVIEW_ONLY") == "1";
    private static readonly string[] Colors = ["white", "black", "yellow", "pink"];
    private static readonly int[] PollingRates = [125, 250, 500, 1000, 2000, 4000, 8000];
    private static readonly int[] ScanRates = [1000, 2000, 4000, 8000];
    private static readonly Lazy<Dictionary<string, string>[]> RuntimeHours = new(() =>
        JsonSerializer.Deserialize<Dictionary<string, string>[]>(
            File.ReadAllText(Path.Combine(Path.GetDirectoryName(typeof(LabMouseBackend).Assembly.Location)!, "runtime-hours.json"))) ?? []);
    private Dictionary<string, MouseGroup> _groups = new(StringComparer.Ordinal);
    private Dictionary<string, string[]> _physicalConnections = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (DateTimeOffset CapturedAt, MouseState State)> _states = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string Path, Task<StatusSample?> Read)> _batteryReads = new(StringComparer.Ordinal);
    private readonly Dictionary<string, StatusSample> _battery = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _batteryLifetime = new();
    private bool _hasInventory;
    private long _discoveryTimestamp;
    private static readonly TimeSpan SettingsRefresh = TimeSpan.FromSeconds(18);

    public bool BackgroundActivity => false;

    public async Task<PluginTarget[]> DiscoverAsync()
    {
        if (!_hasInventory || System.Diagnostics.Stopwatch.GetElapsedTime(_discoveryTimestamp) >= TimeSpan.FromSeconds(2))
        {
            var result = await _service.ExecuteAsync(new("enumerate", null));
            if (!result.Success) throw new InvalidDataException("mouse.discovery-failed");
            UpdateInventory(result.Groups);
        }
        return _groups.Select(pair => new PluginTarget(pair.Key,
            DisplayName(pair.Value), "device", pair.Value.Connection, true)).ToArray();
    }

    private void UpdateInventory(MouseGroup[] groups)
    {
        var routes = groups.Where(group => Targets.DirectPids.Contains(group.Pid))
            .GroupBy(group => PhysicalIdentity(Identity(group)), StringComparer.Ordinal).ToArray();
        _groups = routes.ToDictionary(route => route.Key, route => route.OrderBy(group => group.Pid != 0x4621).First(), StringComparer.Ordinal);
        _physicalConnections = routes.ToDictionary(route => route.Key, route => route.Select(group => PhysicalIdentity(group.Id)).ToArray(), StringComparer.Ordinal);
        PhysicalConnections.Publish(MouseJson.DataRoot, _physicalConnections);
        foreach (string id in _states.Keys.Where(id => !_groups.TryGetValue(id, out var route)
            || !StringComparer.OrdinalIgnoreCase.Equals(route.Id, _states[id].State.Id)).ToArray()) _states.Remove(id);
        foreach (string missing in _battery.Keys.Where(id => !groups.Any(group => group.Id == id)).ToArray()) _battery.Remove(missing);
        foreach (string missing in _batteryReads.Keys.Where(id => !groups.Any(group => group.Id == id)).ToArray()) _batteryReads.Remove(missing);
        _discoveryTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _hasInventory = true;
        PublishOverview();
    }

    public async Task<Dictionary<string, JsonElement>> ReadAsync(string targetId)
    {
        if (!_groups.TryGetValue(targetId, out var group)) throw new InvalidDataException("target.not-available");
        if (_overviewOnly)
        {
            var overviewBattery = ReadWiredBattery(group);
            if (overviewBattery is null && _batteryReads.TryGetValue(group.Id, out var pending))
            {
                await pending.Read;
                overviewBattery = ReadWiredBattery(group);
            }
            return Values(group, null, "设备已连接", overviewBattery);
        }
        var battery = ReadWiredBattery(group);
        if (_states.TryGetValue(targetId, out var cached) && DateTimeOffset.UtcNow - cached.CapturedAt < SettingsRefresh)
            return Values(group, cached.State, "已读取设备配置", battery);
        var result = await _service.ExecuteAsync(new("refresh", group.Id));
        var sample = ReadWiredBattery(group);
        if (result.Endpoints is not null) UpdateInventory(result.Groups);
        bool connected = result.Groups.Any(item => StringComparer.OrdinalIgnoreCase.Equals(item.Id, group.Id));
        if (result.State is { } state && _groups.TryGetValue(targetId, out var active)
            && state.Id.Equals(active.Id, StringComparison.OrdinalIgnoreCase))
        {
            _states[targetId] = (DateTimeOffset.UtcNow, state);
            return Values(group, state, "已读取设备配置", sample);
        }
        _states.Remove(targetId);
        return Values(group, null, connected ? "已连接，设备未返回完整配置" : "设备已断开", connected ? sample : null);
    }

    private StatusSample? ReadWiredBattery(MouseGroup group)
    {
        if (group.Pid != 0x4621 || group.Status is not { } endpoint) return null;
        if (_battery.TryGetValue(group.Id, out var sample) && BatteryReadback.IsFresh(sample, group.Id, DateTimeOffset.UtcNow)
            && DateTimeOffset.UtcNow - sample.CapturedAtUtc < TimeSpan.FromSeconds(12)) return sample;
        if (!_batteryReads.TryGetValue(group.Id, out var pending) || pending.Path != endpoint.Path)
        {
            _batteryReads[group.Id] = (endpoint.Path, ReadBatteryReportAsync(group.Id, endpoint, _batteryLifetime.Token));
            return null;
        }
        if (!pending.Read.IsCompletedSuccessfully) return null;
        _batteryReads.Remove(group.Id);
        if (pending.Read.Result is not { } reading) return null;
        _battery[group.Id] = reading;
        return reading;
    }

    private static async Task<StatusSample?> ReadBatteryReportAsync(string id, HidEndpoint endpoint, CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3.8));
            using var handle = HidNative.Open(endpoint.Path, 0x80000000, asynchronous: true);
            await using var input = new FileStream(handle, FileAccess.Read, 1, isAsync: true);
            byte[] data = new byte[endpoint.InputLength];
            while (true)
            {
                int length = await input.ReadAsync(data, timeout.Token);
                if (length == 0) return null;
                if (length != data.Length || RapooProtocol.Status(data) is not { Battery: int level } status) continue;
                return new(id, DateTimeOffset.UtcNow, level, status.Charging);
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException
            or System.ComponentModel.Win32Exception) { return null; }
    }

    private Dictionary<string, JsonElement> Values(MouseGroup group, MouseState? state, string status, StatusSample? sample)
    {
        int? speed = WindowsMouseSettings.PointerSpeed;
        int? wheel = WindowsMouseSettings.WheelLines is >= -1 and <= 100 and var lines ? lines : null;
        var values = new Dictionary<string, JsonElement>
        {
            ["device.status"] = JsonSerializer.SerializeToElement(status),
            ["device.name"] = JsonSerializer.SerializeToElement(DisplayName(group)),
            ["mouse.dpi.table"] = JsonSerializer.SerializeToElement(state is null ? [] : new[]
            {
                new { x = state.DpiX, y = state.DpiY, stage = state.Stage }
            }),
            ["mouse.polling.hz"] = Number(state?.PollingRate),
            ["windows.mouse.pointer.speed"] = Number(speed),
            ["windows.mouse.wheel.lines"] = Number(wheel),
            ["device.overview.parameters"] = JsonSerializer.SerializeToElement(MouseOverview.Build(state, speed, wheel), PluginApi.Json),
            ["device.color"] = Number(ColorChoice(group)),
            ["mouse.runtime.estimate"] = JsonSerializer.SerializeToElement(
                EstimateRuntime(state) is { } hours ? new[] { hours } : []),
            ["mouse.battery"] = Number(sample?.Battery),
            ["device.overview.battery-percent"] = Number(sample?.Battery),
            ["device.overview.battery-charging"] = JsonSerializer.SerializeToElement(sample is null ? [] : new[] { sample.Charging }),
            ["device.overview.physical-connections"] = JsonSerializer.SerializeToElement(
                _physicalConnections.GetValueOrDefault(PhysicalIdentity(Identity(group))) ?? []),
            ["mouse.onboard.active"] = Number(state?.ActiveSlot + 1),
            ["mouse.onboard.slots"] = JsonSerializer.SerializeToElement(state?.Slots.Select(slot =>
                new { value = slot.Index + 1, name = slot.Label }).ToArray() ?? [])
        };
        foreach (var (id, key) in Advanced)
            values[id] = JsonSerializer.SerializeToElement(state?.Advanced.TryGetValue(key, out var reading) == true
                ? new[] { reading } : []);
        foreach (string button in RapooSettings.ButtonAddresses.Keys)
            values["mouse.button." + button] = JsonSerializer.SerializeToElement(state?.Buttons.TryGetValue(button, out string? raw) == true
                && DecodeButton(raw) is { } binding ? new[] { binding } : [], PluginApi.Json);
        return values;
    }

    private static string Identity(MouseGroup group)
    {
        const string wiredPrefix = "USB\\VID_24AE&PID_4621\\";
        if (group.Pid != 0x4621 || !group.Id.StartsWith(wiredPrefix, StringComparison.OrdinalIgnoreCase)) return group.Id;
        string serial = group.Id[wiredPrefix.Length..];
        // The wired device and the paired receiver expose the same factory serial.
        return serial.Length > 0 && serial.All(character => char.IsAsciiLetterOrDigit(character) || character == '-')
            ? "USB\\VID_24AE&PID_1421\\" + serial : group.Id;
    }

    private string DisplayName(MouseGroup group) => _service.DisplayName(Identity(group), _service.DisplayName(group.Id, "雷柏 VT3S MAX"));

    private static JsonElement Number(int? value) => JsonSerializer.SerializeToElement(value is { } number ? new[] { number } : []);

    private int ColorChoice(MouseGroup group) => Math.Max(0, Array.IndexOf(Colors,
        _service.DisplayColor(Identity(group), _service.DisplayColor(group.Id)))) + 1;

    private void PublishOverview()
    {
        string path = Path.Combine(MouseJson.DataRoot, "device-overview.json");
        string temporary = path + ".tmp";
        try
        {
            string contents = JsonSerializer.Serialize(_groups.ToDictionary(pair => pair.Key, pair => ColorChoice(pair.Value)));
            if (File.Exists(path) && File.ReadAllText(path) == contents) return;
            Directory.CreateDirectory(MouseJson.DataRoot);
            File.WriteAllText(temporary, contents);
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.WriteLine(error);
        }
    }

    private static string? EstimateRuntime(MouseState? state)
    {
        if (state?.PollingRate is not { } rate
            || !state.Advanced.TryGetValue("commProtocol", out var protocol)
            || !state.Advanced.TryGetValue("performanceMode", out var mode)
            || !state.Advanced.TryGetValue("wirelessStrategy", out var wireless)
            || !state.Advanced.TryGetValue("keyScanningRate", out var scanning)) return null;
        int table = protocol.GetInt32() switch { 0 => 0, 2 => 1, _ => -1 };
        int rateIndex = Array.IndexOf(PollingRates, rate);
        int scanIndex = Array.IndexOf(ScanRates, scanning.GetInt32());
        if (table < 0 || rateIndex < 0 || scanIndex < 0 || table >= RuntimeHours.Value.Length) return null;
        return RuntimeHours.Value[table].TryGetValue(
            $"{rateIndex}/{mode.GetInt32()}/{wireless.GetInt32()}/{scanIndex + 3}", out string? hours)
            ? hours.Replace('-', '–') + " 小时" : null;
    }

    // Match the external inventory's hash of the physical USB anchor, not interface collections.
    private static string PhysicalIdentity(string id) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id.ToUpperInvariant())));

    private static readonly Dictionary<string, string> Advanced = new()
    {
        ["mouse.scan.hz"] = "keyScanningRate", ["mouse.performance.mode"] = "performanceMode",
        ["mouse.wireless.strategy"] = "wirelessStrategy", ["mouse.wireless.protocol"] = "commProtocol",
        ["mouse.sensor.height"] = "opticalHeight", ["mouse.sensor.angle"] = "sensorAngle",
        ["mouse.sensor.sync"] = "motionSync", ["mouse.sensor.linear"] = "linearCorrection",
        ["mouse.sensor.wave"] = "waveCorrection", ["mouse.sensor.glass"] = "glassMode",
        ["mouse.debounce.down"] = "debounceDown", ["mouse.debounce.up"] = "debounceUp",
        ["mouse.sleep.minutes"] = "sleepMinutes", ["mouse.battery.led"] = "lowBatteryLed"
    };

    private sealed record ButtonBinding(string Kind, int Code, int Modifiers);

    private static ButtonBinding? DecodeButton(string raw)
    {
        byte[] data = Convert.FromHexString(raw);
        return data switch
        {
            [7, 0, 0, 0] => new("disabled", 0, 0),
            [0x0a, 0, 0, 0] => new("mouse", 10, 0),
            [3, 0, 0 or 1 or 2 or 4 or 7 or 8 or 16, 0] => new("mouse", data[2], 0),
            [8, 0, 3 or 4, 0] => new("dpi", data[2], 0),
            [0, 0, >= 4 and <= 0xe7, 0] => new("keyboard", data[2], 0),
            [2, >= 4 and <= 0xe7, >= 1 and <= 15, 0] => new("combination", data[1], data[2]),
            [4, 0, 0xb6 or 0xb5 or 0xcd or 0xb7 or 0xe9 or 0xea or 0xe2] => new("consumer", data[3], 0),
            _ => null
        };
    }

    public async Task WriteAsync(string targetId, string capabilityId, JsonElement value)
    {
        if (!_groups.TryGetValue(targetId, out var group)) throw new InvalidDataException("target.not-available");
        if (capabilityId == "device.name")
        {
            string name = value.GetString()!;
            if (name != name.Trim()) throw new InvalidDataException("设备名称不能以空格开头或结尾");
            _service.Rename(group.Id, name, Identity(group));
            return;
        }
        if (value.GetArrayLength() != 1) throw new InvalidDataException("mouse.setting-unavailable");
        var change = value[0];
        if (capabilityId == "windows.mouse.pointer.speed")
        {
            WindowsMouseSettings.SetPointerSpeed(change.GetInt32());
            return;
        }
        if (capabilityId == "windows.mouse.wheel.lines")
        {
            WindowsMouseSettings.SetScrollLines(change.GetInt32());
            return;
        }
        if (capabilityId == "device.color")
        {
            int index = change.GetInt32() - 1;
            if (index < 0 || index >= Colors.Length) throw new InvalidDataException("外观颜色无效");
            _service.LocalSetting("setColor", group.Id, JsonSerializer.SerializeToElement(new { color = Colors[index] }), Identity(group));
            PublishOverview();
            return;
        }
        var baseline = _states.GetValueOrDefault(targetId).State ?? throw new InvalidDataException("请先读取当前板载配置");
        if (Values(group, baseline, "已读取设备配置", null).TryGetValue(capabilityId, out var current) && JsonElement.DeepEquals(current, value)) return;
        if (current.ValueKind != JsonValueKind.Array || current.GetArrayLength() != 1)
            throw new InvalidDataException("当前设置未获得可恢复的原值");

        WorkerRequest request;
        if (Advanced.TryGetValue(capabilityId, out string? key))
            request = new("setSetting", group.Id, Values: JsonSerializer.SerializeToElement(new { key, value = change }));
        else if (capabilityId.StartsWith("mouse.button.", StringComparison.Ordinal))
        {
            string button = capabilityId["mouse.button.".Length..];
            if (!RapooSettings.ButtonAddresses.ContainsKey(button))
                throw new InvalidDataException("当前按键动作的恢复协议尚未确认");
            var binding = change.Deserialize<ButtonBinding>(MouseJson.Wire)!;
            if (binding.Kind != "combination" && binding.Modifiers != 0)
                throw new InvalidDataException("仅组合键可使用修饰键");
            request = new("setButton", group.Id, Values: JsonSerializer.SerializeToElement(new
            {
                button, actionType = binding.Kind, code = binding.Code, modifiers = binding.Modifiers
            }), ConfirmedState: baseline);
        }
        else request = capabilityId switch
        {
            "mouse.dpi.table" => new("setDpiTable", group.Id, Values: JsonSerializer.SerializeToElement(new
            {
                tableX = change.GetProperty("x"), tableY = change.GetProperty("y"), stage = change.GetProperty("stage")
            })),
            "mouse.polling.hz" => new("setPollingRate", group.Id, Hz: change.GetInt32()),
            "mouse.onboard.active" => new("selectOnboardConfiguration", group.Id,
                Values: JsonSerializer.SerializeToElement(new { slot = change.GetInt32() - 1 })),
            _ => throw new InvalidDataException("mouse.read-only")
        };
        if (request.Command == "setPollingRate") _ = RapooProtocol.EncodeRate(request.Hz);
        request = request with { ExpectedSlot = baseline.ActiveSlot, ConfirmedState = baseline };
        var result = await _service.ExecuteAsync(request);
        if (!result.Success || result.State is not { } after)
        {
            // A failed command can have partially written a setting; force a fresh read before recovery.
            var recovery = await _service.ExecuteAsync(new("refresh", group.Id));
            if (recovery.State is { } observed && observed.ActiveSlot == baseline.ActiveSlot)
                _states[targetId] = (DateTimeOffset.UtcNow, observed);
            else _states.Remove(targetId);
            throw new InvalidDataException(result.Message);
        }
        _states[targetId] = (DateTimeOffset.UtcNow, after);
    }

    public ValueTask DisposeAsync()
    {
        _batteryLifetime.Cancel();
        _batteryLifetime.Dispose();
        _service.Dispose();
        return ValueTask.CompletedTask;
    }
}
