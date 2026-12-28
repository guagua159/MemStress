namespace MemStress.Core;

/// <summary>
/// 档位。此前有四档（快速/标准/深度/彻底），实际用起来没人需要从中挑——
/// 「标准」与「深度」的差别用户判断不了，「彻底」又慢到不适合日常。
///
/// 改为两档 + 自定义：
/// - <see cref="Quick"/>：快速筛查，几种模式，先看有没有错；
/// - <see cref="Thorough"/>：全部模式（含 Modulo-X 与 Retention），覆盖最全；
/// - 自定义：由用户逐个勾选模式，见 <see cref="TestOptions.CustomPatterns"/>。
/// </summary>
public enum StressProfile
{
    /// <summary>快速筛查：移动反转 + 地址即数据 + 随机填充。速度与覆盖的折中。</summary>
    Quick,
    /// <summary>
    /// 彻底测试：全部 8 种模式。慢（Modulo-X 慢约 4 倍，Retention 要静置数分钟），
    /// 但覆盖最全——包括缓存掩盖类错误与刷新不足。
    /// </summary>
    Thorough,
    /// <summary>自定义：由用户勾选要跑哪些模式。</summary>
    Custom
}

public sealed class TestOptions
{
    /// <summary>取可用物理内存的百分比（0.5~0.95）。</summary>
    public double MemoryPercent { get; set; } = 0.85;

    /// <summary>非 0 时忽略百分比，按固定 MiB 分配。</summary>
    public int FixedMiB { get; set; }

    /// <summary>0 表示按物理核数。</summary>
    public int Threads { get; set; }

    /// <summary>块大小（MiB）。每块独立分配，便于定位错误地址。</summary>
    public int ChunkMiB { get; set; } = 256;

    /// <summary>
    /// 块大小上限（MiB）。超过这个值就拒绝，而不是静默夹取或溢出：
    /// 引擎里 <c>ChunkMiB * 1024 * 1024</c> 一旦超出 int，4097 MiB 会回绕成 1 MiB
    /// 并通过 MemoryArena 的「≥1 MiB 且 32 字节倍数」契约——报告写 4097 MiB、
    /// 实际按 1 MiB 块跑，切片被夹到 1 MiB，整个压测退化成测缓存（CHANGELOG 1.11）。
    /// 2048 MiB 已是推荐值（≤128 MiB）的 16 倍，再大没有使用场景。
    /// </summary>
    public const int MaxChunkMiB = 2048;

    /// <summary>按时间跑的秒数。压测总是按时长运行，跑满即自然结束。</summary>
    public int DurationSeconds { get; set; } = 600;

    public StressProfile Profile { get; set; } = StressProfile.Quick;

    /// <summary>验收用：在第 1 块的第 1 个模式里故意写坏一个字节，验证报错链路。</summary>
    public bool InjectError { get; set; }

    /// <summary>
    /// 维护用：注入落在模式的第几段校验之前（1 起，默认 1）。
    ///
    /// 一个模式有几段就由哪一段来验，见 <c>StressEngine.SegmentCount</c>：
    /// 默认只验第 1 段是为了保持矩阵与 --inject-error 的历史语义；
    /// 其余段由 --segmenttest 对每个模式逐段遍历（矩阵只跑第 1 段，看不出后面几段坏没坏）。
    /// </summary>
    public int InjectSegment { get; set; } = 1;

    /// <summary>
    /// 累计错误数达到此值时请求停止压测。0 = 永不自动停止（默认）。
    /// 计数用引擎的原始错误累加值，与界面「错误数」、报告「错误数」同一口径；
    /// 因此受逐条上报上限（每块/模式 200 条）影响的是 CSV 明细行数，不是这个计数。
    /// </summary>
    public int StopOnErrors { get; set; }

    /// <summary>
    /// 保留时间测试（<see cref="PatternKind.Retention"/>）的静置秒数。
    ///
    /// 默认 300 与 MemTest86 的 BITFADESECS 默认一致，便于横向对照；
    /// 下限 180 也是照它的下限来的——低于 3 分钟时很多时序余量问题还没显形。
    /// 这个值只在跑 Retention 模式时有意义，其他模式忽略。
    /// </summary>
    public int RetentionSeconds { get; set; } = 300;

    /// <summary>维护用：--inject-fault 指定注入的故障类型。默认 ByteFlip（兼容 --inject-error 原语义）。</summary>
    public FaultKind FaultKind { get; set; } = FaultKind.ByteFlip;

