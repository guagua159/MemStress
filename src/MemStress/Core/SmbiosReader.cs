using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace MemStress.Core;

public sealed record SmbiosMemoryDevice(
    string Slot,
    long CapacityMiB,
    int RatedSpeed,
    int ConfiguredSpeed,
    string Manufacturer,
    string PartNumber);

public sealed record SmbiosHardwareSummary(
    string CpuName,
    int CpuCores,
    int CpuThreads,
    int CpuMaxMHz,
    string Mainboard,
    string Bios,
    List<SmbiosMemoryDevice> Modules);

/// <summary>
/// 直接读取固件原始 SMBIOS 表（GetSystemFirmwareTable 'RSMB'），替代启动 PowerShell 跑 CIM。
///
/// WMI 的 Win32_PhysicalMemory / Win32_BaseBoard / Win32_BIOS(SMBIOSBIOSVersion) 底层本来就是解析
/// SMBIOS Type 17 / Type 2 / Type 0，这里读的是同一份数据源，只是把秒级的 powershell.exe 进程启动
/// 换成毫秒级内存字节解析，彻底消除「点开始按钮卡 1.7 秒」和 stderr 管道死锁类风险。
/// 纯字节解析集中在 <see cref="ParseRawTable"/>，可用合成字节流在单测里完整覆盖。
/// </summary>
internal static class SmbiosReader
{
    private const uint RsmbProviderSignature = 0x52534D42; // 'R' | 'S'<<8 | 'M'<<16 | 'B'<<24

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint GetSystemFirmwareTable(uint FirmwareTableProviderSignature,
        uint FirmwareTableID, IntPtr pFirmwareTableBuffer, uint BufferSize);

