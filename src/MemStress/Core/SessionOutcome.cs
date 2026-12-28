namespace MemStress.Core;

/// <summary>
/// 一轮压测的终态快照：**四个维度分开表达**，任何一处结论都不能由别的维度推断出来。
///
/// <list type="bullet">
/// <item><b>内存</b>：检出多少错误、覆盖是否完整（每个有任务的 worker 跑完首轮、Retention 每块每极性静置满）。</item>
/// <item><b>监控</b>：WHEA 事件日志是否可读、读到几条。「没看过」与「看过且无事件」必须分开。</item>
/// <item><b>外部</b>：交叉验证处于什么状态、是否通过、是否被用户取消。</item>
/// <item><b>执行完整性</b>：是否跑满、是否被阈值/异常/参数提前打断。</item>
/// </list>
///
/// **为什么要有它**：早先 GUI 与命令行自检各自拼一遍「是否完成」——
/// 自检用五个标志算 <c>Completed</c>，GUI 用 <c>_completedNaturally</c>，
/// 两边对同一轮会话可以得出不同结论。判定只在这里算一次，两条路径都从这里取值。
///
/// 「任一已知错误优先显示，缺证据单列」的规则由 <see cref="ReportWriter.VerdictKey"/> 承担，
/// 本类只负责如实取值，不做取舍。
/// </summary>
public sealed class SessionOutcome
{
    // ---------- 内存 ----------
    /// <summary>引擎原始错误总数（不受去重与 200 条上限影响）。</summary>
    public long ErrorCount { get; init; }
    /// <summary>实际逐条记录的条数。</summary>
    public long ReportedErrorCount { get; init; }
    /// <summary>因同 (块, 模式, 地址) 同轮重复被去重的条数。</summary>
    public long DedupedErrorCount { get; init; }
    /// <summary>因每 (块, 模式) 超过 200 条上限未逐条记录的条数。</summary>
    public long TruncatedErrorCount { get; init; }
    /// <summary>有 worker 未跑完首轮全部 (模式, 块)。</summary>
    public bool CoverageIncomplete { get; init; }
    /// <summary>有 Retention 块静置不足，未校验也未计入覆盖。</summary>
    public bool RetentionIncomplete { get; init; }
    /// <summary>静置不足的 Retention 块数。</summary>
    public int RetentionIncompleteBlocks { get; init; }
    /// <summary>最慢 worker 完成的整轮数。</summary>
    public int SlowestWorkerPasses { get; init; }

    // ---------- 监控 ----------
    /// <summary>事件日志是否可读。false 表示「没看过」，不能写成「无事件」。</summary>
    public bool WheaQueryable { get; init; }
    /// <summary>本轮捕获的 WHEA 事件条数。</summary>
    public int WheaEventCount { get; init; }

    // ---------- 外部 ----------
    /// <summary>交叉验证结果。未启用时为默认的 NotRequested。</summary>
    public CrossCheckResult CrossCheck { get; init; } = new();

    // ---------- 执行完整性 ----------
    /// <summary>因错误数达到阈值被自动停止。</summary>
    public bool StoppedByErrorLimit { get; init; }
    /// <summary>有 worker 抛异常中止。</summary>
    public bool WorkerFaulted { get; init; }
    /// <summary>被参数（如 --stop-on-first-error）主动提前打断。</summary>
    public bool InterruptedEarly { get; init; }

    /// <summary>
    /// 执行是否完整：跑满、没有阈值停止、没有 worker 异常、没有参数提前打断。
    /// **只表达「跑没跑完」，不表达「有没有错误」「监控是否可用」「外部是否通过」**——
    /// 那三项各有自己的字段，混在一起就会让「跑完了」被读成「没问题」。
    /// </summary>
    public bool ExecutionComplete =>
        !StoppedByErrorLimit && !WorkerFaulted && !InterruptedEarly;

    /// <summary>
    /// 内存覆盖是否完整：每个有任务的 worker 都跑完首轮，且没有静置不足的块。
    /// </summary>
    public bool MemoryCoverageComplete => !CoverageIncomplete && !RetentionIncomplete;

    /// <summary>
    /// 本轮是否跑满**且**覆盖完整。报告的 <c>Completed</c> 只能用这个值：
    /// 跑满但覆盖不完整（例如 Retention 静置不足）同样不算完成。
    /// </summary>
    public bool Completed => ExecutionComplete && MemoryCoverageComplete;

    /// <summary>
    /// 外部维度在收尾之后还会变（交叉验证从待执行 → 已完成）。
    /// 快照本身不可变，所以用这个方法换一份外部维度已更新的副本，
    /// 其余三个维度原样保留——仍然只有这一处在算终态。
    /// </summary>
    public SessionOutcome WithCrossCheck(CrossCheckResult crossCheck) =>
        new(this) { CrossCheck = crossCheck };

    public SessionOutcome() { }

    private SessionOutcome(SessionOutcome other)
    {
        ErrorCount = other.ErrorCount;
        ReportedErrorCount = other.ReportedErrorCount;
        DedupedErrorCount = other.DedupedErrorCount;
        TruncatedErrorCount = other.TruncatedErrorCount;
        CoverageIncomplete = other.CoverageIncomplete;
        RetentionIncomplete = other.RetentionIncomplete;
        RetentionIncompleteBlocks = other.RetentionIncompleteBlocks;
        SlowestWorkerPasses = other.SlowestWorkerPasses;
        WheaQueryable = other.WheaQueryable;
        WheaEventCount = other.WheaEventCount;
        CrossCheck = other.CrossCheck;
        StoppedByErrorLimit = other.StoppedByErrorLimit;
        WorkerFaulted = other.WorkerFaulted;
        InterruptedEarly = other.InterruptedEarly;
    }

    /// <summary>
    /// 从引擎与调用方提供的外部事实一次性取齐终态。
    /// 两条路径（GUI 与命令行自检）都必须经由这里，不得各自再拼一次。
    /// </summary>
    /// <param name="engine">已停止的引擎。</param>
    /// <param name="wheaQueryable">事件日志是否可读。</param>
    /// <param name="wheaEventCount">本轮捕获的 WHEA 事件条数。</param>
    /// <param name="crossCheck">交叉验证结果。</param>
    /// <param name="interruptedEarly">是否被参数主动提前打断。引擎停止等待超时（worker 未退完）也会并入此项，保证不会误判跑满。</param>
    public static SessionOutcome Capture(StressEngine engine, bool wheaQueryable, int wheaEventCount,
        CrossCheckResult? crossCheck = null, bool interruptedEarly = false)
    {
        var snap = engine.Snapshot();
        return new SessionOutcome
        {
            ErrorCount = snap.Errors,
            ReportedErrorCount = engine.ReportedErrors,
            DedupedErrorCount = engine.DedupedErrors,
            TruncatedErrorCount = engine.TruncatedErrors,
            CoverageIncomplete = engine.CoverageIncomplete,
            RetentionIncomplete = engine.RetentionCoverageIncomplete,
            RetentionIncompleteBlocks = engine.RetentionIncompleteBlocks,
            SlowestWorkerPasses = snap.SlowestWorkerPasses,
            WheaQueryable = wheaQueryable,
            WheaEventCount = wheaEventCount,
            CrossCheck = crossCheck ?? new CrossCheckResult(),
            StoppedByErrorLimit = engine.StoppedByErrorLimit,
            WorkerFaulted = engine.StoppedByWorkerFault,
            InterruptedEarly = interruptedEarly || engine.StopTimedOut
        };
    }
}
