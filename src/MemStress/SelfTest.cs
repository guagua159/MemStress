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
    public static int Run(string[] args)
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
        var opt = new TestOptions
        {
            MemoryPercent = GetDouble(args, "--percent", 0.2),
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
            // CustomPatterns 恒为空 → 引擎按「空 = 全跑」静默跑全部 8 种（含 Retention）。
            // 2026-12-06 起「空 = 报错」，所以这里必须把参数接上，否则该档位无法使用。
            CustomPatterns = ParseCustomPatterns(args),
            // 维护用：--inject-fault <类型> 指定注入的故障类型（默认 ByteFlip，保持 --inject-error 原语义）。
            FaultKind = ParseFaultKind(GetString(args, "--inject-fault", "")),
            // 保留时间测试的静置秒数。只在 --pattern Retention 时有意义。
            RetentionSeconds = (int)GetDouble(args, "--retention-seconds", 300),
            // 错误数达到 N 即自动停止；0 = 不自动停止（默认）。负数按 0 处理并在下面留痕。
            StopOnErrors = ParseStopOnErrors(args)
        };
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

        using var log = new LogWriter(AppPaths.LogsRoot, "selftest");
        using var whea = new WheaMonitor();
        var errors = new List<MemoryError>();
        int wheaCount = 0;

        using var engine = new StressEngine(opt);
        engine.ErrorFound += e =>
        {
            errors.Add(e);
            log.WriteError(e);
            if (errors.Count <= 5)
                Console.WriteLine($"[错误] 轮 {e.Pass} {e.Pattern} 块{e.BlockIndex} 偏移 0x{e.OffsetInBlock:X} 期望 0x{e.Expected:X16} 实际 0x{e.Actual:X16}");
        };
        engine.StatusChanged += s => Console.WriteLine($"[状态] {s}");
        whea.WheaFound += w => { wheaCount++; log.WriteNote("whea", $"事件 {w.EventId} {w.Message}"); };

        var header = info;
        header["options"] = opt.Describe();
        header["mode"] = "selftest";
        log.WriteSessionHeader(header);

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
        Console.WriteLine($"[selftest] 分配 {engine.TotalBytes / 1048576} MiB，运行 {opt.DurationSeconds}s…");
        // 与 GUI 路径保持一致：分配方式必须落进日志，事后才能解释「两次结果为何不同」。
        log.WriteNote("allocation", $"{engine.Arena?.Kind} | {engine.TotalBytes / 1048576} MiB | {engine.Arena?.Note}");
        log.WriteNote("cache", $"L3={Native.LastLevelCacheBytes() / 1048576} MiB | 切片={StressEngine.SliceBytes / 1048576} MiB");

        // 保留时间测试至少要让第一轮跑完：它含静置段，若按 DurationSeconds 硬切，
        // 会在静置中途被杀掉——得到零信息，却看起来「跑过了」（实测踩过：
        // --seconds 30 + 静置 180 会输出 0 MiB 读写、错误 0、FAIL，什么都没测到）。
        // 这里把监控时长延长到「静置秒数 × 2 + 原时长」，给写入与校验也留出时间。
        int effectiveDuration = opt.DurationSeconds;
        bool isRetention = opt.OnlyPattern != null
            && opt.OnlyPattern.Equals("Retention", StringComparison.OrdinalIgnoreCase);
        if (isRetention)
        {
            int settle = Math.Clamp(opt.RetentionSeconds,
                StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds);
            effectiveDuration = Math.Max(effectiveDuration, settle * 2 + 30);
            Console.WriteLine($"[selftest] Retention：静置 {settle}s，监控时长延长至 {effectiveDuration}s（保证第一轮跑完）");
        }

        // 轮询间隔 100ms：注入的错误在第 1 秒内就全部出现，1 秒轮询会在检出后多等近 1 秒。
        // 进度行仍每秒打一行（用 nextReport 控制），输出格式不变，CI 的 grep 不受影响。
        int pollMs = stopOnFirstError ? 100 : 1000;
        double nextReport = 0;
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
                break;
            }
        }
        engine.Stop();
        whea.Stop();
        sw.Stop();

        var snap = engine.Snapshot();
        // 阈值停止 ≠ 自然跑完。报告里 Completed 直接喂给 Verdict 的「未完成（测试被中止）」
        // 分支，写成 true 会把中止说成完整测试。
        bool stoppedByLimit = engine.StoppedByErrorLimit;
        // worker 抛异常中止同样不是「跑完」。只判阈值会把异常中止写成 Completed=true，
        // 报告顶部给「通过」、自检打 PASS——把中止说成通过。
        bool workerFaulted = engine.StoppedByWorkerFault;
        string stopReason = stoppedByLimit
            ? $"错误数达到上限 {opt.StopOnErrors}，自动停止"
            : workerFaulted
            ? "worker 异常中止（未跑完）"
            : "selftest 时长到";
        var report = new ReportWriter.ReportData
        {
            SystemInfo = header,
            Options = opt.DescribeLocalized(),
            SessionDir = log.SessionDir,
            Elapsed = sw.Elapsed,
            TotalBytes = engine.TotalBytes * opt.Patterns.Length,
            AllocationBytes = engine.TotalBytes,
            BytesDone = snap.BytesDone,
            ErrorCount = errors.Count,
            AllocationKind = engine.Arena?.Kind.ToString() ?? "?",
            AllocationNote = engine.Arena?.Note ?? "",
            Errors = errors,
            Whea = whea.Events.ToList(),
            WheaQueryable = whea.Queryable,
            Completed = !stoppedByLimit && !workerFaulted,
            StopReason = stopReason,
            // 自检不写心跳（短时自动化，不需要崩溃取证），但报告里仍反映这台机器的
            // 上一次异常结束——它对判读有参考价值，且由 ReportWriter 明确标注
            // 「不影响本次判定」。注意要排除本次自己刚建的会话目录。
            PreviousSession = FindPreviousSessionExcluding(log.SessionDir)
        };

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

        Console.WriteLine($"[selftest] 完成: {Metrics.FormatBytes(snap.BytesDone)} 读写, {snap.GigaBytesPerSecond:F2} GiB/s, 错误 {errors.Count}, WHEA {wheaCount}");
        if (stoppedByLimit || workerFaulted) Console.WriteLine($"[selftest] {stopReason}");
        Console.WriteLine($"[selftest] 日志: {log.SessionDir}");
        Console.WriteLine($"[selftest] 报告: {reportPath}");
        log.Flush();
        int csvLines = CountLines(log.CsvPath);
        int jsonlLines = CountLines(log.JsonlPath);
        Console.WriteLine($"[selftest] CSV 行数: {csvLines}, JSONL 行数: {jsonlLines}");

        // 验收判据：注入了错误就必须在 CSV/JSONL 里各多一行
        bool ok = true;
        if (opt.InjectError)
        {
            int csvRows = CountLines(log.CsvPath) - 1;
            int jsonlErrorRows = CountLines(log.JsonlPath, "\"pattern\"");
            Console.WriteLine($"[selftest] 注入校验: CSV 错误行 {csvRows}, JSONL 错误行 {jsonlErrorRows}, 内存中 {errors.Count}");
            ok = csvRows > 0 && jsonlErrorRows > 0 && errors.Count > 0;
            if (!ok) Console.WriteLine("[selftest] 失败：注入的错误没有完整落盘");
        }
        // 「没有读写量」只在非注入模式下是失败。注入模式下错误可能在第一个切片校验中途
        // 就报出（ModuloX 的 128 MiB 切片要 2 秒，错误 1 秒内就出现），而 BytesDone 按切片记账，
        // 此时还是 0——早先这里无条件判 FAIL，于是「检出 200 条错误」被写成「没有读写量」。
        // 本机复现：同机并行 4 个 ModuloX/BusLane 自检，其中一个 errors=86481 却 FAIL。
        // 这也是 matrix-test.sh 注释里「并行有一格检出 0 条」的真正根因——不是没检出，是记账没赶上。
        if (snap.BytesDone <= 0 && !opt.InjectError) { Console.WriteLine("[selftest] 失败：没有产生任何读写量"); ok = false; }
        // 报告写不出来也算失败：报告是给用户看的唯一交付物，缺了它测试数据拿不到人手里。
        if (!reportWritten) { Console.WriteLine("[selftest] 失败：报告没有写入"); ok = false; }
        // worker 异常中止必须判 FAIL：它是自检自己的执行路径崩了，不是「跑完了」。
        if (workerFaulted) { Console.WriteLine("[selftest] 失败：worker 异常中止，未跑满时长"); ok = false; }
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
