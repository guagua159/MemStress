namespace MemStress.Core.Next;

/// <summary>
/// 显式状态机：非热路径（每次运行仅迁移几次），用一把短锁串行化迁移；
/// 读取侧（Phase / Outcome / StopReason）全部无锁读单一引用或整数，不撕裂。
/// </summary>
internal sealed class EngineStateMachine
{
    private readonly object _gate = new();
    private int _phase = (int)RunPhase.Idle;
    private RunOutcome? _outcome;
    private int _stopReason = (int)StopReason.None;

    public RunPhase Phase => (RunPhase)Volatile.Read(ref _phase);
    public RunOutcome? Outcome => Volatile.Read(ref _outcome);
    public StopReason StopReason => (StopReason)Volatile.Read(ref _stopReason);

    /// <summary>测试是否仍在推进中（分配、运行或等待停止）；进入 Releasing 后视为正在收尾。</summary>
    public bool IsRunning => Phase is RunPhase.Allocating or RunPhase.Running or RunPhase.Stopping;

    public void BeginAllocation()
    {
        lock (_gate)
        {
            RequirePhase(RunPhase.Idle);
            _stopReason = (int)StopReason.None;
            _outcome = null;
            Volatile.Write(ref _phase, (int)RunPhase.Allocating);
        }
    }

    /// <summary>分配完成进入 Running；Idle 直接调用用于测试或预绑定外部 Arena 的场景。</summary>
    public void BeginRunning()
    {
        lock (_gate)
        {
            if (Phase is not (RunPhase.Allocating or RunPhase.Idle))
                throw new InvalidOperationException($"当前状态 {Phase} 不能进入 Running");
            Volatile.Write(ref _phase, (int)RunPhase.Running);
        }
    }

    /// <summary>
    /// 登记停止意图并（若仍在 Allocating/Running）迁移到 Stopping。已是 Stopping/Releasing 时不倒退。
    /// 返回 true 表示当前尚未 Terminal。
    /// </summary>
    public bool RequestStop(StopReason reason)
    {
        if (reason == StopReason.None) throw new ArgumentOutOfRangeException(nameof(reason));
        lock (_gate)
        {
            if (Phase == RunPhase.Terminal) return false;
            if ((int)reason > Volatile.Read(ref _stopReason))
                Volatile.Write(ref _stopReason, (int)reason);
            if (Phase is RunPhase.Allocating or RunPhase.Running)
                Volatile.Write(ref _phase, (int)RunPhase.Stopping);
            return true;
        }
    }

    /// <summary>进入 Releasing（worker Join 与 Arena 释放的唯一合法前序状态）。</summary>
    public bool BeginReleasing()
    {
        lock (_gate)
        {
            if (Phase == RunPhase.Releasing) return true;
            if (Phase is not (RunPhase.Allocating or RunPhase.Running or RunPhase.Stopping))
                return false;
            Volatile.Write(ref _phase, (int)RunPhase.Releasing);
            return true;
        }
    }

    /// <summary>
    /// 唯一构造并锁定 <see cref="RunOutcome"/> 的地方。只允许从 Releasing 进入；
    /// 从 Allocating 直接进入仅用于「未产生任何 worker 与 Arena」的分配失败快速回滚。
    /// 并发或重复调用幂等返回首次锁定的那份 Outcome，绝不二次改写。
    /// </summary>
    public RunOutcome EnterTerminal(Func<RunOutcome> outcomeFactory)
    {
        lock (_gate)
        {
            if (Phase == RunPhase.Terminal) return _outcome!;
            if (Phase == RunPhase.Allocating)
            {
                var fast = outcomeFactory();
                if (fast.Kind != RunOutcomeKind.AllocationFailed)
                    throw new InvalidOperationException($"Allocating 直接终结的原因必须是 AllocationFailed，收到 {fast.Kind}");
                Volatile.Write(ref _outcome, fast);
                Volatile.Write(ref _phase, (int)RunPhase.Terminal);
                return fast;
            }
            if (Phase != RunPhase.Releasing)
                throw new InvalidOperationException($"当前状态 {Phase} 不能进入 Terminal（须先进入 Releasing）");

            var outcome = outcomeFactory();
            Volatile.Write(ref _outcome, outcome);
            Volatile.Write(ref _phase, (int)RunPhase.Terminal);
            return outcome;
        }
    }

    private void RequirePhase(RunPhase expected)
    {
        if (Phase != expected)
            throw new InvalidOperationException($"当前状态 {Phase}，期望 {expected}");
    }
}
