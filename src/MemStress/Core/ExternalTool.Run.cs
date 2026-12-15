using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 外部工具集成（二）：拉起子进程、实时回传输出、归档工具自有日志、按 id 停止。
/// 进程登记只有一张表（见下），界面靠它判断按钮状态，退出时靠它清孤儿进程。
/// y-cruncher 的特殊路径见 ExternalTool.Yc.cs。
/// </summary>
public sealed partial class ExternalTool
{
    /// <summary>
    /// 按工具 id 登记的运行句柄，一张表同时承担两件事：
    /// 一是界面判断「这个工具在不在跑」，二是主程序退出时把所有子进程带走。
    /// 早期这里是两套登记（HashSet&lt;Process&gt; + 按 id 的字典），各自增删容易漏掉一边，
    /// 漏掉的那一边就会变成孤儿进程，现已合并为一套。
    /// </summary>
    private sealed class ToolHandle
    {
        public Process? Proc;
        /// <summary>y-cruncher 的本轮归属账本；其它工具为 null。</summary>
        public YcSessionOwnership? Ownership;
        public bool IsYc;
    }

    private static readonly Dictionary<string, ToolHandle> _handles = new();

    private static void TrackProcess(string id, Process proc, bool isYc, YcSessionOwnership? before = null)
    {
        lock (_handles)
        {
            _handles[id] = new ToolHandle { Proc = proc, IsYc = isYc, Ownership = before };
        }
    }

    /// <summary>启动器拿到真实 PID 后换掉占位账本。</summary>
    private static void TrackOwnership(string id, YcSessionOwnership ownership)
    {
        lock (_handles)
        {
            if (_handles.TryGetValue(id, out var h)) h.Ownership = ownership;
        }
    }

    private static void UntrackProcess(string id)
    {
        lock (_handles) _handles.Remove(id);
    }

    /// <summary>
    /// 停掉指定工具。y-cruncher 走差集清理（父启动器死了子进程还占着内存），
    /// 其它工具直接杀进程树。返回是否确实找到并处理了进程。
    ///
    /// 「工具在不在跑」原先由 <c>IsToolRunning(id)</c> 从这张表回答，但界面实际用的是
    /// <c>_ycCts != null</c>（MainWindow.Shutdown.cs），那个查询从未被调用，已删除；
    /// 本表现在只承担「退出时把子进程带走」这一件事。
    /// </summary>
    public static bool StopTool(string id)
    {
        ToolHandle? h;
        lock (_handles) { if (!_handles.TryGetValue(id, out h)) return false; }
        if (h.IsYc)
        {
            // 只清理能证明属于本轮的进程；归属不明的报告为残留（见 YcSessionOwnership）。
            if (h.Ownership != null) YcRunner.StopAll(h.Ownership, h.Proc);
            return true;
        }
        try
        {
            if (h.Proc is { HasExited: false }) { h.Proc.Kill(entireProcessTree: true); return true; }
        }
        catch { }
        return false;
    }

    /// <summary>
    /// 终止所有仍在运行的外部工具（含其子进程树）。主程序退出时调用。
    ///
    /// 注释顺序说明：下面那段「尽力终止整棵进程树」是 KillQuietly 的文档，
    /// 早先被误放在 KillRunning 的 summary 之后，成了「一个方法挂两条 summary」。
    /// </summary>
    /// <summary>
    /// 尽力终止整棵进程树。失败一律忽略——调用点都在清理路径上，
    /// 此时进程可能已自行退出、句柄可能已失效，抛出来只会掩盖真正的错误。
    /// </summary>
    private static void KillQuietly(Process? p)
    {
        try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
    }

