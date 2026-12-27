using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

[CollectionDefinition("MemStressSerial", DisableParallelization = true)]
public sealed class MemStressSerialCollection
{
}

/// <summary>
/// 第 2、3 档修复回归测试（纯单元级，不启动外部压测子进程）。
/// </summary>
public sealed unsafe class P2P3Round2Tests
{
    private static ReportBuilder.Inputs BaseInputs(
        bool wheaGap = false, bool wheaQueryable = true,
        CrossCheckResult? crossCheck = null, LogWriter? log = null) => new()
    {
        SystemInfo = new JsonObject(),
        Options = "unit-test",
        SessionDir = "",
        Elapsed = TimeSpan.FromSeconds(5),
        TotalBytes = 1024,
        BytesDone = 1024,
        ErrorCount = 0,
        AllocationKind = "unit",
        AllocationNote = "",
        Errors = new List<MemoryError>(),
        WheaEvents = new List<WheaMonitor.WheaEvent>(),
        WheaQueryable = wheaQueryable,
        WheaMonitoringGap = wheaGap,
        CrossCheck = crossCheck,
        Log = log,
        Completed = true,
        StopReason = "done"
    };

    private static string NewTempDir(string prefix)
    {
        string d = Path.Combine(Path.GetTempPath(), prefix + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    [Fact]
    public void UsageText_ListsAllRealFlagsExactlyOnceAndNoRemovedFlags()
    {
        string u = SelfTest.UsageText;
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(u, System.Text.RegularExpressions.Regex.Escape("--arena-guard")));
        Assert.DoesNotContain("--no-large-pages", u);
        Assert.DoesNotContain("--passes", u);
        string[] required =
        {
            "--help", "--selftest", "--toolselftest", "--wheaselftest", "--toolscan", "--yctailtest",
            "--p0test", "--chunksizingtest", "--arena-guard", "--segmenttest", "--langpacktest",
            "--inject-error", "--seconds", "--percent", "--chunk", "--threads", "--profile",
            "--pattern", "--patterns", "--retention-seconds", "--inject-fault", "--inject-segment",
            "--stop-on-errors", "--stop-on-first-error", "--skip-sysinfo", "--report"
        };
        foreach (string flag in required) Assert.Contains(flag, u);
        string profileLine = u.Split('\n').First(l => l.TrimStart().StartsWith("--profile ", StringComparison.Ordinal));
        Assert.Contains("Quick", profileLine);
        Assert.Contains("Thorough", profileLine);
        Assert.Contains("Custom", profileLine);
        Assert.DoesNotContain("standard", profileLine, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("deep", profileLine, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void YcVerdict_FailureEvidenceBeatsTimeoutAndAbort()
    {
        Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(-1, true, sawFailure: true, sawPassed: true, sawFinished: false));
        Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(-9, false, sawFailure: true, sawPassed: true, sawFinished: true));
        Assert.Equal(YcOutcome.Aborted, YcVerdict.Classify(-1, false, sawFailure: false, sawPassed: true, sawFinished: true));
        Assert.Equal(YcOutcome.Aborted, YcVerdict.Classify(1, true, sawFailure: false, sawPassed: true, sawFinished: false));
        Assert.Equal(YcOutcome.Unknown, YcVerdict.Classify(0, false, sawFailure: false, sawPassed: true, sawFinished: false));
        Assert.Equal(YcOutcome.Pass, YcVerdict.Classify(0, false, sawFailure: false, sawPassed: true, sawFinished: true));
    }

    [Fact]
    public void ReportBuilder_MapsWheaAndCrossCheckVerdictsConsistently()
    {
        var d1 = ReportBuilder.Build(BaseInputs(wheaGap: true));
        Assert.Equal("Verdict.WheaGap", d1.VerdictKey);
        Assert.False(d1.IsPass);

        var d2 = ReportBuilder.Build(BaseInputs(wheaQueryable: false));
        Assert.Equal("Verdict.NoWhea", d2.VerdictKey);
        Assert.False(d2.IsPass);

        var d3 = ReportBuilder.Build(BaseInputs(crossCheck: new CrossCheckResult
        {
            State = CrossCheckState.Completed, Cancelled = true, Outcome = YcOutcome.Failed, Passed = false
        }));
        Assert.Equal("Verdict.CrossCheckFailed", d3.VerdictKey);
        Assert.False(d3.IsPass);

        var d4 = ReportBuilder.Build(BaseInputs(crossCheck: new CrossCheckResult
        {
            State = CrossCheckState.Completed, Cancelled = true, Outcome = YcOutcome.Aborted, Passed = false
        }));
        Assert.Equal("Verdict.CrossCheckCancelled", d4.VerdictKey);
    }

    [Fact]
    public void LogWriter_ThreeStreamsDegradeIndependentlyAndDoNotCrossReportErrors()
    {
        string rootA = NewTempDir("ms-log-csv");
        try
        {
            var baseTime = DateTime.Now;
            for (int k = 0; k < 5; k++)
            {
                string dir = Path.Combine(rootA, baseTime.AddSeconds(k).ToString("yyyyMMdd-HHmmss") + "-selftest");
                Directory.CreateDirectory(dir);
                Directory.CreateDirectory(Path.Combine(dir, "errors.csv"));
            }
            using var log = new LogWriter(rootA, "selftest");
            Assert.True(log.WriteFailed);
            Assert.False(log.RunLogFailed);
            log.WriteError(new MemoryError { Pattern = "Checkerboard", Expected = 1, Actual = 2 });
            log.WriteRunLog("run.log still alive after csv failure");
            log.Flush();
            Assert.Equal(0, log.WrittenErrors);

            var d = ReportBuilder.Build(BaseInputs(log: log));
            Assert.False(string.IsNullOrEmpty(d.LogWriteError));
            Assert.Equal("", d.RunLogError);
            Assert.Equal("Verdict.LogWriteFailed", d.VerdictKey);
            Assert.False(d.IsPass);

            log.Dispose();
            string runLogText = File.ReadAllText(log.RunLogPath);
            Assert.Contains("run.log still alive", runLogText);

            log.Dispose();
            Assert.True(Directory.Exists(log.CsvPath));
        }
        finally { TryDeleteDir(rootA); }

        string rootB = NewTempDir("ms-log-run");
        try
        {
            var baseTime = DateTime.Now;
            for (int k = 0; k < 5; k++)
            {
                string dir = Path.Combine(rootB, baseTime.AddSeconds(k).ToString("yyyyMMdd-HHmmss") + "-selftest");
                Directory.CreateDirectory(dir);
                Directory.CreateDirectory(Path.Combine(dir, "run.log"));
            }
            using var log = new LogWriter(rootB, "selftest");
            Assert.True(log.RunLogFailed);
            Assert.False(log.WriteFailed);
            log.WriteError(new MemoryError { Pattern = "Checkerboard", Expected = 1, Actual = 2 });
            log.Flush();
            Assert.Equal(1, log.WrittenErrors);

            var d = ReportBuilder.Build(BaseInputs(log: log));
            Assert.Equal("", d.LogWriteError);
            Assert.False(string.IsNullOrEmpty(d.RunLogError));
            Assert.Equal("Verdict.LogWriteFailed", d.VerdictKey);
            Assert.False(d.IsPass);
            Assert.False(Directory.Exists(log.CsvPath));
            log.Dispose();
            Assert.True(new FileInfo(log.CsvPath).Length > 0);
        }
        finally { TryDeleteDir(rootB); }
    }

    [Fact]
    public void RetentionBudget_And_YcMemoryCap_And_PercentMath_Hold()
    {
        int budget = TestOptions.ComputeRetentionMinimumBudget(requestedSeconds: 10, settleSeconds: 180, estimatedBlocks: 4, threads: 2);
        Assert.True(budget >= 960, $"budget={budget}");
        Assert.Equal(5000, TestOptions.ComputeRetentionMinimumBudget(5000, 10, 1, 8));

        const ulong GiB = 1024UL * 1024 * 1024;
        long smallCap = YcPreset.ComputeMemoryGiB(50, 8 * GiB);
        Assert.True(smallCap <= (long)(8 * GiB * 0.90 / GiB), $"smallCap={smallCap}");
        Assert.True(YcPreset.ComputeMemoryGiB(50, 2 * GiB) <= 1);

        for (long done = 0; done <= 10_000; done += 137)
        {
            double pct = new Metrics { BytesDone = done, BytesTotal = 1000 }.Percent;
            Assert.True(pct >= 0.0 && pct < 100.0, $"done={done} pct={pct}");
        }
    }

    [Theory]
    [InlineData(4096 + 13)]
    [InlineData(65536 + 45)]
    [InlineData((1 << 20) + 37)]
    public void BlockCopy_Non64ByteMultipleLength_WritesEntireTailAndLeavesNoGap(long len)
    {
        using var buf = new GuardedBuffer(len);
        byte* p = (byte*)buf.Base;
        for (long i = 0; i < len; i++) p[i] = 0x77;

        using var engine = new StressEngine(new TestOptions { DurationSeconds = 1, RetentionSeconds = 1 });
        var errors = new List<MemoryError>();
        engine.ErrorFound += e => errors.Add(e);

        engine.RunPatternForTest(PatternKind.BlockCopy, p, len, buf.Block, pass: 1);

        long leftover = 0;
        for (long i = 0; i < len; i++) if (p[i] == 0x77) leftover++;
        Assert.True(leftover == 0, $"len={len}: 有 {leftover} 字节未被 BlockCopy 覆盖（残留初始 0x77）");
        Assert.Empty(errors);
    }

    [Fact]
    public void RandomFill_SeedIsDeterministicAndDependsOnSliceOffset()
    {
        Assert.Equal(StressEngine.ComputeRandomSeed(2, 1, 0), StressEngine.ComputeRandomSeed(2, 1, 0));
        Assert.NotEqual(StressEngine.ComputeRandomSeed(2, 1, 0), StressEngine.ComputeRandomSeed(2, 1, 4096));
        Assert.NotEqual(StressEngine.ComputeRandomSeed(2, 1, 0), StressEngine.ComputeRandomSeed(2, 2, 0));
        Assert.NotEqual(StressEngine.ComputeRandomSeed(2, 1, 0), StressEngine.ComputeRandomSeed(3, 1, 0));
    }

    private static YcLogTail ParseSample(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "TestData", fileName);
        Assert.True(File.Exists(path), $"测试样本未复制到输出目录：{path}");
        var tail = new YcLogTail(path);
        tail.Poll(flushPartial: true);
        return tail;
    }

    [Fact]
    public void RealSample_FullPassLog_ClassifiesPass()
    {
        var t = ParseSample("real-pass.log");
        Assert.True(t.SawPassed);
        Assert.True(t.Finished);
        Assert.False(t.SawFailure);
        Assert.Equal(YcOutcome.Pass, YcVerdict.Classify(0, false, t.SawFailure, t.SawPassed, t.Finished));
    }

    [Fact]
    public void RealSample_UnfinishedMenuEchoLog_NotFailureAndNeverPass()
    {
        var t = ParseSample("real-unfinished.log");
        Assert.False(t.SawFailure, "启动菜单 Stop on Error: Enabled 回显不得误判为失败");
        Assert.True(t.SawPassed);
        Assert.False(t.Finished);
        Assert.Equal(YcOutcome.Unknown, YcVerdict.Classify(0, false, t.SawFailure, t.SawPassed, t.Finished));
        Assert.Equal(YcOutcome.Aborted, YcVerdict.Classify(-1, false, t.SawFailure, t.SawPassed, t.Finished));
    }

    [Fact]
    public void RealSample_FailureThenKilledOrTimeout_StillClassifiesFailed()
    {
        var t = ParseSample("real-failure.log");
        Assert.True(t.SawFailure);
        Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(0, false, t.SawFailure, t.SawPassed, t.Finished));
        Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(-1, true, t.SawFailure, t.SawPassed, t.Finished));
        Assert.Equal(YcOutcome.Failed, YcVerdict.Classify(-1, false, t.SawFailure, t.SawPassed, t.Finished));
    }
}

