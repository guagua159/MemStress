using System;
using System.Diagnostics;
using System.Threading;
using MemStress.Core;
using MemStress.Core.Next;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 阶段 4 门面接线契约测试：StressEngine 委托到 Next.EngineCore 后，
/// 生命周期（Stop 保留 Arena 供报告读、Dispose 才释放、Idle 安全、同实例可重开）
/// 与测试接缝、事件转发、SessionOutcome 四维度判定均与旧门面语义一致。
/// </summary>
public sealed class StressEngineFacadeTests
{
    private static TestOptions FastOpt() => new()
    {
        FixedMiB = 32,
        ChunkMiB = 16,
        Threads = 1,
        DurationSeconds = 1,
        OnlyPattern = "MovingInversion"
    };

    [Fact]
    public void Stop_PreservesArenaAndTotalBytes_UntilDisposeReleases()
    {
        var engine = new StressEngine(FastOpt());
        long totalAfterStop;
        engine.Start();
        var sw = Stopwatch.StartNew();
        while (engine.IsRunning && sw.Elapsed.TotalSeconds < 10)
            Thread.Sleep(20);

        engine.Stop();
        Assert.False(engine.IsRunning);
        Assert.NotNull(engine.Arena);
        totalAfterStop = engine.TotalBytes;
        Assert.Equal(engine.Arena!.TotalBytes, totalAfterStop);
        Assert.True(totalAfterStop > 0);
        Assert.True(engine.Snapshot().BytesTotal >= totalAfterStop);

        engine.Dispose();
        Assert.Null(engine.Arena);
        Assert.Equal(0, engine.TotalBytes);
    }

    [Fact]
    public void IdleStopAndRepeatedDispose_AreSafeNoOps()
    {
        var engine = new StressEngine(FastOpt());
        engine.Stop();
        Assert.False(engine.IsRunning);
        engine.Dispose();
        engine.Dispose();
        engine.Stop();

        var core = new EngineCore(FastOpt());
        var outcome = core.Stop();
        Assert.NotNull(outcome);
        core.Dispose();
    }

    [Fact]
    public void NaturalCompletion_SessionOutcome_CompletedAndArenaReadableAfterStop()
    {
        using var engine = new StressEngine(FastOpt());
        engine.Start();
        var sw = Stopwatch.StartNew();
        while (engine.IsRunning && sw.Elapsed.TotalSeconds < 15)
            Thread.Sleep(30);

        Assert.False(engine.IsRunning, "1 秒 MovingInversion 压测超过 15s 仍未自然结束");
        engine.Stop();

        Assert.False(engine.StoppedByWorkerFault);
        Assert.False(engine.StoppedByErrorLimit);
        Assert.False(engine.StopTimedOut);
        Assert.False(engine.CoverageIncomplete);
        Assert.Equal(engine.Arena!.TotalBytes, engine.TotalBytes);
        Assert.True(engine.TotalBytes > 0);

        var outcome = SessionOutcome.Capture(engine, wheaQueryable: true, wheaEventCount: 0);
        Assert.True(outcome.ExecutionComplete);
        Assert.True(outcome.MemoryCoverageComplete);
        Assert.True(outcome.Completed);
        Assert.True(engine.ElapsedSeconds is >= 0.9 and < 10.0);
    }

    [Fact]
    public void SameFacadeInstance_CanStartTwice_WithFreshCoreState()
    {
        using var engine = new StressEngine(FastOpt());
        for (int run = 0; run < 2; run++)
        {
            engine.Start();
            var sw = Stopwatch.StartNew();
            while (engine.IsRunning && sw.Elapsed.TotalSeconds < 15)
                Thread.Sleep(30);
            engine.Stop();

            Assert.False(engine.IsRunning);
            Assert.False(engine.StoppedByWorkerFault);
            Assert.False(engine.CoverageIncomplete);
            Assert.NotNull(engine.Arena);
            Assert.Equal(engine.Arena!.TotalBytes, engine.TotalBytes);
            Assert.True(engine.TotalBytes > 0);
            Assert.True(engine.Snapshot().BytesDone > 0);
            engine.Dispose();
        }
    }

    [Fact]
    public unsafe void InjectedTestSeam_ForwardsErrorEventsOnceAndKeepsInstanceDedup()
    {
        using var buf = new GuardedBuffer(1 << 20);
        for (int round = 0; round < 2; round++)
        {
            using var engine = new StressEngine(new TestOptions { FaultKind = FaultKind.ByteFlip });
            int events = 0;
            engine.ErrorFound += _ => events++;

            long found = engine.RunInjectedForTest(PatternKind.MovingInversion, buf.Block, segment: 1);

            Assert.True(found > 0);
            Assert.True(events > 0);
            Assert.Equal(engine.ReportedErrors, events);
            Assert.Equal(found, engine.Errors);
        }
    }
}
