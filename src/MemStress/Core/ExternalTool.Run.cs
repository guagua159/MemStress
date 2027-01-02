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
    private static readonly ToolRunRegistry _registry = new();

    /// <summary>登记一次运行并返回它的唯一令牌；同 id 并发运行各占一个条目，互不覆盖。</summary>
    private static Guid TrackProcess(Process proc, bool isYc, YcSessionOwnership? before = null)
        => _registry.Add(proc, isYc, before);

    /// <summary>启动器拿到真实 PID 后换掉占位账本（只更新本运行的条目）。</summary>
    private static void TrackOwnership(Guid token, YcSessionOwnership ownership)
        => _registry.SetOwnership(token, ownership);

    /// <summary>只注销本运行的令牌，不会误删同工具其它仍在运行的条目。</summary>
    private static void UntrackProcess(Guid token) => _registry.Remove(token);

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
        // 若 y-cruncher 已纳入内核 Job，先一刀终止整棵 Job 进程树（含 Binaries 下的负载），
        // 下面的账本清理只是对未入 Job 的运行做兜底。
        try { YcJobScope.TerminateAllActive(); } catch { }

        // 先把快照拷出来再处理：StopAll 要跑几十秒（等进程真正消失），不能握着登记表锁做。
        var handles = _registry.DrainAll();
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
            // 杀后等待退出并排空异步输出事件（无参 WaitForExit 才会等流读完成），
            // 否则上层 using 释放 StreamWriter 后，迟到回调仍写已释放 writer。
            try { if (proc.WaitForExit(3000)) proc.WaitForExit(); } catch { }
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
    private static Process StartRedirected(string exePath, IReadOnlyList<string> args, string workDir,
        bool isYc, YcSessionOwnership? beforeYc, out Guid runToken,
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
        runToken = TrackProcess(proc, isYc: isYc, beforeYc);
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
        int writersClosed = 0;
        string workDir = Path.GetDirectoryName(exePath) ?? sessionDir;
        using var proc = StartRedirected(exePath, args.ToList(), workDir, isYc: false, beforeYc: null,
            out Guid runToken,
            onLine,
            onOutLine: data =>
            {
                lock (outWriter) { if (Volatile.Read(ref writersClosed) == 0) outWriter.WriteLine(data); }
                onLine(data);
            },
            onErrorLine: (_, e) =>
            {
                if (e.Data == null) return;
                lock (errWriter)
                {
                    if (Volatile.Read(ref writersClosed) == 0)
                    {
                        errWriter.WriteLine(e.Data);
                        lock (errLines) errLines.Add(e.Data);
                    }
                }
                onLine("[stderr] " + e.Data);
            });

        try
        {
            await WaitOrKillAsync(proc, timeoutSeconds, ct, result, flushPendingOutput: true).ConfigureAwait(false);

            var errText = string.Join(" | ", errLines.Take(3));
            result.Summary = result.TimedOut
                ? $"超时 {timeoutSeconds}s 后终止"
                : $"退出码 {result.ExitCode}" + (errText.Length > 0 ? $"，stderr: {errText}" : "");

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
        finally
        {
            Volatile.Write(ref writersClosed, 1);
            UntrackProcess(runToken);
        }
    }
}

/// <summary>一次外部工具运行的句柄。按实例令牌区分，同工具并发运行各占一条。</summary>
internal sealed class ToolRunHandle
{
    public Guid Token { get; } = Guid.NewGuid();
    public Process? Proc { get; set; }
    /// <summary>y-cruncher 的本轮归属账本；其它工具为 null。</summary>
    public YcSessionOwnership? Ownership { get; set; }
    public bool IsYc { get; set; }
}

/// <summary>
/// 运行中外部工具登记表：以每次运行的 Guid 令牌为键，退出时由 <c>KillRunning</c> 统一带走。
/// 早先按工具 id 存单个槽位，同 id 并发运行会互相覆盖、先结束者误删后者条目，导致退出清理漏杀。
/// </summary>
internal sealed class ToolRunRegistry
{
    private readonly object _gate = new();
    private readonly Dictionary<Guid, ToolRunHandle> _byToken = new();

    public int Count { get { lock (_gate) return _byToken.Count; } }

    public Guid Add(Process? proc, bool isYc, YcSessionOwnership? ownership = null)
    {
        var h = new ToolRunHandle { Proc = proc, IsYc = isYc, Ownership = ownership };
        lock (_gate)
        {
            _byToken[h.Token] = h;
        }
        return h.Token;
    }

    public void SetOwnership(Guid token, YcSessionOwnership ownership)
    {
        lock (_gate)
        {
            if (_byToken.TryGetValue(token, out var h)) h.Ownership = ownership;
        }
    }

    public void Remove(Guid token)
    {
        lock (_gate) _byToken.Remove(token);
    }

    public List<ToolRunHandle> DrainAll()
    {
        lock (_gate)
        {
            var list = _byToken.Values.ToList();
            _byToken.Clear();
            return list;
        }
    }
}
