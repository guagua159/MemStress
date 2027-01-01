using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;

namespace MemStress.Core;

/// <summary>
/// 压测引擎。每块内存常驻不释放（不换页才测得准），
/// worker 线程按块编号交错分片，块内按模式顺序跑，任何不一致都进错误队列。
/// </summary>
public sealed unsafe partial class StressEngine : IDisposable
{
    private readonly TestOptions _opt;
    private CancellationTokenSource? _cts;
    private Thread[] _threads = Array.Empty<Thread>();
    private MemoryArena.Result? _arena;
    private volatile bool _running;
    private long _bytesDone;
    private long _errors;
    /// <summary>实际逐条上报（触发 <see cref="ErrorFound"/>）的条数。</summary>
    private long _reportedErrors;
    /// <summary>因「同 (块, 模式, 地址) 同轮重复」被去重、未逐条上报的条数。</summary>
    private long _dedupedErrors;
    /// <summary>因「同 (块, 模式) 超过 <see cref="MaxReportsPerScope"/> 条」未逐条上报的条数。</summary>
    private long _truncatedErrors;
    /// <summary>还在跑的 worker 数。最后一个退出的负责收尾，让「自然跑完」与「手动停止」走同一套结束逻辑。</summary>
    private int _workersAlive;
    private readonly System.Diagnostics.Stopwatch _clock = new();
    private TimeSpan _finalElapsed;
    /// <summary>
    /// 本次停止是否由「错误数达到上限」触发。只增不减：一旦置位，界面层据此把收尾原因
    /// 写成「错误数达到上限 N，自动停止」，而不能记成「全部轮次完成 / 时长到」。
    /// 用 int 而非 bool，是为了能用 Interlocked.CompareExchange 做「只有第一次跨越阈值才触发取消」的门闩。
    /// </summary>
    private int _stoppedByErrorLimit;
    /// <summary>
    /// 本次停止是否由 worker 抛异常触发（只增不减）。与 <see cref="_stoppedByErrorLimit"/>
    /// 同样的门闩写法。界面层与自检必须像判阈值一样先判它，否则一次异常中止会被
    /// 写成「时长到 / 全部完成」——把中止说成通过。
    /// </summary>
    private int _stoppedByWorkerFault;
    /// <summary>
    /// 本轮因静置预算不足而**未覆盖**的 Retention 块数。只增不减。
    /// 静置不足的块不校验、不计入读写量；只要它大于 0，本次结果就不能判成完整通过。
    /// </summary>
    private int _retentionIncomplete;
    /// <summary>本轮真正分到内存块的 worker 数（空 worker 不算）。</summary>
    private int _workersWithBlocks;
    /// <summary>本轮已跑完「首轮全部 (模式, 块)」的 worker 数。</summary>
    private int _workersWithFullPass;
    /// <summary>每个 worker 已完成的整轮数（按 worker 下标）。</summary>
    private int[] _passesPerWorker = Array.Empty<int>();
    /// <summary>每个 worker 当前正在跑的模式（PatternKind 整数值，-1 = 空闲/未在跑块）。
    /// 只在每个 (模式, 块) 开始前写一次，块粒度，不进切片热循环。</summary>
    private int[] _workerPatterns = Array.Empty<int>();
    /// <summary>每个 worker 当前 Retention 静置截止的 Stopwatch 时间戳（0 = 未在静置）。
    /// 用单调时钟而不是 DateTime，避免改系统时间/NTP 校时让倒计时跳变。</summary>
    private long[] _workerSettleDeadlines = Array.Empty<long>();
    private readonly object _reportLock = new();
    private readonly Dictionary<(int, string), int> _reportedPerScope = new();
    /// <summary>已逐条上报过的 (块, 模式, 绝对地址)，用于跨轮去重。</summary>
    private readonly Dictionary<(int, string, ulong), int> _reportedAddrs = new();
    private const int MaxReportsPerScope = 200;
    /// <summary>
    /// 跨轮去重字典的容量上限。它只在 Start() 清空，运行期只增不减；
    /// 大面积真实故障下条目数上界 = 故障地址数（32 GiB arena 可达数十亿），
    /// 会把内存吃光并让每次 Report 的锁内工作持续变慢。到上限后不再登记新地址，
    /// 新地址按「首次」处理——宁可多记一条证据，也不漏记。
    /// 100 万条约占 97 MiB（2026-12-28 实测：Dictionary&lt;(int,string,ulong),int&gt; 的 key 含
    /// 字符串分配，每条目实际开销高于早期按值元组估的 60 MiB），远大于正常故障场景，
    /// 又远小于 OOM。到上限后不再登记新地址，新地址按「首次」处理——宁可多记一条证据，也不漏记。
    /// </summary>
    private const int MaxTrackedAddrs = 1_000_000;

    public event Action<MemoryError>? ErrorFound;
    public event Action<string>? StatusChanged;

    // 指标不推送、只轮询：界面用 500ms 的 DispatcherTimer 调 Snapshot() 取数。
    // 早期这里有个从不触发的 MetricsUpdated 事件（CS0067），留着会让接手者
    // 以为存在推送机制而去找订阅点，故删除。

    public MemoryArena.Result? Arena => _arena;
    public bool IsRunning => _running;
    public long TotalBytes => _arena?.TotalBytes ?? 0;
    public long Errors => Interlocked.Read(ref _errors);

    /// <summary>实际逐条上报的条数（受同轮地址去重与每范围 200 条上限影响）。</summary>
    public long ReportedErrors => Interlocked.Read(ref _reportedErrors);

    /// <summary>因同 (块, 模式, 地址) 同轮重复被去重的条数。</summary>
    public long DedupedErrors => Interlocked.Read(ref _dedupedErrors);

