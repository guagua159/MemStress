using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 引擎内核热路径测试：门面与直接 EngineCore 结果逐字节一致、120 格分段故障检出矩阵、
/// 哨兵页越界守卫、WalkSet 首次读定位、热路径零堆分配，以及 Start/WorkerLoop/Stop 端到端闭环。
/// </summary>
public sealed class EngineCorePatternKernelTests
{
    private static readonly PatternKind[] NonRetentionPatterns =
    {
        PatternKind.MovingInversion, PatternKind.AddressAsData, PatternKind.RandomFill,
        PatternKind.BlockCopy, PatternKind.WalkingOnes, PatternKind.Checkerboard, PatternKind.ModuloX, PatternKind.RandomAddr
    };

    private static TestOptions Opt() => new()
    {
        FixedMiB = 64,
        ChunkMiB = 64,
        Threads = 1,
        DurationSeconds = 5,
        Profile = StressProfile.Quick
    };

    private static unsafe byte[] SnapshotBytes(byte* p, long len) => new ReadOnlySpan<byte>(p, (int)len).ToArray();

    // ---------- 1. 门面转发与直接驱动内核逐字节等价：同一块内存先后跑两种入口，干净结果字节完全一致 ----------

    [Theory]
    [InlineData(PatternKind.MovingInversion)]
    [InlineData(PatternKind.AddressAsData)]
    [InlineData(PatternKind.RandomFill)]
    [InlineData(PatternKind.BlockCopy)]
    [InlineData(PatternKind.WalkingOnes)]
    [InlineData(PatternKind.Checkerboard)]
    [InlineData(PatternKind.ModuloX)]
    [InlineData(PatternKind.RandomAddr)]
    [InlineData(PatternKind.Retention)]
    public unsafe void RunPatternForTest_FacadeAndDirectCoreByteIdentical(PatternKind kind)
    {
        const long len = 65536;
        using var buf = new GuardedBuffer(len);

        var legacy = new StressEngine(Opt());
        legacy.RunPatternForTest(kind, buf.Base, len, buf.Block, pass: 2);
        Assert.Equal(0, legacy.Errors);
        byte[] expectedBytes = SnapshotBytes(buf.Base, len);

        var core = new EngineCore(Opt());
        core.RunPatternForTest(kind, buf.Base, len, buf.Block, pass: 2);
        Assert.Equal(0, core.Errors);
        byte[] actualBytes = SnapshotBytes(buf.Base, len);

        Assert.Equal(expectedBytes, actualBytes);
    }

    // ---------- 2. 120 格分段注入矩阵（15 段 × 8 故障）：Next 内核每段每类故障都能自行检出 ----------

    [Fact]
    public unsafe void VectorizedAddressAndCheckerboard_CleanLayoutAndSegment2Expected_AreExact()
    {
        const long len = 1L * 1024 * 1024 + 24; // 故意带非 32 字节整数倍的字尾，同时覆盖向量尾与标量尾
        var arena = MemoryArena.Allocate(2 * 1024 * 1024, 2 * 1024 * 1024, 1);
        try
        {
            var block = arena.Blocks[0];
            long count = len / 8;
            const ulong M = 0x9E3779B97F4A7C15UL;

            using (var core = new EngineCore(new TestOptions { InjectError = false }))
            {
                core.RunPatternForTest(PatternKind.AddressAsData, block.Base, len, block, pass: 1);
                Assert.Equal(0, core.Errors);
                Assert.Equal(2, EngineCore.SegmentCount(PatternKind.AddressAsData));
                ulong addrBase = (ulong)block.Base;
                ulong* q = (ulong*)block.Base;
                for (long k = 0; k < count; k++)
                    Assert.True(q[k] == ~((addrBase + (ulong)k * 8) ^ M), $"AddressAsData 终态第 {k} 字不是补码原图");
            }

            using (var core = new EngineCore(new TestOptions { InjectError = false }))
            {
                core.RunPatternForTest(PatternKind.Checkerboard, block.Base, len, block, pass: 1);
                Assert.Equal(0, core.Errors);
                ulong* q = (ulong*)block.Base;
                for (long k = 0; k < count; k++)
                {
                    ulong want = (k & 1) == 0 ? 0xAAAAAAAAAAAAAAAAUL : 0x5555555555555555UL;
                    Assert.True(q[k] == want, $"Checkerboard 第 2 极性终态第 {k} 字不符");
                }
            }

            // 第 2 段注入落在段 2 反向校验之前、块里仍是原图 V(addr)：上报的 Expected 必须等于 V(addr)
            using (var core = new EngineCore(new TestOptions
            {
                FaultKind = FaultKind.ByteFlip, InjectError = true, InjectSegment = 2
            }))
            {
                long det = core.RunInjectedForTest(PatternKind.AddressAsData, block, segment: 2);
                Assert.True(det > 0);
                var s = core.FrozenSamples[0];
                ulong want = ((ulong)(block.Base + s.OffsetInBlock)) ^ M;
                Assert.Equal(want, s.Expected);
            }
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }
    }

