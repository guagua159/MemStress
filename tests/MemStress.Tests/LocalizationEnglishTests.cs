using System.IO;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Windows;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 英文模式漏翻回归测试：英文语言包不得残留汉字，英文模式生成的完整 report.md 不得夹带中文；
/// 同时锁定中文语言包下所有复用旧文案与原文逐字一致（CLI stdout 与 zh 报告零变化）。
/// </summary>
[Collection("MemStressSerial")]
public sealed class LocalizationEnglishTests
{
    [Fact]
    public void StartupLanguage_FilePreferenceOverridesLocale()
    {
        string prefPath = UiLanguage.PreferencePath;
        string prevLang = UiLanguage.Current;
        byte[]? backup = File.Exists(prefPath) ? File.ReadAllBytes(prefPath) : null;
        try
        {
            File.WriteAllText(prefPath, "en");
            Assert.Equal("en", UiLanguage.ResolveStartupLanguage());
            File.WriteAllText(prefPath, "zh");
            Assert.Equal("zh", UiLanguage.ResolveStartupLanguage());
        }
        finally
        {
            if (backup != null) File.WriteAllBytes(prefPath, backup);
            else if (File.Exists(prefPath)) File.Delete(prefPath);
            UiLanguage.Apply(prevLang);
        }
    }

    private static readonly Regex CjkRegex = new("[\\u4e00-\\u9fff]", RegexOptions.Compiled);

    private static Dictionary<string, string> LoadEmbeddedStrings(string lang)
        => UiLanguage.LoadEmbeddedStrings(lang);

