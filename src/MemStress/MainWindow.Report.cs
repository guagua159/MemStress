using System.Text;

namespace MemStress;

/// <summary>
/// 报告页：测试结束后在这里直接显示完整结论，不依赖浏览器。
///
/// 为什么单独一页而不是塞进「运行日志」：报告是结构化内容（结论、参数表、错误明细表、WHEA 段），
/// 而日志框是滚动追加的——后续任何一条日志都会把报告冲走，用户想回看就得翻。
/// 这里的内容只在「导出报告」或测试收尾时整体替换，不被日志干扰。
/// </summary>
public partial class MainWindow
{
    /// <summary>缓存最近一次生成的报告正文，供复制按钮使用。</summary>
    private string _lastReportText = "";

    /// <summary>
    /// 压测收尾时自动生成并落盘报告，不需要用户点任何按钮。
    ///
    /// 为什么不直接切到报告页：手动停止时用户往往正在看错误表格或别的页，
    /// 强制跳走会打断他。改为显示横幅提示，同时在「结论不是通过」时自动切过去——
    /// 那种情况用户需要立刻看到问题，晚一步都可能漏掉。
    /// </summary>
    private void AutoGenerateReport()
    {
        string dir = _log?.SessionDir ?? AppPaths.LogsRoot;
        string mdPath = Path.Combine(dir, "report.md");
        string probeError = ProbeWritable(dir);
        if (probeError.Length > 0 && !_softwareFailures.Any(f => f.LogText.StartsWith("报告写入失败", StringComparison.Ordinal)))
            _softwareFailures.Add(new SoftwareFailureNote($"报告写入失败：{probeError}", "Status.ReportWriteFailed", probeError));

        var data = BuildReportData();
        if (data == null) return;
        string md = ReportWriter.BuildMarkdown(data);
        ShowReportText(md);

        // 先写临时文件再替换：写入失败时旧报告必须原样保留。
        // 直接 WriteAllText 覆盖会在写到一半时失败，留下一个被截断的 report.md，
        // 下游读到的是残缺结论——比没有报告更糟。
        bool written = probeError.Length == 0;
        if (written)
        {
            string tmpPath = mdPath + ".tmp";
            try
            {
                File.WriteAllText(tmpPath, md, new UTF8Encoding(false));
                File.Move(tmpPath, mdPath, overwrite: true);
            }
            catch (Exception ex)
            {
                written = false;
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                AppendLog($"[报告] 写入失败：{ex.Message}（已保留原有报告）");
            }
        }

        // 横幅文案区分三种情形：写成功、写失败、以及软件侧有异常。
        // 「报告已生成」却指向不存在的文件，是这个功能最容易变成谎话的地方。
        if (written)
        {
            ReportBannerText.Text = UiLanguage.L("Report.Written", Path.Combine(dir, "report.md"));
            AppendLog($"[报告] {mdPath}");
        }
        else
        {
            ReportBannerText.Text = UiLanguage.L("Report.ShownNotWritten", probeError);
            StatusText.Text = UiLanguage.L("Status.ReportWriteFailedSeeReport");
        }
        ReportBanner.Visibility = Visibility.Visible;

        // 自动切页只在「用户没主动打断、但结论不是通过」时发生。
        // 手动停止本身是用户的选择，他明确表示不要继续了，此时把他从正在看的页面
        // 弹走是打断，不是帮忙——横幅已经告诉他报告在哪，让他自己决定看不看。
        // 跳转条件只看**判定状态**，不看结论文案：早先写的是 verdict.StartsWith("通过")，
        // 中文界面能匹配、英文界面（"PASS (…)"）永远不匹配，同一份结论两种行为。
        // 与 StopInternal 的 interruptedEarly 共用同一个显式布尔：覆盖启动阶段取消，
        // 且不会把「中止交叉验证」或「手动停止（启动阶段）」判错方向。
        bool userStopped = _stopRequestedByUser;
        if (!userStopped && !data.IsPass)
        {
            ReportTab.IsSelected = true;
            ReportTab.Focus();
        }
    }

    private void ShowReportBanner_Click(object sender, RoutedEventArgs e)
    {
        ReportTab.IsSelected = true;
        ReportTab.Focus();
        ReportBox.Focus();
    }

    private void DismissReportBanner_Click(object sender, RoutedEventArgs e) =>
        ReportBanner.Visibility = Visibility.Collapsed;

    /// <summary>
    /// 生成报告并显示在程序内。返回是否成功（失败时已提示用户）。
    /// </summary>
    private bool ShowReportInApp()
    {
        var data = BuildReportData();
        if (data == null) return false;
        ShowReportText(ReportWriter.BuildMarkdown(data));
        return true;
    }

    /// <summary>把报告正文放进报告页。生成与显示分开：写盘路径要能先拿到正文再决定是否落盘。</summary>
    private void ShowReportText(string md)
    {
        _lastReportText = md;
        ReportBox.Text = md;

        // 报告正文是 Markdown 源文：程序内按纯文本显示，可读、可滚动、可全选复制。
        // 不做富文本渲染——那需要自己写一个 Markdown 渲染器，而这里的目的是「看结论」，
        // 表格用等宽字体对齐已经够用，且纯文本能直接粘到论坛/工单里。
        ReportBox.FontFamily = new System.Windows.Media.FontFamily("Consolas, Microsoft YaHei");
        ReportTab.Visibility = Visibility.Visible;
    }

    private void CopyReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_lastReportText.Length == 0) return;
        try
        {
            Clipboard.SetText(_lastReportText);
            StatusText.Text = UiLanguage.L("Status.ReportCopied");
        }
        catch (Exception ex)
        {
            StatusText.Text = UiLanguage.L("Status.CopyFailed", ex.Message);
        }
    }

    private void SaveReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (!ShowReportInApp()) return;
        WriteReportFiles();
    }
}
