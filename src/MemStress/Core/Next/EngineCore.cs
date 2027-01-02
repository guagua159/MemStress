using System.Diagnostics;

namespace MemStress.Core.Next;

/// <summary>
/// 新引擎骨架（阶段 2）：把状态机、Arena 生命周期、错误账本、指标与心跳契约组装在一起。
/// 本阶段与现有 StressEngine 并存，不接管 Start/模式热循环（热路径搬迁在阶段 3、门面接线在阶段 4）。
/// 门面只读状态统一从「当前 Phase / StopReason + 唯一 RunOutcome」读取，消除多 volatile bool 撕裂读。
/// </summary>
internal sealed class EngineCore
{
    /// <summary>停止时 Join 全部 worker 的全局默认预算（所有 worker 共用一份，不是每人 10 秒）。</summary>
    public static readonly TimeSpan DefaultStopJoinBudget = TimeSpan.FromSeconds(10);

    private readonly TestOptions _opt;
    private readonly EngineStateMachine _fsm = new();
    private readonly ErrorLedger _ledger;
    private readonly ArenaOwner _arenaOwner;
    private readonly Stopwatch _clock = new();

    private CancellationTokenSource? _cts;
    private int _ctsDisposed;

    /// <summary>仅测试与收尾断言用：CTS 是否已在确认全部 worker 退出后释放。</summary>
    internal bool CtsDisposed => Volatile.Read(ref _ctsDisposed) == 1;
    private IReadOnlyList<IWorkerHandle> _workers = Array.Empty<IWorkerHandle>();
    private readonly TimeSpan _stopJoinBudget;

    private long _bytesDone;
    private long _finalElapsedTicks;
    private int _retentionIncomplete;
    private int _workersWithBlocks;
    private int _workersWithFullPass;
    private int[] _passesPerWorker = Array.Empty<int>();
    private int[] _workerPatterns = Array.Empty<int>();
    private long[] _workerSettleDeadlines = Array.Empty<long>();

    private string _heartbeatDir = "";
    private int _beatState = (int)Heartbeat.State.Running;

    public event Action<MemoryError>? ErrorFound;
    public event Action<string>? StatusChanged;

    public EngineCore(TestOptions opt, TimeSpan? stopJoinBudget = null, Action? releaseArenaOverride = null)
    {
        _opt = opt;
        _stopJoinBudget = stopJoinBudget ?? DefaultStopJoinBudget;
        _ledger = new ErrorLedger(opt.StopOnErrors);
        _arenaOwner = new ArenaOwner(releaseOverride: releaseArenaOverride);

        _ledger.StopRequested += reason =>
        {
            _fsm.RequestStop(reason);
            SafeCancelCts();
        };
        _ledger.ErrorFound += err => ErrorFound?.Invoke(err);
        _ledger.StatusChanged += msg => StatusChanged?.Invoke(msg);
    }

    // ---- 生命周期与终态（门面只读属性全部从这里推导） ----

    public RunPhase Phase => _fsm.Phase;
    public RunOutcome? Outcome => _fsm.Outcome;
    public bool IsRunning => _fsm.IsRunning;
    public ArenaOwner ArenaOwner => _arenaOwner;
    public ErrorLedger Ledger => _ledger;
    public CancellationToken CancellationToken
    {
        get
        {
            var cts = _cts;
            if (cts == null) return CancellationToken.None;
            try { return cts.Token; } catch (ObjectDisposedException) { return CancellationToken.None; }
        }
    }

    public bool StoppedByErrorLimit
    {
        get
        {
            var o = Outcome;
            return o != null ? o.Kind == RunOutcomeKind.ErrorLimitReached : _fsm.StopReason == StopReason.ErrorLimitReached;
        }
    }

    public bool StoppedByWorkerFault
    {
        get
        {
            var o = Outcome;
            return o != null ? o.Kind == RunOutcomeKind.WorkerFaulted : _fsm.StopReason == StopReason.WorkerFaulted;
        }
    }

    public bool StopTimedOut => Outcome?.StopTimedOut ?? false;

    public bool RetentionCoverageIncomplete
    {
        get
        {
            var o = Outcome;
            return o != null ? o.RetentionIncomplete : Volatile.Read(ref _retentionIncomplete) > 0;
        }
    }

    public int RetentionIncompleteBlocks
    {
        get
        {
            var o = Outcome;
            return o != null ? o.RetentionIncompleteBlocks : Volatile.Read(ref _retentionIncomplete);
        }
    }

    public bool CoverageIncomplete
    {
        get
        {
            var o = Outcome;
            return o != null ? o.CoverageIncomplete : WorkersWithoutFullPass > 0;
        }
    }

    public int WorkersWithoutFullPass
    {
        get
        {
            var o = Outcome;
            return o != null ? o.WorkersWithoutFullPass
                : Math.Max(0, Volatile.Read(ref _workersWithBlocks) - Volatile.Read(ref _workersWithFullPass));
        }
    }

