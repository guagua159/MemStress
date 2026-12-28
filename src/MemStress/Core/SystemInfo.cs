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
    /// <paramref name="skipSlow"/> 为 true 时跳过 4 次 PowerShell/WMI 查询（CPU 型号、主板、BIOS、内存条），
    /// 只保留 BCL 与 Win32 能直接拿到的字段。这 4 次查询本机实测约 2.1 秒，占了
    /// `--selftest` 单次运行的 40%——63 格故障注入矩阵因此白花 2 分钟。
    /// 矩阵只关心「这一格能否检出注入的错误」，不关心机器型号，所以可以跳过。
    /// 代价是报告里的 cpu/mainboard/bios/memoryModules 为空，因此只在明确知道不需要时传 true。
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

        // 一次 PowerShell 进程取回四类 CIM 数据。此前四次 Query 各启一个 powershell.exe
        // （每次约 0.4s 进程启动 + CIM 初始化），用户刚开窗口就点「开始」时，这 1.7s
        // 会同步卡在 StartButton_Click 的 _systemInfo ??= Collect() 上，看起来像「分配慢」。
        // 字段映射与原来逐字相同——session.json / report.md 的 schema 不变。
        const string ps = @"
$cpu = Get-CimInstance Win32_Processor | Select-Object -First 1 Name,NumberOfCores,NumberOfLogicalProcessors,MaxClockSpeed
$board = Get-CimInstance Win32_BaseBoard | Select-Object Manufacturer,Product
$bios = Get-CimInstance Win32_BIOS | Select-Object SMBIOSBIOSVersion,ReleaseDate
$mem = @(Get-CimInstance Win32_PhysicalMemory | Select-Object BankLabel,DeviceLocator,Capacity,Speed,ConfiguredClockSpeed,Manufacturer,PartNumber)
[pscustomobject]@{ cpu=$cpu; board=$board; bios=$bios; mem=$mem }";
        var bundle = Query(ps);
        var cpu = bundle?["cpu"]?.AsObject();
        if (cpu != null)
        {
            o["cpu"] = (cpu["Name"]?.ToString() ?? "").Trim();
            o["cpuCores"] = cpu["NumberOfCores"]?.GetValue<int>() ?? 0;
            o["cpuThreads"] = cpu["NumberOfLogicalProcessors"]?.GetValue<int>() ?? 0;
            o["cpuMaxMHz"] = cpu["MaxClockSpeed"]?.GetValue<int>() ?? 0;
        }

        var board = bundle?["board"]?.AsObject();
        if (board != null) o["mainboard"] = $"{board["Manufacturer"]} {board["Product"]}".Trim();

        var bios = bundle?["bios"]?.AsObject();
        if (bios != null) o["bios"] = bios["SMBIOSBIOSVersion"]?.ToString() ?? "";

        var mods = new JsonArray();
        var mem = bundle?["mem"]?.AsArray();
        if (mem is JsonArray arr)
        {
            foreach (var item in arr)
            {
                if (item is not JsonObject m) continue;
                mods.Add(new JsonObject
                {
                    ["slot"] = m["DeviceLocator"]?.ToString() ?? m["BankLabel"]?.ToString() ?? "",
                    ["capacityMiB"] = (long)(m["Capacity"]?.GetValue<long>() ?? 0) / 1048576,
                    ["ratedSpeed"] = m["Speed"]?.GetValue<int>() ?? 0,
                    ["configuredSpeed"] = m["ConfiguredClockSpeed"]?.GetValue<int>() ?? 0,
                    ["manufacturer"] = (m["Manufacturer"]?.ToString() ?? "").Trim(),
                    ["partNumber"] = (m["PartNumber"]?.ToString() ?? "").Trim()
                });
            }
        }
        o["memoryModules"] = mods;
        return o;
    }

    private static JsonNode? Query(string psCommand)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{psCommand.Replace("\"", "\\\"")} | ConvertTo-Json -Compress -Depth 4\"",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8
            };
            using var p = Process.Start(psi);
            if (p == null) return null;
            // stderr 必须被持续排空：早先重定向了却从不读，子进程往 stderr 写满管道缓冲
            // （约 4 KB）后会阻塞在写操作上，而本方法同步 ReadToEnd(stdout) 又在等 stdout EOF——
            // 两边互等，ReadToEnd 永不返回（实测阻塞 88.8 秒）。WaitForExit(15000) 排在
            // ReadToEnd 之后也永远执行不到，15 秒超时形同虚设。
            // 这里用事件把 stderr 排掉（内容只用于诊断，不进报告），stdout 仍同步读到 EOF。
            p.ErrorDataReceived += (_, e) => { /* 排空即可，内容不进报告 */ };
            p.BeginErrorReadLine();
            string json = p.StandardOutput.ReadToEnd().Trim();
            if (!p.WaitForExit(15000))
            {
                try { p.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            if (string.IsNullOrWhiteSpace(json) || !json.StartsWith('{') && !json.StartsWith('[')) return null;
            return JsonNode.Parse(json);
        }
        catch { return null; }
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
