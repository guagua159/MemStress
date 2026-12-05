using System.Runtime.Intrinsics;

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
    /// 保留时间测试：写满 → 静置 → 回读校验。
    ///
    /// 结构上分三段，中间那段**不能有任何内存访问**——包括读别的块。
    /// 这也是它必须独占 worker 的原因：若该 worker 在静置期间去跑下一个块，
    /// 那段访问会刷新行缓冲，静置就白等了。
    /// <paramref name="workerIndex"/> 只用于心跳（见 <see cref="Settle"/>）。
    /// </summary>
    private void Retention(byte* p, long len, MemoryBlock block, int pass, int workerIndex, CancellationToken ct, StressEngine owner)
    {
        // 极性 0：0x55 / 0xAA 交替；极性 1：两者互换。
        // 两趟都要跑：耦合故障通常是方向性的，只测一种极性会漏一半。
        for (int polarity = 0; polarity < 2; polarity++)
        {
            byte even = polarity == 0 ? (byte)0x55 : (byte)0xAA;
            byte odd = polarity == 0 ? (byte)0xAA : (byte)0x55;

            // ---- 第一段：写入 ----
            // 非临时写：让数据真正落到 DRAM，不留在缓存里。
            // 若留在缓存，静置期间的刷新与漏电根本不会影响它——测的就不是内存了。
            WriteRetentionPattern(p, len, even, odd);

            // 注入自检：写入之后、静置之前篡改。这个位置是本模式的检测力所在——
            // 若放在静置之后（校验之前），就退化成一次普通的即时校验，
            // 那 Retention 与现有模式没有区别，注入通过也不能证明它能抓漏电。
            owner.ApplyFault(p, len);

            // ---- 第二段：静置 ----
            Settle(owner, workerIndex, pass, block.Index, ct);

            // ---- 第三段：回读校验 ----
            owner.SetBeatState(Heartbeat.State.Verifying);
            VerifyRetentionPattern(p, len, even, odd, block, pass, ct, owner);
            owner.SetBeatState(Heartbeat.State.Running);
        }
    }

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
        // 每次迭代写两个 32 字节向量（共 8 个 ulong）但只前进 4 个 ulong，
        // 所以第二次写入的守卫必须按「本次要写的全部 8 个 ulong 都在界内」判：
        // 写成 i + 4 <= count 时，末次迭代 i = count - 4 会写出 q + count 起的 32 字节，
        // 越过块尾（块由 VirtualAlloc 精确预留，没有尾部余量）——那是越界写，
        // 会改写相邻测试块（被报成假内存错误）或直接访问违例崩溃。
        for (long i = 0; i < count; i += 4)
        {
            Vector256.StoreAlignedNonTemporal(Vector256.Create(pattern), q + i);
            if (i + 8 <= count) Vector256.StoreAlignedNonTemporal(Vector256.Create(pattern), q + i + 4);
        }
        // 尾部不足 8 字节：逐字节补齐。块来自 VirtualAlloc，len 是 8 的倍数，
        // 但这里仍然处理，避免将来有人改块大小时静默漏写。
        for (long i = count * 8; i < len; i++) p[i] = ((i & 1) == 0) ? even : odd;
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
    private void Settle(StressEngine owner, int workerIndex, int pass, int blockIndex, CancellationToken ct)
    {
        int seconds = Math.Clamp(_opt.RetentionSeconds, RetentionMinSeconds, RetentionMaxSeconds);
        // 静置不得超出本次配置时长：时长是硬上限（见 StressEngine.DurationReached）。
        // Retention 的静置被 Clamp 到最少 180 秒 × 2 趟极性，用户填 1 分钟时
        // 若不夹取，这一块就要睡 360 秒——「时长到」的报告里实际跑了几十分钟。
        // 用剩余时长夹取而不是直接跳过静置：静置是本模式的检测力所在，
        // 跳过就等于把 Retention 退化成一次即时校验。
        double left = _opt.DurationSeconds - owner.ElapsedSeconds;
        if (left <= 0) return;
        if (left < seconds) seconds = (int)Math.Max(1, left);

        owner.SetBeatState(Heartbeat.State.Settling);
        // 先写一次心跳，让「正在静置」这个状态落到文件里。
        // 否则用户看到的心跳会停在静置前的最后一个块，误以为卡死了。
        //
        // 只有 worker 0 写（审计 D 项）：Beat() 的规矩就是「多 worker 同时覆写同一文件
        // 会互相踩」。Retention 下每个 worker 各自静置不同的块，若都写心跳，
        // 蓝屏后文件里停在哪个块全看运气。此前这里写的是 Beat(0, ...)——冒充 worker 0，
        // 恰好绕过了那条规矩。
        if (workerIndex == 0) Beat(0, pass, PatternKind.Retention, blockIndex, ct);

        bool sleepBlocked = Native.PreventSleep();
        if (!sleepBlocked)
            StatusChanged?.Invoke(UiLanguage.L("Status.SleepNotBlocked"));

        try
        {
            // WaitHandle.WaitOne 会在取消时立刻返回 false。
            // 注意：令牌已取消时 WaitOne 直接返回，不会睡满。
            if (ct.WaitHandle.WaitOne(TimeSpan.FromSeconds(seconds)))
                ct.ThrowIfCancellationRequested();   // 抛 OperationCanceledException，由上层捕获
        }
        finally
        {
            Native.AllowSleep();
        }
    }
}