    public long TotalBytes => _arenaOwner.TotalBytes;
    public long Errors => _ledger.Errors;
    public long ReportedErrors => _ledger.ReportedErrors;
    public long DedupedErrors => _ledger.DedupedErrors;
    public long TruncatedErrors => _ledger.TruncatedErrors;
    public double ElapsedSeconds => _clock.Elapsed.TotalSeconds;
    public IReadOnlyList<MemoryError> FrozenSamples => _ledger.SamplesSnapshot();

    public int SlowestWorkerPasses
    {
        get
        {
            var arr = _passesPerWorker;
            int min = int.MaxValue;
            for (int i = 0; i < arr.Length; i++)
            {
                int cur = Volatile.Read(ref arr[i]);
                if (cur < min) min = cur;
            }
            return min == int.MaxValue ? 0 : min;
        }
    }

    // ---- 测试与后续接线用的内部入口 ----

    public void BeginAllocation()
    {
        _fsm.BeginAllocation();
        _ledger.Reset();
        Interlocked.Exchange(ref _bytesDone, 0);
        Interlocked.Exchange(ref _retentionIncomplete, 0);
        Interlocked.Exchange(ref _workersWithBlocks, 0);
        Interlocked.Exchange(ref _workersWithFullPass, 0);
        Interlocked.Exchange(ref _finalElapsedTicks, 0);
        Array.Clear(_passesPerWorker);
        Array.Fill(_workerPatterns, -1);
        Array.Clear(_workerSettleDeadlines);
        _cts = new CancellationTokenSource();
        Volatile.Write(ref _ctsDisposed, 0);
        _clock.Restart();
    }

    public void BeginRunning()
    {
        bool fromIdle = Phase == RunPhase.Idle;
        _fsm.BeginRunning();
        if (fromIdle || !_clock.IsRunning) _clock.Restart();
    }

    public void AttachArena(MemoryArena.Result arena) => _arenaOwner.AttachArena(arena);

    public void AttachWorkers(IReadOnlyList<IWorkerHandle> workers) => _workers = workers;

    public void ConfigureWorkerSlots(int workerCount)
    {
        _passesPerWorker = new int[workerCount];
        _workerPatterns = new int[workerCount];
        Array.Fill(_workerPatterns, -1);
        _workerSettleDeadlines = new long[workerCount];
    }

    public void RequestUserStop()
    {
        _fsm.RequestStop(StopReason.UserRequested);
        SafeCancelCts();
    }

    public void NotifyWorkerFault()
    {
        _fsm.RequestStop(StopReason.WorkerFaulted);
        SafeCancelCts();
    }

    /// <summary>分配失败回滚：进 Releasing → 释放已分配的部分块（或空）→ 终态 AllocationFailed。</summary>
    public RunOutcome CompleteAllocationFailure() => CompleteRun(RunOutcomeKind.AllocationFailed);

    public RunOutcome CompleteRun() => CompleteRun(null);

    private RunOutcome CompleteRun(RunOutcomeKind? forcedKind)
    {
        if (Phase == RunPhase.Terminal) return Outcome!;
        if (!_fsm.BeginReleasing())
            throw new InvalidOperationException($"当前状态 {Phase} 不能收尾");

        // 只有进入 Releasing 后才能走到这里。worker 未全退时 ArenaOwner 绝不释放内存。
        var rel = _arenaOwner.ReleaseIfSafe(_fsm, _workers, _stopJoinBudget);
        if (rel.AllWorkersExited) DisposeCtsSafely();
        // 未全退时：刻意保留 _cts 不 Dispose（残留 worker 仍要读它的 Token），Arena 留给进程退出回收。

        _clock.Stop();
        long elapsedTicks = _clock.Elapsed.Ticks;
        Interlocked.Exchange(ref _finalElapsedTicks, elapsedTicks);
        _ledger.FreezeSamples();

        long errors = _ledger.Errors;
        long reported = _ledger.ReportedErrors;
        long deduped = _ledger.DedupedErrors;
        long truncated = _ledger.TruncatedErrors;
        int retInc = Volatile.Read(ref _retentionIncomplete);
        int withoutFull = Math.Max(0, Volatile.Read(ref _workersWithBlocks) - Volatile.Read(ref _workersWithFullPass));
        bool retentionIncomplete = retInc > 0;
        bool coverageIncomplete = withoutFull > 0;
        bool stopTimedOut = !rel.AllWorkersExited;

        RunOutcomeKind kind = forcedKind ?? MapKind(_fsm.StopReason, retentionIncomplete, coverageIncomplete);

        // 与旧 Finish 一致：正常结束/用户停止/阈值停清掉心跳；worker 异常保留心跳供蓝屏/异常定位。
        if (_heartbeatDir.Length > 0 && kind != RunOutcomeKind.WorkerFaulted && rel.AllWorkersExited)
            Heartbeat.Clear(_heartbeatDir);

        return _fsm.EnterTerminal(() => new RunOutcome
        {
            Kind = kind,
            StopTimedOut = stopTimedOut,
            RetentionIncomplete = retentionIncomplete,
            RetentionIncompleteBlocks = retInc,
            CoverageIncomplete = coverageIncomplete,
            WorkersWithoutFullPass = withoutFull,
            Errors = errors,
            ReportedErrors = reported,
            DedupedErrors = deduped,
            TruncatedErrors = truncated,
            Elapsed = TimeSpan.FromTicks(elapsedTicks)
        });
    }

