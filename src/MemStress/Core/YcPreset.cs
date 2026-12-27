using System.Diagnostics;
using System.Text;

namespace MemStress.Core;


/// <summary>
/// y-cruncher 的一键压测预设。
/// 参数依据：N63 与 VT3 是社区公认对内存/IMC 最敏感的两个算法，
/// FFTv4 补足浮点与缓存层次路径；三段时长分别对应快筛 / 确认 / 长驻留。
/// 算法名取自官方命令行手册 v0.8.6+ 的有效集合，N32/N64/HNT/VST/C17 已废弃。
/// </summary>
public sealed class YcPreset
{
    public required string Key { get; init; }
    public required string LabelKey { get; init; }
    /// <summary>本地化后的档位名。Key 见 Strings.*.xaml 的 YcPreset.*。</summary>
    public string Label => UiLanguage.L(LabelKey);
    /// <summary>每项测试秒数，对应 -D。</summary>
    public required int PerTestSeconds { get; init; }
    /// <summary>总时限秒数，对应 -TL。到点 y-cruncher 自行退出。</summary>
    public required int TotalSeconds { get; init; }
    /// <summary>算法列表，对应命令行末尾的位置参数。</summary>
    public required string[] Algorithms { get; init; }
    /// <summary>按物理内存总量的百分比申请 -M。</summary>
    public required double MemoryPercent { get; init; }
    public string Description => $"{string.Join(" + ", Algorithms)}，每项 {PerTestSeconds}s，总 {TotalSeconds / 60} 分钟，内存 {MemoryPercent * 100:F0}%";

    public static readonly YcPreset Quick = new()
    {
        Key = "quick", LabelKey = "YcPreset.Quick", PerTestSeconds = 60, TotalSeconds = 900,
        Algorithms = new[] { "N63", "VT3" }, MemoryPercent = 0.70
    };

    public static readonly YcPreset Standard = new()
    {
        Key = "standard", LabelKey = "YcPreset.Standard", PerTestSeconds = 120, TotalSeconds = 3600,
        Algorithms = new[] { "FFTv4", "N63", "VT3" }, MemoryPercent = 0.85
    };

    public static readonly YcPreset Deep = new()
    {
        Key = "deep", LabelKey = "YcPreset.Deep", PerTestSeconds = 300, TotalSeconds = 14400,
        Algorithms = new[] { "FFTv4", "N63", "VT3" }, MemoryPercent = 0.90
    };

    public static readonly IReadOnlyList<YcPreset> All = new[] { Quick, Standard, Deep };

    /// <summary>
    /// 按物理内存总量算出 -M 的 GiB 值。向下取整，最小 4 GiB，且不超过总量的 90%。
    /// 上限用 Math.Min 再夹一次，是为了让 Deep 的 90% 不会因取整而越界。
    /// </summary>
    public long MemoryGiB() => ComputeMemoryGiB(MemoryPercent, Native.TotalPhysicalBytes());

    /// <summary>可单测的纯计算：默认最小 4 GiB，但硬封顶物理总量 90%，小内存机绝不强塞 4 GiB。</summary>
    internal static long ComputeMemoryGiB(double memoryPercent, ulong totalBytes)
    {
        const long GiB = 1024L * 1024 * 1024;
        if (totalBytes == 0) return 4;
        double pct = Math.Min(memoryPercent, 0.90);
        long gib = (long)(totalBytes * pct / GiB);
        long want = Math.Max(4L, gib);
        long capGiB = Math.Max(1L, (long)(totalBytes * 0.90 / GiB));
        return Math.Min(want, capGiB);
    }

    public string MemoryArg() => $"-M:{MemoryGiB()}G";

    /// <summary>组装完整命令行参数（不含 exe 本身）。logFile 必须是 Windows 绝对路径。</summary>
    public string[] BuildArgs(string logFile)
    {
        var list = new List<string> { $"logfile:\"{logFile}\"", "stress", MemoryArg(), $"-D:{PerTestSeconds}", $"-TL:{TotalSeconds}" };
        list.AddRange(Algorithms);
        return list.ToArray();
    }
}
