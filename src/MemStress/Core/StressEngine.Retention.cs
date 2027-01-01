using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MemStress.Core;

/// <summary>
/// 保留时间测试（Retention / bit fade）。
///
/// **它抓的是哪类故障**：现有 7 种模式全是「写完立即回读」——数据刚写进去，
/// 电荷还没来得及泄漏，回读当然是对的。真实的失效场景是：写入 → 一段较长时间
/// 没有任何访问 → 回读时电荷已经不够。所谓「单元漏电 / 刷新不足」只在静置后现形。
///
/// 依据：MemTest86 的 Test 10 (Bit Fade)「initializes all of memory with a pattern
/// and then sleeps for a few minutes. Then memory is examined to see whether any
/// memory bits have changed」。
///
/// **为什么对本项目特别相关**：DDR5 超频最常见的余量压缩项就是 tREFI 拉长，
/// 这类配置在即时回读里完全通过，只有静置后才现形。
///
/// **写入用确定的常量而不是随机**：回读时若发现不一致，必须能分辨
/// 「单元改变了」与「pattern 生成错了」。随机流一旦种子或生成逻辑有偏差，
/// 整块都会被报成错误——那就成了一个永远失败的测试。
/// 两种极性各一趟（0x55/0xAA 交替与取反），与 Checkerboard 同理，
/// 覆盖方向性耦合。
/// </summary>
public sealed unsafe partial class StressEngine
{
    /// <summary>静置期的下限与上限（秒）。下限照 MemTest86 的 BITFADESECS 下限（180s）。</summary>
    public const int RetentionMinSeconds = 180;
    public const int RetentionMaxSeconds = 3600;

    /// <summary>
    /// 保留时间测试（单次双极性混合静置）：一轮只睡**一次** `RetentionSeconds` 秒，不翻倍成 2 倍。
    ///
    /// 怎样做到一次睡眠又不丢两个极性的检出率：不同块写入相反的两种背景
    /// （一半 `0x55/0xAA`，另一半 `0xAA/0x55`，按全局块号与轮次交错分配）后**一起静置一次**，
    /// 然后各自按自己的期望值回读。DRAM 物理地址跨通道交织，两种互补背景在同一静置窗口里同时受压，
    /// 原先分前后两趟各睡 300 秒的事现在一趟 300 秒就完成。轮与轮之间各块极性还会互换，多轮后每块两种都测过。
    /// </summary>
    /// <returns>
    /// true = 本轮至少完整跑完了一轮静置，本段可正常结束或进入下一轮；
    /// false = 本段一次完整静置都没跑成（剩余预算不够或用户取消）。
    /// </returns>
    private bool RunRetentionBatch(IReadOnlyList<MemoryBlock> blocks, int pass, int workerIndex,
        bool isFirstPattern, ref bool completedAnyRetention, CancellationToken ct)
    {
        if (blocks.Count == 0) return true;

        TimeSpan dwell = SettleSleepForTests
                         ?? TimeSpan.FromSeconds(Math.Clamp(_opt.RetentionSeconds, RetentionMinSeconds, RetentionMaxSeconds));
        // 单独跑 Retention 时本段连续跑多轮到预算放不下完整一轮为止；
        // 与其它模式混跑时每次轮到 Retention 只插一轮，让其它模式也能交错执行。
        int maxRoundsThisTurn = _opt.Patterns.Length == 1 ? int.MaxValue : 1;
        long batchBytes = 0;
        foreach (var b in blocks) batchBytes += b.Size;
        bool ranThisTurn = false;

        for (int round = 0; round < maxRoundsThisTurn; round++)
        {
            if (ct.IsCancellationRequested || DurationReached()) break;
            if (!ShouldStartRetentionDwell(_opt.DurationSeconds - ElapsedSeconds, dwell.TotalSeconds)) break;

            int roundTag = pass + round;
            // ---- 第一段：全部块写入（按块号奇偶分配两种相反背景），写完立刻进入唯一一次静置 ----
            foreach (var block in blocks)
            {
                ct.ThrowIfCancellationRequested();
                byte* p = block.Base;
                long len = block.Size;
                var (even, odd) = RetentionBlockPolarity(block.Index, roundTag);
                WriteRetentionPattern(p, len, even, odd);

                // 注入自检：写入之后、静置之前篡改（与原先逐块路径同一时点，仍只落在目标块上）。
                bool intermittent = _opt.InjectError && _opt.FaultKind == FaultKind.Intermittent;
                bool corrupt = isFirstPattern && _opt.InjectError && workerIndex == 0
                               && block.Index == 0 && (pass == 1 || intermittent);
                if (corrupt)
                {
                    ArmFault(PatternKind.Retention);
                    try { ApplyFault(p, len); }
                    finally { DisarmFault(); }
                }
            }

            // ---- 第二段：一次静置，严格睡设定的 RetentionSeconds（设 300 就睡一次 300 秒，不翻倍） ----
            Settle(workerIndex, roundTag, blocks[0].Index, dwell, ct);

            // ---- 第三段：按各块自己的期望值统一回读 ----
            SetBeatState(Heartbeat.State.Verifying);
            foreach (var block in blocks)
            {
                var (even, odd) = RetentionBlockPolarity(block.Index, roundTag);
                VerifyRetentionPattern(block.Base, block.Size, even, odd, block, roundTag, ct, this);
            }
            SetBeatState(Heartbeat.State.Running);

            Interlocked.Add(ref _bytesDone, batchBytes);   // 一轮全部块完成一次完整静置+校验，计一次长度
            completedAnyRetention = true;
            ranThisTurn = true;
        }
        return ranThisTurn;
    }

