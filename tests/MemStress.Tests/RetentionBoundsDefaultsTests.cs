using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed class RetentionBoundsDefaultsTests
{
    [Fact]
    public void RetentionDefaultsAndBounds_Are10sDefault_1To60Range()
    {
        Assert.Equal(1, StressEngine.RetentionMinSeconds);
        Assert.Equal(60, StressEngine.RetentionMaxSeconds);
        Assert.Equal(10, new TestOptions().RetentionSeconds);
        Assert.False(EngineCore.ShouldStartRetentionDwell(remainingSeconds: 0.5, dwellSeconds: 1));
        Assert.True(EngineCore.ShouldStartRetentionDwell(remainingSeconds: 2, dwellSeconds: 1));
    }

    [Fact]
    public void ShortSettleNearBudgetBoundary_DoesNotStartUnfinishableRound_FalseCoverageIncomplete()
    {
        // 回归测试：2s 静置配 5s 预算时，最后可能剩 ~2.05s 只够 sleep 不够 write+verify；
        // 预算闸加上写读储备后应主动在预算内干净收尾，而非硬开一轮被到点停砍成 CoverageIncomplete。
        using var engine = new StressEngine(new TestOptions
        {
            DurationSeconds = 5,
            RetentionSeconds = 2,
            OnlyPattern = "Retention",
            FixedMiB = 256,
            ChunkMiB = 64,
            Threads = 4
        });
        try
        {
            engine.Start();
            Assert.True(SpinWait.SpinUntil(() => !engine.IsRunning, TimeSpan.FromSeconds(25)),
                "Retention 5 秒测试未在预期时间内自然结束");
            Assert.False(engine.CoverageIncomplete, $"首轮覆盖不应不完整：{engine.WorkersWithoutFullPass} 个 worker 未计首轮");
            Assert.False(engine.RetentionCoverageIncomplete, "至少一轮完整静置+校验后不应报 Retention 静置不足");
            Assert.True(engine.Errors == 0);
        }
        finally
        {
            engine.Stop();
        }
    }

    [Fact]
    public void RetentionLabelAndCheckText_ShowCurrentBounds_NotLegacy180To3600()
    {
        var zh = UiLanguage.LoadEmbeddedStrings("zh");
        var en = UiLanguage.LoadEmbeddedStrings("en");
        int lo = StressEngine.RetentionMinSeconds;
        int hi = StressEngine.RetentionMaxSeconds;

        foreach (string label in new[] { zh["Label.RetentionSeconds"], en["Label.RetentionSeconds"] })
        {
            Assert.Contains($"{lo}", label);
            Assert.Contains($"{hi}", label);
            Assert.DoesNotContain("180", label);
            Assert.DoesNotContain("3600", label);
        }
        Assert.Contains("10", zh["Label.RetentionSeconds"]);
        Assert.Contains("10", en["Label.RetentionSeconds"]);
        Assert.DoesNotContain("耗时较长", zh["Check.Retention"]);
        Assert.DoesNotContain("slow", en["Check.Retention"], StringComparison.OrdinalIgnoreCase);
    }
}
