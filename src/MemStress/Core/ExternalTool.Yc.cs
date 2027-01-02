using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 外部工具集成（三）：y-cruncher 专用启动路径。
/// 单独成文件是因为它和其它工具的运行方式差别很大——每次带时间戳日志、
/// 按启动前快照做进程树差集清理、从日志增量解析状态。通用路径见 ExternalTool.Run.cs。
/// </summary>
public sealed partial class ExternalTool
{
    /// <summary>
    /// 运行 y-cruncher 预设档位。与 <see cref="RunAsync"/> 的差别都在 y-cruncher 的特殊性上：
    /// 1) 每次用带时间戳的 logfile，避免同名追加导致读到上一次的 Iteration / Test Finished；
    /// 2) 停止时按「启动前快照 + 差集」杀进程树，因为父启动器死了子进程仍会占着内存；
    /// 3) 状态从本次日志增量解析，只读这一个文件。
    /// </summary>
    public async Task<RunResult> RunYcPresetAsync(string exePath, YcPreset preset, string sessionDir,
        Action<string> onLine, Action<string> onStatus, CancellationToken ct)
    {
        Directory.CreateDirectory(sessionDir);
        // yc 走 logfile: 写自己的日志并实时泵到 onLine，不生成 y-cruncher.stdout.log 等文件——
        // 不填这两个路径，避免返回结果里出现磁盘上不存在的文件路径。
        var result = new RunResult();

        string workDir = Path.GetDirectoryName(exePath) ?? sessionDir;
        string logFile = YcRunner.NewLogPath(workDir);
        string[] args = preset.BuildArgs(logFile);

        onLine($"[y-cruncher] 档位 {preset.Label}：{preset.Description}");
        onLine($"[y-cruncher] 命令行：y-cruncher.exe {string.Join(' ', args)}");
        onLine($"[y-cruncher] 本次日志：{Path.GetFileName(logFile)}（不会写入目录里的历史日志）");

        // 本轮归属账本：只有父进程链能证明归属（见 YcSessionOwnership）。
        // 早先这里是「启动前快照求差集」，用户在本次运行期间自己另开的实例不在快照里，
        // 会被当成本次启动的负载杀掉。
        DateTime sessionStartUtc = DateTime.UtcNow;
        var ownership = new YcSessionOwnership(0, sessionStartUtc);
        int preexisting = YcRunner.Enumerate().Count(p => YcSessionOwnership.IsWorkerImage(p.ImagePath));
        if (preexisting > 0) onLine($"[y-cruncher] 启动前已有 {preexisting} 个负载进程，本次不会动它们");

        using var proc = StartRedirected(exePath, args, workDir, isYc: true, beforeYc: ownership,
            out Guid runToken, onLine);
        ownership = new YcSessionOwnership(proc.Id, sessionStartUtc);
        TrackOwnership(runToken, ownership);

        // 优先交给内核 Job Object 管整棵进程树；环境不允许入 Job 时 job 为 null，回退原归属账本。
        YcJobScope? job = YcJobScope.TryAssign(proc, onLine);
        YcCleanupResult CleanTree(Process? launcher, TimeSpan? budget = null)
        {
            if (job != null)
            {
                var r = job.TerminateAndConfirm(budget ?? TimeSpan.FromSeconds(8));
                KillQuietly(launcher);
                return r;
            }
            return YcRunner.StopAll(ownership, launcher, null, budget);
        }

        try
        {
        var tail = new YcLogTail(logFile);
        bool userStopped = false;
        bool hardKilled = false;
        // 启动器被外部结束（任务管理器 / 安全软件 / 自身崩溃）与「用户点停止」是两件事。
        // 早先两者落进同一个不带 when 的 catch，一律记 userStopped=true，于是界面与报告
        // 都写「用户停止，本轮进程已全部退出」——把一次真实的工具失败洗成用户的选择。
        bool externallyKilled = false;

        // 状态轮询：日志增量 + 负载进程存活检查
        using var pollCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // 启动器进程被外部杀死（任务管理器/脚本 taskkill/崩溃）时有个 .NET 行为坑：
        // WaitForExitAsync 在「重定向 stdout + 进程被杀」的组合下可能不返回
        //（continuation 等 stdout 泵排空，而死进程的泵已断）——界面就永远「运行中」。
        // 所以 poller 里自己盯 proc.HasExited：启动器死了且日志没有 Test Finished，
        // 就取消等待、按被中止处理。实测（v1 的标志位方案）证明 flag 传不到已挂起的
        // await——必须用取消才能打断它。
        using var launcherDeathCts = new CancellationTokenSource();
        var poller = Task.Run(async () =>
        {
            DateTime lastObserveUtc = DateTime.MinValue;
            while (!pollCts.IsCancellationRequested)
            {
                try
                {
                    // 归属账本的全量进程枚举降为每 2 秒一次：Enumerate 要对每个进程读 MainModule 与
                    // StartTime（System.Management/句柄开销大），每秒一次纯属浪费。而 StopAll 在
                    // 最终清理前会自己全量枚举并 Observe 一次，漏掉窗口内的登记不影响收尾归属判断。
                    // 日志增量、状态刷新和启动器退出检测仍保持每秒一次。
                    if (job == null && DateTime.UtcNow - lastObserveUtc >= TimeSpan.FromSeconds(2))
                    {
                        ownership.Observe(YcRunner.Enumerate());
                        lastObserveUtc = DateTime.UtcNow;
                    }
                    var fresh = tail.Poll();
                    foreach (var line in fresh) onLine(line);
                    onStatus(tail.StatusLine());
                    if (tail.Finished) break;
                    if (proc.HasExited && !tail.Finished)
                    {
                        onLine("[y-cruncher] 启动器进程已终止（外部结束/崩溃），中止等待并清理…");
                        launcherDeathCts.Cancel();
                        break;
                    }
                }
                catch { }
                try { await Task.Delay(1000, pollCts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, pollCts.Token);

        try
        {
            // -TL 到点后 y-cruncher 会打印 "Test Finished"，但它不一定立刻退出：
            // 实测见过停在 "Waiting for threads to terminate..." 再也不动的进程（工作集已降到 16 KB）。
            // 所以除了 preset 自己的时限，还要有一道兜底：超过总时限 + 宽限期仍不退出就强制收尾。
            // 没有这道兜底，界面会永远停在「交叉验证中」，用户只能杀进程。
            int graceSeconds = 120;
            using var hardCts = new CancellationTokenSource(
                TimeSpan.FromSeconds(preset.TotalSeconds + graceSeconds));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(
                ct, hardCts.Token, launcherDeathCts.Token);
            try
            {
                await proc.WaitForExitAsync(linkedCts.Token).ConfigureAwait(false);
                result.ExitCode = proc.ExitCode;
            }
            catch (OperationCanceledException) when (hardCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // 超过「时限 + 宽限」还没退：多数时候日志已写完（Test Finished），按已完成收尾；
                // 但若日志也没收尾（卡在半程），ExitCode 0 会在下面被清掉——
                // 强杀是我们干的，不是 y-cruncher 的正常退出，不能冒充「通过」的证据。
                onLine($"[y-cruncher] 超过时限 {graceSeconds} 秒仍未退出，强制收尾");
                var cleanup = CleanTree(proc);
                ReportCleanup(onLine, cleanup, "超过时限强制收尾");
                hardKilled = true;
                result.ExitCode = 0;
            }
        }
        catch (OperationCanceledException) when (launcherDeathCts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            // 启动器已被外部结束：日志也停在半程。按工具异常收尾，不能记成用户停止。
            onLine("[y-cruncher] 启动器已被外部结束（非用户操作），按工具异常收尾");
            var cleanup = CleanTree(proc);
            ReportCleanup(onLine, cleanup, "启动器被外部结束");
            result.ExitCode = -1;
            result.Summary = cleanup.Clean
                ? "启动器被外部结束，本轮进程已全部退出"
                : $"启动器被外部结束：残留 {cleanup.Residue.Count} 个，归属不明未处理 {cleanup.Unowned.Count} 个";
            externallyKilled = true;
        }
        catch (OperationCanceledException)
        {
            userStopped = true;
            onLine("[y-cruncher] 收到停止请求，正在清理进程树…");
            var cleanup = CleanTree(proc);
            ReportCleanup(onLine, cleanup, "用户停止");
            result.ExitCode = -1;
            result.Summary = cleanup.Clean
                ? "用户停止，本轮进程已全部退出"
                : $"用户停止：残留 {cleanup.Residue.Count} 个，归属不明未处理 {cleanup.Unowned.Count} 个";
        }

        try { pollCts.Cancel(); } catch { }
        try { await poller.ConfigureAwait(false); } catch { }

        // 判定前必须再读一次日志：poller 每 1000ms 轮询一次，且在看到 Test Finished
        // 或 proc.HasExited 时就 break，进程退出与最后一次轮询之间必然有窗口——
        // 最后那 1 秒写出的失败行（以及 Test Finished 之后的收尾汇总）全落在未读区间。
        // 不补这一口，SawFailure 可能仍为 false 而 SawPassed 已由早期迭代置真，
        // 下游就会把「最后时刻才失败」判成通过。
        // flushPartial: true —— 进程已退出，若最后一行失败摘要没带换行符，也必须把它读完再判。
        try { tail.Poll(flushPartial: true); } catch { }

        // 正常退出路径也要做一次清理确认：y-cruncher 自己退出时子进程一般会跟着退，
        // 但 -TL 到点与异常退出行为不同，查一遍才算数。
        // 外部结束那条路已经清理过并写过 Summary，这里不能再走「正常退出」分支把它盖掉。
        if (!userStopped && !externallyKilled)
        {
            var cleanup = CleanTree(null);
            ReportCleanup(onLine, cleanup, "正常退出");
            result.Summary = cleanup.Clean
                ? $"退出码 {result.ExitCode}，进程已全部退出"
                : $"退出码 {result.ExitCode}：残留 {cleanup.Residue.Count} 个，归属不明未处理 {cleanup.Unowned.Count} 个";
        }

        // 把日志解析结果带回去，供「交叉验证」一节使用。
        // 不解析就让调用方自己去读日志文件，等于把同一件事做两遍。
        result.LogPath = logFile;
        result.Iterations = Math.Max(0, tail.Iteration);
        result.SawFailure = tail.SawFailure;
        result.SawPassed = tail.SawPassed;
        result.SawFinished = tail.Finished;
        // 超过「时限 + 宽限」被我们强杀的就是超时。此前这条路径从不置 TimedOut，
        // 强杀且日志恰好写完时会以退出码 0 + Passed + Finished 判成通过。
        result.TimedOut = hardKilled;
        // 强杀兜底给的 0 不是 y-cruncher 自己的退出码，不能当「正常结束」证据。
        // 没看到 Test Finished 就清掉这个 0，让下游按「无证据」处理而不是「通过」。
        if (hardKilled && !tail.Finished) result.ExitCode = -1;

        // 只归档本次这个日志，历史日志不动
        try
        {
            if (File.Exists(logFile))
            {
                string dest = Path.Combine(sessionDir, Path.GetFileName(logFile));
                File.Copy(logFile, dest, overwrite: true);
                result.Summary += $"；已归档 {Path.GetFileName(dest)}";
                onLine($"[y-cruncher] 已归档 {Path.GetFileName(logFile)}");
            }
            else
            {
                result.Summary += "；未生成日志文件";
                onLine("[y-cruncher] 警告：本次没有生成日志文件");
            }
        }
        catch (Exception ex) { onLine($"[y-cruncher] 归档失败：{ex.Message}"); }

        return result;
        }
        finally { try { job?.Dispose(); } catch { } UntrackProcess(runToken); }
    }

    /// <summary>把清理结果如实说出来：残留与「归属不明所以没碰」是两回事，不能混成一句。</summary>
    private static void ReportCleanup(Action<string> onLine, YcCleanupResult c, string when)
    {
        if (c.Residue.Count > 0)
            onLine($"[y-cruncher] {when}：本轮仍有 {c.Residue.Count} 个进程未退出，PID {string.Join(",", c.Residue)}");
        if (c.Unowned.Count > 0)
            onLine($"[y-cruncher] {when}：{c.Unowned.Count} 个进程归属不明（非本轮启动），未处理，PID {string.Join(",", c.Unowned)}");
        if (c.Clean) onLine($"[y-cruncher] {when}：本轮进程已全部退出");
    }
}