    /// <summary>测试专用：把配速目标静置替换为极短时长（如 50ms），以便秒级验证多轮与到点精度而不真睡 180 秒。</summary>
    internal TimeSpan? SettleSleepForTests { get; set; }

    /// <summary>
    /// 按 0x55/0xAA 交替写入。用 ulong 写，比逐字节快一个数量级。
    /// 非临时写绕过缓存——这是本模式的关键：数据必须在 DRAM 里，
    /// 否则静置的是缓存行而不是内存单元。
    /// </summary>
    private static void WriteRetentionPattern(byte* p, long len, byte even, byte odd)
    {
        ulong pattern =
            0x0000000000000000UL
            | ((ulong)even << 0) | ((ulong)odd << 8)
            | ((ulong)even << 16) | ((ulong)odd << 24)
            | ((ulong)even << 32) | ((ulong)odd << 40)
            | ((ulong)even << 48) | ((ulong)odd << 56);

        ulong* q = (ulong*)p;
        long count = len / 8;
        // 每个 32 字节向量恰好写一次：下标每次前进 4 个 ulong（= 一个向量）。
        // 旧写法每次写 q+i 与 q+i+4 两个向量却只前进 4 个 ulong，第二个正好是下一轮的
        // 第一个——对 N 个向量发出 2N-1 次存储，同一段被写两遍。那不是第二个极性的
        // 独立校验，只是重复施压，还让首轮写入时间虚高。
        var v = Vector256.Create(pattern);
        for (long i = 0; i + 4 <= count; i += 4)
            Vector256.StoreAlignedNonTemporal(v, q + i);
        // 尾部不足一个向量的 ulong 逐个补写（块长是 32 的倍数时此循环为空）。
        for (long i = count & ~3L; i < count; i++) q[i] = pattern;
        // 尾部不足 8 字节：逐字节补齐。块来自 VirtualAlloc，len 是 8 的倍数，
        // 但这里仍然处理，避免将来有人改块大小时静默漏写。
        for (long i = count * 8; i < len; i++) p[i] = ((i & 1) == 0) ? even : odd;
        // NT 写必须在静置计时开始前全部排出写合并缓冲，否则「静置时长」里混着仍在落盘的前序写入。
        Sse.StoreFence();
    }

