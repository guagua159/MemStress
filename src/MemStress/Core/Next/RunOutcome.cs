namespace MemStress.Core.Next;

/// <summary>
/// 引擎终态的不可变事实快照。由状态机在迁移到 <see cref="RunPhase.Terminal"/> 的唯一一处方法中
/// 构造并锁定一次，此后所有门面只读属性都从这一份记录读取，不再维护一组各自为政的 volatile bool。
/// </summary>
internal sealed record RunOutcome
{
    public RunOutcomeKind Kind { get; init; }

    /// <summary>停止预算耗尽后仍有 worker 未退出。此时 Arena 未释放、由进程退出回收。</summary>
    public bool StopTimedOut { get; init; }

    /// <summary>是否存在未完成静置覆盖的 Retention 块（与 Kind 独立，非自然完成时同样如实记录）。</summary>
    public bool RetentionIncomplete { get; init; }
    public int RetentionIncompleteBlocks { get; init; }

    /// <summary>是否存在未跑完首轮全部 (模式, 块) 的有任务 worker（与 Kind 独立记录）。</summary>
    public bool CoverageIncomplete { get; init; }
    public int WorkersWithoutFullPass { get; init; }

    /// <summary>原始错误真值（不受去重、200 条截断与阈值后丢弃影响）。</summary>
    public long Errors { get; init; }
    public long ReportedErrors { get; init; }
    public long DedupedErrors { get; init; }
    public long TruncatedErrors { get; init; }

    public TimeSpan Elapsed { get; init; }
}