    /// <summary>因每 (块, 模式) 超过 200 条上限而未逐条记录的条数。</summary>
    public long TruncatedErrors => Interlocked.Read(ref _truncatedErrors);

    /// <summary>
    /// 本次停止是否由错误阈值触发。界面层必须在「引擎已停但用户没点停止」的分支里先判断它，
    /// 否则阈值停止会被当成自然跑完，报告里出现「全部轮次完成」——把中止说成通过。
    /// </summary>
    public bool StoppedByErrorLimit => Volatile.Read(ref _stoppedByErrorLimit) != 0;

    /// <summary>
    /// 本次停止是否由 worker 抛异常触发。界面层与自检必须在「引擎已停但用户没点停止」的
    /// 分支里先判断它（与 <see cref="StoppedByErrorLimit"/> 同等地位），否则异常中止会被
    /// 写成「时长到 / 全部完成」——把中止说成通过。
    /// </summary>
    public bool StoppedByWorkerFault => Volatile.Read(ref _stoppedByWorkerFault) != 0;

    /// <summary>
    /// 本轮是否存在静置不足、未完成覆盖的 Retention 块。调用方必须像判
    /// <see cref="StoppedByWorkerFault"/> 一样先判它，否则一次没静置的 Retention
    /// 会被写成「时长到 / 通过」。
    /// </summary>
    public bool RetentionCoverageIncomplete => Volatile.Read(ref _retentionIncomplete) != 0;

    /// <summary>本轮静置不足的 Retention 块数（0 = 全部静置完整）。</summary>
    public int RetentionIncompleteBlocks => Volatile.Read(ref _retentionIncomplete);

    /// <summary>
    /// 本轮是否有分到内存块的 worker 还没跑完首轮全部 (模式, 块)。
    /// 只跑了几个切片就被时长或停止打断的测试，覆盖是不完整的，调用方不得判成完成。
    /// </summary>
    public bool CoverageIncomplete =>
        Volatile.Read(ref _workersWithBlocks) - Volatile.Read(ref _workersWithFullPass) > 0;

    /// <summary>本轮尚未跑完首轮的 worker 数（0 = 每个有任务的 worker 都跑完了首轮）。</summary>
    public int WorkersWithoutFullPass =>
        Math.Max(0, Volatile.Read(ref _workersWithBlocks) - Volatile.Read(ref _workersWithFullPass));

    /// <summary>
    /// 本轮各 worker 完成的整轮数中最小的那个（0 = 还没有 worker 跑完一整轮）。
    /// 累计读写量可以由少数快线程堆出来，这个数不会被快线程掩盖。
    /// </summary>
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

    public StressEngine(TestOptions opt) { _opt = opt; _faultKind = opt.FaultKind; }

    /// <summary>
    /// 配置时长是否已到。判定用 <see cref="_clock"/>（Stopwatch）而不是 DateTime.Now：
    /// 后者会因 NTP 校时或用户改系统时间跳变，把「已到点」判成「没到」或反过来。
    ///
    /// 判定点有两个：整轮 pass 结束处（原有），以及**每个 (模式, 块) 开始之前**（新增）。
    /// 只留前者时，Retention 一轮要 2×RetentionSeconds×块数（含 Retention 时最少 360 秒），
    /// 时长检查要等这一整轮结束才生效——用户填 1 分钟实际跑几十分钟。
    /// </summary>
    private bool DurationReached() => _clock.Elapsed.TotalSeconds >= _opt.DurationSeconds;

    /// <summary>本次已运行的秒数。Retention 的静置用它夹取，不让静置超出配置时长。</summary>
    internal double ElapsedSeconds => _clock.Elapsed.TotalSeconds;