    /// <summary>回读校验。向量整体相等则跳过逐字节比较——与其它模式同一套做法。</summary>
    private static void VerifyRetentionPattern(byte* p, long len, byte even, byte odd,
        MemoryBlock block, int pass, CancellationToken ct, StressEngine owner)
    {
        ulong* q = (ulong*)p;
        long count = len / 8;
        for (long i = 0; i < count; i++)
        {
            ulong expect =
                ((ulong)even << 0) | ((ulong)odd << 8) |
                ((ulong)even << 16) | ((ulong)odd << 24) |
                ((ulong)even << 32) | ((ulong)odd << 40) |
                ((ulong)even << 48) | ((ulong)odd << 56);
            ulong actual = q[i];
            if (actual != expect)
                owner.Report(Mk("Retention", block, p + i * 8, pass, expect, actual));
            if ((i & 0x3FFFF) == 0) ct.ThrowIfCancellationRequested();
        }
        for (long i = count * 8; i < len; i++)
        {
            byte expect = ((i & 1) == 0) ? even : odd;
            if (p[i] != expect) owner.Report(Mk("Retention", block, p + i, pass, expect, p[i]));
        }
    }

    /// <summary>
    /// 静置：等待 N 秒，期间不访问被测内存。
    ///
    /// **必须用可取消的等待，不能用 Thread.Sleep**：Sleep 无法被中断，
    /// 用户点了停止要等满 5 分钟才响应，会被当成程序卡死。
    /// 用 CancellationToken 的等待句柄可以立刻响应取消。
    ///
    /// 同时阻止系统睡眠：静置期间 CPU/内存全空闲，正是 Windows 判定可以睡眠的条件。
    /// 一旦睡过去，计时基准与真实时间不符，静置时长就失真了。
    /// </summary>
    private void Settle(int workerIndex, int pass, int blockIndex, TimeSpan sleep, CancellationToken ct)
    {
        SetBeatState(Heartbeat.State.Settling);
        // 先写一次心跳，让「正在静置」这个状态落到文件里（只由 worker 0 写，避免多 worker 覆写同一文件）。
        // force：静置状态切换不能被每秒一次的节流吃掉，否则心跳会停在 running，看着像卡死。
        if (workerIndex == 0) Beat(0, pass, PatternKind.Retention, blockIndex, ct, force: true);

        bool sleepBlocked = Native.PreventSleep();
        if (!sleepBlocked)
            StatusChanged?.Invoke(UiLanguage.L("Status.SleepNotBlocked"));

        long deadline = System.Diagnostics.Stopwatch.GetTimestamp()
                        + (long)(sleep.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        Volatile.Write(ref _workerSettleDeadlines[workerIndex], deadline);
        try
        {
            if (ct.WaitHandle.WaitOne(sleep))
                ct.ThrowIfCancellationRequested();   // 抛 OperationCanceledException，由上层捕获
        }
        finally
        {
            Volatile.Write(ref _workerSettleDeadlines[workerIndex], 0L);
            Native.AllowSleep();
        }
    }

    /// <summary>
    /// 某块在某一轮使用的背景极性：相邻块互补、相邻轮互换，保证单次静置窗口内两种极性同时存在。
    internal static (byte Even, byte Odd) RetentionBlockPolarity(int blockIndex, int pass)
    {
        bool first = ((blockIndex + pass - 1) & 1) == 0;
        return first ? ((byte)0x55, (byte)0xAA) : ((byte)0xAA, (byte)0x55);
    }

    /// <summary>
    /// 是否开始下一轮完整静置：每趟固定睡满目标秒数（不拉长也不截短）。
    /// 给目标秒数留出至多 5 秒的写入/回读余量（如 10 分钟=600s 配 300s 静置，第一趟加写读约花 301 秒，
    /// 留 5 秒余量后剩余 299s 仍允许跑第二趟完整 300s），余量之外放不下完整一趟就不硬凑。
    /// </summary>
    internal static bool ShouldStartRetentionDwell(double remainingSeconds, double dwellSeconds)
    {
        if (remainingSeconds <= 0 || dwellSeconds <= 0) return false;
        double grace = Math.Min(5.0, dwellSeconds * 0.05);
        return remainingSeconds + grace >= dwellSeconds;
    }
}
