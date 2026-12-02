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

    /// <summary>读取。文件不存在或损坏时返回默认值（轮数模式、1 轮），不抛异常。</summary>
    public static TimingPreference Load()
    {
        try
        {
            if (!File.Exists(FilePath)) return new TimingPreference();
            var o = JsonNode.Parse(File.ReadAllText(FilePath)) as JsonObject;
            if (o == null) return new TimingPreference();
            return new TimingPreference
            {
                ByPasses = o["byPasses"]?.GetValue<bool>() ?? true,
                Passes = o["passes"]?.GetValue<int>() ?? 1,
                Hours = o["hours"]?.GetValue<string>() ?? ""
            };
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
