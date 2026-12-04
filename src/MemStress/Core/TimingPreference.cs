namespace MemStress.Core;

/// <summary>
/// 运行时长的跨进程记忆。压测总是按时长运行，这里只存用户输入的分钟数。
///
/// **用字符串存**：原样保存用户输入的文本，避免整数格式（如千分位）在界面与文件之间
/// 往返时失真；读取时按整数解析并校验范围。
///
/// 非法/空值不保存——只在 <c>CommitDuration</c> 成功提交后写盘，
/// 读取时也会校验范围，越界回退默认。
/// </summary>
public sealed class TimingPreference
{
    public static readonly string FilePath = Path.Combine(AppPaths.Root, "timing-pref.json");

    /// <summary>时长模式下的分钟数，原样保存文本。空串视为未设置。</summary>
    public string Minutes { get; set; } = "";

    /// <summary>时长为正整数分钟。下限 1 是语义要求（0/负数不可能是时长）；
    /// 上限来自 DurationSeconds 是 int 这一类型约束（分钟 × 60 不能溢出），不是体验判断。
    /// 原先 6..2880 的上下限是人为加的，已移除——短测与长测都该由用户决定。</summary>
    public const int MinMinutes = 1;
    public const int MaxMinutes = int.MaxValue / 60;

    /// <summary>时长文本是否为合法正整数分钟且换算成秒不溢出。</summary>
    public static bool IsValidMinutes(string? text) =>
        int.TryParse(text, out int m) && m >= MinMinutes && m <= MaxMinutes;

    /// <summary>
    /// 读取。文件不存在或损坏时返回默认值（空串 → 界面回退 30 分钟），不抛异常。
    /// 越界值或非整数同样回退默认。旧版 `hours` 字段不再读取（单位已改为分钟）。
    /// </summary>
    public static TimingPreference Load()
    {
        var o = PreferenceFile.ReadObject(FilePath);
        if (o == null) return new TimingPreference();
        try
        {
            var d = new TimingPreference();
            string minutes = PreferenceFile.ReadString(o, "minutes", "");
            d.Minutes = IsValidMinutes(minutes) ? minutes : "";
            return d;
        }
        catch { return new TimingPreference(); }
    }

    /// <summary>写回。失败不抛异常——设置写不进去不该阻断启动。</summary>
    public void Save()
    {
        PreferenceFile.WriteObject(FilePath, new JsonObject
        {
            ["minutes"] = Minutes
        });
    }
}
