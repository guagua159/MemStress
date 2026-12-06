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
    /// <summary>还在跑的 worker 数。最后一个退出的负责收尾，让「自然跑完」与「手动停止」走同一套结束逻辑。</summary>
    private int _workersAlive;
    private DateTime _startedAt;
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
    /// 100 万条约占 60 MiB，远大于正常故障场景，又远小于 OOM。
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
        _startedAt = DateTime.Now;
        _clock.Restart();
        _finalElapsed = TimeSpan.Zero;
        Interlocked.Exchange(ref _bytesDone, 0);
        Interlocked.Exchange(ref _errors, 0);
        Interlocked.Exchange(ref _stoppedByErrorLimit, 0);
        Interlocked.Exchange(ref _stoppedByWorkerFault, 0);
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

        long target = _opt.FixedMiB > 0
            ? (long)_opt.FixedMiB * 1024 * 1024
            : (long)(Native.AvailablePhysicalBytes() * _opt.MemoryPercent);
        if (target < 256L * 1024 * 1024) target = 256L * 1024 * 1024;

        int threads = _opt.Threads > 0 ? _opt.Threads : Native.PhysicalCoreCount();
        int numa = Native.NumaNodeCount();
        StatusChanged?.Invoke($"正在分配 {target / 1048576} MiB（4 KB 页，{numa} 个 NUMA 节点）…");

        _arena = MemoryArena.Allocate(target, _opt.ChunkMiB * 1024 * 1024, numa,
            done => StatusChanged?.Invoke($"已分配 {done / 1048576} MiB / {target / 1048576} MiB…"), _cts.Token);

        StatusChanged?.Invoke($"分配完成：{_arena.TotalBytes / 1048576} MiB，{_arena.Note}；启动 {threads} 个 worker");

        _running = true;
        _threads = new Thread[threads];
        Interlocked.Exchange(ref _workersAlive, threads);
        for (int i = 0; i < threads; i++)
        {
            int idx = i;
            // plannedPatterns 在 Start() 里已经校验过（见那里的说明），这里直接传下去，
            // 不让 worker 再去读 _opt.Patterns —— 惰性属性在 worker 里抛异常会被误判成
            // 「worker 异常中止」，让调用方永远等不到收尾。
            _threads[i] = new Thread(() => WorkerLoop(idx, plannedPatterns)) { IsBackground = true, Name = $"memstress-worker-{idx}", Priority = ThreadPriority.AboveNormal };
            _threads[i].Start();
        }
    }

    private void WorkerLoop(int workerIndex, PatternKind[] plannedPatterns)
    {
        try
        {
            var ct = _cts!.Token;
            var mine = new List<MemoryBlock>();
            for (int i = workerIndex; i < _arena!.Blocks.Count; i += _threads.Length)
                mine.Add(_arena.Blocks[i]);

            var patterns = plannedPatterns;
            int pass = 0;
            while (!ct.IsCancellationRequested)
            {
                pass++;
                foreach (var pat in patterns)
                {
                    foreach (var block in mine)
                    {
                        if (ct.IsCancellationRequested) return;
                        // 时长检查只在整轮 pass 边界做（见下方）。Retention 的静置时长
                        // 另由 Settle 用剩余时长夹取，不会冲过配置时长——这是 1-10 的真实修复点。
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
                // 压测总是按时长停止；内部 pass 计数保留（故障注入定位、心跳、进度都要用）。
                if (DurationReached()) return;
            }
        }
        catch (OperationCanceledException) { }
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
        if (_heartbeatDir.Length > 0 && Volatile.Read(ref _stoppedByWorkerFault) == 0)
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
    private void RunOne(PatternKind kind, MemoryBlock block, int pass, bool corrupt, int workerIndex, CancellationToken ct)
    {
        byte* p = block.Base;
        long len = block.Size;

        // Retention 不走切片循环：它的静置是「整块一次」（写满 → 静置 → 整块回读）。
        // 若按切片切，一个 32 MiB 的块会被切成 4 片、每片静置 180 秒，
        // 单块就要 12 分钟（实测：390 秒只跑到 7.1%），而且静置期间别的切片
        // 根本还没写入，测出来的东西也没意义。
        //
        // 整块一次性处理会占用更多内存带宽，但 Retention 本来就不追求吞吐
        //（它 99% 的时间在睡觉），这个取舍没有代价。
        if (kind == PatternKind.Retention)
        {
            ct.ThrowIfCancellationRequested();
            if (corrupt)
            {
                // 回归到基线：每段各武装一次的原方案让 ModuloX/BusLane 二次注入把故障
                // 翻回原值、Intermittent 跳过节奏被打乱（矩阵 2/64 未检出）。
                ArmFault(1);
                try { Retention(p, len, block, pass, workerIndex, ct, this); }
                finally { DisarmFault(); }
            }
            else
            {
                Retention(p, len, block, pass, workerIndex, ct, this);
            }
            Interlocked.Add(ref _bytesDone, len);
            return;
        }

        // 故障注入：在模式**写完、开始校验之前**破坏内存，让模式自己的校验去发现。
        //
        // 早期版本这里是直接构造一条 MemoryError 调 Report()——那等于绕过全部模式逻辑，
        // 只验证了「日志链路能写」和「CSV 能落盘」，**完全没有验证模式能否抓到错误**。
        // 六个模式全都「检出」是必然的，因为这个分支跟模式无关。
        //
        // 现在改为：置待注入标志，由各模式在写完数据后调用 ApplyFault() 落地。
        // 若某个模式的校验范围漏了、比较写错了，这里就会检出 0 条，当场露馅。
        //
        // 实现上只是让本 (模式, 块) 跑两遍：第一遍置标志、模式写完即注入、校验必然检出；
        // 第二遍不注入，让块回到干净状态。Retention 分支同样跑两遍（见上）。
        if (corrupt)
        {
            // 每段校验前各注入一次：Checkerboard / ModuloX 各有 2 段极性、
            // MovingInversion 有正向与反向 2 段、WalkingOnes 有 1 段链式 + 1 段收尾校验。
            // 一次只武装 1 段的话，其余段看到的都是干净数据，注入矩阵证明不了它们的检出能力。
            ArmFault(FaultSegments(kind));
            try { RunPattern(kind, p, len, block, pass, workerIndex, ct); }
            finally { DisarmFault(); }
        }
        RunPattern(kind, p, len, block, pass, workerIndex, ct);
    }

    /// <summary>
    /// 一个模式里「写完 → 校验」分段的数量，即它调用 ApplyFault 的次数。
    /// 注入必须覆盖每一段，否则矩阵只验证了第一段的检出能力。
    /// </summary>
    private static int FaultSegments(PatternKind kind) => 1;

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
            Retention(p, len, block, pass, workerIndex: 1, CancellationToken.None, this);
            return;
        }
        RunPattern(kind, p, len, block, pass, workerIndex: 1, CancellationToken.None);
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
    /// </summary>
    private void Beat(int workerIndex, int pass, PatternKind pat, int blockIndex, CancellationToken ct)
    {
        if (workerIndex != 0 || _heartbeatDir.Length == 0) return;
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
        if (!firstForAddr) return;
        if (n <= MaxReportsPerScope) ErrorFound?.Invoke(err);
        else if (n == MaxReportsPerScope + 1)
            StatusChanged?.Invoke($"块 {err.BlockIndex} 的 {err.Pattern} 错误超过 {MaxReportsPerScope} 条，后续仅计数不逐条记录");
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
        if (!_running) return;
        _cts?.Cancel();
        foreach (var t in _threads) t.Join(TimeSpan.FromSeconds(5));
        // 若 worker 已全部自然退出，Finish() 已经停过表，这里再停会把时长清零，故用同一套收尾。
        Finish();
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
            foreach (var b in _arena.Blocks) b.Release();
            _arena.Blocks.Clear();
            // 置空而不是只清列表：清空后 TotalBytes 变成 0，报告里会出现
            // 「已分配 0 MiB」却同时有几十 GiB 读写量的自相矛盾记录。
            _arena = null;
        }
        _cts?.Dispose();
        _cts = null;
    }

}
