using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Hhub.Mouse;

public sealed record StatusSample(string DeviceId, DateTimeOffset CapturedAtUtc, int? Battery, bool Charging);
public sealed record StatusRequest(string DeviceId, string Path, int Length);

// Passive status must be listened to continuously. It is not a query response.
// Keep the native read in a separate process so a stuck HID driver can be stopped.
public sealed class StatusMonitor : IDisposable
{
    private readonly object _gate = new();
    private Process? _process;
    private string? _path;
    private bool _disposed;
    public event Action<StatusSample>? Sample;
    public string? Error { get; private set; }
    public void Select(MouseGroup? group)
    {
        lock (_gate)
        {
            if (_disposed) return;
            var endpoint=group?.Status;
            if(endpoint is not null && _path==endpoint.Path && _process is { HasExited:false }) return;
            Stop();
            if(endpoint is null) { Error=group is null?null:"此连接未找到唯一的电量状态输入端点";return; }
            var start=new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardOutput=true,RedirectStandardError=true,StandardInputEncoding=new UTF8Encoding(false),StandardOutputEncoding=Encoding.UTF8,StandardErrorEncoding=Encoding.UTF8 };
            MouseProcess.SelectEntry(start);
            start.ArgumentList.Add("--status-worker");
            try
            {
                var process=Process.Start(start)??throw new IOException("无法启动状态监听进程");
                _process=process;_path=endpoint.Path;Error=null;
                process.StandardInput.WriteLine(JsonSerializer.Serialize(new StatusRequest(group!.Id,endpoint.Path,endpoint.InputLength),MouseJson.Wire));process.StandardInput.Close();
                _=Observe(process,group.Id);
            }
            catch(Exception ex) { Error=ex.Message;Stop(); }
        }
    }
    private async Task Observe(Process process,string deviceId)
    {
        try
        {
            var errors=process.StandardError.ReadToEndAsync();
            while(await process.StandardOutput.ReadLineAsync() is { } line)
            {
                if(line.Length>4096)continue;
                var sample=JsonSerializer.Deserialize<StatusSample>(line,MouseJson.Wire);
                bool active;lock(_gate)active=!_disposed&&ReferenceEquals(_process,process);
                if(active&&sample is not null&&sample.DeviceId==deviceId)Sample?.Invoke(sample);
            }
            var error=await errors;
            lock(_gate)if(ReferenceEquals(_process,process))Error=string.IsNullOrWhiteSpace(error)?"状态监听已结束":error.Trim();
        }
        catch(Exception ex) { lock(_gate)if(ReferenceEquals(_process,process))Error=ex.Message; }
        finally
        {
            lock(_gate)if(ReferenceEquals(_process,process)){_process=null;_path=null;}
            process.Dispose();
        }
    }
    private void Stop()
    {
        var process=_process;_process=null;_path=null;
        try { if(process is { HasExited:false })process.Kill(true); }
        catch(Exception ex) when(ex is InvalidOperationException or System.ComponentModel.Win32Exception) { Error=ex.Message; }
    }
    public void Dispose(){lock(_gate){_disposed=true;Stop();}}

    public static int RunWorker()
    {
        try
        {
            var request=JsonSerializer.Deserialize<StatusRequest>(Console.ReadLine()??"",MouseJson.Wire)??throw new InvalidDataException("状态端点请求为空");
            if(request.Length is <9 or >65||!request.Path.Contains("vid_24ae",StringComparison.OrdinalIgnoreCase))throw new InvalidDataException("状态端点无效");
            using var stream=new FileStream(HidNative.Open(request.Path,0x80000000,true),FileAccess.Read,4096,true);
            while(true)
            {
                byte[] data=new byte[request.Length];int length=stream.ReadAsync(data).AsTask().GetAwaiter().GetResult();
                if(length==0)break;
                if(length!=data.Length||RapooProtocol.Status(data) is not { } status)continue;
                Console.WriteLine(JsonSerializer.Serialize(new StatusSample(request.DeviceId,DateTimeOffset.UtcNow,status.Battery,status.Charging),MouseJson.Wire));
            }
            return 0;
        }
        catch(Exception ex){Console.Error.WriteLine(ex.Message);return 1;}
    }
}

public static class BatteryReadback
{
    public const int MaxAgeSeconds = 120;
    public static bool IsFresh(StatusSample? sample,string? deviceId,DateTimeOffset now)
        => sample is not null && StringComparer.OrdinalIgnoreCase.Equals(sample.DeviceId, deviceId)
            && sample.Battery is >=0 and <=100 && sample.CapturedAtUtc <= now
            && now - sample.CapturedAtUtc <= TimeSpan.FromSeconds(MaxAgeSeconds);

    public static MouseState Apply(MouseState state,StatusSample? sample,DateTimeOffset now)
        =>sample is not null&&IsFresh(sample,state.Id,now)
            &&(state.Battery is null||state.BatteryCapturedAtUtc is null||sample.CapturedAtUtc>state.BatteryCapturedAtUtc)
            ?state with{Battery=sample.Battery,Charging=sample.Charging,BatteryCapturedAtUtc=sample.CapturedAtUtc}:state;
}
