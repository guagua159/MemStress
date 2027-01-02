namespace MemStress.Core;

/// <summary>
/// 按引擎实例隔离的错误账本。去重字典、每 (块, 模式) 计数、冻结样本全部挂在实例上，
/// 绝不使用 static 共享（否则 --segmenttest 新建引擎复用同地址会把第二次注入去重成 0 条）。
///
/// 四个计数口径严格分离（与旧引擎一致，供 SessionOutcome 直接消费）：
/// Errors = 原始真值；ReportedErrors = 逐条上报；DedupedErrors = 同轮同地址重复；
/// TruncatedErrors = 同 (块, 模式) 超过 <see cref="MaxReportsPerScope"/> 条未逐条记录。
/// 本类**绝不写心跳文件**：Report 热路径里没有文件 I/O。
/// </summary>
internal sealed class ErrorLedger
{
    internal const int MaxReportsPerScope = 200;
    private const int MaxTrackedAddrs = 1_000_000;

    private readonly int _stopOnErrors;
    private readonly bool _stopOnFirstError;
    private readonly int _sampleCap;

    private readonly object _gate = new();
    private readonly Dictionary<(int Block, string Pattern), int> _reportedPerScope = new();
    private readonly Dictionary<(int Block, string Pattern, ulong Address), int> _reportedAddrs = new();
    private readonly List<MemoryError> _samples = new();
    private MemoryError[]? _frozenSamples;

    private long _errors;
    private long _reportedErrors;
    private long _dedupedErrors;
    private long _truncatedErrors;
    private int _stopTriggered;

    /// <summary>触发错误上限/首错即停时回调（携带 StopReason.ErrorLimitReached），由外层迁移状态机与取消 CTS。</summary>
    public event Action<StopReason>? StopRequested;
    public event Action<MemoryError>? ErrorFound;
    public event Action<string>? StatusChanged;

    public ErrorLedger(int stopOnErrors = 0, bool stopOnFirstError = false, int sampleCap = 5000)
    {
        _stopOnErrors = stopOnErrors;
        _stopOnFirstError = stopOnFirstError;
        _sampleCap = Math.Max(0, sampleCap);
    }

    public long Errors => Interlocked.Read(ref _errors);
    public long ReportedErrors => Interlocked.Read(ref _reportedErrors);
    public long DedupedErrors => Interlocked.Read(ref _dedupedErrors);
    public long TruncatedErrors => Interlocked.Read(ref _truncatedErrors);

    /// <summary>已触发错误阈值停止门闩。置位后新到的错误不再计数也不再逐条上报。</summary>
    public bool StopTriggered => Volatile.Read(ref _stopTriggered) != 0;

    public void Reset()
    {
        lock (_gate)
        {
            _reportedPerScope.Clear();
            _reportedAddrs.Clear();
            _samples.Clear();
            _frozenSamples = null;
        }
        Interlocked.Exchange(ref _errors, 0);
        Interlocked.Exchange(ref _reportedErrors, 0);
        Interlocked.Exchange(ref _dedupedErrors, 0);
        Interlocked.Exchange(ref _truncatedErrors, 0);
        Volatile.Write(ref _stopTriggered, 0);
    }

    /// <summary>记录一次检出。返回 true 表示本条被逐条上报（触发 ErrorFound）。</summary>
    public bool Report(MemoryError err)
    {
        int limit = _stopOnErrors;
        if (Volatile.Read(ref _stopTriggered) != 0) return false;

        long total = Interlocked.Increment(ref _errors);
        bool hitStop = (limit > 0 && total >= limit) || _stopOnFirstError;
        if (hitStop && Interlocked.CompareExchange(ref _stopTriggered, 1, 0) == 0)
            StopRequested?.Invoke(StopReason.ErrorLimitReached);

        var key = (err.BlockIndex, err.Pattern);
        var addrKey = (err.BlockIndex, err.Pattern, err.AbsoluteAddress);
        bool firstForAddr;
        int n;
        lock (_gate)
        {
            _reportedPerScope.TryGetValue(key, out n);
            _reportedPerScope[key] = ++n;

            // 同一 (块, 模式, 地址) 同轮去重；跨轮再发现视为间歇故障新证据重新上报。
            firstForAddr = !_reportedAddrs.TryGetValue(addrKey, out int lastPass) || lastPass != err.Pass;
            if (firstForAddr && _reportedAddrs.Count < MaxTrackedAddrs)
                _reportedAddrs[addrKey] = err.Pass;
        }

        if (!firstForAddr)
        {
            Interlocked.Increment(ref _dedupedErrors);
            return false;
        }

        if (n <= MaxReportsPerScope)
        {
            lock (_gate)
            {
                if (_frozenSamples == null && _samples.Count < _sampleCap)
                    _samples.Add(err);
            }
            Interlocked.Increment(ref _reportedErrors);
            ErrorFound?.Invoke(err);
            return true;
        }

        Interlocked.Increment(ref _truncatedErrors);
        if (n == MaxReportsPerScope + 1)
            StatusChanged?.Invoke(UiLanguage.L("Status.ScopeErrorCap", err.BlockIndex, err.Pattern, MaxReportsPerScope));
        return false;
    }

    /// <summary>终态收尾时冻结样本列表，之后不再增长；与 UI 的 5000 条滚动裁剪完全解耦。</summary>
    public IReadOnlyList<MemoryError> FreezeSamples()
    {
        lock (_gate)
        {
            return _frozenSamples ??= _samples.ToArray();
        }
    }

    public IReadOnlyList<MemoryError> SamplesSnapshot()
    {
        lock (_gate)
        {
            return _frozenSamples ?? _samples.ToArray();
        }
    }
}
