using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 机器信息采集。内存条信息走 Win32_PhysicalMemory（SMBIOS 内存设备表）——它比 WMI 的
/// Win32_MemoryDevice 更可靠，也是 RunMemtestStartup 采用 SMBIOS 而非 CPU-Z 的同一个理由：
/// 免管理员、即时可用。采集失败不阻断压测，字段留空并在报告里标注。
/// </summary>
public static class SystemInfo
{
    /// <summary>
    /// 采集机器信息。
    /// <para>
    /// <paramref name="skipSlow"/> 为 true 时跳过 SMBIOS/注册表详情读取（CPU 型号、主板、BIOS、内存条），
    /// 只保留 BCL 与 Win32 能直接拿到的字段。矩阵只关心「这一格能否检出注入的错误」，
    /// 不关心机器型号，继续传 true。代价是报告里的 cpu/mainboard/bios/memoryModules 为空。
    /// </para>
    /// </summary>
    public static JsonObject Collect(bool skipSlow = false)
    {
        var o = new JsonObject
        {
            ["app"] = "MemStress",
            ["version"] = typeof(SystemInfo).Assembly.GetName().Version?.ToString() ?? "1.0.0",
            ["sessionStart"] = DateTime.Now.ToString("O"),
            ["machineName"] = Environment.MachineName,
            ["os"] = Environment.OSVersion.VersionString,
            ["osBuild"] = Environment.OSVersion.Version.Build,
            ["dotnet"] = Environment.Version.ToString(),
            ["processorCount"] = Environment.ProcessorCount,
            ["physicalCores"] = Native.PhysicalCoreCount(),
            ["numaNodes"] = Native.NumaNodeCount(),
            ["totalPhysicalMiB"] = (long)(Native.TotalPhysicalBytes() / 1048576),
            ["availablePhysicalMiB"] = (long)(Native.AvailablePhysicalBytes() / 1048576),
            // largePageMinimumKB 已随大页功能移除（2026-12-06）。
            // isElevated 保留：它是报告机器信息里的既有字段（下游可能按列名解析，红线要求不改字段名），
            // 即使界面已不再显示提权状态。
            // L3 拓扑：谁与谁共享最后一级缓存。这是厂商中立的概念（Intel 与 AMD
            // 返回相同结构），刻意不用「CCX」——那是 AMD 术语。
            // 报告里展示它是为了让「切片 > 4×L3」这个前提可被用户核对。
            ["l3Domains"] = Native.TopologySummary(),
            ["isElevated"] = IsElevated(),
            ["is64BitProcess"] = Environment.Is64BitProcess
        };

        if (skipSlow)
        {
            // 只保留 BCL / Win32 能直接拿到的字段。cpu 与 memoryModules 留空，
            // 报告里会显示为未知——矩阵测试不读这两个字段。
            o["memoryModules"] = new JsonArray();
            return o;
        }

        // 直接读固件 SMBIOS Type 0/2/17 与 CPU 注册表（与 CIM 的内存/主板/BIOS 同源），
        // 毫秒级完成，不再启动 powershell.exe。失败不阻断压测，字段留空语义不变。
        var hw = SmbiosReader.CollectHardware();
        if (hw != null)
        {
            o["cpu"] = hw.CpuName;
            o["cpuCores"] = hw.CpuCores;
            o["cpuThreads"] = hw.CpuThreads;
            o["cpuMaxMHz"] = hw.CpuMaxMHz;
            o["mainboard"] = hw.Mainboard;
            o["bios"] = hw.Bios;

            var mods = new JsonArray();
            foreach (var m in hw.Modules)
            {
                mods.Add(new JsonObject
                {
                    ["slot"] = m.Slot,
                    ["capacityMiB"] = m.CapacityMiB,
                    ["ratedSpeed"] = m.RatedSpeed,
                    ["configuredSpeed"] = m.ConfiguredSpeed,
                    ["manufacturer"] = m.Manufacturer,
                    ["partNumber"] = m.PartNumber
                });
            }
            o["memoryModules"] = mods;
        }
        else
        {
            o["memoryModules"] = new JsonArray();
        }
        return o;
    }

    public static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }
}
