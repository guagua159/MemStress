namespace MemStress.Core;

/// <summary>
/// 运行调度与切片分发（提取自 StressEngine.cs 的 Start / WorkerLoop / RunOne / RunPattern / Beat 与测试接缝）。
/// 接线差异仅三处：
/// 1. Arena 挂在 <see cref="ArenaOwner"/>，worker 句柄同步交给 ArenaOwner 在 Releasing 统一 Join；
/// 2. 最后一个退出的 worker 只停表、置 _allWorkersExited（使 IsRunning 变 false）并按规则清心跳，
///    不在自身 finally 里调 CompleteRun（否则 Join 会等自己造成自等待超时）；Arena 释放与终态锁定由 Stop/CompleteRun 完成；
/// 3. worker 异常走 NotifyWorkerFault() 登记 StopReason.WorkerFaulted 到显式状态机。
/// </summary>
internal sealed unsafe partial class EngineCore : IDisposable
{
    internal static readonly long SliceBytes = ComputeSlice();

    private static long ComputeSlice()
    {
        long l3 = Native.LastLevelCacheBytes();
        long target = l3 > 0 ? l3 * ChunkSizing.SliceFactor : ChunkSizing.UnknownL3Bytes * ChunkSizing.SliceFactor;
        target = (target + (4L << 20) - 1) / (4L << 20) * (4L << 20);
        return Math.Clamp(target, (long)ChunkSizing.SliceMinMiB << 20, (long)ChunkSizing.SliceMaxMiB << 20);
    }

    private bool DurationReached() => _clock.Elapsed.TotalSeconds >= _opt.DurationSeconds;

    /// <summary>启动真实压测：分配 → Running → 后台 worker。参数错误与分配异常同步抛出并回滚到 Terminal。</summary>
    public void Start()
    {
        if (Phase != RunPhase.Idle)
            throw new InvalidOperationException("已在运行中或已终结");
        BeginAllocation();

        try
        {
            var plannedPatterns = _opt.Patterns.Select(Patterns.Parse).ToArray();

            long availBytes = (long)Native.AvailablePhysicalBytes();
            if (_opt.FixedMiB <= 0 && availBytes <= 0)
                StatusChanged?.Invoke(UiLanguage.L("Status.MemProbeFailed"));
            long target = _opt.FixedMiB > 0
                ? (long)_opt.FixedMiB * 1024 * 1024
                : (long)(availBytes * _opt.MemoryPercent);
            if (target < 256L * 1024 * 1024) target = 256L * 1024 * 1024;

            int threads = _opt.Threads > 0 ? _opt.Threads : Native.PhysicalCoreCount();
            int numa = Native.NumaNodeCount();
            if (_opt.ChunkMiB > TestOptions.MaxChunkMiB)
                throw new ArgumentOutOfRangeException(nameof(_opt.ChunkMiB), _opt.ChunkMiB,
                    $"块大小上限 {TestOptions.MaxChunkMiB} MiB，收到 {_opt.ChunkMiB} MiB");
            long chunkBytes = (long)_opt.ChunkMiB * 1024 * 1024;
            if (chunkBytes > target)
                throw new ArgumentOutOfRangeException(nameof(_opt.ChunkMiB), _opt.ChunkMiB,
                    $"块大小 {_opt.ChunkMiB} MiB 超过本次分配目标 {target / 1048576} MiB");

            StatusChanged?.Invoke(UiLanguage.L("Status.AllocatingDetail", target / 1048576, numa));
            var arena = MemoryArena.Allocate(target, (int)chunkBytes, numa,
                done => StatusChanged?.Invoke(UiLanguage.L("Status.AllocatedProgress", done / 1048576, target / 1048576)), _cts!.Token);
            AttachArena(arena);
            _cts.Token.ThrowIfCancellationRequested();

            threads = Math.Min(threads, Math.Max(1, arena.Blocks.Count));
            StatusChanged?.Invoke(UiLanguage.L("Status.AllocDoneStarting", arena.TotalBytes / 1048576, arena.Note, threads));

            ConfigureWorkerSlots(threads);
            BeginRunning();
            _threads = new Thread[threads];
            var startedHandles = new List<IWorkerHandle>(threads);
            int started = 0;
            try
            {
                for (int i = 0; i < threads; i++)
                {
                    _cts.Token.ThrowIfCancellationRequested();
                    int idx = i;
                    var t = new Thread(() => WorkerLoop(idx, plannedPatterns))
                    {
                        IsBackground = true,
                        Name = $"memstress-worker-{idx}",
                        Priority = ThreadPriority.AboveNormal
                    };
                    _threads[i] = t;
                    var handle = new ThreadWorkerHandle(t);
                    Interlocked.Increment(ref _workersAlive);
                    try { t.Start(); }
                    catch { Interlocked.Decrement(ref _workersAlive); throw; }
                    startedHandles.Add(handle);
                    started++;
                    AttachWorkers(startedHandles.ToArray());
                }
            }
            catch
            {
                try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
                if (Phase == RunPhase.Running) _fsm.RequestStop(StopReason.UserRequested);
                CompleteRun();
                throw;
            }
        }
        catch (OperationCanceledException) when (Phase != RunPhase.Terminal)
        {
            if (Outcome == null)
            {
                _fsm.RequestStop(StopReason.UserRequested);
                CompleteRun();
            }
            throw;
        }
        catch (Exception) when (Outcome == null)
        {
            if (Phase == RunPhase.Allocating || Phase == RunPhase.Running || Phase == RunPhase.Stopping)
                CompleteAllocationFailure();
            throw;
        }
    }

