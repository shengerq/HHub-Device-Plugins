// SPDX-License-Identifier: GPL-3.0-only
// Win32 HID transport adapted from the FerrisPulse HID/Rapoo implementation.
// Reworked for per-instance handles and worker-process lifetime isolation.
using Microsoft.Win32.SafeHandles;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Hhub.Mouse;

public interface IRapooTransport : IDisposable
{
    byte[] Read(byte bank, byte address, int length);
    void Write(byte bank, byte address, byte[] value);
    byte[]? Telemetry();
}

public sealed class RapooTransport : IRapooTransport
{
    private readonly SafeFileHandle _output, _feature;
    private readonly MouseGroup _group;
    private readonly List<string> _trace;
    private readonly Mutex _bus;
    private bool _replyHasEcho;
    private bool _disposed;
    public RapooTransport(MouseGroup group, List<string> trace)
    {
        _group = group; _trace = trace;
        string target = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(group.Id.ToUpperInvariant())));
        _bus = new Mutex(false, @"Local\Hhub.Mouse.Hid." + target);
        bool held = false;
        try
        {
            try { held = _bus.WaitOne(TimeSpan.FromMilliseconds(700)); }
            catch (AbandonedMutexException) { held = true; }
            if (!held) throw new IOException("鼠标状态接口正在读取，请重试。");
            _output = HidNative.Open(group.Control.Path, 0x40000000);
            try { _feature = HidNative.Open(group.Feature.Path, 0); }
            catch { _output.Dispose(); throw; }
        }
        catch
        {
            if (held) _bus.ReleaseMutex();
            _bus.Dispose();
            throw;
        }
    }
    private void Send(byte[] bytes)
    {
        _trace.Add("TX " + Convert.ToHexString(bytes));
        if (!HidNative.HidD_SetOutputReport(_output, bytes, bytes.Length)) throw new IOException("HID OUT 发送失败：" + Marshal.GetLastWin32Error());
    }
    private byte[] Receive(byte bank, byte address, int length)
    {
        for (int i = 0; i < 8; i++)
        {
            Thread.Sleep(i == 0 ? 12 : 20);
            byte[] bytes = new byte[33]; bytes[0] = 8;
            bool ok = HidNative.HidD_GetFeature(_feature, bytes, bytes.Length);
            _trace.Add(ok ? "RX " + Convert.ToHexString(bytes) : "RX ERROR " + Marshal.GetLastWin32Error());
            bool wired = _group.Pid == 0x4621;
            if (ok && RapooProtocol.Reply(bytes, bank, address, length, wired) is { } data)
            { _replyHasEcho = RapooProtocol.HasAddressEcho(bytes, wired); return data; }
        }
        throw new IOException($"未收到匹配的 Feature 回复（bank={bank:X2}, address={address:X2}）；可能休眠、驱动占用或固件不同。请移动鼠标后刷新／导出诊断。");
    }
    public byte[] Read(byte bank, byte address, int length)
    {
        Send(RapooProtocol.Read(bank, address, length));
        byte[] first = Receive(bank, address, length);
        if (_replyHasEcho) return first;
        // No wire transaction/address field: issue a second serialized read,
        // rather than inventing an echo or trusting one possibly stale reply.
        Thread.Sleep(16);
        Send(RapooProtocol.Read(bank, address, length));
        byte[] confirmed = Receive(bank, address, length);
        if (!first.SequenceEqual(confirmed)) throw new IOException($"连续读取不一致（{bank:X2}:{address:X2}），请刷新后重试。");
        return confirmed;
    }
    public void Write(byte bank, byte address, byte[] value)
    {
        Send(RapooProtocol.Write(bank, address, value));
        // Consume ACKs; readback below is mandatory even when an ACK is present.
        Thread.Sleep(40);
        byte[] ack = new byte[33]; ack[0] = 8;
        if (HidNative.HidD_GetFeature(_feature, ack, ack.Length)) _trace.Add("ACK " + Convert.ToHexString(ack));
        Thread.Sleep(80);
        if (!Read(bank, address, value.Length).SequenceEqual(value))
            throw new IOException($"设备回读不一致（{bank:X2}:{address:X2}），未确认生效；请刷新实际状态。");
    }
    public byte[]? Telemetry()
    {
        if (_group.Status is not { } status) return null;
        try
        {
            using var stream = new FileStream(HidNative.Open(status.Path, 0x80000000, true), FileAccess.Read, 4096, true);
            using var cancellation = new CancellationTokenSource(350);
            byte[] report = new byte[status.InputLength];
            while (!cancellation.IsCancellationRequested)
            {
                int count = stream.ReadAsync(report, cancellation.Token).AsTask().GetAwaiter().GetResult();
                if (count == report.Length && RapooProtocol.Status(report) is not null)
                { _trace.Add("IN " + Convert.ToHexString(report)); return report; }
            }
        }
        catch (Exception ex) { _trace.Add("STATUS " + ex.Message); }
        return null;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _feature.Dispose();
        _output.Dispose();
        _bus.ReleaseMutex();
        _bus.Dispose();
    }
}