    [Fact]
    public void SegmentMatrix_All120Cells_DetectedOnNextKernels()
    {
        var faults = new[]
        {
            FaultKind.ByteFlip, FaultKind.StuckAt, FaultKind.BitFlip, FaultKind.BusLane,
            FaultKind.AddressAlias, FaultKind.Coupling, FaultKind.RowStripe, FaultKind.Burst
        };

        var arena = MemoryArena.Allocate(1 << 20, 1 << 20, 1);
        try
        {
            var block = arena.Blocks[0];
            int cells = 0;
            var failedCells = new List<string>();
            foreach (var kind in NonRetentionPatterns)
            {
                int segments = EngineCore.SegmentCount(kind);
                Assert.Equal(StressEngine.SegmentCount(kind), segments);
                for (int seg = 1; seg <= segments; seg++)
                {
                    foreach (var fault in faults)
                    {
                        cells++;
                        using var core = new EngineCore(new TestOptions
                        {
                            FaultKind = fault,
                            InjectError = true,
                            InjectSegment = seg
                        });
                        long detections = core.RunInjectedForTest(kind, block, seg);
                        if (detections <= 0)
                            failedCells.Add($"{kind}/seg{seg}/{fault}");
                    }
                }
            }
            Assert.Equal(120, cells);
            Assert.True(failedCells.Count == 0,
                "Next 内核漏检格子：" + string.Join(", ", failedCells));
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }
    }

    // ---------- 3. 哨兵页越界守卫（与 PatternBoundsTests 同规格） ----------

    [Theory]
    [InlineData(PatternKind.MovingInversion)]
    [InlineData(PatternKind.AddressAsData)]
    [InlineData(PatternKind.RandomFill)]
    [InlineData(PatternKind.BlockCopy)]
    [InlineData(PatternKind.WalkingOnes)]
    [InlineData(PatternKind.Checkerboard)]
    [InlineData(PatternKind.ModuloX)]
    [InlineData(PatternKind.RandomAddr)]
    [InlineData(PatternKind.Retention)]
    public unsafe void RunPatternForTest_DoesNotCrossGuardPage(PatternKind kind)
    {
        long[] lengths = { 4096, 4096 * 2, (1 << 20) + 32, 65536 + 4096 };
        foreach (long len in lengths)
        {
            using var buf = new GuardedBuffer(len);
            var core = new EngineCore(Opt());
            core.RunPatternForTest(kind, buf.Base, len, buf.Block, pass: 1);
            Assert.True(core.Errors == 0, $"{kind} len={len} 干净内存报错 {core.Errors} 条");
        }
    }