    [Fact]
    public void EnglishDictionary_HasZeroChineseCharacters_AndKeyParityWithChinese()
    {
        var zh = LoadEmbeddedStrings("zh");
        var en = LoadEmbeddedStrings("en");

        Assert.Equal(zh.Keys.OrderBy(x => x, StringComparer.Ordinal), en.Keys.OrderBy(x => x, StringComparer.Ordinal));

        var offenders = en.Where(kv => CjkRegex.IsMatch(kv.Value)).Select(kv => $"{kv.Key}={kv.Value}").ToList();
        Assert.True(offenders.Count == 0, "Strings.en.xaml 仍有中文值：\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void AllKeys_ResolveThroughUiLanguageL_WithoutMissingTokens_InBothLanguages()
    {
        var zhKeys = LoadEmbeddedStrings("zh").Keys.OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.True(zhKeys.Length > 300, "语言包键数异常偏少，说明参考字典本身加载不完整");

        string prev = UiLanguage.Current;
        try
        {
            foreach (string lang in new[] { "zh", "en" })
            {
                UiLanguage.Apply(lang);
                foreach (string k in zhKeys)
                {
                    string val = UiLanguage.L(k);
                    Assert.False(val == $"!{k}!", $"UiLanguage.L 在 {lang} 下缺失键 {k}");
                }
            }
        }
        finally
        {
            RestoreLanguage(prev);
        }
    }

    [Fact]
    public void EnglishReport_EndToEnd_HasZeroChineseCharacters()
    {
        string prev = UiLanguage.Current;
        try
        {
            UiLanguage.Apply("en");

            var opts = new TestOptions { FixedMiB = 128, DurationSeconds = 120, Threads = 2, StopOnErrors = 50 };
            var sys = new JsonObject
            {
                ["app"] = "MemStress",
                ["version"] = "1.15.3",
                ["sessionStart"] = "2027-01-02 12:00:00",
                ["cpu"] = "Test CPU",
                ["mainboard"] = "Test Board",
                ["bios"] = "1.0",
                ["l3Domains"] = Native.TopologySummary(),
                ["memoryModules"] = new JsonArray(new JsonObject
                {
                    ["slot"] = "A2", ["capacityMiB"] = 16384, ["ratedSpeed"] = "6000 MHz",
                    ["configuredSpeed"] = "6000 MHz", ["manufacturer"] = "TestCo", ["partNumber"] = "P1"
                })
            };

            var data = ReportBuilder.Build(new ReportBuilder.Inputs
            {
                SystemInfo = sys,
                Options = opts.DescribeLocalized(),
                SessionDir = @"C:\tmp\session",
                Elapsed = TimeSpan.FromSeconds(120),
                TotalBytes = 128L * 1024 * 1024,
                AllocationBytes = 128L * 1024 * 1024,
                BytesDone = 128L * 1024 * 1024,
                ErrorCount = 2,
                ReportedErrorCount = 2,
                SlowestWorkerPasses = 3,
                AllocationKind = "Normal",
                AllocationNote = opts.DescribeLocalized().Length > 0 ? UiLanguage.L("Alloc.Plain4K") : "",
                Errors = new List<MemoryError>
                {
                    new() { Timestamp = DateTime.Now, ThreadId = 1, Pass = 1, Pattern = "MovingInversion", BlockIndex = 0, OffsetInBlock = 8, AbsoluteAddress = 0x1000, Expected = 1, Actual = 0 },
                    new() { Timestamp = DateTime.Now, ThreadId = 2, Pass = 1, Pattern = "Checkerboard", BlockIndex = 1, OffsetInBlock = 64, AbsoluteAddress = 0x2000, Expected = 0xAA, Actual = 0xAB }
                },
                WheaEvents = new List<WheaMonitor.WheaEvent>(),
                WheaQueryable = true,
                WheaMonitoringGap = false,
                Completed = false,
                CrossCheck = new CrossCheckResult
                {
                    State = CrossCheckState.Completed,
                    PresetLabel = "Quick",
                    Iterations = 3,
                    Passed = true,
                    ElapsedSeconds = 95,
                    LogPath = @"C:\tmp\yc.log"
                },
                StopReason = UiLanguage.L("Stop.Reason.ErrorLimit", 50),
                SoftwareFailures = new List<string> { UiLanguage.L("Status.ReportWriteFailed", "disk full") },
                PreviousSession = new Heartbeat.Beat(new DateTime(2027, 1, 1, 12, 0, 0, DateTimeKind.Local),
                    2, "MovingInversion", 3, 0, Heartbeat.State.Verifying),
                PreviousSessionDir = @"C:\logs\prev"
            });

            string md = ReportWriter.BuildMarkdown(data);
            string? badLine = md.Split('\n').FirstOrDefault(l => CjkRegex.IsMatch(l));
            Assert.True(badLine == null, "英文报告仍含中文行：" + badLine);
            Assert.Contains("**Verdict:", md);
            Assert.Contains("## System information", md);
            Assert.DoesNotContain("!Rpt.", md);
            Assert.DoesNotContain("!Cross.", md);
        }
        finally
        {
            RestoreLanguage(prev);
        }
    }

    private static void RestoreLanguage(string lang)
    {
        UiLanguage.Apply(lang);
        // 预热回目标语言缓存，避免后续测试第一次取字符串时触发冷 BAML 加载抖动。
        _ = UiLanguage.L("Status.Ready");
    }

    [Fact]
    public async Task ConcurrentLanguageSwitching_DoesNotMixCachedDictionaryWithLabel()
    {
        string prev = UiLanguage.Current;
        try
        {
            // 4 个后台线程在切语言期间高频并发取字符串，验证缓存字典与语言标签绝不串台。
            using var cts = new CancellationTokenSource();
            var errors = new System.Collections.Concurrent.ConcurrentBag<string>();
            var workers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                {
                    string s = UiLanguage.L("Status.AllocatedProgress", 64, 256);
                    if (s.Contains('!'))
                        errors.Add(s);
                }
            })).ToArray();
            for (int i = 0; i < 8; i++)
            {
                UiLanguage.Apply(i % 2 == 0 ? "en" : "zh");
                Thread.Sleep(15);
            }
            cts.Cancel();
            await Task.WhenAll(workers).WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Empty(errors);

            // 切回中文后必须立即返回中文缓存，不能被后台线程留下的英文缓存冒充。
            UiLanguage.Apply("zh");
            Assert.Equal("已分配 64 MiB / 256 MiB…", UiLanguage.L("Status.AllocatedProgress", 64, 256));
        }
        finally
        {
            RestoreLanguage(prev);
        }
    }

    [Fact]
    public void LocalizedHelpers_KeepChineseByteIdenticalAndEnglishTranslated()
    {
        var cases = new[]
        {
            new CrossCheckResult { State = CrossCheckState.NotRequested },
            new CrossCheckResult { State = CrossCheckState.ToolNotFound },
            new CrossCheckResult { State = CrossCheckState.Running, PresetLabel = "Quick" },
            new CrossCheckResult { State = CrossCheckState.Pending, PresetLabel = "Standard" },
            new CrossCheckResult { State = CrossCheckState.Completed, PresetLabel = "Quick", Iterations = 4, ElapsedSeconds = 130.0, Passed = true },
            new CrossCheckResult { State = CrossCheckState.Completed, PresetLabel = "Quick", Iterations = 4, ElapsedSeconds = 130.0, Passed = false },
            new CrossCheckResult { State = CrossCheckState.Completed, PresetLabel = "Quick", Cancelled = true, ElapsedSeconds = 61.5 }
        };

        string prev = UiLanguage.Current;
        try
        {
            UiLanguage.Apply("zh");
            foreach (var c in cases)
                Assert.Equal(c.Describe(), c.DescribeLocalized());

            var w = new YcLogTail(Path.Combine(Path.GetTempPath(), "nonexistent-yclogs-test-file.log"));
            Assert.Equal("等待 y-cruncher 启动…", w.StatusLine());
            Assert.Equal("错误数达到上限 50，自动停止", UiLanguage.L("Stop.Reason.ErrorLimit", 50));
            Assert.Equal("有 2 个 worker 未跑完首轮全部（模式, 块）", UiLanguage.L("Stop.Reason.CoverageIncomplete", 2));
            Assert.Equal("块 3 的 MovingInversion 错误超过 200 条，后续仅计数不逐条记录", UiLanguage.L("Status.ScopeErrorCap", 3, "MovingInversion", 200));

            var gap = WheaMonitor.EvaluateBatch(5, DateTime.Now.AddMinutes(-10), 12, false, false, true,
                new List<WheaMonitor.WheaEvent>());
            Assert.Equal("WHEA 事件日志记录号回退（日志可能被清空或重建），本轮监控存在间断", gap.GapReason);

            UiLanguage.Apply("en");
            foreach (var c in cases)
            {
                string enDesc = c.DescribeLocalized();
                Assert.False(CjkRegex.IsMatch(enDesc), "英文 DescribeLocalized 仍含中文：" + enDesc);
            }

            // Describe() 固定中文供 run.log / CLI，即使界面切英文也不变。
            Assert.Contains("未启用", cases[0].Describe());
            string optsEn = new TestOptions { FixedMiB = 64, DurationSeconds = 60 }.DescribeLocalized();
            Assert.False(CjkRegex.IsMatch(optsEn), "英文参数描述仍含中文：" + optsEn);
            Assert.Contains("可用内存", new TestOptions { FixedMiB = 0, MemoryPercent = 0.25, DurationSeconds = 60 }.Describe());
            Assert.False(CjkRegex.IsMatch(Native.TopologySummary()), "英文 L3 拓扑摘要仍含中文：" + Native.TopologySummary());
        }
        finally
        {
            RestoreLanguage(prev);
        }
    }
    [Fact]
    public void PatternCardLine_ShowsModeNameOnlyOnce_InBothLanguages()
    {
        string prev = UiLanguage.Current;
        try
        {
            UiLanguage.Apply("zh");
            Assert.Equal("• 移动反转（MovingInversion）：走到哪先校验该位置再写补码，正反各一趟，压数据总线与写缓冲",
                MemStress.MainWindow.FormatPatternLine(PatternKind.MovingInversion));

            UiLanguage.Apply("en");
            string enLine = MemStress.MainWindow.FormatPatternLine(PatternKind.MovingInversion);
            Assert.Equal("• Moving inversion (MovingInversion): verify then invert at each step, one forward and one backward pass; stresses the data bus and write buffers.", enLine);
            Assert.False(CjkRegex.IsMatch(enLine), "英文说明行仍含中文：" + enLine);

            foreach (PatternKind k in Enum.GetValues<PatternKind>())
            {
                UiLanguage.Apply("zh");
                string z = MemStress.MainWindow.FormatPatternLine(k);
                string sn = Patterns.ShortName(k);
                int count = 0, idx = 0;
                while ((idx = z.IndexOf(sn, idx, StringComparison.Ordinal)) >= 0) { count++; idx += sn.Length; }
                Assert.Equal(1, count);
            }
        }
        finally
        {
            RestoreLanguage(prev);
        }
    }
}
