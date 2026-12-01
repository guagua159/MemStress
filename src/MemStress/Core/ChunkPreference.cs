using System.Text.Json;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 块大小的用户偏好，跨进程持久化。解决两个问题：
///
/// 1. **不要每次启动都重算**。推荐值只依赖硬件，硬件不变时结果必然相同，
///    重算一次等于做无用功，还会在「用户上次看到 128、这次看到 128」之间制造
///    一次不必要的写盘。
/// 2. **用户手填的值要活过重启**。此前手填的值只活在当前进程内，关掉就丢。
///
/// 三种状态（<see cref="Mode"/>）：
/// - <c>Auto</c>：沿用上次算出的值；硬件变了就重算。
/// - <c>Manual</c>：始终用用户填的数字，硬件变了也不动。
/// - 输入框填 0 等价于切回 <c>Auto</c> 并立即重算（见 <see cref="RequestsAuto"/>）。
///
/// 硬件指纹取「CPU 型号 + 物理核 + 总内存 + 最小 L3 + 大页粒度」。
/// 不取可用内存：它随别的程序浮动，同一台机器上每次启动都不同，拿它当指纹会让
/// 「每台机器每次启动都判定为硬件变化」，优化等于没做。
/// </summary>
public sealed class ChunkPreference
{
    public static readonly string FilePath = Path.Combine(AppPaths.Root, "chunk-pref.json");

    public bool IsManual { get; set; }
    /// <summary>Manual 模式下用户填的数字；Auto 模式下是上次算出的推荐值。</summary>
    public int ChunkMiB { get; set; }
    /// <summary>上次计算时的硬件指纹。空串表示从未算过。</summary>
    public string Fingerprint { get; set; } = "";

    /// <summary>输入框填 0 表示「放弃自定义，回到自动」。仅 Manual 模式下有意义。</summary>
    public static bool RequestsAuto(int value) => value == 0;

    /// <summary>
    /// 当前硬件指纹。只包含**不随系统负载变化**的量。
    /// 主板/BIOS 不进指纹：BIOS 升级不该让块大小失效（推荐值不依赖它）。
    /// </summary>
    public static string CurrentFingerprint()
    {
        var l3 = Native.LastLevelCacheInstances();
        long minL3 = 0;
        if (l3.Length > 0)
        {
            long m = long.MaxValue;
            foreach (var s in l3) if (s > 0 && s < m) m = s;
            minL3 = m == long.MaxValue ? 0 : m;
        }
        // CPU 型号走 WMI 要 1~2 秒，但指纹只用来判断「要不要重算」，
        // 而这个判断本身发生在启动的后台线程里（SystemInfo.Collect 之后），不阻塞界面。
        string cpu = SafeCpuName();
        return $"{cpu}|{Native.PhysicalCoreCount()}|{Native.TotalPhysicalBytes()}|{minL3}|{l3.Length}|{Native.LargePageMinimum}";
    }

    private static string SafeCpuName()
    {
        try
        {
            // 复用 SystemInfo 的采集路径会触发整轮 WMI 查询；这里只要型号字符串，
            // 读注册表更快且失败时不影响判断（退化为空串，指纹仍能区分核数与内存）。
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("ProcessorNameString") is string s) return s.Trim();
        }
        catch { /* 注册表读不到：退化为空串 */ }
        return "";
    }

    /// <summary>读取偏好。文件不存在或损坏时返回一个「从未算过」的空对象，不抛异常。</summary>
    public static ChunkPreference Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new ChunkPreference();
            var o = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            if (o == null) return new ChunkPreference();
            return new ChunkPreference
            {
                IsManual = o["isManual"]?.GetValue<bool>() ?? false,
                ChunkMiB = o["chunkMiB"]?.GetValue<int>() ?? 0,
                Fingerprint = o["fingerprint"]?.GetValue<string>() ?? ""
            };
        }
        catch { return new ChunkPreference(); }
    }

    /// <summary>写回偏好。失败不抛异常——设置写不进去不该阻断启动。</summary>
    public void Save()
    {
        try
        {
            var o = new JsonObject
            {
                ["isManual"] = IsManual,
                ["chunkMiB"] = ChunkMiB,
                ["fingerprint"] = Fingerprint
            };
            File.WriteAllText(FilePath,
                o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 只读安装目录：下次启动重新判断即可 */ }
    }
}