    // ---------- 4. WalkSet 反射与静态契约 ----------

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    [InlineData(31)]
    [InlineData(64)]
    [InlineData(127)]
    public unsafe void WalkSet_Reflection_UsesFirstReadVector(int badOffset)
    {
        var method = typeof(EngineCore).GetMethod("WalkSet", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        using var buf = new GuardedBuffer(4096);
        const long bytes = 128;
        for (int i = 0; i < bytes; i++) buf.Base[i] = 0x00;
        buf.Base[badOffset] = 0x80;

        var core = new EngineCore(Opt());
        var samples = new List<MemoryError>();
        core.ErrorFound += samples.Add;

        method!.Invoke(null, new object?[]
        {
            Pointer.Box(buf.Base, typeof(byte*)),
            bytes, (byte)0x00, (byte)0x01, buf.Block, 1, CancellationToken.None, core
        });

        Assert.Equal(1, core.Errors);
        Assert.Equal(1, core.ReportedErrors);
        var e = Assert.Single(samples);
        Assert.Equal(badOffset, e.OffsetInBlock);
        Assert.Equal(0UL, e.Expected);
        Assert.Equal(0x80UL, e.Actual);
        Assert.Equal(0x01, buf.Base[badOffset]);
    }

    [Fact]
    public void StaticContracts_MatchLegacyEngine()
    {
        foreach (PatternKind k in Enum.GetValues<PatternKind>())
        {
            Assert.Equal(StressEngine.SegmentCount(k), EngineCore.SegmentCount(k));
            for (int pass = 1; pass <= 3; pass++)
            {
                for (int blockIdx = 0; blockIdx < 4; blockIdx++)
                {
                    Assert.Equal(StressEngine.RetentionBlockPolarity(blockIdx, pass),
                        EngineCore.RetentionBlockPolarity(blockIdx, pass));
                    Assert.Equal(StressEngine.ComputeRandomSeed(blockIdx, pass, blockIdx * 1024L),
                        EngineCore.ComputeRandomSeed(blockIdx, pass, blockIdx * 1024L));
                }
            }
        }
        Assert.Equal(StressEngine.SliceBytes, EngineCore.SliceBytes);
        Assert.Equal(StressEngine.RetentionMinSeconds, EngineCore.RetentionMinSeconds);
        Assert.Equal(StressEngine.RetentionMaxSeconds, EngineCore.RetentionMaxSeconds);
        for (double rem = 0; rem <= 600; rem += 17)
        {
            Assert.Equal(StressEngine.ShouldStartRetentionDwell(rem, 180),
                EngineCore.ShouldStartRetentionDwell(rem, 180));
        }
    }

    // ---------- 5. 热路径零堆分配 ----------

    [Fact]
    public unsafe void HotPath_PatternSliceLoop_ZeroHeapAllocation()
    {
        const long len = 4 * 1024 * 1024;
        using var buf = new GuardedBuffer(len);
        var core = new EngineCore(Opt());

        foreach (var k in NonRetentionPatterns)
            core.RunPatternForTest(k, buf.Base, len, buf.Block, pass: 1); // JIT 预热

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int round = 0; round < 5; round++)
        {
            foreach (var k in NonRetentionPatterns)
                core.RunPatternForTest(k, buf.Base, len, buf.Block, pass: 2 + round);
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(0, core.Errors);
        Assert.True(allocated < 1024, $"热路径产生了 {allocated} 字节堆分配");
    }

    // ---------- 6. Next Start / WorkerLoop / Stop 端到端闭环 ----------

    private static async Task<EngineCore> RunNextUntilDoneAsync(TestOptions opt, double timeoutSec, TimeSpan? settle = null, IEngineClock? clock = null)
    {
        var core = new EngineCore(opt);
        if (settle.HasValue) core.SettleSleepForTests = settle.Value;
        if (clock is not null) core.ClockForTests = clock;
        var sw = Stopwatch.StartNew();
        core.Start();
        while (core.IsRunning && sw.Elapsed.TotalSeconds < timeoutSec)
            await Task.Delay(20);
        Assert.False(core.IsRunning, $"压测超过 {timeoutSec}s 仍未自然停止");
        Assert.False(core.StoppedByWorkerFault, "worker 异常中止");
        return core;
    }

    [Fact]
    public async Task NextStart_NaturalDuration_CompleteCoverageThenReleaseOnStop()
    {
        var opt = new TestOptions
        {
            FixedMiB = 256, ChunkMiB = 64, Threads = 2, DurationSeconds = 8,
            Profile = StressProfile.Quick
        };
        // 步进时钟每次读 Elapsed 前进 2s：worker 跑完首轮后在第 4~5 次时钟读取到达 8s 虚拟时长即停（真实耗时毫秒级）。
        using var core = await RunNextUntilDoneAsync(opt, timeoutSec: 40, clock: new StepEngineClock(TimeSpan.FromSeconds(2)));

        // worker 自然跑完后、Stop/CompleteRun 前：计时停住、Arena 仍保留供报告读 TotalBytes
        Assert.False(core.IsRunning);
        Assert.False(core.CoverageIncomplete, "自然跑满时长却首轮未覆盖完");
        Assert.Equal(256L * 1024 * 1024, core.TotalBytes);
        Assert.Null(core.Outcome);

        var o = core.Stop();
        Assert.True(o.Elapsed.TotalSeconds >= 8.0, $"虚拟时钟自然结束时长应 >= 8s，实际 {o.Elapsed.TotalSeconds:F2}s");
        Assert.Equal(RunOutcomeKind.CompletedDuration, o.Kind);
        Assert.Equal(RunPhase.Terminal, core.Phase);
        Assert.False(core.IsRunning);
        Assert.Equal(0, o.Errors);
        Assert.Equal(0, o.WorkersWithoutFullPass);
        Assert.True(core.CtsDisposed);
        Assert.Equal(0, core.TotalBytes); // 全部 worker 退出后 Arena 已归还

        var snapAfter = core.Snapshot();
        Assert.True(snapAfter.BytesDone > 0);
        Assert.Equal(o.Elapsed, snapAfter.Elapsed);
    }

    [Fact]
    public async Task NextStart_InjectedByteFlip_DetectsRealMemoryCorruption()
    {
        var opt = new TestOptions
        {
            FixedMiB = 256, ChunkMiB = 64, Threads = 2, DurationSeconds = 2,
            OnlyPattern = "MovingInversion", InjectError = true, FaultKind = FaultKind.ByteFlip
        };
        // 并发 2 线程下故障不得被其它 worker「偷走」落到别的块（审计 B 项回归）。
        using var core = new EngineCore(opt);
        // 步进 100ms：首轮内只读一次时钟（0.1s 虚拟 < 2s 预算），首轮注入 ByteFlip 完整检出后毫秒级到点。
        core.ClockForTests = new StepEngineClock(TimeSpan.FromMilliseconds(100));
        var blocksSeen = new List<int>();
        var gate = new object();
        core.ErrorFound += e => { lock (gate) blocksSeen.Add(e.BlockIndex); };

        var sw = Stopwatch.StartNew();
        core.Start();
        while (core.IsRunning && sw.Elapsed.TotalSeconds < 20)
            await Task.Delay(20);
        Assert.False(core.IsRunning, "压测超过 20s 仍未停止");
        Assert.False(core.StoppedByWorkerFault);
        var o = core.Stop();
        Assert.True(o.Errors > 0, "Next 生产 WorkerLoop 注入 ByteFlip 未检出");
        Assert.True(o.ReportedErrors > 0 && o.ReportedErrors <= 200);
        Assert.False(core.StoppedByWorkerFault);
        Assert.NotEmpty(blocksSeen);
        Assert.All(blocksSeen, b => Assert.Equal(0, b));
    }

    [Fact]
    public async Task NextStart_StopOnErrors_StopReasonIsErrorLimitAndCountsExact()
    {
        var opt = new TestOptions
        {
            FixedMiB = 256, ChunkMiB = 64, Threads = 2, DurationSeconds = 60,
            OnlyPattern = "MovingInversion", InjectError = true, FaultKind = FaultKind.ByteFlip,
            StopOnErrors = 5
        };
        using var core = await RunNextUntilDoneAsync(opt, timeoutSec: 20);
        Assert.True(core.StoppedByErrorLimit);
        var o = core.CompleteRun();
        Assert.Equal(RunOutcomeKind.ErrorLimitReached, o.Kind);
        Assert.Equal(5, o.Errors);
        Assert.True(core.StoppedByErrorLimit);
        Assert.False(core.StoppedByWorkerFault);
    }

    [Fact]
    public async Task NextStart_Intermittent_HasAppliedAndSkippedCycles()
    {
        var opt = new TestOptions
        {
            FixedMiB = 128, ChunkMiB = 64, Threads = 1, DurationSeconds = 10,
            OnlyPattern = "MovingInversion", InjectError = true, FaultKind = FaultKind.Intermittent
        };
        // 步进 100ms：虚拟 10s 到点只需约百次时钟读取，真实约百轮压测（1s 量级）替代真睡 10s。
        using var core = await RunNextUntilDoneAsync(opt, timeoutSec: 40, clock: new StepEngineClock(TimeSpan.FromMilliseconds(100)));
        var o = core.Stop();
        Assert.True(core.IntermittentApplied > 0, "间歇注入从未落地");
        Assert.True(core.IntermittentSkipped > 0, "间歇注入从未跳过");
        Assert.True(o.Errors > 0);
    }

    [Fact]
    public void NextStart_ManualStopMidFirstPass_TerminatesPromptlyWithoutLeak()
    {
        // 用 Retention 制造确定的长窗口：首轮写完进入静置驻留（Settle 用 ct.WaitHandle 等待，取消即醒）时
        // _workersWithFullPass 尚不递增且 worker 确实活着，「首轮未完成」窗口持续整个静置期（秒级以上）。
        // 注意 DurationSeconds 必须大于 RetentionSeconds，否则预算闸 ShouldStartRetentionDwell 会提前跳过静置。
        // 普通 3 模式首轮实测在负载下约 70ms 即跑完，主线程稍被晚调度就会错过窗口误判（云端连挂两次已证实）。
        var opt = new TestOptions
        {
            FixedMiB = 1024, ChunkMiB = 64, Threads = 4, DurationSeconds = 600,
            OnlyPattern = "Retention", RetentionSeconds = EngineCore.RetentionMinSeconds
        };
        using var core = new EngineCore(opt);
        core.Start();
        bool allInFirstPass = SpinWait.SpinUntil(
            () => core.WorkersWithoutFullPass == opt.Threads, TimeSpan.FromSeconds(15));
        Assert.True(allInFirstPass, $"15 秒内未等到全部 worker 处于首轮未完成状态（当前 withoutFull={core.WorkersWithoutFullPass}）");
        Assert.True(core.IsRunning);

        var sw = Stopwatch.StartNew();
        core.RequestUserStop();
        var o = core.CompleteRun();
        sw.Stop();

        Assert.Equal(RunOutcomeKind.UserRequested, o.Kind);
        Assert.False(o.StopTimedOut);
        Assert.True(o.CoverageIncomplete, $"首轮未跑完就被手动停止应如实标记覆盖不足（withoutFull={o.WorkersWithoutFullPass}）");
        Assert.True(core.CoverageIncomplete);
        Assert.False(core.IsRunning);
        Assert.True(core.CtsDisposed);
        Assert.Equal(0, core.TotalBytes); // 全部退出后内存已归还
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"取消收尾过慢：{sw.Elapsed.TotalSeconds:F2}s");
    }