    public static SmbiosHardwareSummary? CollectHardware()
    {
        try
        {
            byte[]? raw = ReadRawTable();
            string cpuName = ReadRegString(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "ProcessorNameString")
                             ?? Environment.GetEnvironmentVariable("PROCESSOR_IDENTIFIER") ?? "";
            int cpuMaxMhz = ReadRegDword(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0", "~MHz");

            string bios = "", boardMfr = "", boardProd = "";
            List<SmbiosMemoryDevice> modules = new();

            if (raw != null)
            {
                var p = ParseRawTable(raw);
                bios = p.BiosVersion;
                boardMfr = p.BoardManufacturer;
                boardProd = p.BoardProduct;
                modules = p.Modules;
            }

            // BIOS 字符串在个别老固件里为空时退回注册表（注册表 BIOSVersion 同样来自 SMBIOS）。
            if (string.IsNullOrWhiteSpace(bios))
                bios = ReadRegString(@"HARDWARE\DESCRIPTION\System\BIOS", "BIOSVersion") ?? "";
            if (string.IsNullOrWhiteSpace(boardMfr))
                boardMfr = ReadRegString(@"HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardManufacturer") ?? "";
            if (string.IsNullOrWhiteSpace(boardProd))
                boardProd = ReadRegString(@"HARDWARE\DESCRIPTION\System\BIOS", "BaseBoardProduct") ?? "";

            string mainboard = $"{boardMfr} {boardProd}".Trim();
            return new SmbiosHardwareSummary(
                cpuName.Trim(),
                Native.PhysicalCoreCount(),
                Environment.ProcessorCount,
                cpuMaxMhz,
                mainboard,
                bios.Trim(),
                modules);
        }
        catch { return null; }
    }

    private static byte[]? ReadRawTable()
    {
        // RawSMBIOSData 头 8 字节：Used20CallingMethod(1), Major(1), Minor(1), DmiRev(1), Length(4)。
        uint needed = GetSystemFirmwareTable(RsmbProviderSignature, 0, IntPtr.Zero, 0);
        if (needed < 8 || needed > 64 * 1024 * 1024) needed = 4 * 1024 * 1024;
        IntPtr buf = Marshal.AllocHGlobal((int)needed);
        try
        {
            uint got = GetSystemFirmwareTable(RsmbProviderSignature, 0, buf, needed);
            if (got < 8 || got > needed) return null;
            byte[] bytes = new byte[got];
            Marshal.Copy(buf, bytes, 0, (int)got);
            return bytes;
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    public sealed record ParsedTable(string BiosVersion, string BoardManufacturer, string BoardProduct,
        List<SmbiosMemoryDevice> Modules);

    /// <summary>
    /// 纯解析：输入含 8 字节 RawSMBIOSData 头的原始字节缓冲（也接受纯结构体流由调用方补头）。
    /// </summary>
    public static ParsedTable ParseRawTable(ReadOnlySpan<byte> raw)
    {
        byte[] data = raw.ToArray();
        int pos = 8;   // 跳过 RawSMBIOSData 头
        string bios = "", bMfr = "", bProd = "";
        var modules = new List<SmbiosMemoryDevice>();

        while (pos + 4 <= data.Length)
        {
            byte type = data[pos];
            int len = data[pos + 1];
            if (len < 4) break;
            int formattedEnd = pos + len;
            if (formattedEnd > data.Length) break;

            // 定位字符串集结尾（连续两个 NUL）。
            int strEnd = formattedEnd;
            while (strEnd + 1 < data.Length && !(data[strEnd] == 0 && data[strEnd + 1] == 0)) strEnd++;
            int next = Math.Min(data.Length, strEnd + 2);
            if (next <= pos) break;

            int StrIdx(int offset) => offset < len ? data[pos + offset] : 0;
            string S(int idx) => GetString(data, formattedEnd, strEnd, idx);

            switch (type)
            {
                case 0 when len >= 0x06:
                    bios = S(StrIdx(0x05));
                    break;
                case 2 when len >= 0x06:
                    bMfr = S(StrIdx(0x04));
                    bProd = S(StrIdx(0x05));
                    break;
                case 17 when len >= 0x1B:
                    ushort sizeField = U16(data, pos + 0x0C);
                    if (sizeField == 0) break;   // 空槽位，与 Win32_PhysicalMemory 一样不列出
                    long capacityBytes = 0;
                    if (sizeField == 0xFFFF && len >= 0x20)
                    {
                        uint ext = U32(data, pos + 0x1C);
                        capacityBytes = (ext & 0x80000000) != 0
                            ? (long)(ext & 0x7FFFFFFF) * 1024L
                            : (long)ext * 1048576L;
                    }
                    else if ((sizeField & 0x8000) != 0)
                    {
                        capacityBytes = (long)(sizeField & 0x7FFF) * 1024L;   // 低位单位 KiB
                    }
                    else
                    {
                        capacityBytes = (long)sizeField * 1048576L;           // 常规单位 MiB
                    }
                    if (capacityBytes <= 0) break;

                    int speed = U16(data, pos + 0x15);
                    if (speed == 0xFFFF && len >= 0x58)
                        speed = (int)Math.Min(int.MaxValue, U32(data, pos + 0x54));
                    int cfgSpeed = len >= 0x22 ? U16(data, pos + 0x20) : 0;
                    if (cfgSpeed == 0xFFFF && len >= 0x5C)
                        cfgSpeed = (int)Math.Min(int.MaxValue, U32(data, pos + 0x58));

                    string slot = S(StrIdx(0x10));
                    if (string.IsNullOrWhiteSpace(slot)) slot = S(StrIdx(0x11));
                    modules.Add(new SmbiosMemoryDevice(
                        slot, capacityBytes / 1048576L, speed, cfgSpeed,
                        S(StrIdx(0x17)).Trim(), S(StrIdx(0x1A)).Trim()));
                    break;
            }

            if (type == 127) break;
            pos = next;
        }

        return new ParsedTable(bios, bMfr, bProd, modules);
    }

    private static string GetString(byte[] data, int start, int strEnd, int oneBasedIndex)
    {
        if (oneBasedIndex <= 0) return "";
        int cur = start, n = 1;
        while (cur < strEnd)
        {
            int end = cur;
            while (end < strEnd && data[end] != 0) end++;
            if (n == oneBasedIndex)
                return Encoding.Latin1.GetString(data, cur, end - cur);
            cur = end + 1;
            n++;
        }
        return "";
    }

    private static ushort U16(byte[] d, int o) => (ushort)(d[o] | (d[o + 1] << 8));
    private static uint U32(byte[] d, int o) => (uint)(d[o] | (d[o + 1] << 8) | (d[o + 2] << 16) | (d[o + 3] << 24));

    private static string? ReadRegString(string subKey, string value)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            return k?.GetValue(value) as string;
        }
        catch { return null; }
    }

    private static int ReadRegDword(string subKey, string value)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(subKey);
            object? v = k?.GetValue(value);
            return v switch
            {
                int i => i,
                long l => (int)Math.Min(int.MaxValue, l),
                string s when int.TryParse(s, out int p) => p,
                _ => 0
            };
        }
        catch { return 0; }
    }
}
