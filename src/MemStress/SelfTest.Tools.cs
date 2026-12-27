using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using MemStress.Core;

namespace MemStress;

/// <summary>
/// CLI 自检（二）：外部工具相关。--toolselftest / --wheaselftest / --toolscan 都在这里，
/// 避免主文件被这些一次性诊断代码占满。总入口与自研压测自检见 SelfTest.cs。
/// </summary>
public static partial class SelfTest
{
    private static int RunToolSelfTest()
    {
        Console.WriteLine("[toolselftest] 验证外部工具编排链路");

        using var log = new LogWriter(AppPaths.LogsRoot, "toolselftest");
        var tool = ExternalTool.Catalog.First(t => t.Id == "ycruncher");

        // 用一个确定存在、参数行为可预期的系统程序代替真实压测工具。
        // 注意必须把它复制到可写的临时目录再跑：RunAsync 会把工作目录设为可执行文件所在目录，
        // 而工具自己写的日志就落在那里——直接用 System32 里的 exe 会把测试残留写进系统目录。
        string exe = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        Console.WriteLine($"[toolselftest] 被测可执行文件: {exe}");
        if (!File.Exists(exe)) { Console.WriteLine("[toolselftest] FAIL: 找不到 cmd.exe"); return 2; }

        string sandbox = Path.Combine(Path.GetTempPath(), "memstress-toolselftest-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(sandbox);
        string sandboxExe = Path.Combine(sandbox, "cmd.exe");
        File.Copy(exe, sandboxExe, overwrite: true);
        Console.WriteLine($"[toolselftest] 隔离工作目录: {sandbox}");

        var lines = new List<string>();
        var runner = new ExternalTool
        {
            Id = tool.Id, DisplayName = tool.DisplayName, Role = tool.Role,
            DownloadUrl = tool.DownloadUrl,
            // 故意写一个文件，验证「工具自有日志归档」这条分支真的会把文件搬回来
            ArtifactGlobs = new[] { "toolselftest-artifact.txt" }
        };

        // cmd /c "echo ... > artifact && echo out && echo err 1>&2"
        var argv = new[]
        {
            "/c",
            "echo artifact-body>toolselftest-artifact.txt && echo hello-stdout && echo hello-stderr 1>&2 && exit 7"
        };

        ExternalTool.RunResult result;
        try
        {
            result = runner.RunAsync(sandboxExe, argv, log.SessionDir, l => lines.Add(l), 30, CancellationToken.None)
                            .GetAwaiter().GetResult();
        }
        finally
        {
            try { Directory.Delete(sandbox, recursive: true); } catch { }
        }

        Console.WriteLine($"[toolselftest] 退出码: {result.ExitCode}（期望 7）");
        Console.WriteLine($"[toolselftest] 摘要: {result.Summary}");
        Console.WriteLine($"[toolselftest] stdout 行数: {lines.Count}");

        bool ok = true;
        if (result.ExitCode != 7) { Console.WriteLine("[toolselftest] FAIL: 退出码未正确捕获"); ok = false; }
        if (!File.Exists(result.StdOutPath)) { Console.WriteLine("[toolselftest] FAIL: stdout 日志未生成"); ok = false; }
        else if (!File.ReadAllText(result.StdOutPath).Contains("hello-stdout")) { Console.WriteLine("[toolselftest] FAIL: stdout 内容未落盘"); ok = false; }
        if (!File.Exists(result.StdErrPath)) { Console.WriteLine("[toolselftest] FAIL: stderr 日志未生成"); ok = false; }
        else if (!File.ReadAllText(result.StdErrPath).Contains("hello-stderr")) { Console.WriteLine("[toolselftest] FAIL: stderr 内容未落盘"); ok = false; }

        // 归档分支：cmd 的工作目录是 System32，工具日志写在那里；归档后应出现在会话目录
        string archived = Path.Combine(log.SessionDir, "cmd.toolselftest-artifact.txt");
        if (!File.Exists(archived)) { Console.WriteLine($"[toolselftest] WARN: 工具自有日志未归档到 {archived}（可能无写权限）"); }
        else { Console.WriteLine("[toolselftest] 工具自有日志已归档 ✓"); try { File.Delete(archived); } catch { } }

        // 结果落 JSONL
        log.WriteNote("external-tool", ExternalTool.ToJson(tool.Id, result).ToJsonString());
        log.Flush();

        int jsonlRows = CountLines(log.JsonlPath, "external-tool");
        Console.WriteLine($"[toolselftest] JSONL 中 external-tool 记录: {jsonlRows}");
        if (jsonlRows < 1) { Console.WriteLine("[toolselftest] FAIL: 运行结果未写入 JSONL"); ok = false; }

        Console.WriteLine($"[toolselftest] 日志目录: {log.SessionDir}");
        Console.WriteLine(ok ? "[toolselftest] PASS" : "[toolselftest] FAIL");
        return ok ? 0 : 2;
    }

    /// <summary>
    /// WHEA 链路自检。真实机器未必有 WHEA 事件（本机只有一条 2026-11-25 的历史事件，
    /// 跑自检时不会有新的），所以分两段验证：
    /// ① 真实订阅能否建立并存活（<see cref="WheaMonitor.Queryable"/>）——这是「读不到事件日志
    /// 必须写未监控」这条红线的正面保障；
    /// ② 用合成事件走「去重 → WheaFound → 判定不通过 → 进报告与 JSONL」。
    ///
    /// ②用 <c>InjectForTest</c> 喂数据。原先靠 <c>MEMSTRESS_WHEA_SCRIPT</c> 指向一个
    /// powershell 脚本输出合成 JSON——订阅模式下没有「子进程输出」这个注入点，那个钩子已删除。
    /// </summary>
    private static int RunWheaSelfTest()
    {
        Console.WriteLine("[wheaselftest] 验证 WHEA 订阅与事件判定链路");

        using var log = new LogWriter(AppPaths.LogsRoot, "wheaselftest");
        using var whea = new WheaMonitor();
        int found = 0;
        whea.WheaFound += w => { found++; log.WriteNote("whea", $"事件 {w.EventId} {w.Message}"); };

        whea.Start();
        // 订阅错误是异步上报的（Enabled=true 不抛异常），给事件日志服务一点时间投递。
        Thread.Sleep(500);

        bool ok = true;
        Console.WriteLine($"[wheaselftest] 订阅: Queryable={whea.Queryable} AliveConfirmed={whea.AliveConfirmed}");
        if (!whea.Queryable)
        {
            Console.WriteLine($"[wheaselftest] FAIL: 事件日志不可读（{whea.LastError}）");
            ok = false;
        }

        var now = DateTime.Now;
        whea.InjectForTest(new WheaMonitor.WheaEvent
        {
            Time = now, EventId = 47, Level = "Warning",
            Message = "A corrected hardware error has occurred. Component: Memory Error Source: 1",
            RecordId = 900001
        });
        whea.InjectForTest(new WheaMonitor.WheaEvent
        {
            Time = now, EventId = 17, Level = "Warning",
            Message = "A corrected hardware error has occurred. Component: PCI Express Root Port",
            RecordId = 900002
        });
        // 重复记录号必须被去重：订阅在事件风暴下可能把同一条投递多次。
        whea.InjectForTest(new WheaMonitor.WheaEvent
        {
            Time = now, EventId = 47, Level = "Warning",
            Message = "A corrected hardware error has occurred. Component: Memory Error Source: 1",
            RecordId = 900001
        });
        whea.Stop();
        log.Flush();

        var events = whea.Events;
        Console.WriteLine($"[wheaselftest] 解析到事件: {events.Count}（期望 2，第 3 条重复记录号应被去重）");
        foreach (var e in events) Console.WriteLine($"[wheaselftest]   ID {e.EventId} {e.Level} {e.Message[..Math.Min(60, e.Message.Length)]}");

        if (events.Count != 2) { Console.WriteLine("[wheaselftest] FAIL: 事件数不符"); ok = false; }
        if (found != 2) { Console.WriteLine("[wheaselftest] FAIL: WheaFound 未按事件触发（或去重失效）"); ok = false; }
        if (!events.Any(e => e.EventId == 47)) { Console.WriteLine("[wheaselftest] FAIL: 未解析到 47"); ok = false; }
        if (!events.Any(e => e.EventId == 17)) { Console.WriteLine("[wheaselftest] FAIL: 未解析到 17"); ok = false; }
        if (!events.All(e => e.Time.Year > 2000)) { Console.WriteLine("[wheaselftest] FAIL: 时间未正确解析"); ok = false; }

        // Stop() 之后必须**保留本轮终态**：订阅已拆掉，但本轮是否监控到、监控是否有过间断
        // 是已经发生的事实，停止后不能被改写成「未监控」。零事件 + 可读 = 已监控、无事件。
        if (!whea.Queryable) { Console.WriteLine("[wheaselftest] FAIL: Stop() 后 Queryable 应保留本轮结果"); ok = false; }
        if (whea.MonitoringGap) { Console.WriteLine($"[wheaselftest] FAIL: 本轮监控出现间断：{whea.GapReason}"); ok = false; }

        // 判定：零内存错误 + 有 WHEA 事件，结论必须是不通过
        var report = new ReportWriter.ReportData
        {
            SystemInfo = SystemInfo.Collect(),
            Options = "wheaselftest",
            SessionDir = log.SessionDir,
            Elapsed = TimeSpan.FromSeconds(1),
            TotalBytes = 1, BytesDone = 1, ErrorCount = 0,
            AllocationKind = "Test", AllocationNote = "",
            Errors = new List<MemoryError>(),
            Whea = events.ToList(), WheaQueryable = true,
            Completed = true, StopReason = "wheaselftest"
        };
        string md = ReportWriter.BuildMarkdown(report);
        // 断言必须与界面语言无关：期望值取当前语言下的 Verdict.Whea 文案，
        // 而不是写死中文「不通过」——English 界面下报告是 "FAIL (WHEA...)"，
        // 硬编码中文会误报 FAIL。两者相等才证明「有 WHEA 事件 → 不通过分支」生效。
        string expectedVerdict = UiLanguage.L("Verdict.Whea");
        bool verdictOk = report.Verdict == expectedVerdict && md.Contains(expectedVerdict);
        Console.WriteLine($"[wheaselftest] 判定（0 错误 + 2 条 WHEA）: {(verdictOk ? "不通过 ✓" : "错误 ✗")}");
        if (!verdictOk) ok = false;

        // 三态夹具：同一个构造点换参数，避免三份 12 行的重复初始化。
        ReportWriter.ReportData Make(List<WheaMonitor.WheaEvent> evs, bool queryable,
            CrossCheckState cc = CrossCheckState.NotRequested) => new()
        {
            SystemInfo = report.SystemInfo, Options = report.Options, SessionDir = report.SessionDir,
            Elapsed = report.Elapsed, TotalBytes = 1, BytesDone = 1, ErrorCount = 0,
            AllocationKind = "Test", AllocationNote = "",
            Errors = new List<MemoryError>(),
            Whea = evs, WheaQueryable = queryable,
            Completed = true, StopReason = "wheaselftest",
            CrossCheck = new CrossCheckResult { State = cc }
        };

        // 勾了交叉验证却找不到工具：也不能给「通过」。这是「没测」不是「没问题」，
        // 与上面 WHEA 那条同一原则；断言键值而不是文案，与界面语言无关。
        var noTool = Make(new List<WheaMonitor.WheaEvent>(), true, CrossCheckState.ToolNotFound);
        bool noToolOk = noTool.VerdictKey == "Verdict.NoCrossCheck" && !noTool.IsPass;
        Console.WriteLine($"[wheaselftest] 判定（交叉验证未找到工具）: {(noToolOk ? "不给通过 ✓" : "错误 ✗")} key={noTool.VerdictKey}");
        if (!noToolOk) ok = false;

        // WHEA 两态必须口径一致：不可读时摘要行不能写「事件：0 条」。
        string unmonText = UiLanguage.L("Rpt.WheaUnmonitored");
        string zeroText = UiLanguage.L("Rpt.WheaCount", 0);
        string unmonMd = ReportWriter.BuildMarkdown(Make(new List<WheaMonitor.WheaEvent>(), false));
        bool unmonOk = unmonMd.Contains(unmonText) && !unmonMd.Contains(zeroText);
        Console.WriteLine($"[wheaselftest] 摘要（不可读）: {(unmonOk ? "写未监控、不写 0 条 ✓" : "错误 ✗")}");
        if (!unmonOk) ok = false;

        // 有事件但监控不可读：事件表必须仍然出现（证据不能被「未监控」顶掉）。
        string mixedMd = ReportWriter.BuildMarkdown(Make(events.ToList(), false));
        bool mixedOk = mixedMd.Contains(UiLanguage.L("Rpt.TblWhea")) && mixedMd.Contains(unmonText);
        Console.WriteLine($"[wheaselftest] 正文（有事件且不可读）: {(mixedOk ? "事件表与未监控并存 ✓" : "错误 ✗")}");
        if (!mixedOk) ok = false;

        string path = Path.Combine(log.SessionDir, "report.md");
        File.WriteAllText(path, md);
        Console.WriteLine($"[wheaselftest] 报告: {path}");
        Console.WriteLine(ok ? "[wheaselftest] PASS" : "[wheaselftest] FAIL");
        return ok ? 0 : 2;
    }

    /// <summary>
    /// 工具发现自检：把每个外部工具的「建议目录 / 搜索目录 / 是否找到 / 找到的路径」全部打出来。
    /// 这条路径原本无法验证，导致「下载了工具但程序找不到」这种问题只能靠猜。
    /// </summary>
    private static int RunToolScan()
    {
        Console.WriteLine("[toolscan] 外部工具发现结果");
        // 与 GUI 启动走同一条路径：确保投放点和说明文件确实被建出来，而不是只在界面里存在
        ExternalTool.SeedDropInFolders();
        Console.WriteLine($"[toolscan] 建议目录根: {AppPaths.ToolsRoot}");
        string? repaired = ExternalTool.RepairPrefs();
        if (repaired != null) Console.WriteLine($"[toolscan] 注意: paths.json 损坏，已备份为 {repaired}");
        int found = 0;
        foreach (var t in ExternalTool.Catalog)
        {
            string? path = ExternalTool.LoadManualPath(t.Id) ?? t.ResolvePath();
            string manual = ExternalTool.LoadManualPath(t.Id) != null ? "（手动指定，已记住）" : "";
            Console.WriteLine($"[toolscan] {t.DisplayName}: {(path != null ? "已找到" : "未找到")}{manual}");
            if (path != null)
            {
                found++;
                Console.WriteLine($"[toolscan]   路径: {path}");
            }
            Console.WriteLine($"[toolscan]   搜索范围: {t.SearchDescription()}");
        }
        Console.WriteLine($"[toolscan] 共 {found}/{ExternalTool.Catalog.Count} 个工具可用");
        return 0;
    }

    /// <summary>边读边数，避免与仍打开的写入句柄抢文件。</summary>
    private static int CountLines(string path, string? contains = null)
    {
        // 文件不存在返回 0 而不是抛异常：日志目录不可写时 LogWriter 会降级为
        // StreamWriter.Null，此时文件根本没被创建。让这里抛会把进程带走，
        // 而调用方本来就有「行数为 0 → 判定失败」的语义，返回 0 正好落到那条路径上。
        if (!File.Exists(path)) return 0;
        int n = 0;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(fs);
        while (reader.ReadLine() is { } line)
            if (contains == null || line.Contains(contains, StringComparison.Ordinal)) n++;
        return n;
    }

    private static StressProfile ParseProfile(string[] args)
    {
        string p = GetString(args, "--profile", "Quick");
        return Enum.TryParse<StressProfile>(p, true, out var v) && Enum.IsDefined(v)
            ? v
            : throw new ArgumentException($"未知测试档位「{p}」（可用：Quick, Thorough, Custom）");
    }

    /// <summary>
    /// 解析 <c>--patterns A,B,C</c>（自定义档要跑哪些模式）。
    ///
    /// 只接受 <see cref="TestOptions.AllPatterns"/> 里有的名字——写错的模式名会被静默忽略，
    /// 那等于「用户以为跑了这个模式、实际没跑」，是比报错更糟的失败方式。
    /// </summary>
    private static string[] ParseCustomPatterns(string[] args)
    {
        string raw = GetString(args, "--patterns", "");
        if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
        var wanted = raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<string>();
        foreach (var name in wanted)
        {
            if (!TestOptions.AllPatterns.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"--patterns 含未知模式「{name}」（可用：{string.Join(", ", TestOptions.AllPatterns)}）");
            }
            string canonical = TestOptions.AllPatterns.First(x => x.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (!result.Contains(canonical)) result.Add(canonical);
        }
        return result.ToArray();
    }

    /// <summary>
    /// 解析 --inject-fault 的故障类型。空值返回 ByteFlip（保持 --inject-error 的历史语义）。
    /// 名字大小写不敏感，与 FaultKind 枚举成员同名。
    /// </summary>
    private static FaultKind ParseFaultKind(string name)
    {
        if (string.IsNullOrEmpty(name)) return FaultKind.ByteFlip;
        return Enum.TryParse<FaultKind>(name, true, out var v) && Enum.IsDefined(v)
            ? v
            : throw new ArgumentException($"未知故障类型「{name}」");
    }

    private static double GetDouble(string[] args, string name, double def)
    {
        int i = Array.IndexOf(args, name);
        if (i < 0) return def;
        if (i + 1 >= args.Length
            || !double.TryParse(args[i + 1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v)
            || !double.IsFinite(v))
        {
            throw new ArgumentException($"参数 {name} 需要一个有限数值，收到「{(i + 1 < args.Length ? args[i + 1] : "<缺失>")}」");
        }
        return v;
    }

    private static string GetString(string[] args, string name, string def)
    {
        int i = Array.IndexOf(args, name);
        if (i >= 0 && i + 1 < args.Length) return args[i + 1];
        return def;
    }

    /// <summary>
    /// 解析 --stop-on-errors。0 = 不自动停止（默认）。负数按 0 处理并留一行日志——
    /// 静默变成 0 会让用户以为开了这个功能，实际一次都不会停。
    /// </summary>
    private static int ParseStopOnErrors(string[] args)
    {
        int i = Array.IndexOf(args, "--stop-on-errors");
        if (i < 0) return 0;   // 未指定：默认不自动停止，既有行为不变
        if (i + 1 >= args.Length || !double.TryParse(args[i + 1],
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v)
            || !double.IsFinite(v))
        {
            Console.WriteLine("[selftest] --stop-on-errors 缺少数值，按 0（不自动停止）处理");
            return 0;
        }
        if (v < 0)
        {
            Console.WriteLine($"[selftest] --stop-on-errors 传入负数 {v}，按 0（不自动停止）处理");
            return 0;
        }
        return (int)v;
    }
}