    [Fact]
    public async Task NextStart_Retention_CompressedSettle_CompletesCleanly_AndBudgetShortageReported()
    {
        var goodOpt = new TestOptions
        {
            FixedMiB = 64, ChunkMiB = 16, Threads = 2, DurationSeconds = 4,
            RetentionSeconds = EngineCore.RetentionMinSeconds, OnlyPattern = "Retention"
        };
        using var good = await RunNextUntilDoneAsync(goodOpt, timeoutSec: 15, settle: TimeSpan.FromMilliseconds(60));
        var goodOutcome = good.Stop();
        Assert.Equal(RunOutcomeKind.CompletedDuration, goodOutcome.Kind);
        Assert.False(good.RetentionCoverageIncomplete);
        Assert.False(good.CoverageIncomplete);
        Assert.True(good.Snapshot().BytesDone > 0);
        Assert.Equal(0, goodOutcome.Errors);

        var shortOpt = new TestOptions
        {
            FixedMiB = 32, ChunkMiB = 16, Threads = 1, DurationSeconds = 1,
            RetentionSeconds = EngineCore.RetentionMinSeconds, OnlyPattern = "Retention"
        };
        using var shortCore = await RunNextUntilDoneAsync(shortOpt, timeoutSec: 10, settle: TimeSpan.FromSeconds(30));
        var shortOutcome = shortCore.Stop();
        Assert.Equal(RunOutcomeKind.RetentionIncomplete, shortOutcome.Kind);
        Assert.True(shortCore.RetentionCoverageIncomplete);
        Assert.True(shortOutcome.RetentionIncompleteBlocks > 0);
    }
}
