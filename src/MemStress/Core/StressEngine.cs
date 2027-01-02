namespace MemStress.Core;

/// <summary>
/// 压测引擎对外薄门面：公共 API、内部测试接缝与报告读取契约保持不变，
/// 实现全部委托给 <see cref="EngineCore"/>（状态机、ArenaOwner、ErrorLedger 与模式内核）。
/// 生命周期与旧版一致：Stop() 停表并清心跳但保留 Arena 供报告读取；Dispose() 才释放 Arena 与 CTS。
/// </summary>
public sealed unsafe class StressEngine : IDisposable
{
    private readonly TestOptions _opt;
    private EngineCore _core;
    private string _heartbeatDir = "";
    private TimeSpan? _settleSleepForTests;

    public event Action<MemoryError>? ErrorFound;
    public event Action<string>? StatusChanged;

    public StressEngine(TestOptions opt)
    {
        _opt = opt;
        _core = CreateCore();
    }

    private EngineCore CreateCore()
    {
        var core = new EngineCore(_opt)
        {
            HeartbeatDir = _heartbeatDir,
            SettleSleepForTests = _settleSleepForTests
        };
        core.ErrorFound += e => ErrorFound?.Invoke(e);
        core.StatusChanged += s => StatusChanged?.Invoke(s);
        return core;
    }

    public MemoryArena.Result? Arena => _core.ArenaOwner.Arena;
    public bool IsRunning => _core.IsRunning;
    public long TotalBytes => _core.TotalBytes;
    public long Errors => _core.Errors;
    public long ReportedErrors => _core.ReportedErrors;
    public long DedupedErrors => _core.DedupedErrors;
    public long TruncatedErrors => _core.TruncatedErrors;
    public bool StoppedByErrorLimit => _core.StoppedByErrorLimit;
    public bool StoppedByWorkerFault => _core.StoppedByWorkerFault;
    public bool RetentionCoverageIncomplete => _core.RetentionCoverageIncomplete;
    public int RetentionIncompleteBlocks => _core.RetentionIncompleteBlocks;
    public bool CoverageIncomplete => _core.CoverageIncomplete;
    public int WorkersWithoutFullPass => _core.WorkersWithoutFullPass;
    public int SlowestWorkerPasses => _core.SlowestWorkerPasses;
    public bool StopTimedOut => _core.StopTimedOut;
    public long IntermittentApplied => _core.IntermittentApplied;
    public long IntermittentSkipped => _core.IntermittentSkipped;

    public const int RetentionMinSeconds = EngineCore.RetentionMinSeconds;
    public const int RetentionMaxSeconds = EngineCore.RetentionMaxSeconds;
    internal static readonly long SliceBytes = EngineCore.SliceBytes;
    internal double ElapsedSeconds => _core.ElapsedSeconds;

    public string HeartbeatDir
    {
        get => _heartbeatDir;
        set
        {
            _heartbeatDir = value ?? "";
            _core.HeartbeatDir = _heartbeatDir;
        }
    }

    internal TimeSpan? SettleSleepForTests
    {
        get => _settleSleepForTests;
        set
        {
            _settleSleepForTests = value;
            _core.SettleSleepForTests = value;
        }
    }

    internal IEngineClock ClockForTests
    {
        get => _core.ClockForTests;
        set => _core.ClockForTests = value;
    }

    internal void SetBeatState(Heartbeat.State s) => _core.SetBeatState(s);

    public Metrics Snapshot() => _core.Snapshot();

    public void Start()
    {
        if (_core.IsRunning)
            throw new InvalidOperationException("已在运行中");
        // EngineCore 状态机单次运行；门面保留旧 StressEngine 允许同一实例再次 Start 的语义。
        if (_core.Phase != RunPhase.Idle)
        {
            _core.Dispose();
            _core = CreateCore();
        }
        _core.Start();
    }

    /// <summary>取消、在全局预算内 Join 并停表；不释放 Arena（报告仍需读 TotalBytes / AllocationKind）。</summary>
    public void Stop() => _core.StopPreservingArena();

    public void RequestStop() => _core.RequestStop();

    public void Dispose() => _core.Dispose();

    // ---- 内部测试接缝（薄委托到 EngineCore，保持签名不变） ----

    internal void RunPatternForTest(PatternKind kind, byte* p, long len, MemoryBlock block, int pass)
    {
        EnsureIdleCore();
        _core.RunPatternForTest(kind, p, len, block, pass);
    }

    internal long RunInjectedForTest(PatternKind kind, MemoryBlock block, int segment)
    {
        EnsureIdleCore();
        return _core.RunInjectedForTest(kind, block, segment);
    }

    private void EnsureIdleCore()
    {
        if (_core.Phase != RunPhase.Idle)
        {
            _core.Dispose();
            _core = CreateCore();
        }
    }

    internal static (byte Even, byte Odd) RetentionBlockPolarity(int blockIndex, int pass) =>
        EngineCore.RetentionBlockPolarity(blockIndex, pass);

    internal static bool ShouldStartRetentionDwell(double remainingSeconds, double dwellSeconds) =>
        EngineCore.ShouldStartRetentionDwell(remainingSeconds, dwellSeconds);

    internal static ulong ComputeRandomSeed(long blockIndex, int pass, long sliceOffset) =>
        EngineCore.ComputeRandomSeed(blockIndex, pass, sliceOffset);

    internal static int SegmentCount(PatternKind kind) => EngineCore.SegmentCount(kind);

    // 保留私有静态名称与末参 StressEngine 形状：WalkingOnesFirstReadTests 通过反射按此签名调用。
    private static void WalkSet(byte* p, long bytes, byte expected, byte next,
        MemoryBlock block, int pass, CancellationToken ct, StressEngine owner) =>
        EngineCore.WalkSet(p, bytes, expected, next, block, pass, ct, owner._core);
}