    /// <summary>终止所有仍在运行的外部工具（含其子进程树）。主程序退出时调用。</summary>
    public static void KillRunning()
    {
        // 先把快照拷出来再处理：StopAll 要跑几十秒（等进程真正消失），不能握着 _handles 的锁做。
        List<ToolHandle> handles;
        lock (_handles)
        {
            handles = _handles.Values.ToList();
            _handles.Clear();
        }
        foreach (var h in handles)
        {
            // y-cruncher 必须走差集清理：它的工作负载在 Binaries\*.exe 子进程里，
            // 父启动器被杀后子进程还占着 70~90% 物理内存。KillQuietly 只杀启动器
            // 这一个进程（entireProcessTree 能否覆盖 Binaries 下的负载进程取决于 y-cruncher
            // 的启动方式，代码作者自己的注释判定不能），于是关窗后留孤儿进程继续吃内存，
            // 且本次 yc 日志不归档。StopTool 一直知道要走这条路，只有 KillRunning 漏了。
            if (h.IsYc && h.Ownership != null)
            {
                // 关窗路径在 UI 线程上跑：Kill 已经发出去了，这里只等确认，
                // 20 秒的默认预算会让窗口卡死 20 秒，缩到 3 秒——少等的只会是「确认」。
                try { YcRunner.StopAll(h.Ownership, h.Proc, null, TimeSpan.FromSeconds(3)); } catch { }
                try { h.Proc?.Dispose(); } catch { }
                continue;
            }
            KillQuietly(h.Proc);
            try { h.Proc?.Dispose(); } catch { }
        }
    }

    public sealed class RunResult
    {
        public int ExitCode { get; set; }
        public bool TimedOut { get; set; }
        public string StdOutPath { get; set; } = "";
        public string StdErrPath { get; set; } = "";
        public string Summary { get; set; } = "";

        /// <summary>本次运行的工具自有日志路径（y-cruncher 的 logfile）。没有则为空。</summary>
        public string LogPath { get; set; } = "";

        /// <summary>从工具日志里解析出的迭代次数。0 表示没解析到。</summary>
        public int Iterations { get; set; }

        /// <summary>日志里见过至少一行 Passed。判定「通过」的必要证据（见 YcLogTail.SawPassed）。</summary>
        public bool SawPassed { get; set; }

        /// <summary>工具日志里出现过 Failed。仅 y-cruncher 这类可解析日志的工具会置位。</summary>
        public bool SawFailure { get; set; }

        /// <summary>
        /// 工具日志里出现过结束标记（y-cruncher 的 Test Finished）。
        /// 判定「整场跑完」的必要证据：只有 Passed 行不能证明跑完，见 <see cref="YcVerdict"/>。
        /// </summary>
        public bool SawFinished { get; set; }
    }

    /// <summary>拉起工具并把输出落到同一会话目录，输出同时实时回传给界面。</summary>
    /// <summary>
    /// 等子进程退出，超时或取消时杀掉它并标记结果。
    /// <paramref name="flushPendingOutput"/> 为 true 时再 WaitForExit 一次，
    /// 确保异步读事件全部投递完（重定向输出的路径需要，否则末尾几行会丢）。
    /// </summary>
    private static async Task WaitOrKillAsync(Process proc, int timeoutSeconds, CancellationToken ct,
        RunResult result, bool flushPendingOutput)
    {
        using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
        try
        {
            await proc.WaitForExitAsync(linked.Token).ConfigureAwait(false);
            if (flushPendingOutput) proc.WaitForExit();
            result.ExitCode = proc.ExitCode;
        }
        catch (OperationCanceledException)
        {
            result.TimedOut = !ct.IsCancellationRequested;
            KillQuietly(proc);
            result.ExitCode = -1;
        }
    }