    /// <summary>非阻塞停止请求（仅取消令牌并登记用户停止意图，分配阶段用）。</summary>
    public void RequestStop() => RequestUserStop();

    /// <summary>
    /// 请求取消、在全局预算内 Join worker 并收尾到 Terminal：
    /// 全部退出才释放 Arena 并 Dispose CTS；超时未全退置 StopTimedOut 并保留内存与心跳。
    /// 若 worker 已自然跑完退出，保留其自然完成原因不被改写。
    /// </summary>
    public RunOutcome Stop()
    {
        SafeCancelCts();
        if (Phase == RunPhase.Idle)
            return Outcome ?? new RunOutcome { Kind = RunOutcomeKind.UserRequested };
        if (Phase == RunPhase.Terminal) return Outcome!;
        if (Volatile.Read(ref _allWorkersExited) == 0)
            RequestUserStop();
        return CompleteRun();
    }

    private static readonly TimeSpan LegacyStopJoinBudget = TimeSpan.FromSeconds(5);

    /// <summary>
    /// 与旧 StressEngine.Stop() 一致的停止：取消并全局预算 Join、停表清心跳，但**不释放 Arena、不强锁 Terminal**，
    /// 供门面在 Stop 后继续读 TotalBytes / Arena / Snapshot().BytesTotal 写报告；Arena 由 <see cref="Dispose"/> 释放。
    /// </summary>
    public void StopPreservingArena(TimeSpan? joinBudget = null)
    {
        SafeCancelCts();
        if (Phase == RunPhase.Idle || Phase == RunPhase.Terminal) return;
        if (Volatile.Read(ref _allWorkersExited) != 0)
        {
            OnAllWorkersExited();
            return;
        }
        RequestUserStop();
        double budgetSec = (joinBudget ?? LegacyStopJoinBudget).TotalSeconds;
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                        + (long)(budgetSec * System.Diagnostics.Stopwatch.Frequency);
        foreach (var t in _threads)
        {
            if (!t.IsAlive) continue;
            long remaining = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
            if (remaining <= 0) break;
            t.Join(TimeSpan.FromSeconds((double)remaining / System.Diagnostics.Stopwatch.Frequency));
        }
        if (AllThreadsExited())
            OnAllWorkersExited();
        else if (Interlocked.CompareExchange(ref _stopJoinTimedOut, 1, 0) == 0)
            StatusChanged?.Invoke(UiLanguage.L("Status.StopBudgetWait"));
    }

    private bool AllThreadsExited()
    {
        foreach (var t in _threads) if (t.IsAlive) return false;
        return true;
    }

    public void Dispose()
    {
        // 测试接缝（RunPatternForTest / RunInjectedForTest）不经过 Start 直接在 Idle 下使用，
        // 与旧 StressEngine.Dispose 一致：没有 worker 时不报错、不强迁终态。
        if (Phase == RunPhase.Idle)
        {
            SafeCancelCts();
            DisposeCtsSafely();
            return;
        }
        if (Phase != RunPhase.Terminal)
            StopPreservingArena();
        // worker 未全退绝不释放测试内存（不 Dispose CTS），留给进程退出回收。
        if (!AllThreadsExited())
        {
            StatusChanged?.Invoke(UiLanguage.L("Status.WorkerExit5s"));
            return;
        }
        if (Phase != RunPhase.Terminal)
            CompleteRun();
    }

