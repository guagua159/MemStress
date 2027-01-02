namespace MemStress.Core.Next;

/// <summary>
/// 新引擎生命周期的显式状态。单实例单向流转，进入 <see cref="Terminal"/> 后不再迁移。
/// Idle → Allocating → Running → Stopping → Releasing → Terminal
/// （Allocating 分配失败可走 Releasing 回滚或直接进入 Terminal）。
/// </summary>
internal enum RunPhase
{
    Idle = 0,
    Allocating = 1,
    Running = 2,
    Stopping = 3,
    Releasing = 4,
    Terminal = 5
}

/// <summary>终态原因分类。只描述执行层为什么停，不替代报告层 SessionOutcome 的四维度结论。</summary>
internal enum RunOutcomeKind
{
    CompletedDuration,
    UserRequested,
    ErrorLimitReached,
    WorkerFaulted,
    RetentionIncomplete,
    CoverageIncomplete,
    AllocationFailed
}

/// <summary>运行中的停止意图。数值即优先级：高优先级意图可覆盖低优先级（WorkerFaulted 永不被用户停止掩盖）。</summary>
internal enum StopReason
{
    None = 0,
    UserRequested = 1,
    ErrorLimitReached = 2,
    WorkerFaulted = 3
}