    public void Start()
    {
        if (_running) throw new InvalidOperationException("已在运行中");
        _cts = new CancellationTokenSource();
        _clock.Restart();
        _finalElapsed = TimeSpan.Zero;
        Interlocked.Exchange(ref _bytesDone, 0);
        Interlocked.Exchange(ref _errors, 0);
        Interlocked.Exchange(ref _reportedErrors, 0);
        Interlocked.Exchange(ref _dedupedErrors, 0);
        Interlocked.Exchange(ref _truncatedErrors, 0);
        Interlocked.Exchange(ref _stoppedByErrorLimit, 0);
        Interlocked.Exchange(ref _stoppedByWorkerFault, 0);
        Interlocked.Exchange(ref _retentionIncomplete, 0);
        Interlocked.Exchange(ref _workersWithBlocks, 0);
        Interlocked.Exchange(ref _workersWithFullPass, 0);
        lock (_reportLock) { _reportedPerScope.Clear(); _reportedAddrs.Clear(); }

        // **在分配内存之前**校验模式列表。
        //
        // `_opt.Patterns` 是惰性属性，自定义档一个模式都没勾时它抛异常
        // （2026-12-06 起不再静默按全部模式跑，见 TestOptions.Patterns）。
        // 若不在这里先读一次，那个异常会在 worker 线程里抛（WorkerLoop 的 patterns 行），
        // 被当成「worker 异常中止」——引擎进入中止态，而调用方还在等「正常跑完」，
        // 于是永远等下去（实测：CLI --profile custom 挂住，进程 CPU 0.2 秒不动）。
        // 在这里读一次，异常就同步抛给调用方，调用方能给出准确的提示并正常退出。
        var plannedPatterns = _opt.Patterns.Select(Patterns.Parse).ToArray();

        long availBytes = (long)Native.AvailablePhysicalBytes();
        // 探针失败返回 0，被下面的 256 MiB 下限夹住后就「正常开跑」了——用户以为按 85%
        // 可用内存压，实际只压了 256 MiB。这里是 CLI --percent 路径才会遇到的情况
        // （GUI 走 FixedMiB），所以只补一条状态，不改返回值语义。
        if (_opt.FixedMiB <= 0 && availBytes <= 0)
            StatusChanged?.Invoke("内存探针失败（GlobalMemoryStatusEx 返回 0），将按 256 MiB 下限开跑——本次覆盖率不具代表性");
        long target = _opt.FixedMiB > 0
            ? (long)_opt.FixedMiB * 1024 * 1024
            : (long)(availBytes * _opt.MemoryPercent);
        if (target < 256L * 1024 * 1024) target = 256L * 1024 * 1024;

        int threads = _opt.Threads > 0 ? _opt.Threads : Native.PhysicalCoreCount();
        int numa = Native.NumaNodeCount();
        // 块大小必须先按 long 算：int 乘法在 2048 MiB 以上溢出，4097 MiB 会回绕成
        // 1 MiB 并恰好通过 MemoryArena 的契约检查，于是「块 4097 MiB」被静默执行成
        // 1 MiB 块——SliceBytes 被 Math.Min 夹到 1 MiB，写读间隔全在 L2/L3 内，
        // 测的是缓存不是 DRAM（CHANGELOG 1.11）。宁可报错，不静默降级。
        if (_opt.ChunkMiB > TestOptions.MaxChunkMiB)
            throw new ArgumentOutOfRangeException(nameof(_opt.ChunkMiB), _opt.ChunkMiB,
                $"块大小上限 {TestOptions.MaxChunkMiB} MiB，收到 {_opt.ChunkMiB} MiB");
        long chunkBytes = (long)_opt.ChunkMiB * 1024 * 1024;
        // 块不能大于本次分配目标：否则 chunkCount 会被下限夹成 1，实际分配量超过请求量，
        // 报告里的「块 N MiB」与实际不符。
        if (chunkBytes > target)
            throw new ArgumentOutOfRangeException(nameof(_opt.ChunkMiB), _opt.ChunkMiB,
                $"块大小 {_opt.ChunkMiB} MiB 超过本次分配目标 {target / 1048576} MiB");

        // 参数校验放状态行之前：先报「正在分配 …」再抛参数错误，读日志的人会以为
        // 分配已经开始过一次（实测 CLI 输出就是这个观感）。
        StatusChanged?.Invoke($"正在分配 {target / 1048576} MiB（4 KB 页，{numa} 个 NUMA 节点）…");

        _arena = MemoryArena.Allocate(target, (int)chunkBytes, numa,
            done => StatusChanged?.Invoke($"已分配 {done / 1048576} MiB / {target / 1048576} MiB…"), _cts.Token);
        // 分配器只在**每块之前**查取消：最后一块分配完之后到达的取消不会让它抛出。
        // 这里补一道闸——否则调用方已经按「停止」收尾，引擎却接着启动 worker 继续压内存。
        _cts.Token.ThrowIfCancellationRequested();

        // 线程数不得超过块数：分不到块的 worker 只会空转读时钟（AboveNormal 优先级），
        // 白占 CPU 却没有任何覆盖责任。块数是并行度的真实上界。
        threads = Math.Min(threads, Math.Max(1, _arena.Blocks.Count));

        StatusChanged?.Invoke($"分配完成：{_arena.TotalBytes / 1048576} MiB，{_arena.Note}；启动 {threads} 个 worker");

        _running = true;
        _threads = new Thread[threads];
        _passesPerWorker = new int[threads];
        _workerPatterns = new int[threads];
        Array.Fill(_workerPatterns, -1);
        _workerSettleDeadlines = new long[threads];
        // 存活计数按**真正启动成功**的线程累加：若中途 Thread.Start 抛异常，
        // 按 threads 预置的计数永远减不到 0，Finish() 不会被调用，引擎会一直停在
        // 「运行中」——调用方等不到收尾。
        Interlocked.Exchange(ref _workersAlive, 0);
        int started = 0;
        try
        {
            for (int i = 0; i < threads; i++)
            {
                // 启动循环必须响应取消：分配阶段用户点「停止」只取消令牌，若这里不检查，
                // 已启动的 worker 会一直跑到 DurationSeconds 才收尾——GUI 在分配期间
                // （数秒到数十秒）点停止会看起来完全失效，界面永远停在「运行中」。
                // 取消后 break 走下方统一收尾：已启动的 worker 收到取消自行退出，
                // _workersAlive 减到 0 时 Finish() 照常执行，调用方不会等不到收尾。
                _cts.Token.ThrowIfCancellationRequested();
                int idx = i;
                // plannedPatterns 在 Start() 里已经校验过（见那里的说明），这里直接传下去，
                // 不让 worker 再去读 _opt.Patterns —— 惰性属性在 worker 里抛异常会被误判成
                // 「worker 异常中止」，让调用方永远等不到收尾。
                _threads[i] = new Thread(() => WorkerLoop(idx, plannedPatterns)) { IsBackground = true, Name = $"memstress-worker-{idx}", Priority = ThreadPriority.AboveNormal };
                // **必须先加一再 Start()**：worker 的 finally 会做减一。若启动后才发现
                // 计数没加，快速退出的 worker 会把计数减成负数，永远减不到 0，
                // Finish() 不会被调用，引擎停在「运行中」直到调用方超时。
                Interlocked.Increment(ref _workersAlive);
                try { _threads[i].Start(); }
                catch { Interlocked.Decrement(ref _workersAlive); throw; }
                started++;
            }
        }
        catch
        {
            // 部分启动失败：取消并只等已经启动的那些，然后让异常照常抛给调用方。
            // 不释放内存——Dispose 会先确认 worker 全部退出。
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
            for (int i = 0; i < started; i++) _threads[i].Join(TimeSpan.FromSeconds(5));
            Finish();
            throw;
        }
    }

