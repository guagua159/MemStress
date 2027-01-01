using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 进度条下方小字（<c>MainWindow.BuildProgressLine</c>）与引擎当前模式/静置倒计时快照的测试。
/// 钉住三件事：不再重复显示「已运行」、如实显示当前正在跑的模式、Retention 静置时给出递减的结束倒计时。
/// </summary>
public sealed class ProgressLineTests
{
    private static string Loc(string key, object?[] args)
    {
        string fmt = key switch
        {
            "Progress.Current" => "当前轮进度 {0:F1}% · 单轮 {1:F2} GiB · 当前模式：{2}",
            "Progress.Stopped" => "当前轮进度 {0:F1}% · 单轮 {1:F2} GiB · 已停止",
            "Progress.ModePending" => "准备中",
            "Progress.SettleCountdown" => "静置倒计时 {0}",
            "Status.Stopped" => "已停止",
            _ => throw new Xunit.Sdk.XunitException($"未预期的资源键：{key}")
        };
        return string.Format(fmt, args);
    }

    private static string ShortName(PatternKind k) => k switch
    {
        PatternKind.Checkerboard => "棋盘格",
        PatternKind.Retention => "保留时间",
        _ => k.ToString()
    };

    private const long GiB = (long)Metrics.BytesPerGiB;

    [Fact]
    public void RunningNormalPattern_ShowsModeWithoutRepeatedElapsed()
    {
        var m = new Metrics
        {
            Elapsed = TimeSpan.FromSeconds(1811),
            BytesDone = 77 * GiB,
            BytesTotal = 100 * GiB,
            RunningPatterns = new[] { PatternKind.Checkerboard }
        };
        string line = MainWindow.BuildProgressLine(m, true, Loc, ShortName);
        Assert.Equal("当前轮进度 77.0% · 单轮 100.00 GiB · 当前模式：棋盘格", line);
        Assert.DoesNotContain("已运行", line);
    }

    [Fact]
    public void MultipleWorkersInDifferentPatterns_JoinsDistinctModes()
    {
        var m = new Metrics
        {
            BytesTotal = 10 * GiB,
            RunningPatterns = new[] { PatternKind.Checkerboard, PatternKind.Retention }
        };
        string line = MainWindow.BuildProgressLine(m, true, Loc, ShortName);
        Assert.Contains("当前模式：棋盘格 / 保留时间", line);
    }

    [Fact]
    public void RetentionSettling_AppendsCountdown_AndFormatsOverOneHour()
    {
        var m = new Metrics
        {
            BytesTotal = 10 * GiB,
            RunningPatterns = new[] { PatternKind.Retention },
            RetentionSettling = true,
            RetentionSettleRemainingSeconds = 179
        };
        Assert.EndsWith("当前模式：保留时间 · 静置倒计时 02:59",
            MainWindow.BuildProgressLine(m, true, Loc, ShortName));

        var overHour = new Metrics
        {
            BytesTotal = 10 * GiB,
            RunningPatterns = new[] { PatternKind.Retention },
            RetentionSettling = true,
            RetentionSettleRemainingSeconds = 3601
        };
        Assert.EndsWith("静置倒计时 01:00:01",
            MainWindow.BuildProgressLine(overHour, true, Loc, ShortName));
    }

    [Fact]
    public void RetentionOutsideSettle_ShowsModeWithoutFakeCountdown()
    {
        var m = new Metrics
        {
            BytesTotal = 10 * GiB,
            RunningPatterns = new[] { PatternKind.Retention },
            RetentionSettling = false,
            RetentionSettleRemainingSeconds = 0
        };
        string line = MainWindow.BuildProgressLine(m, true, Loc, ShortName);
        Assert.EndsWith("当前模式：保留时间", line);
        Assert.DoesNotContain("倒计时", line);
    }

    [Fact]
    public void Stopped_ShowsStoppedInsteadOfLastRunningMode()
    {
        var m = new Metrics
        {
            BytesTotal = 10 * GiB,
            RunningPatterns = new[] { PatternKind.Retention },
            RetentionSettling = true,
            RetentionSettleRemainingSeconds = 120
        };
        string line = MainWindow.BuildProgressLine(m, false, Loc, ShortName);
        Assert.EndsWith("已停止", line);
        Assert.DoesNotContain("保留时间", line);
        Assert.DoesNotContain("倒计时", line);
    }

    [Fact]
    public void RunningBeforeWorkersEnterBlocks_ShowsPreparing()
    {
        var m = new Metrics { BytesTotal = 10 * GiB };
        Assert.EndsWith("准备中", MainWindow.BuildProgressLine(m, true, Loc, ShortName));
    }

    [Fact]
    public void EngineSnapshot_ReportsRealRunningPatternAndLiveSettleCountdown()
    {
        var opt = new TestOptions
        {
            FixedMiB = 256,
            ChunkMiB = 64,
            Threads = 1,
            DurationSeconds = 600,
            RetentionSeconds = StressEngine.RetentionMinSeconds,
            OnlyPattern = "Retention"
        };
        using var engine = new StressEngine(opt);
        engine.Start();
        try
        {
            Metrics? snap = null;
            var deadline = DateTime.UtcNow.AddSeconds(20);
            while (DateTime.UtcNow < deadline)
            {
                snap = engine.Snapshot();
                if (snap.RetentionSettling) break;
                Thread.Sleep(100);
            }

            Assert.NotNull(snap);
            Assert.True(snap!.RetentionSettling, "20 秒内 Retention 未进入静置段");
            Assert.Equal(new[] { PatternKind.Retention }, snap.RunningPatterns);
            // 一轮只睡一次设定秒数（不翻倍成 2 倍、也不拉长）：剩余倒计时必须在目标秒数附近。
            Assert.InRange(snap.RetentionSettleRemainingSeconds, StressEngine.RetentionMinSeconds - 3, StressEngine.RetentionMinSeconds);

            // 倒计时必须随单调时钟真实递减。
            Thread.Sleep(2100);
            var later = engine.Snapshot();
            Assert.True(later.RetentionSettling);
            Assert.True(later.RetentionSettleRemainingSeconds < snap.RetentionSettleRemainingSeconds,
                $"倒计时未递减：{snap.RetentionSettleRemainingSeconds} -> {later.RetentionSettleRemainingSeconds}");
        }
        finally
        {
            engine.Stop();
        }

        var stopped = engine.Snapshot();
        Assert.False(stopped.RetentionSettling);
        Assert.Empty(stopped.RunningPatterns);
    }
}
