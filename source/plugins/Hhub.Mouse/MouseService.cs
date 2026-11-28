using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Hhub.Mouse;

public sealed class MouseService : IDisposable
{
    private readonly SemaphoreSlim _gate = new(1);
    private readonly object _stateGate = new();
    private readonly CancellationTokenSource _stop = new();
    private WorkerReply _last = new(true, "连接 VT3S MAX 后点击刷新", [], null, []);
    private string? _selected;
    private bool _stuck;
    private Process? _worker;
    private readonly Dictionary<string, string> _names = LoadNames();
    private string? _diagnosticPath;
    private MousePreferences _preferences=MousePreferences.Load();
    private readonly StatusMonitor _statusMonitor=new();
    private StatusSample? _batterySample;
    private readonly bool _observeBattery;

    public MouseService(bool observeBattery = true)
    {
        _observeBattery = observeBattery;
        if (observeBattery) _statusMonitor.Sample += StatusReceived;
    }
    private void StatusReceived(StatusSample sample)
    {
        if(sample.Battery is null)return;
        lock(_stateGate)
        {
            if(!StringComparer.OrdinalIgnoreCase.Equals(_selected,sample.DeviceId))return;
            _batterySample=sample;
            if(_last.State is { } state)_last=_last with{State=BatteryReadback.Apply(state,sample,DateTimeOffset.UtcNow)};
        }
        Changed?.Invoke();
    }
    public WorkerReply Last { get { lock (_stateGate) return _last; } }
    public string? Selected { get { lock (_stateGate) return _selected; } }
    public event Action? Changed;
    public async Task<WorkerReply> ExecuteAsync(WorkerRequest request, bool background = false)
    {
        if (background) { if (!await _gate.WaitAsync(0)) return Last; }
        else await _gate.WaitAsync(_stop.Token);
        WorkerReply reply;
        try
        {
            if (_stuck) throw new IOException("上一硬件调用未能结束，请退出插件后重试；未启动新的写入。");
            if (background) request = request with { Target = Selected };
            if (!_observeBattery) request = request with { ReadBattery = false };
            reply = await RunWorkerAsync(request);
            lock (_stateGate)
            {
                if(reply.State is { } current)reply=reply with{State=BatteryReadback.Apply(current,_batterySample,DateTimeOffset.UtcNow)};
                _last = reply;
                string? previous = _selected;
                if (reply.State is { } state) _selected = state.Id;
                else if (request.Target is { } target && reply.Groups.Any(g => g.Id.Equals(target, StringComparison.OrdinalIgnoreCase))) _selected = target;
                else if (!reply.Groups.Any(g => g.Id.Equals(_selected, StringComparison.OrdinalIgnoreCase)))
                    _selected = request.Target is null && reply.Groups.Length == 1 ? reply.Groups[0].Id : null;
                if (!StringComparer.OrdinalIgnoreCase.Equals(previous, _selected)) _batterySample = null;
            }
            if (_observeBattery)
                _statusMonitor.Select(reply.Groups.FirstOrDefault(g=>StringComparer.OrdinalIgnoreCase.Equals(g.Id,Selected)));
            SaveLog(request, reply);
        }
        catch (Exception ex)
        {
            lock (_stateGate) _last = reply = _last with { Success = false, Message = ex.Message, State = null, Trace = [ex.ToString()] };
            SaveLog(request, reply);
        }
        finally { _gate.Release(); }
        Changed?.Invoke();
        return reply;
    }
    private async Task<WorkerReply> RunWorkerAsync(WorkerRequest request)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        MouseProcess.SelectEntry(info);
        info.ArgumentList.Add("--worker");
        using var process = Process.Start(info) ?? throw new IOException("无法启动鼠标工作进程");
        _worker = process;
        try
        {
            var output = process.StandardOutput.ReadToEndAsync();
            var errors = process.StandardError.ReadToEndAsync();
            await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(request, MouseJson.Wire));
            process.StandardInput.Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(11));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch (OperationCanceledException)
            {
                try { process.Kill(true); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(2)); }
                catch { _stuck = true; }
                throw new IOException("硬件调用超时或已取消，工作进程已请求结束。写入可能部分生效，请移动鼠标后刷新；原值备份保留。");
            }
            string json = await output, stderr = await errors;
            if (json.Length > 2_000_000) throw new IOException("硬件诊断输出过大");
            return JsonSerializer.Deserialize<WorkerReply>(json, MouseJson.Wire)
                ?? throw new IOException("鼠标工作进程没有返回状态：" + stderr);
        }
        finally { _worker = null; }
    }
    private static void SaveLog(WorkerRequest request, WorkerReply reply)
    {
        try
        {
            string folder = Path.Combine(MouseJson.DataRoot, "logs"); Directory.CreateDirectory(folder);
            string path = Path.Combine(folder, "session.jsonl");
            if (File.Exists(path) && new FileInfo(path).Length > 4_000_000) File.Move(path, path + ".previous", true);
            File.AppendAllText(path, JsonSerializer.Serialize(new { time = DateTimeOffset.UtcNow, request, reply }, MouseJson.Wire) + "\n", new UTF8Encoding(false));
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
    public async Task PollAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), _stop.Token);
                await ExecuteAsync(new("refresh", null), background: true);
            }
        }
        catch (OperationCanceledException) { }
    }
    public void Export(string destination)
    {
        var last = Last;
        string log = Path.Combine(MouseJson.DataRoot, "logs", "session.jsonl");
        File.WriteAllText(destination, JsonSerializer.Serialize(new
        {
            product = "Hhub.Mouse", version = "0.3.2", capturedAtUtc = DateTimeOffset.UtcNow,
            os = Environment.OSVersion.VersionString, processArchitecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
            selected = Selected, last, sessions = File.Exists(log) ? File.ReadAllLines(log).TakeLast(24).ToArray() : [],
            backups = Directory.Exists(Path.Combine(MouseJson.DataRoot, "backups")) ? Directory.GetFiles(Path.Combine(MouseJson.DataRoot, "backups"), "*.json")
                .Select(path => new { file = Path.GetFileName(path), content = File.ReadAllText(path) }).ToArray() : []
        }, MouseJson.File), new UTF8Encoding(false));
    }
    private static Dictionary<string, string> LoadNames()
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(Path.Combine(MouseJson.DataRoot, "names.json")), MouseJson.Wire) ?? []; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return []; }
    }
    public void Rename(string? target, string name, string? preferenceId = null)
    {
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(name) || name.Length > 80 || name.Any(char.IsControl)) throw new ArgumentException("设备名称需为 1–80 个可显示字符");
        lock (_stateGate)
        {
            var group = Targets.Select(_last.Groups, target);
            string id = preferenceId ?? group.Id;
            var names = new Dictionary<string, string>(_names) { [id] = name.Trim() };
            string path = Path.Combine(MouseJson.DataRoot, "names.json");
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(names, MouseJson.File)); File.Move(path + ".tmp", path, true);
            _names[id] = name.Trim();
        }
        Changed?.Invoke();
    }

    public string DisplayName(string target, string fallback)
    {
        lock (_stateGate)
            return _names.TryGetValue(target, out var name) && !string.IsNullOrWhiteSpace(name) ? name : fallback;
    }
    public void ExportDefault()
    {
        string folder = Path.Combine(MouseJson.DataRoot, "exports"); Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "Hhub-Mouse-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff") + ".json");
        Export(path);
        lock (_stateGate) _diagnosticPath = path;
        Changed?.Invoke();
    }
    public object Snapshot() => new { type = "snapshot", capturedAtUtc = DateTimeOffset.UtcNow, values = SnapshotValues() };
    public Dictionary<string, object?> SnapshotValues()
    {
        lock (_stateGate)
        {
              var values=MouseSnapshot.Values(_last, _selected, _names, _diagnosticPath,_preferences,_batterySample);
            values["statusReadError"]=_statusMonitor.Error;
            return values;
        }
    }
    public void SaveConfiguration(string target, string name)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 80 || name.Any(char.IsControl) || name == "板载配置")
            throw new ArgumentException("配置名称需为 1–80 个可显示字符，且不能使用保留名称「板载配置」");
        lock (_stateGate)
        {
            var state = _last.State;
            if (state is null || state.Id != target || DateTimeOffset.UtcNow - state.CapturedAtUtc > TimeSpan.FromSeconds(12))
                throw new InvalidOperationException("请先刷新并读取当前设备的板载设置");
            var configuration = new MouseConfiguration(name, state.Id, state.ModelPid, state.Stage, state.DpiX, state.DpiY, state.PollingRate);
            configuration.Validate();
            var configurations = _preferences.Configurations.Where(item => item.DeviceId != target || item.Name != name).ToList();
            if (configurations.Count(item => item.DeviceId == target) >= 32)
                throw new InvalidOperationException("每台鼠标最多保存 32 个配置");
            configurations.Add(configuration);
            SaveSelection(target, name, _preferences with { Configurations = configurations.ToArray() });
        }
        Changed?.Invoke();
    }

    public async Task<WorkerReply> ApplyConfigurationAsync(string target, string name)
    {
        // The slot number is stable across renames; names from older scenes
        // still resolve to their original local preset.
        if (name.StartsWith("配置 ", StringComparison.Ordinal) && name.Length > 6
            && name.AsSpan(4).StartsWith(" · ", StringComparison.Ordinal) && name[3] is >= '1' and <= '8')
            return await ExecuteAsync(new("selectOnboardConfiguration", target,
                Values: JsonSerializer.SerializeToElement(new { slot = name[3] - '1' }, MouseJson.Wire)));
        MouseConfiguration configuration;
        lock (_stateGate)
        {
            if (_last.State is { } state && state.InstanceIds.Contains(target, StringComparer.OrdinalIgnoreCase)) target = state.Id;
            configuration = _preferences.Configurations.FirstOrDefault(item => item.DeviceId == target && item.Name == name)
                ?? throw new InvalidOperationException("找不到当前设备的已保存配置");
        }
        var reply = await ExecuteAsync(new("applyConfiguration", target,
            Values: JsonSerializer.SerializeToElement(configuration, MouseJson.Wire)));
        if (reply.Success)
        {
            lock (_stateGate) SaveSelection(target, name, _preferences);
            Changed?.Invoke();
        }
        return reply;
    }

    private void SaveSelection(string target, string name, MousePreferences preferences)
    {
        var selected = new Dictionary<string, string>(preferences.SelectedConfigurations) { [target] = name };
        var updated = preferences with { SelectedConfigurations = selected };
        updated.Save();
        _preferences = updated;
    }

    public string DisplayColor(string target, string fallback = "white")
    {
        lock (_stateGate) return _preferences.Colors.GetValueOrDefault(target, fallback);
    }

    public void LocalSetting(string command,string? target,JsonElement values,string? preferenceId = null)
    {
        lock(_stateGate)
        {
            MousePreferences updated;
            if(command=="setColor")
            {
                var group=Targets.Select(_last.Groups,target);string color=values.GetProperty("color").GetString()??"";
                if(!MousePreferences.ColorNames.Contains(color))throw new ArgumentException("外观颜色无效");
                var colors=new Dictionary<string,string>(_preferences.Colors){[preferenceId ?? group.Id]=color};updated=_preferences with{Colors=colors};
            }
            else if(command=="saveMacro")updated=_preferences.WithMacro(values);
            else throw new ArgumentException("本地设置命令无效");
            updated.Save();_preferences=updated;
        }
        Changed?.Invoke();
    }
    public void Dispose()
    {
        _stop.Cancel();
        _statusMonitor.Dispose();
        try { if (_worker is { HasExited: false } process) process.Kill(true); } catch (InvalidOperationException) { }
        // Synchronization objects remain valid until pending callbacks finish.
    }
}
