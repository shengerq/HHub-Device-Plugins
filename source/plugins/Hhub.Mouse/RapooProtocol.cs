// SPDX-License-Identifier: GPL-3.0-only
// Adapted from FerrisPulse RapooDeviceHelper / RapooProtocol, GPL-3.0.
// Status report layout originally from rapoo-tray, Copyright (c) 2026 Iris, MIT.
// See THIRD-PARTY-NOTICES.md and licenses/rapoo-tray-MIT.md.
using System.Buffers.Binary;

namespace Hhub.Mouse;

public static class RapooProtocol
{
    public static readonly int[] Rates = [125, 250, 500, 1000, 2000, 4000, 8000];
    public static byte EncodeRate(int hz) => hz switch { 125 => 8, 250 => 4, 500 => 2, 1000 => 1, 2000 => 0x84, 4000 => 0x82, 8000 => 0x81, _ => throw new ArgumentException("回报率必须为 125/250/500/1000/2000/4000/8000 Hz") };
    public static int? DecodeRate(byte code) => code switch { 8 => 125, 4 => 250, 2 => 500, 1 => 1000, 0x84 => 2000, 0x82 => 4000, 0x81 => 8000, _ => null };
    public static byte PerformanceAddress(int hz) => (byte)(0xdc + Array.IndexOf(Rates, hz));
    public static byte PerformanceCode(int hz) => hz <= 250 ? (byte)1 : hz <= 1000 ? (byte)2 : hz <= 2000 ? (byte)4 : (byte)5;
    public static bool SupportsPerformanceMode(int hz, int mode) => hz switch
    {
        125 or 250 => mode is 0 or 1,
        500 => mode is >= 0 and <= 2,
        1000 => mode is >= 1 and <= 5,
        2000 => mode is >= 2 and <= 5,
        4000 or 8000 => mode is >= 3 and <= 5,
        _ => false
    };
    public static byte[] Read(byte bank, byte address, int length) => Frame(false, bank, address, length, []);
    public static byte[] Write(byte bank, byte address, byte[] payload) => Frame(true, bank, address, payload.Length, payload);
    private static byte[] Frame(bool write, byte bank, byte address, int length, byte[] payload)
    {
        if (length is < 1 or > 25) throw new ArgumentOutOfRangeException(nameof(length));
        byte[] bytes = new byte[33];
        bytes[0] = 6; bytes[1] = 0xa5; bytes[2] = write ? (byte)0xa5 : (byte)0xa4;
        bytes[3] = (byte)length; bytes[4] = address; bytes[5] = bank;
        payload.CopyTo(bytes, 8);
        return bytes;
    }
    public static byte[]? Reply(byte[] data, byte bank, byte address, int length, bool wired = false)
    {
        int offset = data.Length > 1 && data[0] == 8 ? 1 : 0;
        if (length is < 1 or > 25 || data.Length < offset + 4 + length || data[offset] != 1) return null;
        // The documented VT-series layout is 01 00 00 00 [payload]. Those
        // reserved bytes are NOT an address echo. Keep strict validation for
        // firmware that actually supplies the optional echo variant.
        bool reserved = data[offset + 1] == 0 && data[offset + 2] == 0 && data[offset + 3] == 0;
        if (!reserved && !(wired && HasWiredHeader(data))
            && (data[offset + 1] != address || data[offset + 2] != bank || data[offset + 3] != length)) return null;
        return data.AsSpan(offset + 4, length).ToArray();
    }
    public static bool HasAddressEcho(byte[] data, bool wired = false)
    {
        int offset = data.Length > 1 && data[0] == 8 ? 1 : 0;
        return data.Length >= offset + 4 && !(wired && HasWiredHeader(data))
            && (data[offset + 1] != 0 || data[offset + 2] != 0 || data[offset + 3] != 0);
    }

    // VT3S MAX USB echoes the host report ID (06) in the first reserved byte.
    private static bool HasWiredHeader(byte[] data) => data.AsSpan(data[0] == 8 ? 2 : 1, 3) is [6, 0, 0];
    public static (int? Battery, bool Charging, int Stage, int X, int Y)? Status(byte[] data)
    {
        if (data.Length is <9 or >65 || data[0] != 7 || (data[1] & 0xf0) is not (0x10 or 0x20) || data[2] >= 7) return null;
        int x = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(3)), y = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(5));
        if (x < 50 || y < 50) return null;
        return (data[8] <= 100 ? data[8] : null, (data[7] & 2) != 0 || data.Length>9 && data[9] is 1 or 2, data[2] + 1, x, y);
    }
    public static int[] Table(byte[] bytes) => Enumerable.Range(0, bytes.Length / 2).Select(i => (int)BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(i * 2))).ToArray();
    public static byte[] Words(int[] values)
    {
        byte[] data = new byte[values.Length * 2];
        for (int i = 0; i < values.Length; i++) BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(i * 2), checked((ushort)values[i]));
        return data;
    }
    public static void ValidateDpi(int dpi)
    {
        if (dpi is < 50 or > 45000) throw new ArgumentException("VT3S MAX 的 DPI 设置范围为 50–45000 的整数；实际支持值由设备回读确认。");
    }
}
