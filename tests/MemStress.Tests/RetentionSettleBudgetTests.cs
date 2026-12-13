using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 静置预算判定（<c>StressEngine.PlanSettle</c>）的纯函数测试。
///
/// 守的是「Retention 静置不足却被当成完整覆盖」这类缺陷：预算不够时立即回读
/// 测不出保持力，块必须标成未完成。这里不真睡——判定不依赖时钟，直接钉住规则。
/// </summary>
public sealed class RetentionSettleBudgetTests
{
    [Fact]
    public void BudgetExhausted_DoesNotWait_AndIsIncomplete()
    {
        var plan = StressEngine.PlanSettle(requestedSeconds: 300, durationSeconds: 600, elapsedSeconds: 600);
        Assert.Equal(0, plan.Seconds);
        Assert.False(plan.Complete);
    }

    [Fact]
    public void BudgetAlreadyOverrun_DoesNotWait_AndIsIncomplete()
    {
        var plan = StressEngine.PlanSettle(300, 600, 650.5);
        Assert.Equal(0, plan.Seconds);
        Assert.False(plan.Complete);
    }

    [Fact]
    public void RemainingShorterThanRequired_IsIncomplete()
    {
        // 600 秒预算、已跑 400 秒、要求静置 300 秒：只剩 200 秒，只能截短。
        // Seconds 仍如实给出剩余量供诊断，但引擎不会按截短时长去等——等完也不校验。
        var plan = StressEngine.PlanSettle(300, 600, 400);
        Assert.Equal(200, plan.Seconds);
        Assert.False(plan.Complete);
    }

    [Fact]
    public void RemainingBelowOneSecond_IsIncomplete()
    {
        var plan = StressEngine.PlanSettle(300, 600, 599.6);
        Assert.False(plan.Complete);
        Assert.True(plan.Seconds < StressEngine.RetentionMinSeconds);
    }

    [Fact]
    public void EnoughBudget_WaitsFullRequirement_AndIsComplete()
    {
        var plan = StressEngine.PlanSettle(300, 600, 100);
        Assert.Equal(300, plan.Seconds);
        Assert.True(plan.Complete);
    }

    [Fact]
    public void RequestedSeconds_IsClampedToRetentionBounds()
    {
        // 低于下限按 180 秒算，且只要预算够就是完整静置。
        var low = StressEngine.PlanSettle(1, 1000, 0);
        Assert.Equal(StressEngine.RetentionMinSeconds, low.Seconds);
        Assert.True(low.Complete);

        // 高于上限按 3600 秒算；预算不足时截短且不完整。
        var high = StressEngine.PlanSettle(99999, 1000, 0);
        Assert.Equal(1000, high.Seconds);
        Assert.False(high.Complete);
    }

    [Fact]
    public void EveryBlockAfterBudgetRunsOut_IsIncomplete_NotCovered()
    {
        // 同一 worker 依次处理多块：第一个块就把预算用掉，后面的块剩余时长 ≤ 0，
        // 每一个都必须判成不完整，不能因为「第一块等过了」而放过。
        var first = StressEngine.PlanSettle(300, 600, 0);
        Assert.True(first.Complete);

        var second = StressEngine.PlanSettle(300, 600, 600);
        var third = StressEngine.PlanSettle(300, 600, 601);
        Assert.False(second.Complete);
        Assert.False(third.Complete);
    }
}
