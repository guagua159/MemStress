using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// Retention 相位批量调度测试：不再逐块串行各睡一遍导致一轮几小时，也不再被 GUI 静默抬升时长；
/// 配置时长内反复做完整「写→静置→回读」，到点自然停止且不算「静置不足」，同时不放松注入检出。
/// </summary>
public sealed class RetentionScheduleTests
{
    private static void RunUntilNaturalStop(StressEngine engine, double timeoutSeconds)
    {
        engine.Start();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (engine.IsRunning && sw.Elapsed.TotalSeconds < timeoutSeconds)
                Thread.Sleep(30);
        }
        finally
        {
            // 已自然停止时 Stop 是幂等的；若测试断言前超时仍在跑则兜底停掉并释放内存。
            engine.Stop();
        }
    }

    [Fact]
    public void RetentionOnly_StopsAtConfiguredDuration_NaturallyWithCompleteCoverage()
    {
        var opt = new TestOptions
        {
            FixedMiB = 64,
            ChunkMiB = 16,
            Threads = 2,
            DurationSeconds = 4,
            RetentionSeconds = StressEngine.RetentionMinSeconds,
            OnlyPattern = "Retention"
        };
        using var engine = new StressEngine(opt);
        engine.SettleSleepForTests = TimeSpan.FromMilliseconds(60);
        // 步进 0.5s 虚拟时钟：每轮预算检查读两次时钟约推进 1s，几轮内到达虚拟 4s 时长即停（真实 ~0.3s）。
        engine.ClockForTests = new StepEngineClock(TimeSpan.FromSeconds(0.5));

        RunUntilNaturalStop(engine, timeoutSeconds: 15);

        Assert.False(engine.IsRunning);
        Assert.False(engine.StoppedByWorkerFault);
        Assert.False(engine.StoppedByErrorLimit);
        Assert.False(engine.RetentionCoverageIncomplete, "正常跑完时长却被记成 Retention 静置不足");
        Assert.False(engine.CoverageIncomplete, "正常跑完时长却被记成首轮覆盖不完整");
        // 虚拟时钟 Stop 后冻结，断言针对精确虚拟时长，不再受 CI 共享机负载影响。
        Assert.InRange(engine.ElapsedSeconds, 4.0, 20.0);
        Assert.True(engine.Snapshot().BytesDone > 0, "已完成静置与回读的批次未计入有效覆盖字节");
        Assert.Equal(0, engine.Errors);
    }

    [Fact]
    public void RetentionMixedWithOtherPattern_AlsoStopsAtDurationWithoutFalseIncomplete()
    {
        var opt = new TestOptions
        {
            Profile = StressProfile.Custom,
            CustomPatterns = new[] { "Checkerboard", "Retention" },
            FixedMiB = 32,
            ChunkMiB = 16,
            Threads = 1,
            DurationSeconds = 10,
            RetentionSeconds = StressEngine.RetentionMinSeconds
        };
        using var engine = new StressEngine(opt);
        engine.SettleSleepForTests = TimeSpan.FromMilliseconds(40);
        engine.ClockForTests = new StepEngineClock(TimeSpan.FromSeconds(0.5));

        RunUntilNaturalStop(engine, timeoutSeconds: 30);

        Assert.False(engine.IsRunning);
        Assert.False(engine.StoppedByWorkerFault);
        Assert.False(engine.RetentionCoverageIncomplete);
        Assert.False(engine.CoverageIncomplete);
        // 步进虚拟时钟后首轮写读远小于虚拟 10s 预算（首轮必完整覆盖），到点精确停止。
        Assert.InRange(engine.ElapsedSeconds, 10.0, 30.0);
        Assert.True(engine.Snapshot().BytesDone > 0);
    }

    [Fact]
    public void RetentionTooShortForOneDwell_ReportsIncompleteInsteadOfFalsePass()
    {
        // 引擎安全网：即使绕过 GUI 把时长设得比一次静置还短，也必须如实报「未完成」并快速退出，不能假通过或白睡。
        var opt = new TestOptions
        {
            FixedMiB = 32,
            ChunkMiB = 16,
            Threads = 1,
            DurationSeconds = 1,
            RetentionSeconds = StressEngine.RetentionMinSeconds,
            OnlyPattern = "Retention"
        };
        using var engine = new StressEngine(opt);
        engine.SettleSleepForTests = TimeSpan.FromSeconds(30);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        RunUntilNaturalStop(engine, timeoutSeconds: 10);
        sw.Stop();

        Assert.False(engine.IsRunning);
        Assert.True(engine.RetentionCoverageIncomplete, "一次完整静置都没跑成却未标记 RetentionIncomplete");
        Assert.True(sw.Elapsed.TotalSeconds < 5, $"预算不足时未及时退出，耗时 {sw.Elapsed.TotalSeconds:F1}s");
    }

    [Fact]
    public void BatchedRetention_StillDetectsFaultInjectedBeforeSettle()
    {
        var opt = new TestOptions
        {
            FixedMiB = 64,
            ChunkMiB = 16,
            Threads = 1,
            DurationSeconds = 2,
            RetentionSeconds = StressEngine.RetentionMinSeconds,
            OnlyPattern = "Retention",
            InjectError = true,
            FaultKind = FaultKind.ByteFlip
        };
        using var engine = new StressEngine(opt);
        engine.SettleSleepForTests = TimeSpan.FromMilliseconds(50);
        // 步进 200ms：第 1 轮预算闸虚拟剩余时间充足，保证写→静置→回读完整跑完 1 轮检出注入错误后再到点停。
        engine.ClockForTests = new StepEngineClock(TimeSpan.FromMilliseconds(200));

        RunUntilNaturalStop(engine, timeoutSeconds: 10);

        Assert.False(engine.StoppedByWorkerFault);
        Assert.True(engine.Errors > 0, "相位批量后写后注、静置后验的检出链路失效");
    }

    [Theory]
    [InlineData(15, 1, false)]
    [InlineData(16, 1, true)]      // 下限 1 秒：总时长 ≥ 1+15 即可
    [InlineData(24, 10, false)]
    [InlineData(25, 10, true)]     // 默认 10 秒：25 秒即可放下完整一轮
    [InlineData(74, 60, false)]
    [InlineData(75, 60, true)]     // 上限 60 秒：75 秒即可
    [InlineData(74, 180, false)]   // 超过上限的输入被夹到 60 后按 75 秒判
    [InlineData(75, 180, true)]
    public void CanFitRetentionDwell_MatchesClampRule(int durationSec, int settleSec, bool expected)
    {
        Assert.Equal(expected, MainWindow.CanFitRetentionDwell(durationSec, settleSec));
    }

    [Fact]
    public void RetentionClampedToNewMax60_SleepsOnceFor60s_NotDoubled()
    {
        var opt = new TestOptions
        {
            FixedMiB = 64,
            ChunkMiB = 16,
            Threads = 2,
            DurationSeconds = 120,
            RetentionSeconds = 300, // 故意超过新上限 60，验证被夹到 60 而不是旧 300
            OnlyPattern = "Retention"
        };
        using var engine = new StressEngine(opt);
        engine.Start();
        try
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Metrics snap = engine.Snapshot();
            while ((!snap.RetentionSettling || snap.RetentionSettleRemainingSeconds <= 0)
                   && sw.Elapsed.TotalSeconds < 20)
            {
                Thread.Sleep(50);
                snap = engine.Snapshot();
            }
            Assert.True(snap.RetentionSettling, "未进入 Retention 静置");
            Assert.True(snap.RetentionSettleRemainingSeconds >= 55
                        && snap.RetentionSettleRemainingSeconds <= 60,
                $"传入 300 应夹到上限 60 秒，倒计时却为 {snap.RetentionSettleRemainingSeconds}（不应仍为 300 或拉长翻倍）");
        }
        finally
        {
            engine.Stop();
        }
        Assert.False(engine.RetentionCoverageIncomplete, "手动停止在静置中不应误报静置不足");
    }

    [Fact]
    public void ManualStopDuringFirstRetentionDwell_IsNotMarkedAsIncomplete()
    {
        var opt = new TestOptions
        {
            FixedMiB = 64,
            ChunkMiB = 16,
            Threads = 2,
            DurationSeconds = 60,
            RetentionSeconds = StressEngine.RetentionMinSeconds,
            OnlyPattern = "Retention"
        };
        using var engine = new StressEngine(opt);
        // 用接近真实的亚秒静置让线程已进入第一批写入/静置路径，再立即手动停止。
        engine.SettleSleepForTests = TimeSpan.FromMilliseconds(800);
        engine.Start();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (engine.Snapshot().RunningPatterns.Length == 0 && sw.ElapsedMilliseconds < 500)
            Thread.Sleep(10);
        engine.Stop();

        Assert.False(engine.IsRunning);
        Assert.False(engine.RetentionCoverageIncomplete, "用户手动停止被误报为 Retention 静置不足");
        Assert.False(engine.StoppedByWorkerFault);
    }
}