    private void RunOne(PatternKind kind, MemoryBlock block, int pass, bool corrupt, int workerIndex, CancellationToken ct)
    {
        byte* p = block.Base;
        long len = block.Size;

        if (corrupt)
        {
            ArmFault(kind);
            try { RunPattern(kind, p, len, block, pass, workerIndex, ct); }
            finally { DisarmFault(); }
        }
        RunPattern(kind, p, len, block, pass, workerIndex, ct);
    }

    /// <summary>测试专用：对任意一段内存直接跑一个模式（不分配、不切片、不记进度）。</summary>
    internal void RunPatternForTest(PatternKind kind, byte* p, long len, MemoryBlock block, int pass)
    {
        if (kind == PatternKind.Retention)
        {
            WriteRetentionPattern(p, len, 0x55, 0xAA);
            VerifyRetentionPattern(p, len, 0x55, 0xAA, block, pass, CancellationToken.None, this);
            return;
        }
        RunPattern(kind, p, len, block, pass, workerIndex: 1, CancellationToken.None);
    }

    /// <summary>测试专用：对一个块跑一次「写入 → 注入 → 校验」，返回本次检出的原始错误条数增量。</summary>
    internal long RunInjectedForTest(PatternKind kind, MemoryBlock block, int segment)
    {
        int prevSegment = _opt.InjectSegment;
        _opt.InjectSegment = segment;
        long before = Errors;
        try
        {
            ArmFault(kind);
            RunPattern(kind, block.Base, block.Size, block, pass: 1, workerIndex: 1, CancellationToken.None);
        }
        finally { DisarmFault(); _opt.InjectSegment = prevSegment; }
        return Errors - before;
    }

    private void RunPattern(PatternKind kind, byte* p, long len, MemoryBlock block, int pass, int workerIndex, CancellationToken ct)
    {
        long done = 0;
        long slice = SliceBytes;
        while (done < len)
        {
            ct.ThrowIfCancellationRequested();
            long n = Math.Min(slice, len - done);
            switch (kind)
            {
                case PatternKind.MovingInversion: MovingInversion(p + done, n, block, pass, ct, this); break;
                case PatternKind.AddressAsData: AddressAsData(p + done, n, block, pass, ct, this); break;
                case PatternKind.RandomFill: RandomFill(p + done, n, block, pass, ct, this); break;
                case PatternKind.BlockCopy: BlockCopyTest(p + done, n, block, pass, ct, this); break;
                case PatternKind.WalkingOnes: WalkingOnes(p + done, n, block, pass, ct, this); break;
                case PatternKind.Checkerboard: Checkerboard(p + done, n, block, pass, ct, this); break;
                case PatternKind.ModuloX: ModuloX(p + done, n, block, pass, ct, this); break;
                case PatternKind.RandomAddr: RandomAddrTestPattern(p + done, n, block, pass, ct, this); break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind,
                        $"未定义或不能走切片 RunPattern 的模式：{kind}");
            }
            done += n;
            Interlocked.Add(ref _bytesDone, n);
        }
    }

    private void Beat(int workerIndex, int pass, PatternKind pat, int blockIndex, CancellationToken ct, bool force = false)
    {
        if (workerIndex != 0 || HeartbeatDir.Length == 0) return;
        if (!force)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Volatile.Read(ref _lastBeatTicks);
            if (now - last < System.Diagnostics.Stopwatch.Frequency) return;
            Volatile.Write(ref _lastBeatTicks, now);
        }
        Heartbeat.Write(HeartbeatDir, new Heartbeat.Beat(
            DateTime.Now, pass, Patterns.Name(pat), blockIndex, 0,
            (Heartbeat.State)Volatile.Read(ref _beatState)));
    }

    // ---- 心跳（与 WorkerLoop 共用节流 _lastBeatTicks 与 _beatState） ----
    public string HeartbeatDir
    {
        get => _heartbeatDir;
        set => _heartbeatDir = value ?? "";
    }

    public void SetBeatState(Heartbeat.State state) => Volatile.Write(ref _beatState, (int)state);

    /// <summary>每块切换调用一次（写一次原子心跳文件）。</summary>
    public void NotifyBlockSwitch(int pass, PatternKind pattern, int blockIndex)
    {
        if (_heartbeatDir.Length == 0) return;
        Heartbeat.Write(_heartbeatDir, new Heartbeat.Beat(
            DateTime.Now, pass, Patterns.Name(pattern), blockIndex, 0,
            (Heartbeat.State)Volatile.Read(ref _beatState)));
    }
}