[Collection("MemStressSerial")]
public sealed class SerialSelfTestBlackBoxTests
{
    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "src", "MemStress", "MemStress.csproj"))) return dir.FullName;
            dir = dir.Parent!;
        }
        throw new DirectoryNotFoundException("找不到包含 src/MemStress/MemStress.csproj 的仓库根目录");
    }

    private static void TryDeleteDir(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, true); } catch { }
    }

    [Fact]
    public void LangPack_MissingOneFile_Returns2AndNeverClaimsFullConsistency()
    {
        string repo = FindRepoRoot();
        string srcDir = Path.Combine(repo, "src", "MemStress");
        string tmp = Path.Combine(Path.GetTempPath(), "ms-langpack-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var outWriter = new StringWriter();
        var errWriter = new StringWriter();
        var oldOut = Console.Out;
        var oldErr = Console.Error;
        try
        {
            File.Copy(Path.Combine(srcDir, "Strings.zh.xaml"), Path.Combine(tmp, "Strings.zh.xaml"));
            Console.SetOut(outWriter);
            Console.SetError(errWriter);
            int rcOnlyZh = SelfTest.RunLangPackTest(tmp);
            Console.SetOut(oldOut);
            Console.SetError(oldErr);

            string text = outWriter.ToString() + "\n" + errWriter.ToString();
            Assert.Equal(2, rcOnlyZh);
            Assert.Contains("仅找到 1/2", text);
            Assert.DoesNotContain("两边键集合完全一致", text);
            Assert.DoesNotContain("[lang-pack] PASS", text);

            File.Copy(Path.Combine(srcDir, "Strings.en.xaml"), Path.Combine(tmp, "Strings.en.xaml"));
            var out2 = new StringWriter();
            Console.SetOut(out2);
            int rcBoth = SelfTest.RunLangPackTest(tmp);
            Console.SetOut(oldOut);
            Assert.Equal(0, rcBoth);
            Assert.Contains("[lang-pack] PASS", out2.ToString());
        }
        finally
        {
            Console.SetOut(oldOut);
            Console.SetError(oldErr);
            TryDeleteDir(tmp);
        }
    }

    [Fact]
    public void SelfTest_BlockedErrorsCsv_Exit2AndReportLogWriteFailed()
    {
        var (rc, stdout, report, dir) = RunSelfTestWithBlockedPath("errors.csv");
        try
        {
            Assert.Equal(2, rc);
            Assert.DoesNotContain("[selftest] PASS", stdout);
            Assert.False(string.IsNullOrWhiteSpace(report), "写盘降级路径也必须产出报告文件");
            bool hasLogFail = report.Contains("日志写入失败", StringComparison.Ordinal)
                || report.Contains("log write failed", StringComparison.OrdinalIgnoreCase);
            Assert.True(hasLogFail, "报告结论必须反映日志写失败（非通过）：" + report.Substring(0, Math.Min(900, report.Length)));
            Assert.False(string.IsNullOrEmpty(dir));
        }
        finally { TryDeleteDir(dir); }
    }

    [Fact]
    public void SelfTest_BlockedRunLog_Exit2ReportLogWriteFailedButCsvSurvives()
    {
        var (rc, stdout, report, dir) = RunSelfTestWithBlockedPath("run.log");
        try
        {
            Assert.Equal(2, rc);
            Assert.DoesNotContain("[selftest] PASS", stdout);
            Assert.False(string.IsNullOrWhiteSpace(report));
            bool hasLogFail = report.Contains("日志写入失败", StringComparison.Ordinal)
                || report.Contains("log write failed", StringComparison.OrdinalIgnoreCase);
            Assert.True(hasLogFail, "RunLogFailed 必须映射到报告 LogWriteFailed 而非 PASS：" + report.Substring(0, Math.Min(900, report.Length)));
            // 独立降级实证：本次自检产生过 0 条业务错误，但 errors.csv 表头文件作为普通文件真实存在（未被 run.log 故障连坐）
            bool csvIsRealFile = Directory.GetDirectories(dir)
                .Select(d => Path.Combine(d, "errors.csv"))
                .Any(p => File.Exists(p));
            Assert.True(csvIsRealFile, "run.log 打开失败不应阻止同会话 errors.csv 文件创建");
        }
        finally { TryDeleteDir(dir); }
    }

    private static (int rc, string stdout, string report, string dir) RunSelfTestWithBlockedPath(string blockFileName)
    {
        string root = Path.Combine(Path.GetTempPath(), "ms-selftest-blk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        string reportPath = Path.Combine(root, "out-report.md");
        var outWriter = new StringWriter();
        var oldOut = Console.Out;
        string? prevOverride = SelfTest.LogRootOverrideForTests;
        try
        {
            var baseTime = DateTime.Now;
            for (int k = 0; k < 5; k++)
            {
                string sessionDir = Path.Combine(root, baseTime.AddSeconds(k).ToString("yyyyMMdd-HHmmss") + "-selftest");
                Directory.CreateDirectory(sessionDir);
                Directory.CreateDirectory(Path.Combine(sessionDir, blockFileName));
            }
            Console.SetOut(outWriter);
            SelfTest.LogRootOverrideForTests = root;
            int rc = SelfTest.Run(new[]
            {
                "--selftest", "--seconds", "1", "--percent", "0.01", "--chunk", "32",
                "--skip-sysinfo", "--report", reportPath
            });
            Console.SetOut(oldOut);
            SelfTest.LogRootOverrideForTests = prevOverride;
            string report = File.Exists(reportPath) ? File.ReadAllText(reportPath) : "";
            return (rc, outWriter.ToString(), report, root);
        }
        catch
        {
            TryDeleteDir(root);
            throw;
        }
        finally
        {
            Console.SetOut(oldOut);
            SelfTest.LogRootOverrideForTests = prevOverride;
        }
    }
}