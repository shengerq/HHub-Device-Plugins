using System.Text.Json;

namespace Hhub.Mouse;

// Register facts from the local Rapoo references. UI values are independently
// encoded here; reserved bits and neighbouring settings are always preserved.
public sealed record RapooSetting(string Key, byte Bank, byte Address, int Length = 1);
public static class RapooSettings
{
    public static readonly RapooSetting[] Definitions = [
        new("keyScanningRate",8,0x81), new("opticalHeight",8,0x84), new("motionSync",8,0x85),
        new("linearCorrection",8,0xc3), new("waveCorrection",8,0xc3), new("sensorAngle",8,0xc4),
        new("glassMode",8,0xc5),new("debounceDown",8,0xc0),new("debounceUp",8,0xc1),new("sleepMinutes",8,0xc2),
        new("wirelessStrategy",8,0xd8,4),new("lowBatteryLed",8,0xd8,4),new("commProtocol",0,0x60)
    ];
    public static readonly Dictionary<string, byte> ButtonAddresses = new()
    { ["left"]=0, ["middle"]=4, ["right"]=8, ["forward"]=0x14, ["back"]=0x18, ["diy"]=0x34 };
    public static RapooSetting Spec(string key, int? rate)
    {
        if (key == "performanceMode") return new(key,8,RapooProtocol.PerformanceAddress(rate ?? throw new InvalidOperationException("回报率尚未读到")));
        return Definitions.SingleOrDefault(s => s.Key == key) ?? throw new ArgumentException("未知设置项");
    }
    public static object Decode(string key, byte[] bytes)
    {
        byte b = bytes[0];
        return key switch
        {
            "keyScanningRate" => b switch {3=>1000,4=>2000,5=>4000,6=>8000,_=>throw new InvalidDataException("扫描率编码未识别")},
            "opticalHeight" when b is >=1 and <=11 => (b+6)/10d,
            "motionSync" or "glassMode" when b is 0 or 1 => b==1,
            "linearCorrection" => (b&1)==0,
            "waveCorrection" => (b&2)==0,
            "sensorAngle" when unchecked((sbyte)b) is >=-30 and <=30 => (int)unchecked((sbyte)b),
            "debounceDown" or "debounceUp" when b<=32 => (int)b,
            "sleepMinutes" when b is 0 or 0xff => 0,
            "sleepMinutes" when b is >=2 and <=120 => (int)b,
            "wirelessStrategy" when b is 0 or 1 => (int)b,
            "lowBatteryLed" when bytes.Length==4 && bytes[1] is 0 or 1 => bytes[1]==1,
            "commProtocol" when b is 0 or 2 => (int)b,
            "performanceMode" when b<=5 => (int)b,
            _ => throw new InvalidDataException("当前固件返回了未确认的值")
        };
    }
    private static int Integer(JsonElement value, int min, int max)
    {
        if (value.ValueKind!=JsonValueKind.Number || !value.TryGetDouble(out double number) || !double.IsFinite(number) || number!=Math.Truncate(number) || number<min || number>max)
            throw new ArgumentException($"参数须为 {min}–{max} 内的整数");
        return (int)number;
    }
    private static bool Boolean(JsonElement value) => value.ValueKind is JsonValueKind.True or JsonValueKind.False ? value.GetBoolean() : throw new ArgumentException("参数须为开关值");
    public static byte[] Encode(string key, JsonElement value, byte[] original)
    {
        byte[] bytes=original.ToArray();
        switch(key)
        {
            case "keyScanningRate": bytes[0]=Integer(value,1000,8000) switch {1000=>3,2000=>4,4000=>5,8000=>6,_=>throw new ArgumentException("扫描率仅支持 1000/2000/4000/8000")};break;
            case "opticalHeight":
                double height=value.GetDouble(); int level=(int)Math.Round(height*10)-6;
                if(!double.IsFinite(height)||level is <1 or >11||Math.Abs(height*10-Math.Round(height*10))>0.00001)throw new ArgumentException("静默高度为 0.7–1.7 mm，步进 0.1");
                bytes[0]=(byte)level;break;
            case "motionSync": case "glassMode": bytes[0]=Boolean(value)?(byte)1:(byte)0;break;
            case "linearCorrection": bytes[0]=(byte)((bytes[0]&~1)|(Boolean(value)?0:1));break;
            case "waveCorrection": bytes[0]=(byte)((bytes[0]&~2)|(Boolean(value)?0:2));break;
            case "sensorAngle":bytes[0]=unchecked((byte)(sbyte)Integer(value,-30,30));break;
            case "debounceDown": case "debounceUp":bytes[0]=(byte)Integer(value,0,32);break;
            case "sleepMinutes":
                int minutes=Integer(value,0,120);
                if(minutes==1)throw new ArgumentException("休眠时间至少 2 分钟");
                // VT3S MAX reports FF when sleep is disabled. Preserve legacy zero if already present.
                bytes[0] = minutes == 0 && original[0] != 0 ? (byte)0xff : (byte)minutes;
                break;
            case "wirelessStrategy":bytes[0]=(byte)Integer(value,0,1);break;
            case "lowBatteryLed":
                bool on=Boolean(value);bytes[1]=on?(byte)1:(byte)0;bytes[3]=on?(byte)15:(byte)255;break;
            case "commProtocol":
                int protocol=Integer(value,0,2);if(protocol==1)throw new ArgumentException("通信协议仅支持高效 / 初始");bytes[0]=(byte)protocol;break;
            case "performanceMode":
                bytes[0]=(byte)Integer(value,0,5);break;
            default:throw new ArgumentException("未知设置项");
        }
        return bytes;
    }
    public static MouseState Read(IRapooTransport io, MouseState state)
    {
        Dictionary<string,JsonElement> values=[]; Dictionary<string,string> errors=[];Dictionary<string,string> buttons=[];
        var sensor = TryReadBlock(io, 8, 0x80, 6);
        var parameters = TryReadBlock(io, 8, 0xc0, 6);
        var mainButtons = TryReadBlock(io, 6, 0, 12);
        var sideButtons = TryReadBlock(io, 6, 0x14, 8);
        Dictionary<(byte Bank,byte Address,int Length),byte[]> cache=[];
        foreach(var spec in Definitions.Concat(state.PollingRate is { } rate ? new[]{Spec("performanceMode",rate)} : []))
        {
            try
            {
                var id = (spec.Bank, spec.Address, spec.Length);
                if (!cache.TryGetValue(id, out var raw))
                    cache[id] = raw = (id.Bank, id.Address) switch
                    {
                        (8, >= 0x80 and <= 0x85) when sensor is not null => sensor.AsSpan(id.Address - 0x80, id.Length).ToArray(),
                        (8, >= 0xc0 and <= 0xc5) when parameters is not null => parameters.AsSpan(id.Address - 0xc0, id.Length).ToArray(),
                        _ => io.Read(id.Bank, id.Address, id.Length)
                    };
                values[spec.Key]=JsonSerializer.SerializeToElement(Decode(spec.Key,raw));
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or KeyNotFoundException){errors[spec.Key]=ex.Message;}
        }
        foreach(var (key,address) in ButtonAddresses)
        {
            try
            {
                var raw = address switch
                {
                    <= 8 when mainButtons is not null => mainButtons.AsSpan(address, 4).ToArray(),
                    0x14 or 0x18 when sideButtons is not null => sideButtons.AsSpan(address - 0x14, 4).ToArray(),
                    _ => io.Read(6, address, 4)
                };
                if (raw.Length != 4) throw new InvalidDataException("按键映射回复不足 4 字节");
                buttons[key] = Convert.ToHexString(raw);
            }
            catch(Exception ex) when(ex is IOException or InvalidDataException or KeyNotFoundException){errors["button."+key]=ex.Message;}
        }
        return state with{Advanced=values,AdvancedErrors=errors,Buttons=buttons};
    }

