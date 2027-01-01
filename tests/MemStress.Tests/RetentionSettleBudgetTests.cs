using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// Retention「一轮一次静置」规则测试：
/// 每次纯静置严格等于 RetentionSeconds 不翻倍，两种背景在同一次静置里同时存在；
/// 新起一轮前只在预算容得下完整一趟时才启动，不砍短凑数、不超时硬塞。
/// </summary>
public sealed class RetentionSettleBudgetTests
{
    [Fact]
    public void BothPolaritiesExistInSameRound_AndSwapAcrossRounds()
    {
        // 同一轮内相邻块的两种背景必须互补，保证这一次睡眠里两种极性都在。
        var p0 = StressEngine.RetentionBlockPolarity(0, pass: 1);
        var p1 = StressEngine.RetentionBlockPolarity(1, pass: 1);
        Assert.NotEqual(p0, p1);
        Assert.Equal(((byte)0x55, (byte)0xAA), p0);

        // 下一轮同一块换到另一种极性，多轮下来每块两种都测过。
        var p0Next = StressEngine.RetentionBlockPolarity(0, pass: 2);
        Assert.NotEqual(p0, p0Next);
        Assert.Equal(p1, p0Next);
    }

    [Theory]
    [InlineData(300.0, 300.0, true)]     // 刚满一趟，允许
    [InlineData(299.0, 300.0, true)]     // 第一趟写完回读花了约 1 秒，余量覆盖整倍数时长
    [InlineData(294.0, 300.0, false)]    // 只差 6 秒就不硬凑一趟完整 300s，直接按预算收尾
    [InlineData(150.0, 300.0, false)]    // 绝不拉长到 450s 凑满总时长
    [InlineData(60.0, 300.0, false)]
    [InlineData(0.0, 300.0, false)]
    [InlineData(-5.0, 300.0, false)]
    public void StartNewRound_OnlyWhenFullDwellFits(double remainingSeconds, double dwellSeconds, bool expected)
    {
        Assert.Equal(expected, StressEngine.ShouldStartRetentionDwell(remainingSeconds, dwellSeconds));
    }
}
