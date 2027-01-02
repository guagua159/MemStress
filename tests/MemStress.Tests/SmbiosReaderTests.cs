using System.Text;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed class SmbiosReaderTests
{
    private static byte[] BuildStructure(byte type, int length, string[] strings, Action<byte[]> fillFormatted)
    {
        var formatted = new byte[length];
        formatted[0] = type;
        formatted[1] = (byte)length;
        fillFormatted(formatted);

        var body = new List<byte>(formatted);
        foreach (var s in strings)
        {
            body.AddRange(Encoding.Latin1.GetBytes(s));
            body.Add(0);
        }
        body.Add(0);
        if (strings.Length == 0) body.Add(0);   // 空字符串集需要连续两个 NUL
        return body.ToArray();
    }

    private static byte[] WrapRaw(params byte[][] structs)
    {
        var list = new List<byte> { 0, 3, 5, 0, 0, 0, 0, 0 };
        foreach (var s in structs) list.AddRange(s);
        return list.ToArray();
    }

    [Fact]
    public void ParseRawTable_ReadsBiosBoardAndMemoryModules_SkipsEmptySlots()
    {
        var t0 = BuildStructure(0, 0x18, new[] { "AMI", "F10" }, b => b[0x05] = 2);
        var t2 = BuildStructure(2, 0x10, new[] { "Gigabyte", "B650M AORUS" }, b => { b[4] = 1; b[5] = 2; });
        var m1 = BuildStructure(17, 0x28, new[] { "A1", "BANK 0", "Micron", "CT16G56C46S5" }, b =>
        {
            b[0x0C] = 0x00; b[0x0D] = 0x40;   // 0x4000 = 16384 MiB = 16 GiB
            b[0x10] = 1; b[0x11] = 2; b[0x17] = 3; b[0x1A] = 4;
            b[0x15] = 0x70; b[0x16] = 0x17;   // 0x1770 = 6000
            b[0x20] = 0xE0; b[0x21] = 0x15;   // 0x15E0 = 5600
        });
        var m2 = BuildStructure(17, 0x28, new[] { "A2" }, b =>
        {
            b[0x0C] = 0x00; b[0x0D] = 0x20;   // 8192 MiB = 8 GiB
            b[0x10] = 1;                        // 其它字符串索引缺省 → 返回空串，不越界
        });
        var empty = BuildStructure(17, 0x28, new[] { "A3" }, b => { b[0x0C] = 0; b[0x0D] = 0; b[0x10] = 1; });
        var end = BuildStructure(127, 4, Array.Empty<string>(), _ => { });

        var parsed = SmbiosReader.ParseRawTable(WrapRaw(t0, t2, m1, m2, empty, end));

        Assert.Equal("F10", parsed.BiosVersion);
        Assert.Equal("Gigabyte", parsed.BoardManufacturer);
        Assert.Equal("B650M AORUS", parsed.BoardProduct);
        Assert.Equal(2, parsed.Modules.Count);   // 空槽 Size=0 被跳过

        var d0 = parsed.Modules[0];
        Assert.Equal("A1", d0.Slot);
        Assert.Equal(16384L, d0.CapacityMiB);
        Assert.Equal(6000, d0.RatedSpeed);
        Assert.Equal(5600, d0.ConfiguredSpeed);
        Assert.Equal("Micron", d0.Manufacturer);
        Assert.Equal("CT16G56C46S5", d0.PartNumber);

        var d1 = parsed.Modules[1];
        Assert.Equal(8192L, d1.CapacityMiB);
        Assert.Equal("", d1.Manufacturer);
        Assert.Equal("", d1.PartNumber);
    }

    [Fact]
    public void ParseRawTable_SupportsKiBFlagExtendedSizeAndExtendedSpeedWords()
    {
        // Size 字段 bit15=1：低位单位 KiB；Speed=0xFFFF 读 0x54 处 DWORD。
        var mKib = BuildStructure(17, 0x5C, new[] { "DIMM_A", "Samsung" }, b =>
        {
            ushort sz = 0x8000 | 16384; // 16384 KiB = 16 MiB
            b[0x0C] = (byte)(sz & 0xFF); b[0x0D] = (byte)(sz >> 8);
            b[0x10] = 1; b[0x17] = 2;
            b[0x15] = 0xFF; b[0x16] = 0xFF;   // 扩展速度标记
            b[0x20] = 0xFF; b[0x21] = 0xFF;
            b[0x54] = 0x00; b[0x55] = 0x20; b[0x56] = 0x00; b[0x57] = 0x00; // 8192 MT/s
            b[0x58] = 0xC0; b[0x59] = 0x1B; b[0x5A] = 0x00; b[0x5B] = 0x00; // 7104 MT/s
        });

        // 0xFFFF 走 Extended Size (0x1C DWORD)：bit31=1 单位为 KiB。
        var mExt = BuildStructure(17, 0x5C, Array.Empty<string>(), b =>
        {
            b[0x0C] = 0xFF; b[0x0D] = 0xFF;
            uint ext = 0x80000000u | 2097152u;   // 2097152 KiB = 2 GiB
            b[0x1C] = (byte)(ext & 0xFF); b[0x1D] = (byte)((ext >> 8) & 0xFF);
            b[0x1E] = (byte)((ext >> 16) & 0xFF); b[0x1F] = (byte)((ext >> 24) & 0xFF);
        });

        var parsed = SmbiosReader.ParseRawTable(WrapRaw(mKib, mExt));
        Assert.Equal(2, parsed.Modules.Count);
        Assert.Equal(16L, parsed.Modules[0].CapacityMiB);
        Assert.Equal(8192, parsed.Modules[0].RatedSpeed);
        Assert.Equal(7104, parsed.Modules[0].ConfiguredSpeed);
        Assert.Equal(2048L, parsed.Modules[1].CapacityMiB);
        Assert.Equal("", parsed.Modules[1].Slot);   // 字符串集为空时安全回退
    }

    [Fact]
    public void SystemInfoCollect_DirectReadProducesNonEmptyHardwareFieldsWithoutPowerShell()
    {
        var o = SystemInfo.Collect(skipSlow: false);
        Assert.True(((string?)o["cpu"])?.Length > 0, "CPU 名称不应为空");
        Assert.True(o["cpuCores"]?.GetValue<int>() > 0);
        Assert.True(o["cpuThreads"]?.GetValue<int>() >= o["cpuCores"]?.GetValue<int>());
        Assert.True(((string?)o["bios"])?.Length > 0, "BIOS 版本不应为空");
        Assert.True(((string?)o["mainboard"])?.Length > 0, "主板信息不应为空");
        Assert.NotEmpty(o["memoryModules"]!.AsArray());
    }
}
