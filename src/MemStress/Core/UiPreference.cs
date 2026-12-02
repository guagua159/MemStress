using System.Text.Json;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 参数区除「轮数/时长」与「块大小」外的其余设置在跨进程记忆中。
///
/// **为什么不并进 <see cref="TimingPreference"/> 和 <see cref="ChunkPreference"/>**：
/// 三者触发条件完全不同——
/// - 块大小：依赖硬件指纹，硬件变了要重算；
/// - 轮数/时长：纯用户意图，与硬件无关；
/// - 本类：档位、内存占比、线程数、错误上限、四个开关，也是纯用户意图，
///   但数量多、且与「测试怎么跑」强相关，混在一起会让任何一个的改动都波及另外两个的读写。
///
/// **默认值必须与 XAML 里的初值一致**（SelectedIndex=1、Value=85、Text="0"、勾选大页）。
/// 不一致的后果不是崩溃，而是「首次启动看到的界面和以前不一样」——
/// 用户会以为程序改版了。改 XAML 初值时记得同步这里，反之亦然。
///
/// **不存的值**：没有。所有字段都有安全默认，读取时逐项校验范围，
/// 越界就当没设置过（用户可能手改过 JSON，或从旧版本升级）。
/// </summary>
public sealed class UiPreference
{
    public static readonly string FilePath = Path.Combine(AppPaths.Root, "ui-pref.json");

    // ---- 测试强度 ----
    /// <summary>档位索引：0 快速 / 1 标准 / 2 深度 / 3 彻底。XAML 默认 1。</summary>
    public int ProfileIndex { get; set; } = 1;
    /// <summary>内存占用百分比（20–95）。XAML 默认 85。</summary>
    public int MemPercent { get; set; } = 85;
    /// <summary>线程数，0 = 按物理核。XAML 默认 0。</summary>
    public int Threads { get; set; }
    /// <summary>线程数上限，与 NumericBox_KeyDown 的 clamp 同值。</summary>
    public const int MaxThreads = 256;
    /// <summary>错误数达到 N 时自动停止，0 = 不停。默认 0。</summary>
    public int StopOnErrors { get; set; }

    // ---- 下方可选项 ----
    /// <summary>
    /// 保留时间测试的静置秒数。默认 300，范围 180–3600。
    /// 「是否勾选 Retention」**不持久化**（审计 S3，2026-12-02）：它是显式选择型选项，
    /// 勾选被跨进程记住后，每次启动默认就是「只跑 Retention」模式，点开始要等 3 分钟
    /// 才发现跑的不是常规压测。同理 InjectError 也不持久化（勾选后下次启动默认注入错误，
    /// 报告会出现假阳性）。两者每次启动都从不勾开始；静置秒数可以留，那只是个数字。
    /// </summary>
    public int RetentionSeconds { get; set; } = 300;
    /// <summary>优先使用大页。XAML 默认勾选。</summary>
    public bool LargePages { get; set; } = true;
    /// <summary>压测后追加 y-cruncher 交叉验证。默认不勾。</summary>
    public bool CrossCheck { get; set; }
    /// <summary>交叉验证档位索引。默认 0（快速筛查）。</summary>
    public int CrossCheckPreset { get; set; }

    public static UiPreference Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new UiPreference();
            var o = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            if (o == null) return new UiPreference();

            var d = new UiPreference();
            // 逐项带范围校验：手改过的 JSON 或旧版本留下的越界值不该让界面进入奇怪状态。
            d.ProfileIndex = Clamp(o["profileIndex"]?.GetValue<int>() ?? d.ProfileIndex, 0, 3);
            d.MemPercent = Clamp(o["memPercent"]?.GetValue<int>() ?? d.MemPercent, 20, 95);
            // 线程数上限 256 与 NumericBox_KeyDown 的 clamp 一致（审计 S2）：此前只有下限，
            // 打字途中（UiTextChanged 每字符触发 SaveUi）存进去的 99999 会被原样恢复。
            d.Threads = Clamp(o["threads"]?.GetValue<int>() ?? d.Threads, 0, MaxThreads);
            d.StopOnErrors = Math.Max(0, o["stopOnErrors"]?.GetValue<int>() ?? d.StopOnErrors);
            // retentionEnabled / injectError 旧文件里可能还有，忽略即可（不在本类字段里）。
            d.RetentionSeconds = Clamp(
                o["retentionSeconds"]?.GetValue<int>() ?? d.RetentionSeconds,
                StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds);
            d.LargePages = o["largePages"]?.GetValue<bool>() ?? d.LargePages;
            d.CrossCheck = o["crossCheck"]?.GetValue<bool>() ?? d.CrossCheck;
            d.CrossCheckPreset = Math.Max(0, o["crossCheckPreset"]?.GetValue<int>() ?? d.CrossCheckPreset);
            return d;
        }
        catch { return new UiPreference(); }
    }

    public void Save()
    {
        try
        {
            var o = new JsonObject
            {
                ["profileIndex"] = ProfileIndex,
                ["memPercent"] = MemPercent,
                ["threads"] = Threads,
                ["stopOnErrors"] = StopOnErrors,
                ["retentionSeconds"] = RetentionSeconds,
                ["largePages"] = LargePages,
                ["crossCheck"] = CrossCheck,
                ["crossCheckPreset"] = CrossCheckPreset
            };
            File.WriteAllText(FilePath, o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 只读安装目录：下次启动回退到默认值 */ }
    }

    private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);
}