    internal static byte[]? TryReadBlock(IRapooTransport transport, byte bank, byte address, int length)
    {
        try
        {
            var data = transport.Read(bank, address, length);
            return data.Length == length ? data : null;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or KeyNotFoundException) { return null; }
    }
    public static bool AllowedBackup(byte bank, byte address,int length) => Definitions.Any(s=>s.Bank==bank&&s.Address==address&&s.Length==length)
        || bank==8&&address is >=0xdc and <=0xe2&&length==1 || bank==6&&ButtonAddresses.Values.Contains(address)&&length==4;
    public static byte[] ButtonAction(JsonElement values)
    {
        string type=values.GetProperty("actionType").GetString()??"";
        int code=values.TryGetProperty("code",out var c)?Integer(c,0,65535):0;
        switch(type)
        {
            case "disabled" when code == 0: return [7, 0, 0, 0];
            case "mouse" when code == 10: return [0x0a, 0, 0, 0];
            case "mouse":if(!new[]{0,1,2,4,8,16,7}.Contains(code))throw new ArgumentException("未确认的鼠标动作");return [3,0,(byte)code,0];
            case "dpi":if(code is not(3 or 4))throw new ArgumentException("该 DPI 动作尚未确认");return [8,0,(byte)code,0];
            case "keyboard":if(code is <4 or >0xe7)throw new ArgumentException("键盘键码无效");return [0,0,(byte)code,0];
            case "consumer":if(!new[]{0xb6,0xb5,0xcd,0xb7,0xe9,0xea,0xe2}.Contains(code))throw new ArgumentException("多媒体动作尚未确认");return [4,0,(byte)(code>>8),(byte)code];
            case "combination":int modifiers=Integer(values.GetProperty("modifiers"),1,15);if(code is <4 or >0xe7)throw new ArgumentException("组合键码无效");return [2,(byte)code,(byte)modifiers,0];
            default:throw new InvalidOperationException("该动作暂未具备已确认的板载写入协议");
        }
    }
}