    private static RunOutcomeKind MapKind(StopReason reason, bool retentionIncomplete, bool coverageIncomplete) => reason switch
    {
        StopReason.WorkerFaulted => RunOutcomeKind.WorkerFaulted,
        StopReason.ErrorLimitReached => RunOutcomeKind.ErrorLimitReached,
        StopReason.UserRequested => RunOutcomeKind.UserRequested,
        _ => retentionIncomplete ? RunOutcomeKind.RetentionIncomplete
            : coverageIncomplete ? RunOutcomeKind.CoverageIncomplete
            : RunOutcomeKind.CompletedDuration
    };

    private void SafeCancelCts()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    private void DisposeCtsSafely()
    {
        try { _cts?.Dispose(); } catch (ObjectDisposedException) { }
        _cts = null;
        Volatile.Write(ref _ctsDisposed, 1);
    }

    // ---- 运行期事实上报（阶段 3 由 worker 调用） ----

    public void ReportError(MemoryError err)
    {
        // 终态已锁定后不再让账本偏离终态快照。
        if (Phase == RunPhase.Terminal) return;
        _ledger.Report(err);
    }
    public void AddBytesDone(long bytes) => Interlocked.Add(ref _bytesDone, bytes);
    public void MarkWorkerAssignedBlocks() => Interlocked.Increment(ref _workersWithBlocks);
    public void MarkWorkerCompletedFirstPass() => Interlocked.Increment(ref _workersWithFullPass);
    public void NotifyRetentionIncomplete(int blocks) => Interlocked.Add(ref _retentionIncomplete, blocks);

    public void SetWorkerProgress(int workerIndex, PatternKind? pattern, long settleDeadlineTimestamp = 0)
    {
        if ((uint)workerIndex >= (uint)_workerPatterns.Length) return;
        Volatile.Write(ref _workerPatterns[workerIndex], pattern.HasValue ? (int)pattern.Value : -1);
        Volatile.Write(ref _workerSettleDeadlines[workerIndex], settleDeadlineTimestamp);
    }

    public void CompleteWorkerPass(int workerIndex)
    {
        if ((uint)workerIndex >= (uint)_passesPerWorker.Length) return;
        Interlocked.Increment(ref _passesPerWorker[workerIndex]);
    }

    // ---- 心跳与 Snapshot：心跳只在块切换写、Finish 时 Clear，绝不在 Report 里写 ----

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

    private long PassEffectiveBytes()
    {
        int patternCount;
        try { patternCount = _opt.Patterns.Length; }
        catch (InvalidOperationException) { patternCount = 1; }
        return Math.Max(1, TotalBytes * patternCount);
    }

    public Metrics Snapshot()
    {
        bool active = IsRunning;
        var runningPatterns = new List<PatternKind>();
        bool settling = false;
        int settleRemaining = 0;
        if (active)
        {
            var pats = _workerPatterns;
            for (int i = 0; i < pats.Length; i++)
            {
                int p = Volatile.Read(ref pats[i]);
                if (p >= 0 && p <= (int)PatternKind.Retention)
                {
                    var k = (PatternKind)p;
                    if (!runningPatterns.Contains(k)) runningPatterns.Add(k);
                }
            }
            var deadlines = _workerSettleDeadlines;
            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < deadlines.Length; i++)
            {
                long leftTicks = Volatile.Read(ref deadlines[i]) - now;
                if (leftTicks <= 0) continue;
                settling = true;
                int sec = (int)Math.Ceiling(leftTicks / (double)Stopwatch.Frequency);
                if (sec > settleRemaining) settleRemaining = sec;
            }
        }
        return new Metrics
        {
            Elapsed = active ? _clock.Elapsed : TimeSpan.FromTicks(Volatile.Read(ref _finalElapsedTicks)),
            BytesDone = Interlocked.Read(ref _bytesDone),
            BytesTotal = PassEffectiveBytes(),
            Errors = Errors,
            SlowestWorkerPasses = SlowestWorkerPasses,
            RunningPatterns = runningPatterns.ToArray(),
            RetentionSettling = settling,
            RetentionSettleRemainingSeconds = settleRemaining
        };
    }
}
