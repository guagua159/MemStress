using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed unsafe class FaultMatrixTests
{
    [Fact]
    public void FaultMatrix_Positive_AllCellsPass()
    {
        var r = SelfTest.RunFaultMatrixCore();
        Assert.True(r.Passed, string.Join(" | ", r.Failures.Select(f => $"{f.Label}: {f.Reason}")));
        Assert.Equal(0, SelfTest.FaultMatrixExitCode(r));
        // 7 模式段数：AddressAsData / RandomFill 各 1 段，其余 5 个各 2 段 → 12 段 × 8 故障 = 96 核心格
        Assert.Equal(96, r.CoreCells);
        Assert.Equal(7, r.BaselineCells);
        Assert.Equal(1, r.IntermittentCells);
        Assert.Equal(104, r.TotalCells);
        Assert.Equal(104, r.PassedCells);
        Assert.Empty(r.Failures);
        Assert.True(r.ElapsedMs < 30_000, $"矩阵核心总耗时应远小于旧外部进程矩阵，实测 {r.ElapsedMs:F0}ms");
    }

    private static (List<MemoryError> Samples, long TrueErrors, long ReportedErrors) RunRealCellSamples(
        FaultKind fault, PatternKind pattern = PatternKind.MovingInversion, int segment = 1)
    {
        var arena = MemoryArena.Allocate(2 * 1024 * 1024, 2 * 1024 * 1024, 1);
        try
        {
            var block = arena.Blocks[0];
            using var eng = new EngineCore(new TestOptions { FaultKind = fault, InjectError = true, InjectSegment = segment });
            long delta = eng.RunInjectedForTest(pattern, block, segment);
            return (eng.FrozenSamples.ToList(), delta, eng.ReportedErrors);
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }
    }

    private static MemoryError With(MemoryError src, long? offset = null, ulong? expected = null, ulong? actual = null) => new()
    {
        Timestamp = src.Timestamp, ThreadId = src.ThreadId, Pass = src.Pass, Pattern = src.Pattern,
        BlockIndex = src.BlockIndex,
        OffsetInBlock = offset ?? src.OffsetInBlock,
        AbsoluteAddress = src.AbsoluteAddress,
        Expected = expected ?? src.Expected,
        Actual = actual ?? src.Actual
    };

    [Fact]
    public void FaultMatrix_Judge_RejectsMutatedSamplesAcrossFaultKinds()
    {
        // 先取每种故障真实通过判据的样本作为「好底子」
        var good = new Dictionary<FaultKind, (List<MemoryError> Samples, long TrueErrors, long ReportedErrors)>();
        foreach (var f in new[] { FaultKind.ByteFlip, FaultKind.BitFlip, FaultKind.Coupling, FaultKind.StuckAt, FaultKind.BusLane, FaultKind.RowStripe, FaultKind.Burst, FaultKind.AddressAlias })
        {
            var g = RunRealCellSamples(f);
            Assert.Null(SelfTest.ValidateCellSamples(f, 2L * 1024 * 1024, g.Samples, g.TrueErrors, g.ReportedErrors));
            good[f] = g;
        }

        // 1) 漏检：真值计数为 0 / 样本为空
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, good[FaultKind.ByteFlip].Samples, 0, good[FaultKind.ByteFlip].ReportedErrors));
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, new List<MemoryError>(), 10, 0));
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, good[FaultKind.ByteFlip].Samples, 2, 50)); // 真值 < 上报

        // 2) 假错误：Expected == Actual（零差异字节）
        var bf = good[FaultKind.ByteFlip];
        var zeroDiff = new List<MemoryError>(bf.Samples) { With(bf.Samples[0], expected: bf.Samples[0].Actual, actual: bf.Samples[0].Actual) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, zeroDiff, bf.TrueErrors, bf.ReportedErrors));

        // 3) 掩码特征被破坏：ByteFlip 只有一位变化（不是 0xFF）、BitFlip 一次翻两位、Coupling 整字节翻转
        var badByteFlip = new List<MemoryError>(bf.Samples);
        badByteFlip[0] = With(bf.Samples[0], actual: bf.Samples[0].Expected ^ 0x01UL);
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, badByteFlip, bf.TrueErrors, bf.ReportedErrors));

        var bitGood = good[FaultKind.BitFlip];
        var badBitFlip = new List<MemoryError>(bitGood.Samples) { With(bitGood.Samples[0], actual: bitGood.Samples[0].Expected ^ 0x03UL) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.BitFlip, 2L * 1024 * 1024, badBitFlip, bitGood.TrueErrors, bitGood.ReportedErrors));

        var coupGood = good[FaultKind.Coupling];
        var badCoup = new List<MemoryError>(coupGood.Samples) { With(coupGood.Samples[0], actual: coupGood.Samples[0].Expected ^ 0xFFUL) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.Coupling, 2L * 1024 * 1024, badCoup, coupGood.TrueErrors, coupGood.ReportedErrors));

        // 4) StuckAt 违反「只能清位不能置位」：期望 0x10 实际 0x50（凭空多了 0x40 位）
        var stGood = good[FaultKind.StuckAt];
        var badStuck = new List<MemoryError>(stGood.Samples) { With(stGood.Samples[0], expected: 0x10, actual: 0x50) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.StuckAt, 2L * 1024 * 1024, badStuck, stGood.TrueErrors, stGood.ReportedErrors));

        // 5) BusLane 错位置（非 lane 3 或不在前 4 KiB）/ 写入非 0 非 0xFF
        var blGood = good[FaultKind.BusLane];
        var badBusLane = new List<MemoryError>(blGood.Samples) { With(blGood.Samples[0], offset: 0x5000 + 3) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.BusLane, 2L * 1024 * 1024, badBusLane, blGood.TrueErrors, blGood.ReportedErrors));

        // 6) 误报扩散/错位：样本落在非 PointAt 注入偏移上（好样本偏移 + 1 字节，相邻 32 KiB 内不可能撞下一个注入点）
        var spread = new List<MemoryError>(bf.Samples) { With(bf.Samples[0], offset: bf.Samples[0].OffsetInBlock + 1) };
        Assert.NotNull(SelfTest.ValidateCellSamples(FaultKind.ByteFlip, 2L * 1024 * 1024, spread, bf.TrueErrors, bf.ReportedErrors));
    }

    [Fact]
    public void FaultMatrix_EndToEnd_NegativeMissedCell_FailsReportAndExitCode()
    {
        // 端到端负向自测：只把「MovingInversion / BusLane / 第 2 段」模拟成引擎漏检（返回 0），其余格仍走真实引擎。
        // 矩阵执行器必须把整次判 FAIL、只标红这一格、定位信息准确，且退出码映射为 2。
        var r = SelfTest.RunFaultMatrixCore(
            patterns: new[] { PatternKind.MovingInversion },
            cellRunnerForTest: (eng, f, pat, block, seg) =>
                (f == FaultKind.BusLane && seg == 2) ? 0 : eng.RunInjectedForTest(pat, block, seg));

        Assert.False(r.Passed);
        Assert.Equal(2, SelfTest.FaultMatrixExitCode(r));
        Assert.Equal(2 * 8 + 1 + 1, r.TotalCells); // 2 段×8 核心 + 1 基线 + 1 间歇（间歇不受 cellRunner 影响）
        Assert.Equal(1, r.FailedCells);
        Assert.Equal(1, r.FailedCells == 1 ? r.Failures.Count : -1);
        var fail = Assert.Single(r.Failures);
        Assert.Equal("core", fail.Category);
        Assert.Equal("MovingInversion", fail.Pattern);
        Assert.Equal(nameof(FaultKind.BusLane), fail.Fault);
        Assert.Equal(2, fail.Segment);
        Assert.Contains("漏检", fail.Reason);
        Assert.True(fail.TrueErrors == 0);
    }

    [Fact]
    public void FaultMatrix_Intermittent_StrictSequence_CatchesCycleChangesOldWindowMisses()
    {
        // 模拟把周期规律从 %3（33.3% 跳过）改成 %4（25% 跳过）：旧宽窗口 [15%,50%] 会放行，新判据必须拒绝。
        var mod4 = Enumerable.Range(1, 90).Select(n => n % 4 == 0 ? 0L : 8L).ToList();
        Assert.NotNull(SelfTest.ValidateIntermittentSequence(mod4));

        long n4 = mod4.Sum();
        long applied4 = mod4.Count(d => d > 0);
        long skipped4 = 90 - applied4;
        int skipPct4 = (int)(skipped4 * 100 / (double)(applied4 + skipped4));
        bool oldWindowWouldPass4 = applied4 >= 10 && skipped4 >= 5 && n4 > 0 && skipPct4 is >= 15 and <= 50;
        Assert.True(oldWindowWouldPass4, "前提核对：旧 [15%,50%] 窗口确实抓不到 %4 跳过变化，才能体现新判据的增量价值");

        // 模拟单次周期错跳：把唯一一次该跳过的第 3 次改成落地——旧窗口纹丝不动，新判据当场拒绝。
        var singleSkipBug = Enumerable.Range(1, 90).Select(n => n % 3 == 0 ? 0L : 8L).ToList();
        Assert.Null(SelfTest.ValidateIntermittentSequence(singleSkipBug)); // 正确 %3 序列先通过
        singleSkipBug[2] = 8L; // 第 3 次（serial=3，应跳过）错误落地
        Assert.NotNull(SelfTest.ValidateIntermittentSequence(singleSkipBug));

        long sa = singleSkipBug.Count(d => d > 0), ss = 90 - sa;
        int singleSkipPct = (int)(ss * 100 / (double)(sa + ss));
        Assert.True(sa >= 10 && ss >= 5 && singleSkipPct is >= 15 and <= 50, "旧窗口同样漏掉单次错跳");
    }
}