    private void WorkerLoop(int workerIndex, PatternKind[] plannedPatterns)
    {
        var ct = _cts!.Token;
        try
        {
            var mine = new List<MemoryBlock>();
            for (int i = workerIndex; i < _arena!.Blocks.Count; i += _threads.Length)
                mine.Add(_arena.Blocks[i]);
            // 空 worker（线程数多于块数）没有任何覆盖责任，不计入分母。
            if (mine.Count > 0) Interlocked.Increment(ref _workersWithBlocks);

            var patterns = plannedPatterns;
            int pass = 0;
            bool completedAnyRetention = false;
            while (!ct.IsCancellationRequested)
            {
                pass++;
                foreach (var pat in patterns)
                {
                    if (ct.IsCancellationRequested) return;
                    Volatile.Write(ref _workerPatterns[workerIndex], (int)pat);
                    if (pat == PatternKind.Retention)
                    {
                        // Retention 按 worker 批量相位跑（内部自行处理全部 mine 块并检查剩余静置预算），
                        // 不走下面的逐块循环。返回 false = 剩余时长不够下一次完整静置或已到点，结束本 worker。
                        if (!RunRetentionBatch(mine, pass, workerIndex, pat == patterns[0],
                                ref completedAnyRetention, ct))
                        {
                            // 用户手动停止导致的取消不是「静置不足」，直接按取消退出。
                            if (ct.IsCancellationRequested) return;
                            // 整轮一次完整静置都没完成（预算连一轮都不够）：如实记「静置不足」，不能报通过。
                            if (!completedAnyRetention)
                                Interlocked.Increment(ref _retentionIncomplete);
                            // 已经跑过完整轮次、剩余时间不够下一轮完整静置而自然收尾：属于正常按时长结束。
                            else if (pass == 1 && mine.Count > 0)
                                Interlocked.Increment(ref _workersWithFullPass);
                            int donePasses = pass == 1 && completedAnyRetention ? 1 : pass - 1;
                            Volatile.Write(ref _passesPerWorker[workerIndex], donePasses);
                            return;
                        }
                        Beat(workerIndex, pass, pat, mine[0].Index, ct);
                        continue;
                    }
                    foreach (var block in mine)
                    {
                        if (ct.IsCancellationRequested) return;
                        // 非 Retention 模式的时长检查只在整轮 pass 边界做（见下方）：
                        // 曾在这里每块都查一次并直接 return，结果「最后一轮已完成的部分」
                        // 被丢掉：报告少算一整轮错误，间歇故障第 64 格也因为看不到
                        // 「有错的轮次夹住空白轮次」而失败（实测 2/64 → 修后 0/64）。
                        // 注入只落在 worker 0 / 块 0 / 第 1 轮 / 第 1 个模式——矩阵和 --inject-error 验的
                        // 是「校验器能否发现」，一个点就够。
                        // 例外 Intermittent：它的定义是「时有时无」（_faultSerial % 3 == 0 时跳过），
                        // 只在第 1 轮注入的话 _faultSerial 永远是 1，间歇分支是死代码，从未被任何
                        // 自检触发过。对它放开 pass 限制，让第 3 轮真的不注入——矩阵第 64 格验这个。
                        bool intermittent = _opt.InjectError && _opt.FaultKind == FaultKind.Intermittent;
                        bool corrupt = _opt.InjectError && workerIndex == 0 && block.Index == 0
                                       && (pass == 1 || intermittent) && pat == patterns[0];
                        RunOne(pat, block, pass, corrupt, workerIndex, ct);
                        // 崩溃取证：每跑完一个 (模式, 块) 写一次心跳。放在这里而不是 RunOne 内的
                        // 切片循环里——那是每 4 MiB 一次，快机器上一秒能写几十次，而心跳的价值
                        // 只到「块」这个粒度。也绝不能放进 Report()：那里在错误风暴下每秒
                        // 被调上千次，加文件写入会直接毁掉吞吐。
                        Beat(workerIndex, pass, pat, block.Index, ct);
                    }
                }
                // 首轮全部 (模式, 块) 跑完：只有到这里的 worker 才算「覆盖完整」。
                if (pass == 1 && mine.Count > 0) Interlocked.Increment(ref _workersWithFullPass);
                // 记录本 worker 跑完的整轮数：报告用它说明「最慢的那个跑了多少轮」，
                // 避免只看累计读写量把「快的多跑了几轮」误读成「所有线程都覆盖到了」。
                Volatile.Write(ref _passesPerWorker[workerIndex], pass);
                // 压测总是按时长停止；内部 pass 计数保留（故障注入定位、心跳、进度都要用）。
                if (DurationReached()) return;
            }
        }
        // 只把本引擎取消令牌引发的 OCE 视为正常取消；其它来源的 OCE 属于异常，走下面的通用异常分支。
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            // worker 异常必须让整轮测试失败退出：只打一行状态而继续跑，
            // 会让「其余 worker 还在动」掩盖住某个线程已经死了，结果看起来仍是「通过」。
            //
            // 置位「本次是异常中止」：界面与自检只凭 StoppedByErrorLimit 区分「阈值停止」与
            // 「自然跑完」，异常这条路原本两者都不算，会被写成「时长到 / 通过」——
            // 把中止说成通过。标志与 _stoppedByErrorLimit 同一套门闩写法（只第一次置位）。
            Interlocked.CompareExchange(ref _stoppedByWorkerFault, 1, 0);
            StatusChanged?.Invoke($"worker {workerIndex} 异常，压测中止：{ex.Message}");
            // _cts 可能已被 Dispose（Dispose 与 worker 并发），Cancel 会抛 ObjectDisposedException。
            // 这里在 catch 块内，抛出去会逃出 WorkerLoop 委托 → 后台线程未处理异常直接终止进程。
            try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        }
        finally
        {
            Volatile.Write(ref _workerPatterns[workerIndex], -1);
            Volatile.Write(ref _workerSettleDeadlines[workerIndex], 0L);
            // 最后一个退出的 worker 负责把引擎置为停止态，界面才能自然收尾并写出正确结论。
            if (Interlocked.Decrement(ref _workersAlive) == 0) Finish();
        }
    }

    /// <summary>
    /// 全部 worker 已退出后的收尾。手动停止时 <see cref="Stop"/> 会先把 <c>_running</c> 置否，
    /// 这里用比较交换保证只有一方执行，时钟只停一次。
    /// </summary>
    private void Finish()
    {
        if (!_running) return;
        _finalElapsed = _clock.Elapsed;
        _clock.Stop();
        _running = false;

        // 走到这里说明是正常收尾（自然结束或用户点停止），不是崩溃。
        // 清掉心跳——文件存在本身就是「上次没正常结束」的标志，
        // 不清的话下次启动会误报一条「上次异常结束」。
        //
        // 放在 Finish 而不是 Stop：Finish 是两条收尾路径的汇合点，
        // 且用 Interlocked 保证了只执行一次。
        //
        // 例外：worker 异常中止时**不清**。那次运行并没有跑完，心跳留着正是
        // 「最后跑到哪一块」的取证材料；清了等于把一次异常结束伪装成正常结束。
        if (_heartbeatDir.Length > 0 && Volatile.Read(ref _stoppedByWorkerFault) == 0
            && Volatile.Read(ref _workersAlive) == 0)
            Heartbeat.Clear(_heartbeatDir);
    }

    /// <summary>
    /// 单次处理的切片大小。**必须显著大于 L3**，否则「写入 → 回读」全程命中缓存，
    /// 数据根本没到 DRAM，测的是缓存不是内存。
    ///
    /// 取 4×L3（本机 L3=32 MB → 128 MiB），保证写入阶段的尾部数据在回读阶段已被挤出缓存；
    /// 取不到 L3 时退回 64 MiB（大于绝大多数桌面 CPU 的 L3）。
    /// 依据 Chipress《How to avoid cache interference in SoC DRAM testing》：
    /// 测试区间大于缓存时，缓存才无法代替 DRAM 供数。
    ///
    /// L3 用**最小实例**（2026-12-01 起）：多 CCD（5950X = 2×32 MB）与不对称 X3D
    /// （7950X3D = 96+32 MB）的缓存不共享，取总量会高估。必须与
    /// <see cref="ChunkSizing"/> 的上限同源，否则在 X3D 上会出现
    /// 「块上限 128 而切片 384」的内部矛盾。
    /// 实测：4 MiB 与 64 MiB 切片吞吐相差不到 2%，故这是几乎免费的改动。
    /// </summary>
    internal static readonly long SliceBytes = ComputeSlice();

    private static long ComputeSlice()
    {
        long l3 = Native.LastLevelCacheBytes();
        // 回退值必须与 ChunkSizing.UnknownL3Bytes 同源：ChunkSizing 用 32 MiB 占位算块上限
        // （4×32 = 128 MiB），这里若退回 64 MiB 就会算出 256 MiB 切片，出现
        // 「块上限 128 而切片 256」的内部矛盾——切片大于块时 RunOne 走不完一趟，
        // 且 BlockCopy 的 half = len/2 可能正好落在 L3 里，fill+memcpy+verify 全命中缓存。
        // 两处都自称「必须同源」，常量却各写一份；现在统一引用 ChunkSizing 的那一份。
        long target = l3 > 0 ? l3 * ChunkSizing.SliceFactor : ChunkSizing.UnknownL3Bytes * ChunkSizing.SliceFactor;
        // 对齐到 4 MiB，限制在 [4 MiB, 256 MiB]，避免小块时切片大于块本身导致空转
        target = (target + (4L << 20) - 1) / (4L << 20) * (4L << 20);
        return Math.Clamp(target, (long)ChunkSizing.SliceMinMiB << 20, (long)ChunkSizing.SliceMaxMiB << 20);
    }

    /// <summary>
    /// 跑一个 (模式, 块)。<paramref name="workerIndex"/> 只用于心跳：Retention 静置期间
    /// 只有 worker 0 写 heartbeat.txt，否则多个 worker 并发覆写同一个文件，
    /// 蓝屏后看到的「最后位置」随机跳变，不可信。
    ///
    /// 故障注入的置位统一放在这里（2026-12-01 审计 B 项）：此前 Retention 分支和
    /// 通用分支各有一套 <c>_faultPending = true … finally = false</c>，且字段是全引擎
    /// 共享的普通 bool——worker 0 置位到它第一次 ApplyFault 清位之间有几微秒窗口，
    /// 其他 worker 的 ApplyFault 恰好撞进来就把注入「偷走」，错误落在别的块上。
    /// 实测：并发压 CPU 时 64 条注入错误出现在块 11 而非块 0。
    /// 现在字段是 [ThreadStatic]（见 FaultInject.cs），置位/清位只在本线程，这里只剩一处。
    /// </summary>
    // Retention 不走这里：由 WorkerLoop 调 RunRetentionBatch 按 worker 批量相位一次跑完所有块。
    private void RunOne(PatternKind kind, MemoryBlock block, int pass, bool corrupt, int workerIndex, CancellationToken ct)
    {
        byte* p = block.Base;
        long len = block.Size;

        // 故障注入：在模式**写完、开始校验之前**破坏内存，让模式自己的校验去发现。
        //
        // 早期版本这里是直接构造一条 MemoryError 调 Report()——那等于绕过全部模式逻辑，
        // 只验证了「日志链路能写」和「CSV 能落盘」，**完全没有验证模式能否抓到错误**。
        // 六个模式全都「检出」是必然的，因为这个分支跟模式无关。
        //
        // 现在改为：置待注入标志，由各模式在写完数据后调用 ApplyFault() 落地。
        // 若某个模式的校验范围漏了、比较写错了，这里就会检出 0 条，当场露馅。
        //
        // 只跑一遍：置标志 → 模式写完即注入 → 校验必然检出。不跑「第二遍写回干净状态」，
        // 那会把同一 (模式, 块) 的读写量记两次，挤占限时自检里其余块的覆盖（见下方 return）。
        if (corrupt)
        {
            // 默认注入落在第 1 段（与矩阵历史行为一致）；--inject-segment k 指定其它段。
            // 「每段都验过」由 --segmenttest 保证：它按 SegmentCount 遍历每个模式的每一段。
            // 早先的「武装 N 次 = 每段各注入一次」不可取——某段漏检时别的段照样报错，
            // 矩阵会误以为这格通过，分不清是哪一段坏了。
            ArmFault(kind);
            try { RunPattern(kind, p, len, block, pass, workerIndex, ct); }
            finally { DisarmFault(); }
            // 注入分支只跑一遍：第二遍既不注入也不校验，只是把块写回干净状态，
            // 却会把同一 (模式, 块) 的读写量记两次，挤占限时自检里其余块的覆盖。
        }
        RunPattern(kind, p, len, block, pass, workerIndex, ct);
    }

    /// <summary>
    /// 测试专用入口：对任意一段内存直接跑一个模式（不分配、不切片、不记进度）。
    ///
    /// 存在的唯一理由是让「越界写」与「校验覆盖范围」这两类缺陷能被自动化断言：
    /// 测试把一段内存后面紧跟一个 <c>PAGE_NOACCESS</c> 哨兵页，跑完模式后若越界写
    /// 会当场崩，而不是静默污染相邻块并被报成「假内存错误」——那正是 Retention
    /// 那个 32 字节越界写当初的真实表现（它靠人工逐行复核才被发现）。
    ///
    /// Retention 单独走 <see cref="RunPattern"/> 之外，因为它的静置会睡满
    /// <see cref="TestOptions.RetentionSeconds"/>；测试用 <c>RetentionSeconds</c> 设为最小值
    /// 且时长极短来绕开（<see cref="Settle"/> 会按剩余时长夹取）。
    /// </summary>
    internal void RunPatternForTest(PatternKind kind, byte* p, long len, MemoryBlock block, int pass)
    {
        if (kind == PatternKind.Retention)
        {
            // 测试入口**不走 Settle**：静置预算不足时生产路径会跳过校验（那是对的），
            // 但边界测试要的正是「写与读都不越界」，跳过校验就等于把读路径的越界守卫
            // 从测试里删掉了。这里直接写一遍再验一遍，两条路径的越界都会撞上哨兵页。
            // 这不是生产覆盖：它不静置、不计入任何统计，只服务越界断言。
            WriteRetentionPattern(p, len, 0x55, 0xAA);
            VerifyRetentionPattern(p, len, 0x55, 0xAA, block, pass, CancellationToken.None, this);
            return;
        }
        RunPattern(kind, p, len, block, pass, workerIndex: 1, CancellationToken.None);
    }

    /// <summary>
    /// 测试专用：对一个块跑一次「写入 → 注入 → 校验」，返回本次检出的错误条数。
    /// 注入落在第 <paramref name="segment"/> 段（1 起），由 --segmenttest 遍历每个模式的每一段。
    ///
    /// 与生产路径共用 <see cref="RunPattern"/>，不另写一套校验——否则测的就不是生产逻辑了。
    /// 每个单元格用一个新建的引擎：Report 的跨轮去重字典按实例存，复用会让第二次同地址
    /// 注入被当成「重复」而报 0 条。
    /// </summary>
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

    /// <summary>切片循环本体。注入置位在 <see cref="RunOne"/>，这里只管按切片分发。</summary>
    private void RunPattern(PatternKind kind, byte* p, long len, MemoryBlock block, int pass, int workerIndex, CancellationToken ct)
    {
        long done = 0;
        long slice = SliceBytes;
        // 记账语义：_bytesDone 是「已完成的切片字节」，在切片**跑完后**累加。
        // 后果（已知、有意保留）：错误可以在切片校验中途就报出（ModuloX 的 128 MiB 切片
        // 要 2 秒，错误在前几十毫秒就出现），此时 _bytesDone 仍可能是 0。
        // 因此「Errors > 0 而 BytesDone == 0」是合法状态，不是矛盾。
        // 不改成切片前记账：那会让进度条「先跳后跑」，Percent 失真；
        // 也不按子块记账：每 4 MiB 一次 Interlocked 是热路径上的无谓开销。
        // 消费方要判「有没有跑过」时，注入模式下应看 Errors 而不是 BytesDone
        //（SelfTest.cs 已按此处理）。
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
                // 未知枚举值或需整块分发的 Retention 绝不能落进空 switch 后继续 done += n：
                // 那等于一个字节不碰却计满读写量与覆盖轮次。
                default:
                    throw new ArgumentOutOfRangeException(nameof(kind), kind,
                        $"未定义或不能走切片 RunPattern 的模式：{kind}");
            }
            done += n;
            Interlocked.Add(ref _bytesDone, n);
        }
    }

    /// <summary>
    /// 写一次心跳。由 worker 在块切换处调用。
    ///
    /// 只由 **worker 0** 写：多个 worker 同时覆写同一个文件会互相踩，
    /// 而且心跳的意义是「最后跑到哪」，一个流就够。
    /// worker 0 的进度可代表整体（各 worker 按块号交错分片，速度接近）。
    ///
    /// **已知取舍**：Retention 下每个 worker 各自静置自己的块，但心跳只记 worker 0
    /// （见 Settle 里的 `if (workerIndex == 0)`）。因此非 0 worker 正卡在静置时，心跳文件
    /// 里看不到它——这是为了不互踩而有意牺牲的信息，不是 bug，改多文件或加 worker 号前请先读这里。
    /// </summary>
    private void Beat(int workerIndex, int pass, PatternKind pat, int blockIndex, CancellationToken ct, bool force = false)
    {
        if (workerIndex != 0 || _heartbeatDir.Length == 0) return;
        // 节流到每秒最多一次：块切换在快机器上一秒能发生十来次，每次都是
        // 「写临时文件（WriteThrough，真落盘）+ Move」两次文件系统操作，而心跳的
        // 价值只到「最后停在哪个块」。最坏丢 1 秒进度，换 worker 0 不被文件系统拖慢
        // ——它慢了会直接污染 SlowestWorkerPasses 这个口径。
        // force=true 给状态切换用（静置/校验）：那是「是不是卡住了」的判据，一条都不能丢。
        if (!force)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            long last = Volatile.Read(ref _lastBeatTicks);
            if (now - last < System.Diagnostics.Stopwatch.Frequency) return;
            Volatile.Write(ref _lastBeatTicks, now);
        }
        Heartbeat.Write(_heartbeatDir, new Heartbeat.Beat(
            DateTime.Now, pass, Patterns.Name(pat), blockIndex, 0, _beatState));
    }

    /// <summary>
    /// 会话目录。由界面层在 Start 前设置——引擎不该自己去拼日志路径，
    /// 那是 AppPaths / LogWriter 的职责。
    /// </summary>
    public string HeartbeatDir
    {
        get => _heartbeatDir;
        set => _heartbeatDir = value ?? "";
    }
    private string _heartbeatDir = "";

    /// <summary>当前阶段，由 Retention 模式在静置/校验前后切换。</summary>
    private Heartbeat.State _beatState = Heartbeat.State.Running;
    /// <summary>上一次通过节流写出心跳的 Stopwatch 时间戳。只有 worker 0 读写，不需要同步。</summary>
    private long _lastBeatTicks;

    internal void SetBeatState(Heartbeat.State s) => _beatState = s;

    private void Report(MemoryError err)
    {
        // 阈值判定放在去重锁**之前**：锁内只有字典更新，取消后不该被去重逻辑拖住。
        // stopLimit == 0 时热路径只有一次字段读 + 一次比较，不加锁、不分配。
        //
        // 一旦置位就整条丢弃后续错误，有两个理由：
        // 1. 取消要等模式循环走到检查点才生效（i & 0x3FFFF 那一拍），中间还能再报几十条，
        //    计数就会冲到远超阈值，报告里的「错误数」与「上限 N」自相矛盾。
        // 2. 触发停止的那一条仍然照常记录——--inject-error 验收的正是「报错链路能落盘」，
        //    若把跨阈值那条也吞掉，N=1 时 CSV 会一行都没有。
        int limit = _opt.StopOnErrors;
        if (limit > 0 && Volatile.Read(ref _stoppedByErrorLimit) != 0) return;
        long total = Interlocked.Increment(ref _errors);
        if (limit > 0 && total >= limit) RequestStopForErrorLimit();

        var key = (err.BlockIndex, err.Pattern);
        int n;
        // 同一 (块, 模式, 绝对地址) 只逐条上报一次。
        // 为什么需要：WalkingOnes 是 8 轮链式校验，同一个被写坏的字节会在多轮里各被独立发现一次
        //（这是真实行为，不是重复计算）。但把它当成 32 条错误上报会淹没真正的分布信息——
        // 用户要看的是「有几个地址坏了」，不是「这个地址被几轮各抓到一次」。
        // 计数仍然照实累加，只是逐条记录去重。
        var addrKey = (err.BlockIndex, err.Pattern, err.AbsoluteAddress);
        bool firstForAddr;
        lock (_reportLock)
        {
            _reportedPerScope.TryGetValue(key, out n);
            _reportedPerScope[key] = ++n;
            // 跨轮去重：同轮内重复发现同一坏字节仍算一次（WalkingOnes 链式校验的固有
            // 行为）；新一轮再发现 = 间歇性故障新证据，重新记录。旧 HashSet 只增不清，
            // 长跑既涨内存也吞掉间歇性复现。
            if (_reportedAddrs.TryGetValue(addrKey, out int lastPass))
                firstForAddr = lastPass != err.Pass;
            else
                firstForAddr = true;
            // 容量上限：这个字典只在 Start() 清一次，运行期每条错误都往里写，
            // 大面积真实故障（整行/整段坏）下条目数上界 = 故障地址数，可达数十亿 → OOM，
            // 同时让每次 Report 的锁内工作从两次字典操作涨到持续扩张的字典。
            // 到上限后不再登记新地址：新地址一律按「首次」处理（宁可多记一条证据，
            // 也不漏记），逐条上报仍由下面 n <= MaxReportsPerScope 封顶。
            if (firstForAddr && _reportedAddrs.Count < MaxTrackedAddrs)
                _reportedAddrs[addrKey] = err.Pass;
        }
        // 三个口径分开记数，报告才能如实写出「原始多少、逐条记了多少、其余去哪了」：
        // 原始总数 Errors 永远是引擎真值；逐条上报数受去重与 200 条上限影响，两者不是一回事。
        if (!firstForAddr)
        {
            Interlocked.Increment(ref _dedupedErrors);
            return;
        }
        if (n <= MaxReportsPerScope)
        {
            Interlocked.Increment(ref _reportedErrors);
            ErrorFound?.Invoke(err);
        }
        else
        {
            Interlocked.Increment(ref _truncatedErrors);
            if (n == MaxReportsPerScope + 1)
                StatusChanged?.Invoke($"块 {err.BlockIndex} 的 {err.Pattern} 错误超过 {MaxReportsPerScope} 条，后续仅计数不逐条记录");
        }
    }

    /// <summary>
    /// 只有第一次跨越阈值才真正请求停止。错误风暴下每条错误都会进这里，
    /// 若每次都调 _cts.Cancel()，取消回调会被几千次重复调用淹没。
    /// </summary>
    private void RequestStopForErrorLimit()
    {
        // 门闩：0 → 1 只有一次成功，其余线程直接返回。
        if (Interlocked.CompareExchange(ref _stoppedByErrorLimit, 1, 0) != 0) return;
        try
        {
            // _cts 可能已被 Dispose（Dispose 与 worker 并发），Cancel 会抛 ObjectDisposedException。
            // 这时 worker 本来也快退出了，吞掉即可，但不能让异常冒出 Report() 把 worker 打崩。
            _cts?.Cancel();
        }
        catch (ObjectDisposedException) { }
    }

    public void Stop()
    {
        // 取消必须无条件发出：分配阶段引擎还没置 _running，此时 Stop() 若是「直接返回」，
        // 分配会照常跑完并启动 worker——调用方已经认为停了，引擎却还在压内存。
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
        if (!_running) return;
        // 统一截止时间，而不是每个线程各等 5 秒：16 线程机器上最坏会卡住界面 80 秒。
        // 超时后仍有线程存活时，Dispose 的 AllWorkersExited 会阻止释放内存（见那里）。
        long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                        + (long)(StopJoinBudget.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        foreach (var t in _threads)
        {
            if (!t.IsAlive) continue;
            long remaining = deadline - System.Diagnostics.Stopwatch.GetTimestamp();
            if (remaining <= 0) break;
            t.Join(TimeSpan.FromSeconds((double)remaining / System.Diagnostics.Stopwatch.Frequency));
        }
        // 若 worker 已全部自然退出，Finish() 已经停过表，这里再停会把时长清零，故用同一套收尾。
        // 超时仍有 worker 存活时**不能** Finish()：那会把 _running 提前置否、停掉时钟并清掉心跳，
        // 而后台 worker 仍在读写测试内存。保持 IsRunning=true，最后一个退出的 worker 在 finally 里调 Finish()。
        if (AllWorkersExited()) Finish();
        else
        {
            Interlocked.Exchange(ref _stopJoinTimedOut, 1);
            StatusChanged?.Invoke("部分 worker 未在停止预算内退出：保持计时与心跳，待其退出后收尾，测试内存暂不释放");
        }
    }

    /// <summary>Stop() 等待全部 worker 退出的总预算（所有线程共用，不是每个线程各一份）。</summary>
    private static readonly TimeSpan StopJoinBudget = TimeSpan.FromSeconds(5);
    private int _stopJoinTimedOut;
    /// <summary>Stop() 等待超时后是否仍有 worker 未退出。为 true 时引擎尚未真正收尾，不能判为通过。</summary>
    public bool StopTimedOut => Volatile.Read(ref _stopJoinTimedOut) == 1;

    /// <summary>
    /// 只请求取消，不等待。分配阶段用：调用方（界面）不能在 UI 线程上等分配退出，
    /// 取消后由启动任务自己收尾。
    /// </summary>
    public void RequestStop()
    {
        try { _cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    /// <summary>
    /// worker 是否已全部退出。<see cref="Dispose"/> 必须在释放测试内存之前确认这一点——
    /// 见 Dispose 的注释。
    /// </summary>
    private bool AllWorkersExited()
    {
        foreach (var t in _threads) if (t.IsAlive) return false;
        return true;
    }

    public void Dispose()
    {
        Stop();
        // **worker 没退干净就不能释放测试内存**：Stop() 里 t.Join(5s) 的返回值被丢弃，
        // 超时后照样 Finish()。此刻 Dispose 若继续走下面的 Release()，
        // VirtualFree(MEM_RELEASE) 会把 worker 仍在写的地址全部解映射 → use-after-free。
        // 放弃释放、留下内存让进程退出时由 OS 回收，是这里唯一安全的选择；
        // 同时不 _cts?.Dispose()（worker 还要用它的 Token 做取消检查）。
        if (!AllWorkersExited())
        {
            StatusChanged?.Invoke("worker 未在 5 秒内退出，测试内存不予释放（由进程退出回收）");
            return;
        }
        if (_arena != null)
        {
            // 先换出引用再动列表：UI 线程的 Snapshot() 会走 _arena?.TotalBytes 枚举
            // Blocks，而这里是后台线程。若先 Clear 再置空，那次枚举可能撞上
            // 「集合已修改」——DispatcherTimer 回调里没人接这个异常，进程直接崩。
            // 先置空后，并发读者只会看到 null（0 字节），看不到半清空的列表；
            // 置空也正是必须的：清空后 TotalBytes 变 0，报告会出现「已分配 0 MiB」
            // 却同时有几十 GiB 读写量的自相矛盾记录。
            var arena = _arena;
            _arena = null;
            foreach (var b in arena.Blocks)
                if (!b.Release())
                    StatusChanged?.Invoke($"块 {b.Index} 的 VirtualFree 失败，内存未归还（进程退出时回收）");
            arena.Blocks.Clear();
        }
        _cts?.Dispose();
        _cts = null;
    }

}
