using System.Diagnostics;
using System.Text;

namespace MemStress;

public partial class MainWindow
{
    /// <summary>
    /// 记一行过程日志。只写文件，不再上屏——「运行日志」面板已移除。
    ///
    /// 为什么撤掉面板：日志对开发者有用、对使用者价值低，而它占着一个主 Tab，
    /// 让用户以为那是要看的东西。真正要看的是报告。过程记录改写到会话目录的
    /// run.log，软件自身出问题时由报告页给一句「需查看运行日志」并附路径。
    ///
    /// 位置选择（侦察结论）：run.log 挂在 LogWriter 上，而不是主窗口自己开 StreamWriter。
    /// 理由：LogWriter 已经持有会话目录、已经用 WriteFailed 表达了「写不进去」的降级
    /// 语义；另开一条会形成第二套日志设施，两套对「写失败」的判断迟早不一致。
    /// </summary>
    private void AppendLog(string line)
    {
        var text = $"{DateTime.Now:HH:mm:ss} {line}";
        _log?.WriteRunLog(text);
    }

    private void OpenLogButton_Click(object sender, RoutedEventArgs e)
    {
        string dir = _log?.SessionDir ?? AppPaths.LogsRoot;
        try { Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, UiLanguage.L("Dialog.OpenFailed")); }
    }

    private void UpdateLogDir() => LogDirText.Text = UiLanguage.L("Label.LogRoot") + $": {AppPaths.LogsRoot}";

    private void ExportButton_Click(object sender, RoutedEventArgs e)
    {
        // 先在程序内显示：不依赖用户机器上有浏览器，也不需要跳出窗口。
        if (!ShowReportInApp()) return;
        WriteReportFiles();
        ReportTab.Focus();
    }

    /// <summary>
    /// 把报告写到会话目录。只写 report.md——下游按它解析，必须保留。
    /// 不再生成 report.html、也不再自动打开浏览器：报告已经在程序内可见，
    /// 而 html 的存在理由本来就是「给没有渲染器的环境一个可双击的版本」，
    /// 现在这个理由消失了（CHANGELOG 1.6）。
    /// </summary>
    private void WriteReportFiles()
    {
        // 先探一次可写性，再把结论写进正文。顺序反过来会有一个死角：
        // 报告内容是照「已经写成功」的假设生成的，写盘失败后正文里就看不出这件事，
        // 而它恰恰是用户最该知道的——「你以为有报告，其实没写出来」。
        string dir = _log?.SessionDir ?? AppPaths.LogsRoot;
        string mdPath = Path.Combine(dir, "report.md");
        string probeError = ProbeWritable(dir);
        // 探针结果必须在 BuildReportData 之前落进 _softwareFailures，
        // 这样「报告写不出来」这件事才会出现在本次生成的正文里。
        if (probeError.Length > 0 && !_softwareFailures.Any(f => f.LogText.StartsWith("报告写入失败", StringComparison.Ordinal)))
            _softwareFailures.Add(new SoftwareFailureNote($"报告写入失败：{probeError}", "Status.ReportWriteFailed", probeError));

        var data = BuildReportData();
        if (data == null) return;
        string md = ReportWriter.BuildMarkdown(data);
        ShowReportText(md);

        if (probeError.Length > 0)
        {
            AppendLog($"[报告] 写入失败：{probeError}");
            StatusText.Text = UiLanguage.L("Status.ReportWriteFailed", probeError);
            return;
        }
        try
        {
            // 先写临时文件再替换：失败时保留原有报告，不留半截文件。
            string tmpPath = mdPath + ".tmp";
            File.WriteAllText(tmpPath, md, new UTF8Encoding(false));
            File.Move(tmpPath, mdPath, overwrite: true);
        }
        catch (Exception ex)
        {
            try { if (File.Exists(mdPath + ".tmp")) File.Delete(mdPath + ".tmp"); } catch { }
            AppendLog($"[报告] 写入失败：{ex.Message}");
            StatusText.Text = UiLanguage.L("Status.ReportWriteFailed", ex.Message);
            return;
        }
        AppendLog($"[报告] {mdPath}");
        StatusText.Text = UiLanguage.L("Status.ReportWritten", mdPath);
    }

    /// <summary>
    /// 探测会话目录还能不能写。返回空串表示可写，否则返回原因。
    /// 用真实的「建目录 + 建临时文件并删除」来判断，不去查 ACL——
    /// ACL 读出来的权限与进程实际令牌（是否提权、是否有 SeBackupPrivilege）不一定一致。
    /// </summary>
    private static string ProbeWritable(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write-probe");
            using (var fs = new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
                fs.WriteByte(0);
            return "";
        }
        catch (Exception ex) { return ex.Message; }
    }

    /// <summary>取已固化的值，空则用兜底文案。避免把界面提示语当成数据写进报告。</summary>
    private static string Fallback(string value, string fallback) =>
        string.IsNullOrWhiteSpace(value) ? fallback : value;

    private ReportWriter.ReportData? BuildReportData()    {
        if (_systemInfo == null)
        {
            MessageBox.Show(this, UiLanguage.L("Dialog.MachineInfoPending"), "MemStress");
            return null;
        }
        var snap = _engine?.Snapshot() ?? _lastSnapshot;
        // 统一走 ReportBuilder 工厂：VerdictKey 所依赖的监控/日志字段在工厂内部集中映射，
        // 与命令行自检共用同一入口，杜绝两处各自拼装导致结论分叉。
        return ReportBuilder.Build(new ReportBuilder.Inputs
        {
            SystemInfo = _systemInfo,
            // 用**启动时冻结**的选项副本，而不是重新读此刻的输入框：
            // 结束后用户改了模式/线程/时长再导出，报告会把旧结果写成新配置。
            Options = (_startedOptions ?? BuildOptions()).DescribeLocalized(),
            SessionDir = _log?.SessionDir ?? AppPaths.LogsRoot,
            Elapsed = snap?.Elapsed ?? _lastElapsed,
            TotalBytes = snap?.BytesTotal ?? 0,
            AllocationBytes = _engine?.TotalBytes ?? _lastAllocatedBytes,
            BytesDone = snap?.BytesDone ?? 0,
            ErrorCount = _engine?.Errors ?? _lastErrorCount,
            SlowestWorkerPasses = snap?.SlowestWorkerPasses ?? 0,
            ReportedErrorCount = _engine?.ReportedErrors ?? _lastReportedErrors,
            DedupedErrorCount = _engine?.DedupedErrors ?? _lastDedupedErrors,
            TruncatedErrorCount = _engine?.TruncatedErrors ?? _lastTruncatedErrors,
            AllocationKind = _engine?.Arena?.Kind.ToString() ?? Fallback(_lastAllocationKind, UiLanguage.L("Rpt.AllocationReleased")),
            AllocationNote = _engine?.Arena?.Note ?? Fallback(_lastAllocationNote, ""),
            Errors = _engine?.IsRunning == true
                ? _errors.Select(r => r.Error).ToList()
                : _finalErrorSample.ToList(),
            WheaEvents = _whea?.Events.ToList() ?? _finalWheaEvents.ToList(),
            WheaQueryable = _whea?.Queryable ?? _finalWheaQueryable,
            WheaMonitoringGap = _whea?.MonitoringGap ?? _finalWheaMonitoringGap,
            Log = _log,
            Completed = _finalOutcome?.Completed ?? _completedNaturally,
            CrossCheck = _crossCheck,
            StopReason = LocalizedStopReason(),
            SoftwareFailures = _softwareFailures.Select(f => UiLanguage.L(f.Key, f.Args)).ToList(),
            PreviousSession = _previousSession,
            PreviousSessionDir = _previousSessionDir
        });
    }
}