    /// <summary>
    /// 共用的子进程启动原语：构造 ProcessStartInfo（UTF-8 重定向、不弹窗）、
    /// 启动、登记到进程表、开始泵送 stdout/stderr。
    ///
    /// 通用路径与 y-cruncher 路径此前各抄一遍这五步；字段完全相同，只有后续
    /// 等待/清理策略不同（通用 = 超时杀 + 落盘；yc = 日志轮询 + 快照差集清理），
    /// 所以只合并「启动到泵送」这一段，策略留在各自分片。
    /// </summary>
    /// <param name="workDir">工作目录。调用方传自己原本的回退值，保证语义逐字不变。</param>
    /// <param name="onOutLine">stdout 行处理。传 null 用默认（直接回调 onLine）；
    /// 通用路径要额外落盘，所以传合并后的处理器。</param>
    /// <exception cref="InvalidOperationException">进程未能启动。</exception>
    private static Process StartRedirected(string exePath, IReadOnlyList<string> args, string workDir, string id,
        bool isYc, YcSessionOwnership? beforeYc,
        Action<string> onLine, Action<string>? onOutLine = null, DataReceivedEventHandler? onErrorLine = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            WorkingDirectory = workDir,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
        proc.OutputDataReceived += (_, e) => { if (e.Data != null) (onOutLine ?? onLine)(e.Data); };
        if (onErrorLine != null) proc.ErrorDataReceived += onErrorLine;
        else proc.ErrorDataReceived += (_, e) => { if (e.Data != null) onLine("[stderr] " + e.Data); };

        if (!proc.Start()) throw new InvalidOperationException($"无法启动 {exePath}");
        TrackProcess(id, proc, isYc: isYc, beforeYc);
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        return proc;
    }

    public async Task<RunResult> RunAsync(string exePath, IEnumerable<string> args, string sessionDir,
        Action<string> onLine, int timeoutSeconds, CancellationToken ct)
    {
        Directory.CreateDirectory(sessionDir);
        string tag = Path.GetFileNameWithoutExtension(exePath);
        string outPath = Path.Combine(sessionDir, $"{tag}.stdout.log");
        string errPath = Path.Combine(sessionDir, $"{tag}.stderr.log");
        var result = new RunResult { StdOutPath = outPath, StdErrPath = errPath };

        using var outWriter = new StreamWriter(outPath, false, new UTF8Encoding(false)) { AutoFlush = true };
        using var errWriter = new StreamWriter(errPath, false, new UTF8Encoding(false)) { AutoFlush = true };

        var errLines = new List<string>();
        string workDir = Path.GetDirectoryName(exePath) ?? sessionDir;
        using var proc = StartRedirected(exePath, args.ToList(), workDir, Id, isYc: false, beforeYc: null,
            onLine,
            onOutLine: data =>
            {
                lock (outWriter) outWriter.WriteLine(data);
                onLine(data);
            },
            onErrorLine: (_, e) =>
            {
                if (e.Data == null) return;
                lock (errWriter) errWriter.WriteLine(e.Data);
                lock (errLines) errLines.Add(e.Data);
                onLine("[stderr] " + e.Data);
            });

        await WaitOrKillAsync(proc, timeoutSeconds, ct, result, flushPendingOutput: true).ConfigureAwait(false);

        var errText = string.Join(" | ", errLines.Take(3));
        result.Summary = result.TimedOut
            ? $"超时 {timeoutSeconds}s 后终止"
            : $"退出码 {result.ExitCode}" + (errText.Length > 0 ? $"，stderr: {errText}" : "");
        UntrackProcess(Id);

        // 归档工具自己写的日志（y-cruncher 的 stress 模式只认 logfile: 启动选项，标准输出重定向拿不到内容）
        foreach (var glob in ArtifactGlobs)
        {
            try
            {
                foreach (var f in Directory.GetFiles(workDir, glob))
                {
                    string dest = Path.Combine(sessionDir, $"{tag}.{Path.GetFileName(f)}");
                    File.Copy(f, dest, overwrite: true);
                    result.Summary += $"；工具日志已归档 {Path.GetFileName(dest)}";
                }
            }
            catch { /* 归档失败不影响结论，日志里已有 stdout/stderr */ }
        }
        return result;
    }
}
