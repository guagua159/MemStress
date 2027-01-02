using System.Windows;
using MemStress.Core;

namespace MemStress;

/// <summary>
/// 无界面入口（--selftest / --inject-error）：验收脚本用，也方便在 CI 里跑一遍。
/// 用法：
///   MemStress.exe --selftest [--seconds 8] [--percent 0.2] [--inject-error] [--report out.md]
/// </summary>
public static partial class SelfTest
{
    /// <summary>测试专用日志根目录覆盖；默认 null 时与原先完全一致（AppPaths.LogsRoot）。</summary>
    internal static string? LogRootOverrideForTests;

    private sealed class ResultJsonCapture
    {
        public string Outcome { get; set; } = "未跑到汇总";
        public long Errors { get; set; }
        public long IntermittentApplied { get; set; }
        public long IntermittentSkipped { get; set; }
        public bool WorkerFaulted { get; set; }
    }

    public static int Run(string[] args)
    {
        string resultJson = GetString(args, "--result-json", "");
        var cap = new ResultJsonCapture();
        int code = RunInner(args, cap);
        return resultJson.Length == 0 ? code : WriteResultJson(resultJson, code, cap);
    }

    private static int WriteResultJson(string path, int exitCode, ResultJsonCapture r)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? dir = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var payload = new
            {
                exitCode = exitCode,
                passed = exitCode == 0,
                errors = r.Errors,
                intermittentApplied = r.IntermittentApplied,
                intermittentSkipped = r.IntermittentSkipped,
                workerFaulted = r.WorkerFaulted,
                outcome = r.Outcome
            };
            string tmp = full + ".tmp";
            File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(payload,
                new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new System.Text.UTF8Encoding(false));
            File.Move(tmp, full, overwrite: true);
            return exitCode;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[selftest] 结果 JSON 写入失败：{ex.Message}");
            return exitCode == 0 ? 2 : exitCode;
        }
    }

    private static int RunInner(string[] args, ResultJsonCapture cap)
    {
        // 自检的控制台输出固定中文（面向 CI 日志与开发者，grep 断言依赖它），
        // 但 report.md 是给用户看的，应当跟随界面语言。这里只初始化语言，
        // 不影响任何 Console.WriteLine。
        UiLanguage.Apply(UiLanguage.ResolveStartupLanguage());

        // 外部工具编排的自检单独走一条路：不跑压测，只验证「拉起子进程 → 捕获输出 → 归档 → 落盘」这条链
        if (args.Contains("--toolselftest")) return RunToolSelfTest();
        // 工具发现自检：验证「找得到已安装的第三方工具」，并打印实际搜索了哪些目录
        if (args.Contains("--toolscan")) return RunToolScan();
        // WHEA 解析链路自检：用合成事件验证「查询 → JSON → 解析 → 过滤 → 判定 → 报告」，
        // 真实机器上未必有 WHEA 事件可测（本机就是零事件）
        if (args.Contains("--wheaselftest")) return RunWheaSelfTest();
        TestOptions opt;
        try
        {
            opt = new TestOptions
            {
                MemoryPercent = GetDouble(args, "--percent", 0.2),
                // 固定分配 MiB（优先于 --percent，供自动化矩阵等要求跨机内存布局完全一致的调用方使用；0 表示按比例）
                FixedMiB = (int)GetDouble(args, "--fixed-mib", 0),
                // 压测总是按时长跑，固定时长便于自检；不再有 --passes。
                DurationSeconds = (int)GetDouble(args, "--seconds", 8),
                InjectError = args.Contains("--inject-error"),
                Threads = (int)GetDouble(args, "--threads", 0),
                ChunkMiB = (int)GetDouble(args, "--chunk", 64),
                Profile = ParseProfile(args),
                // 维护用：--pattern MovingInversion 只跑这一个模式，用于单独量化它的吞吐与检测力。
                OnlyPattern = GetString(args, "--pattern", "") is { Length: > 0 } op ? op : null,
                // 维护用：--patterns MovingInversion,Checkerboard 给自定义档指定要跑哪些模式。
                // 配合 --profile Custom 使用。早先 --profile Custom 没有配套参数，
                // CustomPatterns 恒为空 → 引擎按「空 = 全跑」静默跑全部模式（含 Retention）（含 Retention）。
                // 2026-12-06 起「空 = 报错」，所以这里必须把参数接上，否则该档位无法使用。
                CustomPatterns = ParseCustomPatterns(args),
                // 维护用：--inject-fault <类型> 指定注入的故障类型（默认 ByteFlip，保持 --inject-error 原语义）。
                FaultKind = ParseFaultKind(GetString(args, "--inject-fault", "")),
                // 维护用：--inject-segment N 指定注入落在第几段校验（默认 1）。
                // 一个模式有几段见 StressEngine.SegmentCount；逐段验证走 --segmenttest。
                InjectSegment = (int)GetDouble(args, "--inject-segment", 1),
                // 保留时间测试的静置秒数。只在 --pattern Retention 时有意义。
                RetentionSeconds = (int)GetDouble(args, "--retention-seconds", 10),
                // 错误数达到 N 即自动停止；0 = 不自动停止（默认）。负数按 0 处理并在下面留痕。
                StopOnErrors = ParseStopOnErrors(args)
            };
            if (opt.MemoryPercent <= 0 || opt.MemoryPercent > 1)
                throw new ArgumentException($"--percent 需在 (0, 1] 区间内（0.2 表示 20% 可用内存），收到 {opt.MemoryPercent}");
            if (opt.Threads < 0)
                throw new ArgumentException($"--threads 不能为负数，收到 {opt.Threads}");
            // 严格校验模式名（含 --pattern 99 这类未定义枚举值、拼错名、--patterns 未知项），
            // 在分配内存与采集机器信息之前直接报错退出 2。
            foreach (var p in opt.Patterns) _ = Patterns.Parse(p);
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"[selftest] 参数错误：{ex.Message}");
            return 2;
        }
        // 引擎内部已按 DurationSeconds 做配速与相位批量，--seconds 设多少就跑多少，不再静默抬升时长。
        int effectiveDuration = opt.DurationSeconds;
        var paramWarnings = new List<string>();
        if (opt.InjectError && opt.InjectSegment < 1)
        {
            string w = $"--inject-segment {opt.InjectSegment} 小于 1，已夹取为第 1 段";
            paramWarnings.Add(w);
            Console.WriteLine($"[selftest] 警告: {w}");
            opt.InjectSegment = 1;
        }
        foreach (var patName in opt.Patterns)
        {
            int segCount = StressEngine.SegmentCount(Patterns.Parse(patName));
            if (opt.InjectSegment > segCount)
            {
                string w = $"--inject-segment {opt.InjectSegment} 超出模式 {patName} 的校验段数（共 {segCount} 段），将按第 {segCount} 段执行";
                paramWarnings.Add(w);
                Console.WriteLine($"[selftest] 警告: {w}");
            }
        }
        // 矩阵用：检出第一条错误就结束，不等 --seconds 到。这是自检层的控制参数，
        // 不是压测参数——不进 TestOptions，免得 Describe() 把它写进报告。
        // 只对 --inject-error 有意义；--seconds 在这个模式下变成「上限」而不是「至少」。
        // 原行为（跑满时长）由不带此参数的调用保留，语义不变。
        bool stopOnFirstError = args.Contains("--stop-on-first-error");

        Console.WriteLine($"[selftest] 参数: {opt.Describe()}");
        // 矩阵回归用：跳过 WMI 机器信息采集。4 次 PowerShell 查询本机实测约 2.1 秒，
        // 63 格就是 2 分钟白等，而矩阵只关心「这一格能否检出注入的错误」，不关心机器型号。
        var info = SystemInfo.Collect(skipSlow: args.Contains("--skip-sysinfo"));
        Console.WriteLine($"[selftest] 机器: {info["cpu"]} / {info["mainboard"]} / 物理核 {info["physicalCores"]} / 可用 {info["availablePhysicalMiB"]} MiB");

        // 仅测试可注入隔离日志根目录（默认 null 走 AppPaths.LogsRoot，CLI 行为不变）。
        using var log = new LogWriter(LogRootOverrideForTests ?? AppPaths.LogsRoot, "selftest");
        using var whea = new WheaMonitor();
        // 样本必须并发安全：ErrorFound 在锁外触发，多 worker 会同时进来。
        // 早先用 List<T> 裸 Add，并发写会丢条甚至抛异常，而它正是「内存中 N 条」的唯一来源。
        // 有界：自检只保留前 SelfTestSampleCap 条用于报告明细，完整记录在日志文件里。
        const int SelfTestSampleCap = 5000;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<MemoryError>();
        long sampleCount = 0;
        int wheaCount = 0;

        using var engine = new StressEngine(opt);
        engine.ErrorFound += e =>
        {
            if (Interlocked.Increment(ref sampleCount) <= SelfTestSampleCap) errors.Enqueue(e);
            log.WriteError(e);
            if (Interlocked.Read(ref sampleCount) <= 5)
                Console.WriteLine($"[错误] 轮 {e.Pass} {e.Pattern} 块{e.BlockIndex} 偏移 0x{e.OffsetInBlock:X} 期望 0x{e.Expected:X16} 实际 0x{e.Actual:X16}");
        };
        engine.StatusChanged += s => Console.WriteLine($"[状态] {s}");
        whea.WheaFound += w => { wheaCount++; log.WriteNote("whea", $"事件 {w.EventId} {w.Message}"); };

        var header = info;
        header["options"] = opt.DescribeLocalized();
        header["mode"] = "selftest";
        log.WriteSessionHeader(header);
        foreach (var pw in paramWarnings) log.WriteRunLog("警告：");

        whea.Start();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        // Start() 会校验模式列表（自定义档一个都没勾时抛 ArgumentException）。
        // 这里必须捕获并正常退出：异常若逃出去，进程会以非零码崩掉，
        // 而 CI 的 grep 断言看不到「为什么失败」。
        try
        {
            engine.Start();
        }
        catch (ArgumentException ex)
        {
            Console.WriteLine($"[selftest] 参数错误：{ex.Message}");
            log.WriteNote("startup", $"参数错误：{ex.Message}");
            log.Flush();
            whea.Stop();
            return 2;
        }
        catch (Exception ex)
        {
            // OOM 等非参数异常也要让 CLI 正常拿到退出码 2；若漏进 WPF DispatcherUnhandledException
            // 并被 Handled=true 吞掉，进程会无窗口空转挂死、CI 卡到超时。
            Console.WriteLine($"[selftest] 启动失败：{ex.GetType().Name}: {ex.Message}");
            log.WriteNote("startup", $"启动失败：{ex.GetType().Name}: {ex.Message}");
            log.Flush();
            whea.Stop();
            return 2;
        }
        Console.WriteLine($"[selftest] 分配 {engine.TotalBytes / 1048576} MiB，运行 {opt.DurationSeconds}s…");
        // 与 GUI 路径保持一致：分配方式必须落进日志，事后才能解释「两次结果为何不同」。
        log.WriteNote("allocation", $"{engine.Arena?.Kind} | {engine.TotalBytes / 1048576} MiB | {engine.Arena?.Note}");
        log.WriteNote("cache", $"L3={Native.LastLevelCacheBytes() / 1048576} MiB | 切片={StressEngine.SliceBytes / 1048576} MiB");

        // 轮询间隔 100ms：注入的错误在第 1 秒内就全部出现，1 秒轮询会在检出后多等近 1 秒。
        // 进度行仍每秒打一行（用 nextReport 控制），输出格式不变，CI 的 grep 不受影响。
        int pollMs = stopOnFirstError ? 100 : 1000;
        double nextReport = 0;
        bool interruptedByFirstError = false;
        while (sw.Elapsed.TotalSeconds < effectiveDuration && engine.IsRunning)
        {
            Thread.Sleep(pollMs);
            var m = engine.Snapshot();
            if (sw.Elapsed.TotalSeconds >= nextReport)
            {
                Console.WriteLine($"[进度] {m.Elapsed.TotalSeconds:F0}s {m.Percent:F1}% {m.GigaBytesPerSecond:F2} GiB/s 错误 {m.Errors}");
                nextReport = sw.Elapsed.TotalSeconds + 1;
            }
            // 检出即停（矩阵用）。慢模式（ModuloX）第一轮校验要 2 秒，它会自然等到检出为止；
            // 快模式 1 秒内就出结果，不用再陪慢模式等满 2 秒。
            if (stopOnFirstError && m.Errors > 0)
            {
                Console.WriteLine($"[selftest] 检出 {m.Errors} 条错误，提前结束（--stop-on-first-error）");
                interruptedByFirstError = true;
                break;
            }
        }
        // 循环退出那一刻引擎是否还在跑：还在跑就说明是**我们**按监控时长打断的，
        // 不是它自己跑完的。这个区别决定本次能不能算「跑满」。
        bool engineStillRunning = engine.IsRunning;
        engine.Stop();
        whea.Stop();
        sw.Stop();

        var snap = engine.Snapshot();
        // 终态只在这里取一次：四个维度（内存/监控/外部/执行完整性）由 SessionOutcome 统一算，
        // 自检不再自己拼「是否完成」——早先自检用五个标志、GUI 用 _completedNaturally，
        // 同一轮会话可以得出两个结论。
        var session = SessionOutcome.Capture(engine, whea.Queryable, whea.Events.Count,
            crossCheck: null, interruptedEarly: interruptedByFirstError);
        bool stoppedByLimit = session.StoppedByErrorLimit;
        bool workerFaulted = session.WorkerFaulted;
        bool coverageIncomplete = session.CoverageIncomplete;
        bool retentionIncomplete = session.RetentionIncomplete;
        // 错误总数取引擎真值：样本队列受「每块每模式 200 条」限流与 5000 条样本上限影响，
        // 拿它的条数当总数会在大面积故障时低报，进而把「检出错误」判成通过。
        long errorTotal = session.ErrorCount;
        var sample = errors.ToArray();
        Console.WriteLine($"[selftest] 错误口径: 原始 {errorTotal} 条，逐条记录 {engine.ReportedErrors} 条，"
                          + $"同轮同地址去重 {engine.DedupedErrors} 条，超每范围 200 条上限 {engine.TruncatedErrors} 条，"
                          + $"内存样本 {sample.Length} 条（上限 {SelfTestSampleCap}），"
                          + $"间歇注入 实际 {engine.IntermittentApplied} / 周期跳过 {engine.IntermittentSkipped}");
        bool wheaQueryable = session.WheaQueryable;

        // 结束类别：五种以上处境必须分开表达，不能都压成「时长到」。
        string outcome;
        if (workerFaulted) outcome = "worker 异常";
        else if (stoppedByLimit) outcome = "错误停止";
        else if (interruptedByFirstError) outcome = "提前停止";
        else if (!opt.InjectError && errorTotal > 0) outcome = "检出意外错误";
        else if (retentionIncomplete) outcome = "静置不足";
        else if (coverageIncomplete) outcome = "覆盖不完整";
        else if (!opt.InjectError && !wheaQueryable) outcome = "监控不可用";
        else if (!opt.InjectError && whea.MonitoringGap) outcome = "监控出现间断";
        else outcome = "正常完成";

        cap.Outcome = outcome; cap.Errors = errorTotal; cap.WorkerFaulted = workerFaulted;
        cap.IntermittentApplied = engine.IntermittentApplied; cap.IntermittentSkipped = engine.IntermittentSkipped;
        string stopReason = outcome switch
        {
            "worker 异常" => "worker 异常中止（未跑完）",
            "错误停止" => $"错误数达到上限 {opt.StopOnErrors}，自动停止",
            "提前停止" => "检出首条错误后按 --stop-on-first-error 提前结束（未跑满）",
            "检出意外错误" => $"检出 {errorTotal} 条错误（未注入，非预期）",
            "静置不足" => $"Retention 有 {engine.RetentionIncompleteBlocks} 个块静置不足，未计入覆盖",
            "覆盖不完整" => $"有 {engine.WorkersWithoutFullPass} 个 worker 未跑完首轮全部（模式, 块）",
            "监控不可用" => "WHEA 事件日志不可读，硬件错误这一半没有结论",
            "监控出现间断" => $"WHEA 监控中途出现间断（{whea.GapReason}），本轮未全程受控",
            _ => engineStillRunning ? "自检计时到，引擎在切片边界完成当前步骤后停止" : "selftest 时长到"
        };
        Console.WriteLine($"[selftest] 结束类别: {outcome}（{stopReason}）");
        // report.md 正文随语言；上面打印到 stdout 的中文 stopReason 属于冻结输出，保持不变。
        string reportStopReason = outcome switch
        {
            "worker 异常" => UiLanguage.L("Stop.Reason.WorkerFault"),
            "错误停止" => UiLanguage.L("Stop.Reason.ErrorLimit", opt.StopOnErrors),
            "提前停止" => UiLanguage.L("Stop.Reason.FirstErrorStop"),
            "检出意外错误" => UiLanguage.L("Stop.Reason.UnexpectedErrors", errorTotal),
            "静置不足" => UiLanguage.L("Stop.Reason.RetentionIncomplete", engine.RetentionIncompleteBlocks),
            "覆盖不完整" => UiLanguage.L("Stop.Reason.CoverageIncomplete", engine.WorkersWithoutFullPass),
            "监控不可用" => UiLanguage.L("Stop.Reason.WheaUnreadable"),
            "监控出现间断" => UiLanguage.L("Stop.Reason.WheaGap", whea.GapReason),
            _ => UiLanguage.L(engineStillRunning ? "Stop.Reason.SelfTestSliceStop" : "Stop.Reason.SelfTestTimeLimit")
        };
        // 生成报告前先 Flush：若 Flush 触发落盘异常，log.WriteFailed / RunLogFailed 会置位，
        // 报告装配与下方 CLI ok 判定都能拿到最终写盘状态，不出现「报告已出但 Flush 才失败」的漏判。
        log.Flush();
        var report = ReportBuilder.Build(new ReportBuilder.Inputs
        {
            SystemInfo = header,
            Options = opt.DescribeLocalized(),
            SessionDir = log.SessionDir,
            Elapsed = sw.Elapsed,
            TotalBytes = engine.TotalBytes * opt.Patterns.Length,
            AllocationBytes = engine.TotalBytes,
            BytesDone = snap.BytesDone,
            ErrorCount = session.ErrorCount,
            SlowestWorkerPasses = session.SlowestWorkerPasses,
            AllocationKind = engine.Arena?.Kind.ToString() ?? "?",
            AllocationNote = engine.Arena?.Note ?? "",
            Errors = sample.ToList(),
            ReportedErrorCount = session.ReportedErrorCount,
            DedupedErrorCount = session.DedupedErrorCount,
            TruncatedErrorCount = session.TruncatedErrorCount,
            WheaEvents = whea.Events.ToList(),
            WheaQueryable = session.WheaQueryable,
            WheaMonitoringGap = whea.MonitoringGap,
            Log = log,
            // Completed 只表达「真的跑完了且覆盖完整」，由 SessionOutcome 统一算：
            // 阈值停止、worker 异常、覆盖不完整、静置不足、参数提前停止都不算。
            Completed = session.Completed,
            StopReason = reportStopReason,
            // 自检不写心跳（短时自动化，不需要崩溃取证），但报告里仍反映这台机器的
            // 上一次异常结束——它对判读有参考价值，且由 ReportWriter 明确标注
            // 「不影响本次判定」。注意要排除本次自己刚建的会话目录。
            PreviousSession = FindPreviousSessionExcluding(log.SessionDir),
            PreviousSessionDir = ""
        });
        string reportPath = GetString(args, "--report", Path.Combine(log.SessionDir, "report.md"));
        // 写报告失败不能把进程带走：磁盘满、安装目录只读、会话目录没建出来，
        // 这时压测数据其实全都拿到了，直接崩会让已跑完的测试白费，
        // 也看不到「到底哪些断言过了」。改为记下失败原因，最后按 FAIL 退出。
        bool reportWritten = true;
        try { File.WriteAllText(reportPath, ReportWriter.BuildMarkdown(report)); }
        catch (Exception ex)
        {
            reportWritten = false;
            Console.WriteLine($"[selftest] 报告写入失败：{ex.Message}（路径 {reportPath}）");
        }

        Console.WriteLine($"[selftest] 完成: {Metrics.FormatBytes(snap.BytesDone)} 读写, {snap.GigaBytesPerSecond:F2} GiB/s, 错误 {errorTotal}, WHEA {wheaCount}");
        if (stoppedByLimit || workerFaulted) Console.WriteLine($"[selftest] {stopReason}");
        Console.WriteLine($"[selftest] 日志: {log.SessionDir}");
        Console.WriteLine($"[selftest] 报告: {reportPath}");
        log.Flush();
        int csvLines = CountLines(log.CsvPath);
        int jsonlLines = CountLines(log.JsonlPath);
        Console.WriteLine($"[selftest] CSV 行数: {csvLines}, JSONL 行数: {jsonlLines}");

        // 验收判据分两条，绝不混用：
        // · 注入模式验的是「注入 → 检出 → 落盘」这条链，成功只代表工具链路正常，
        //   不代表硬件没问题；
        // · 普通模式验的是「跑满 + 无错误 + 监控可用」，任何一项不满足都不能 PASS。
        bool ok;
        if (opt.InjectError)
        {
            int csvRows = CountLines(log.CsvPath) - 1;
            int jsonlErrorRows = CountLines(log.JsonlPath, "\"pattern\"");
            Console.WriteLine($"[selftest] 注入校验: CSV 错误行 {csvRows}, JSONL 错误行 {jsonlErrorRows}, 内存中 {errorTotal}");
            // 除了非零，还要核对 CSV 实际行数、JSONL 错误行数、写盘成功计数三者一致且不超过原始检出数，
            // 并显式拒绝 log.WriteFailed（写盘中途异常后降级写 Null 不再抛异常，仅靠 >0 会漏掉后半段丢失）。
            ok = csvRows > 0 && csvRows == jsonlErrorRows && csvRows == log.WrittenErrors
                 && csvRows <= errorTotal && errorTotal > 0 && !log.WriteFailed && !log.RunLogFailed;
            if (!ok) Console.WriteLine("[selftest] 失败：注入的错误没有完整落盘");
            if (log.WriteFailed) Console.WriteLine($"[selftest] 日志写入失败：{log.LastWriteError}");
            if (log.RunLogFailed) Console.WriteLine($"[selftest] run.log 写入失败：{log.LastRunLogError}");
            // 注入模式里「检出错误」是预期结果，所以结束类别不能按普通模式判；
            // 但工具自身的执行故障（worker 异常、报告写不出）仍然必须失败。
            if (workerFaulted) { Console.WriteLine("[selftest] 失败：worker 异常中止，未跑满时长"); ok = false; }
            if (!reportWritten) { Console.WriteLine("[selftest] 失败：报告没有写入"); ok = false; }
            Console.WriteLine(ok
                ? "[selftest] 注入自检成功（仅验证注入与报错链路，不代表硬件检测通过）"
                : "[selftest] 注入自检失败");
            return ok ? 0 : 2;
        }
        // 普通模式：只有「正常完成」这一类才算通过。
        ok = outcome == "正常完成";
        if (!ok) Console.WriteLine($"[selftest] 失败：{outcome}（{stopReason}）");
        if (snap.BytesDone <= 0) { Console.WriteLine("[selftest] 失败：没有产生任何读写量"); ok = false; }
        // 报告写不出来也算失败：报告是给用户看的唯一交付物，缺了它测试数据拿不到人手里。
        if (!reportWritten) { Console.WriteLine("[selftest] 失败：报告没有写入"); ok = false; }
        if (log.WriteFailed) { Console.WriteLine($"[selftest] 失败：日志写入失败（{log.LastWriteError}）"); ok = false; }
        if (log.RunLogFailed) { Console.WriteLine($"[selftest] 失败：run.log 写入失败（{log.LastRunLogError}）"); ok = false; }
        Console.WriteLine(ok ? "[selftest] PASS" : "[selftest] FAIL");
        return ok ? 0 : 2;
    }

    /// <summary>
    /// 找「上一次异常结束」的心跳，**排除本次会话目录**。
    ///
    /// 为什么必须排除：心跳功能上线后，任何一次会话在启动瞬间都会创建自己的目录。
    /// 若不排除，自检会把自己刚建的空目录报成「上次异常结束」——那不是历史，
    /// 是本次自己，属于把干扰当成证据。
    /// </summary>
    private static Heartbeat.Beat? FindPreviousSessionExcluding(string currentDir)
    {
        var found = Heartbeat.FindUnfinished(AppPaths.LogsRoot);
        if (found is not { } f) return null;
        if (string.Equals(Path.GetFullPath(f.SessionDir),
                Path.GetFullPath(currentDir), StringComparison.OrdinalIgnoreCase))
            return null;
        return f.Last;
    }

    /// <summary>
    /// 外部工具编排自检：用系统自带的一个小工具当被测对象，验证
    /// 「拉起子进程 → 逐行捕获 stdout/stderr → 写日志文件 → 归档工具自有日志 → 结果落 JSONL」整条链路。
    /// 真实工具（y-cruncher）未安装时也能验证这段代码不会在用户机器上炸。
    /// </summary>
}
