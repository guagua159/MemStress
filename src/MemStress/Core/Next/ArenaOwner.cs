using System.Diagnostics;

namespace MemStress.Core.Next;

/// <summary>worker 存活与等待句柄抽象（仅停止/收尾路径使用，绝不进压测热路径）。</summary>
internal interface IWorkerHandle
{
    bool IsAlive { get; }
    bool Join(TimeSpan timeout);
}

internal sealed class ThreadWorkerHandle(Thread thread) : IWorkerHandle
{
    public bool IsAlive => thread.IsAlive;
    public bool Join(TimeSpan timeout) => thread.Join(timeout);
}

/// <summary>Arena 释放尝试的结果。</summary>
internal readonly record struct ArenaReleaseResult(bool AllWorkersExited, bool MemoryReleased, TimeSpan JoinElapsed);

/// <summary>
/// 拥有测试内存 Arena 的生命周期。两条铁律：
/// 1. 释放入口必须先由状态机进入 <see cref="RunPhase.Releasing"/>（由外部在调用前保证并在此强校验）。
/// 2. 只要还有 worker 未退出，就绝不调用释放委托 / VirtualFree——宁可留到进程退出由 OS 回收，
///    也不能把 worker 仍在读写的页解映射掉（use-after-free）。
/// Join 使用**全局统一截止时刻**，所有 worker 共享同一份预算，不随线程数线性相乘。
/// </summary>
internal sealed class ArenaOwner
{
    private MemoryArena.Result? _arena;
    private readonly Action? _releaseOverride;
    private int _releaseStarted;
    private int _releaseCompleted;

    public ArenaOwner(MemoryArena.Result? arena = null, Action? releaseOverride = null)
    {
        _arena = arena;
        _releaseOverride = releaseOverride;
    }

    public MemoryArena.Result? Arena => Volatile.Read(ref _arena);
    public long TotalBytes => Arena?.TotalBytes ?? 0;
    public bool MemoryReleased => Volatile.Read(ref _releaseCompleted) == 1;

    public void AttachArena(MemoryArena.Result arena) =>
        Volatile.Write(ref _arena, arena);

    /// <summary>
    /// 在 Releasing 状态下 Join 全部 worker 并在全部退出后释放一次内存。
    /// 超时未全退时不释放内存、返回 <see cref="ArenaReleaseResult.AllWorkersExited"/> = false，由调用方保留 Arena 且不 Dispose CTS。
    /// 本方法可重入：若首次因超时未释放，之后 worker 真正退出时可再次调用完成释放。
    /// </summary>
    public ArenaReleaseResult ReleaseIfSafe(
        EngineStateMachine fsm,
        IReadOnlyList<IWorkerHandle> workers,
        TimeSpan joinBudget)
    {
        if (fsm.Phase != RunPhase.Releasing)
            throw new InvalidOperationException($"只有进入 Releasing 状态才能释放 Arena（当前 {fsm.Phase}）");

        long start = Stopwatch.GetTimestamp();
        long deadline = start + (long)(joinBudget.TotalSeconds * Stopwatch.Frequency);
        foreach (var w in workers)
        {
            if (!w.IsAlive) continue;
            long remaining = deadline - Stopwatch.GetTimestamp();
            if (remaining <= 0) break;
            w.Join(TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency));
        }

        bool allExited = true;
        foreach (var w in workers)
        {
            if (w.IsAlive) { allExited = false; break; }
        }

        TimeSpan elapsed = Stopwatch.GetElapsedTime(start);
        if (!allExited)
            return new ArenaReleaseResult(false, false, elapsed);

        if (Interlocked.CompareExchange(ref _releaseStarted, 1, 0) == 0)
            ReleaseMemoryCore();

        Volatile.Write(ref _releaseCompleted, 1);
        return new ArenaReleaseResult(true, true, elapsed);
    }

    private void ReleaseMemoryCore()
    {
        if (_releaseOverride != null)
        {
            _releaseOverride();
            return;
        }

        // 先换出引用再释放块：并发 Snapshot() 只会看到 null（0 字节），不会枚举到清到一半的列表。
        var arena = Interlocked.Exchange(ref _arena, null);
        if (arena == null) return;
        foreach (var b in arena.Blocks)
            b.Release();
        arena.Blocks.Clear();
    }
}
