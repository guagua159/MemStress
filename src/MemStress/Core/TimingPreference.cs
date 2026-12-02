using System.Text.Json;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 轮数 / 时长一栏的跨进程记忆。
///
/// **解决什么**：此前每次启动都回到「轮数=1、时长=0」，用户想按时长跑就得
/// 再走一遍「轮数填 0 → 回车」的切换流程，填过的数字也丢了。
///
/// **存三样东西**，缺一样都恢复不完整：
/// - <see cref="ByPasses"/>：当前是轮数模式还是时长模式。不存它，重启后永远从
///   轮数模式开始，用户上次选的时长模式等于没记住。
/// - <see cref="Passes"/>：轮数模式下的值。
/// - <see cref="Hours"/>：时长模式下的值，**用字符串存**。
///   不存 double 是因为用户可能填「0.1」「2.5」这种带小数的文本，
///   转成 double 再转回字符串会出现「0.1」变成「0.10000000000000001」这类失真，
///   而界面上显示的就是这段文本。
///
/// 与 <see cref="ChunkPreference"/> 分开：那个是硬件相关的（要判断指纹是否变化），
/// 这个是纯用户意图（填了多少就是多少，与硬件无关）。混在一起会让
/// 「块大小重算」和「轮数恢复」两件事的触发条件纠缠。
///
/// 非法/空值不保存——只在 <c>CommitDurationMode</c> 成功提交后写盘。
/// </summary>
public sealed class TimingPreference
{
    public static readonly string FilePath = Path.Combine(AppPaths.Root, "timing-pref.json");

    /// <summary>true = 按轮数运行；false = 按时长运行。</summary>
    public bool ByPasses { get; set; } = true;

    /// <summary>轮数模式下的值。&lt;= 0 视为未设置。</summary>
    public int Passes { get; set; } = 1;

    /// <summary>时长模式下的小时数，原样保存文本。空串视为未设置。</summary>
    public string Hours { get; set; } = "";

    /// <summary>轮数合法范围的上限。与界面层的 MaxPasses 同值；越界的偏好值视为未设置。</summary>
    public const int MaxPasses = 100000;
    /// <summary>时长合法范围（小时）。与界面层的 MinHours/MaxHours 同值。</summary>
    public const double MinHours = 0.1;
    public const double MaxHours = 48.0;

    /// <summary>轮数是否在合法范围 [1, MaxPasses]。</summary>
    public static bool IsValidPasses(int p) => p > 0 && p <= MaxPasses;

    /// <summary>时长文本是否可解析且落在 [MinHours, MaxHours]。</summary>
    public static bool IsValidHours(string? text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.CurrentCulture, out double h) && h >= MinHours && h <= MaxHours;

    /// <summary>
    /// 读取。文件不存在或损坏时返回默认值（轮数模式、1 轮），不抛异常。
    /// 越界值同样回退默认（审计 S1，2026-12-02）：此前零校验，timing-pref.json 里的
    /// hours="99999999" 会被原样采用，下次启动直接是 48 小时。注释里「非法/空值不保存」
    /// 只约束了写入侧，而 CommitDurationMode 的 else 分支曾把任意正数原样存盘。
    /// </summary>
    public static TimingPreference Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new TimingPreference();
            var o = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            if (o == null) return new TimingPreference();
            var d = new TimingPreference();
            d.ByPasses = o["byPasses"]?.GetValue<bool>() ?? true;
            int passes = o["passes"]?.GetValue<int>() ?? d.Passes;
            d.Passes = IsValidPasses(passes) ? passes : 1;
            string hours = o["hours"]?.GetValue<string>() ?? "";
            d.Hours = IsValidHours(hours) ? hours : "";
            return d;
        }
        catch { return new TimingPreference(); }
    }

    /// <summary>写回。失败不抛异常——设置写不进去不该阻断启动。</summary>
    public void Save()
    {
        try
        {
            var o = new JsonObject
            {
                ["byPasses"] = ByPasses,
                ["passes"] = Passes,
                ["hours"] = Hours
            };
            File.WriteAllText(FilePath,
                o.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { /* 只读安装目录：下次启动回退到默认值 */ }
    }
}