    /// <summary>
    /// 自研压测结束后是否接着跑 y-cruncher 交叉验证。默认关闭——它要额外几十分钟，
    /// 不能因为「顺手」就让默认路径多花这么多时间。
    /// </summary>
    public bool CrossCheck { get; set; }

    /// <summary>
    /// 维护用：只跑指定的一个模式（空=按档位）。用于单独测量某个模式的吞吐与检测能力，
    /// 否则几个模式混在一起，说不清慢的是哪个。仅命令行自检使用，界面不暴露。
    /// </summary>
    public string? OnlyPattern { get; set; }

    /// <summary>
    /// 自定义模式下要跑的模式名（<see cref="StressProfile.Custom"/> 时生效）。
    /// 空列表直接抛 <see cref="ArgumentException"/>（见 <see cref="Patterns"/>）：不静默回退到全部模式，
    /// 避免用户一个都没勾却被迫跑含 Retention 的全部 8 种模式。
    /// </summary>
    public string[] CustomPatterns { get; set; } = Array.Empty<string>();

    public string[] Patterns => OnlyPattern is { Length: > 0 } one
        ? new[] { one }
        : Profile switch
        {
            // Quick 用共享列表但要拷贝一份：调用方（如 Metrics.ActivePatterns）会长期持有
            // 返回的数组，不能把静态可变数组直接交出去——此前每次访问都分配新数组，语义保持不变。
            // 缓存在实例上：Snapshot() 每 500 ms 读两次 Patterns，每次 Clone 都是白分配。
            // 返回同一份的约定是**只读**——调用方（Metrics/报告）只读长度与元素，不要改内容。
            StressProfile.Quick => _quickPatternsCache ??= (string[])QuickPatterns.Clone(),
            // 自定义一个都没勾：**抛异常**，不再静默回退到全部模式（2026-12-06 改）。
            //
            // 为什么改：静默回退意味着用户明明取消了所有勾选，跑的却是全部 8 种模式，
            // 其中包含 Retention——那意味着**静置 5 分钟起步**。用户以为「什么都没勾 =
            // 快速跑一下」，实际拿到的是最慢的那一档，而且界面上还写着「一个模式都没勾，
            // 将按全部模式运行」，等于把一个反直觉的行为写成了「规则」。
            //
            // 「没跑却显示通过」的危险性由**弹窗报错**接住：用户点了开始就得到明确提示，
            // 而不是跑完一��再告诉他「其实跑了全部」。
            StressProfile.Custom => CustomPatterns.Length > 0
                ? CustomPatterns
                : throw new ArgumentException(
                    "自定义模式下没有勾选任何测试模式。请至少勾选一种再开始测试。"),
            _ => AllPatterns
        };

    /// <summary>Quick 档返回给调用方的那份副本（见 <see cref="Patterns"/>），只读。</summary>
    private string[]? _quickPatternsCache;

    /// <summary>快速档的固定模式组合。界面预置与引擎解析共用这一份，避免两处列表漂移。</summary>
    internal static readonly string[] QuickPatterns =
    {
        "MovingInversion", "AddressAsData", "RandomFill"
    };

    /// <summary>全部 8 种模式。彻底档与自定义档的默认内容。</summary>
    public static readonly string[] AllPatterns =
    {
        "MovingInversion", "AddressAsData", "RandomFill", "BlockCopy",
        "WalkingOnes", "Checkerboard", "ModuloX", "Retention"
    };

    /// <summary>
    /// 冻结参数用的深拷贝：数组字段一并复制，改写原对象不再影响冻结值。
    /// 启动时调用一次，之后所有导出都读冻结值。
    /// </summary>
    public TestOptions Freeze()
    {
        var copy = (TestOptions)MemberwiseClone();
        copy.CustomPatterns = (string[])CustomPatterns.Clone();
        return copy;
    }

