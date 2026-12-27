using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json.Nodes;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 第 1 档结论与输入守门回归：日志写失败 / WHEA 间断禁止 PASS、非法模式名严格拒绝、
/// Retention 自检预算必须覆盖每 worker 块数 × 2 极性静置、y-cruncher 配置回显不误判失败。
/// </summary>
public sealed class VerdictAndInputGuardTests
{
    private static ReportWriter.ReportData BaseReport(string logError = "", bool wheaGap = false, bool completed = true, string runLogError = "") => new()
    {
        SystemInfo = new JsonObject(),
        Options = "test",
        SessionDir = "",
        Elapsed = TimeSpan.FromSeconds(10),
        TotalBytes = 1024,
        BytesDone = 1024,
        ErrorCount = 0,
        AllocationNote = "",
        AllocationKind = "test",
        Errors = new List<MemoryError>(),
        Whea = new List<WheaMonitor.WheaEvent>(),
        Completed = completed,
        StopReason = "selftest 时长到",
        WheaQueryable = true,
        CrossCheck = new CrossCheckResult(),
        LogWriteError = logError,
        RunLogError = runLogError,
        WheaMonitoringGap = wheaGap
    };

    [Fact]
    public void Verdict_LogWriteFailureOrWheaGap_BlocksPass()
    {
        Assert.Equal("Verdict.Pass", BaseReport().VerdictKey);
        Assert.True(BaseReport().IsPass);

        var logFail = BaseReport(logError: "disk full");
        Assert.Equal("Verdict.LogWriteFailed", logFail.VerdictKey);
        Assert.False(logFail.IsPass);

        var gap = BaseReport(wheaGap: true);
        Assert.Equal("Verdict.WheaGap", gap.VerdictKey);
        Assert.False(gap.IsPass);
    }

    [Fact]
    public void Verdict_MonitoringGapStillKeepsHigherPriorityFindings()
    {
        Assert.Equal("Verdict.LogWriteFailed", BaseReport(logError: "disk full", wheaGap: true).VerdictKey);

        var r = BaseReport(wheaGap: true);
        r.Whea.Add(new WheaMonitor.WheaEvent());
        Assert.Equal("Verdict.Whea", r.VerdictKey);
    }

    [Fact]
    public void Verdict_LogWriteFailureOutranksIncompleteCoverage()
    {
        Assert.Equal("Verdict.Incomplete", BaseReport(completed: false).VerdictKey);
        Assert.Equal("Verdict.LogWriteFailed", BaseReport(logError: "disk full", completed: false).VerdictKey);
        Assert.Equal("Verdict.LogWriteFailed", BaseReport(runLogError: "locked", completed: false).VerdictKey);
        Assert.False(BaseReport(logError: "disk full", completed: false).IsPass);
    }

    [Fact]
    public void Patterns_StrictParse_RejectsUndefinedNumbersAndTypos()
    {
        Assert.False(Patterns.TryParse("99", out _));
        Assert.False(Patterns.TryParse("-1", out _));
        Assert.False(Patterns.TryParse("MovingInversoin", out _));
        Assert.False(Patterns.TryParse("", out _));
        Assert.False(Patterns.TryParse(null, out _));

        Assert.True(Patterns.TryParse("movinginversion", out var k));
        Assert.Equal(PatternKind.MovingInversion, k);

        Assert.Throws<ArgumentException>(() => Patterns.Parse("99"));
        Assert.Throws<ArgumentException>(() => Patterns.Parse("MovingInversoin"));
    }

    [Fact]
    public void RetentionSelfTestBudget_CoversTwoPolaritiesPerBlockPerWorker()
    {
        // 8 块分 8 个 worker → 每 worker 1 块 × 2 极性：预算必须让两次静置在 PlanSettle 里都能 Complete。
        int b1 = SelfTest.ComputeRetentionSelfTestBudget(30, 180, 8, 8);
        Assert.True(b1 >= 360);
        Assert.True(StressEngine.PlanSettle(180, b1, 0).Complete);
        Assert.True(StressEngine.PlanSettle(180, b1, b1 * 0.45).Complete);

        // 64 块分 8 个 worker → 每 worker 8 块 × 2 极性 = 16 次静置；原先固定 settle*2+30 只够 1 块。
        int b8 = SelfTest.ComputeRetentionSelfTestBudget(30, 180, 64, 8);
        Assert.True(b8 > 16 * 180, $"b8={b8}");
        Assert.Equal(600, SelfTest.ComputeRetentionSelfTestBudget(600, 180, 1, 8));
    }

    [Fact]
    public void YcLogTail_RealMenuEcho_NotFailure_AndTrailingNoNewlineFlushed()
    {
        string dir = Path.Combine(Path.GetTempPath(), "ms-yctests-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            string f1 = Path.Combine(dir, "ok.log");
            File.WriteAllText(f1, "  6   Stop on Error:      Enabled\nErrors: 0\nIteration: 0\nRunning N63: Passed\nTest Finished.\n");
            var t1 = new YcLogTail(f1);
            t1.Poll();
            Assert.False(t1.SawFailure);
            Assert.True(t1.SawPassed);
            Assert.True(t1.Finished);
            Assert.Equal(YcOutcome.Pass, YcVerdict.Classify(0, false, t1.SawFailure, t1.SawPassed, t1.Finished));

            string f2 = Path.Combine(dir, "tail.log");
            File.WriteAllText(f2, "Iteration: 1\nRunning N63: Passed\nTest Finished.\nMismatch at offset 0x1000");
            var t2 = new YcLogTail(f2);
            t2.Poll();
            Assert.False(t2.SawFailure);
            t2.Poll(flushPartial: true);
            Assert.True(t2.SawFailure);
            Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(0, false, t2.SawFailure, t2.SawPassed, t2.Finished));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}
