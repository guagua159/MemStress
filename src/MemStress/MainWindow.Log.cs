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
        if (probeError.Length > 0 && !_softwareFailures.Any(f => f.StartsWith("报告写入失败")))
            _softwareFailures.Add($"报告写入失败：{probeError}");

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
        return new ReportWriter.ReportData
        {
            SystemInfo = _systemInfo,
            // 用**启动时冻结**的选项副本，而不是重新读此刻的输入框：
            // 结束后用户改了模式/线程/时长再导出，报告会把旧结果写成新配置。
            // 只有构造期（尚未开始任何会话）才回退到读界面。
            Options = (_startedOptions ?? BuildOptions()).DescribeLocalized(),
            SessionDir = _log?.SessionDir ?? AppPaths.LogsRoot,
            Elapsed = snap?.Elapsed ?? _lastElapsed,
            TotalBytes = snap?.BytesTotal ?? 0,
            AllocationBytes = _engine?.TotalBytes ?? _lastAllocatedBytes,
            BytesDone = snap?.BytesDone ?? 0,
            // 报告的错误数用引擎真值（停止时固化）：_errors 是被裁剪到 5000 条的界面滚动窗口，
            // 用它写报告会在长跑后低报，与 CSV/JSONL 的真实行数不一致。
            ErrorCount = _engine?.Errors ?? _lastErrorCount,
            SlowestWorkerPasses = snap?.SlowestWorkerPasses ?? 0,
            ReportedErrorCount = _engine?.ReportedErrors ?? _lastReportedErrors,
            DedupedErrorCount = _engine?.DedupedErrors ?? _lastDedupedErrors,
            TruncatedErrorCount = _engine?.TruncatedErrors ?? _lastTruncatedErrors,
            // 真值来自日志写入器：引擎计的是「交给写盘链路的次数」，写盘失败时会虚高。
            WrittenErrorCount = _log?.WrittenErrors ?? -1,
            // 引擎停止后 Arena 会被释放并置空，这里退回停止时固化的值。
            // 早先回退到 AllocText.Text，而那段文字本身已含「已释放（测试结束）」，
            // 报告里于是出现「已释放（已释放（测试结束））」这种嵌套废话。
            AllocationKind = _engine?.Arena?.Kind.ToString() ?? Fallback(_lastAllocationKind, "已释放"),
            AllocationNote = _engine?.Arena?.Note ?? Fallback(_lastAllocationNote, ""),
            // 样本取停止时冻结的那一份；引擎仍在跑时（运行中导出）才读界面窗口。
            Errors = _engine?.IsRunning == true
                ? _errors.Select(r => r.Error).ToList()
                : _finalErrorSample.ToList(),
            // WHEA 取停止时固化的**终态**（Stop 已全量排空并冻结），不读界面队列：
            // 界面队列每批只搬 200 条，事件风暴时报告会把末批写成「无事件」；
            // 监视器释放后也不能退回默认值 false，那会把「已监控、无事件」写成「未监控」。
            Whea = _whea?.Events.ToList() ?? _finalWheaEvents.ToList(),
            WheaQueryable = _whea?.Queryable ?? _finalWheaQueryable,
            // 只有「跑满且覆盖完整」才算完成，取自收尾时冻结的终态快照；
            // 引擎仍在跑（运行中导出）时退回 _completedNaturally（启动期间它恒为 false）。
            Completed = _finalOutcome?.Completed ?? _completedNaturally,
            CrossCheck = _crossCheck,
            StopReason = _stopReason,
            // 这三项决定报告里是否出现「异常诊断」段。内存校验报错不进这里——
            // 那是被测对象的问题，正是本工具要测出来的东西。
            RunLogPath = _log?.RunLogPath ?? "",
            RunLogError = _log?.RunLogFailed == true ? (_log.LastRunLogError ?? "未知原因") : "",
            LogWriteError = _log?.WriteFailed == true ? (_log.LastWriteError ?? "未知原因") : "",
            SoftwareFailures = _softwareFailures.ToList(),
            // 上次异常结束的会话：只作参考，不参与 Verdict（见 ReportData 的注释）。
            // 用字段而不是重新扫一次目录：启动时已扫过，重复扫会在长会话后又报出
            // 「上次异常结束」——而那个「上次」可能就是本次的前身，属于误导。
            PreviousSession = _previousSession,
            PreviousSessionDir = _previousSessionDir
        };
    }
}