    /// <summary>
    /// 参数描述，**固定中文**。用于 run.log 与命令行自检——那两处的读者是开发者与 CI，
    /// 中英混排会让日志比对与 grep 断言失效。
    /// </summary>
    public string Describe()
    {
        string size = FixedMiB > 0 ? $"{FixedMiB} MiB" : $"{MemoryPercent:P0} 可用内存";
        // 给人看的描述用分钟（与界面输入单位一致）；引擎与命令行仍用秒。
        string dur = DurationSeconds >= 60 ? $"{DurationSeconds / 60} 分钟" : $"{DurationSeconds} 秒";
        string page4K = "4 KB 页";
        string actualSep = " | 实际模式 ";
        return DescribeCore(size, dur, page4K, actualSep,
            StopOnErrors > 0 ? $" | 错误达 {StopOnErrors} 自动停" : "",
            OnlyPattern != null && OnlyPattern.Equals("Retention", StringComparison.OrdinalIgnoreCase)
                ? $" | 静置 {RetentionSeconds}s" : "",
            InjectSegment > 1 ? $" | 注入第 {InjectSegment} 段" : "");
    }

    /// <summary>
    /// 与 <see cref="DescribeLocalized"/> 共用的骨架：只抽「何时追加哪一段」的判定条件与拼接顺序，
    /// 文案仍由两个公开方法各自给出——这样日志那份的固定中文逐字不变（CI grep 断言），
    /// 同时消除「改一处漏另一处」的平行分支。
    /// </summary>
    private string DescribeCore(string size, string dur, string page4K, string actualSep,
        string stop, string settle, string seg)
    {
        // 阈值停止为 0（默认）时不追加，保证既有日志与报告文本逐字不变。
        string actual = OnlyPattern != null || Profile == StressProfile.Custom || CustomPatterns.Length > 0
            ? actualSep + string.Join(",", Patterns)
            : "";
        return DescribeLine(size, dur, page4K, stop + settle + seg + actual);
    }

    private string DescribeLine(string size, string dur, string page4K, string suffix) =>
        $"{Profile} | {size} | 线程 {Threads} | 块 {ChunkMiB} MiB | {dur} | {page4K}{suffix}";

    /// <summary>
    /// 参数描述，**随界面语言**。只用于 report.md——报告是给用户看并往论坛/工单贴的，
    /// 英文界面下不该出现「4% 可用内存」这种中英混排。
    /// 与 <see cref="Describe"/> 分开而不是加参数：日志那份必须固定中文，
    /// 一个方法两个语义迟早有人传错布尔值。
    /// </summary>
    public string DescribeLocalized()
    {
        string size = FixedMiB > 0
            ? $"{FixedMiB} MiB"
            : UiLanguage.L("Opt.SizePercent", $"{MemoryPercent:P0}");
        string dur = DurationSeconds >= 60
            ? UiLanguage.L("Opt.Minutes", DurationSeconds / 60)
            : UiLanguage.L("Opt.Seconds", DurationSeconds);
        string stop = StopOnErrors > 0 ? UiLanguage.L("Opt.StopOnErrors", StopOnErrors) : "";
        string settle = OnlyPattern != null && OnlyPattern.Equals("Retention", StringComparison.OrdinalIgnoreCase)
            ? UiLanguage.L("Opt.Settle", RetentionSeconds) : "";
        // 判定条件与拼接顺序复用 DescribeCore，文案走本地化的 Opt.* 键。
        // 注意 Opt.Line 由语言包提供模板（可能含本地化字段名），这里不能复用写死的中文模板。
        string actual = OnlyPattern != null || Profile == StressProfile.Custom || CustomPatterns.Length > 0
            ? $" | {string.Join(",", Patterns)}"
            : "";
        return DescribeLocalizedLine(size, dur, stop + settle + actual);
    }

    private string DescribeLocalizedLine(string size, string dur, string suffix) =>
        UiLanguage.L("Opt.Line", Profile, size, Threads, ChunkMiB, dur, UiLanguage.L("Opt.Page4K")) + suffix;

    /// <summary>
    /// Retention 首轮完整覆盖（每 worker 分到块 × 2 个极性都静置满）所需的最小时长（秒）。
    /// CLI 自检与 GUI 共用同一份纯计算，避免「自检自动加长、界面按原分钟数跑成静置不足」两套标准。
    /// </summary>
    public static int ComputeRetentionMinimumBudget(int requestedSeconds, int settleSeconds, long estimatedBlocks, int threads)
    {
        threads = Math.Max(1, threads);
        long blocksPerWorker = Math.Max(1, (Math.Max(1, estimatedBlocks) + threads - 1) / threads);
        long perSettleBudget = (long)settleSeconds + Math.Max(30, settleSeconds / 4);
        long needed = blocksPerWorker * 2 * perSettleBudget + 60;
        long result = Math.Max(Math.Max(1, requestedSeconds), needed);
        return (int)Math.Clamp(result, 1, 2_592_000L);
    }
}
