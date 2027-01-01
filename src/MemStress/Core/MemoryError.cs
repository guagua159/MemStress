using System.Runtime.CompilerServices;

namespace MemStress.Core;

/// <summary>单条内存错误。字段与结构化报错所需对齐：轮次、子测试、块、偏移、期望/实际。</summary>
public sealed class MemoryError
{
    // 跨线程可见性说明（曾经的疑虑，分析后不改）：
    // Timestamp 在 worker 线程构造，UI/日志线程读。DateTime 是 8 字节结构体，
    // x64 JIT 对对齐的 8 字节用单条 MOV 加载，实际原子；且对象引用的发布经过
    // ConcurrentQueue.Enqueue（有 full fence 语义），读侧不可能看到半构造对象。
    // 若将来换平台/改结构，把这里改成 long ticks 再在读侧还原。
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public int ThreadId { get; init; }
    public int Pass { get; init; }
    public string Pattern { get; init; } = "";
    public int BlockIndex { get; init; }
    public long OffsetInBlock { get; init; }
    public ulong AbsoluteAddress { get; init; }
    public ulong Expected { get; init; }
    public ulong Actual { get; init; }
    public int WidthBytes { get; init; } = 8;

    public string ToCsvLine() =>
        $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff},{ThreadId},{Pass},{Csv(Pattern)},{BlockIndex},{OffsetInBlock},0x{AbsoluteAddress:X16},0x{Expected:X16},0x{Actual:X16},{WidthBytes}";

    /// <summary>
    /// RFC 4180 转义：含逗号/引号/换行的字段用引号包起，内部引号翻倍。
    /// 现在的 7 个模式名都不含这些字符，但 Pattern 来自字符串、下游按列名解析 CSV——
    /// 加一个转义是买保险，比「将来谁加了个带逗号的名字、整个 CSV 静默错位」便宜得多。
    /// 数字与十六进制字段不可能含分隔符，不过。
    /// </summary>
    private static string Csv(string field) =>
        field.Contains(',') || field.Contains('"') || field.Contains('\n') || field.Contains('\r')
            ? $"\"{field.Replace("\"", "\"\"")}\""
            : field;
}

public sealed class Metrics
{
    /// <summary>1 GiB 的字节数。界面、自检、报告都按它换算，避免各写一份字面量。</summary>
    public const double BytesPerGiB = 1073741824.0;

    private const double BytesPerMiB = 1048576.0;
    private const double BytesPerTiB = 1099511627776.0;

    public TimeSpan Elapsed { get; init; }
    public long BytesDone { get; init; }
    public long BytesTotal { get; init; }
    public long Errors { get; init; }
    public double GigaBytesPerSecond => Elapsed.TotalSeconds > 0.05 ? BytesDone / Elapsed.TotalSeconds / BytesPerGiB : 0;
    /// <summary>
    /// 最慢 worker 完成的整轮数。累计吞吐可以由少数快线程堆出来，
    /// 这个数说明「最慢的那个线程跑到第几轮」，与 <see cref="GigaBytesPerSecond"/> 一起读。
    /// </summary>
    public int SlowestWorkerPasses { get; init; }
    /// <summary>
    /// 当前轮内进度（0 到 &lt;100 之间，进入新一轮回绕到 0 重新开始）。
    /// BytesDone 跨轮累加而 BytesTotal 是「块总量 × 模式数」的单轮工作量，故取模表示轮内进度；
    /// 余数天然小于 BytesTotal，外层 Math.Min(100, …) 永远不起作用，已去掉。
    /// 界面文案已写明「当前轮进度」，整轮完成数请看 <see cref="SlowestWorkerPasses"/>。
    /// </summary>
    public double Percent => BytesTotal > 0 ? BytesDone % BytesTotal * 100.0 / BytesTotal : 0;
    public string[] ActivePatterns { get; init; } = Array.Empty<string>();

    /// <summary>Snapshot 时各 worker 实际正在执行的模式（去重）。引擎未在运行或尚无 worker 进入块时为空。
    /// 与 <see cref="ActivePatterns"/>（配置勾选的全部模式）区分开，供界面如实显示「当前模式」。</summary>
    public PatternKind[] RunningPatterns { get; init; } = Array.Empty<PatternKind>();
    /// <summary>Snapshot 时是否有 worker 正处于 Retention 静置段。</summary>
    public bool RetentionSettling { get; init; }
    /// <summary>仍在静置的 worker 中最晚结束的那段静置剩余秒数（0 = 未在静置）。
    /// Retention 按总时长反复跑「写→静置→回读」，不存在整模式固定结束点，故倒计时口径为当前本批静置收尾。</summary>
    public int RetentionSettleRemainingSeconds { get; init; }

    /// <summary>
    /// 把字节数格式化成带自适应单位的字符串。
    ///
    /// 为什么需要：13 GiB/s 的机器跑 8 小时累计约 48000 GiB，界面那一格只剩 5 位整数
    /// 外加一个 "GiB"，读数时要自己数位数。按量级换到 TiB 后是 "46.9 TiB"，一眼可读。
    ///
    /// 分档：< 1 GiB 用 MiB（刚开始跑时不会显示 "0.0 GiB" 让人以为卡住）、
    /// < 1024 GiB 用 GiB、否则用 TiB。1024 而不是 1000：GiB/TiB 本身就是 1024 进制，
    /// 混用会让 "1023.5 GiB" 与 "1.0 TiB" 之间出现跳变。
    ///
    /// 小数位随单位收窄：MiB 给 0 位（"512 MiB"），GiB 给 1 位（"135.8 GiB"），
    /// TiB 给 2 位（"46.87 TiB"）——单位越大，小数越有意义。
    /// </summary>
    public static string FormatBytes(long bytes)
    {
        if (bytes < 0) bytes = 0;
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / BytesPerMiB:F0} MiB";
        if (bytes < 1024L * 1024 * 1024 * 1024) return $"{bytes / BytesPerGiB:F1} GiB";
        return $"{bytes / BytesPerTiB:F2} TiB";
    }
}
