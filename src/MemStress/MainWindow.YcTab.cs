namespace MemStress;

/// <summary>
/// y-cruncher 前端页。它原生没有 GUI，这一页把「手打命令行 + 翻日志」换成
/// 档位选择 + 实时进度 + 明确的通过/失败判定。
///
/// 与「交叉验证」阶段的关系：两者调的是同一套 <see cref="ExternalTool.RunYcPresetAsync"/>，
/// 只是入口不同——这里用户主动跑，那里是压测收尾后自动接着跑。
/// </summary>
public partial class MainWindow
{
    private CancellationTokenSource? _ycCts;
    private DateTime _ycStartedAt;
    private YcPreset _ycPreset = YcPreset.Quick;

    /// <summary>初始化这一页：填充档位、检测工具是否在位。</summary>
    private void InitYcTab()
    {
        YcPresetBox.Items.Clear();
        foreach (var p in YcPreset.All) YcPresetBox.Items.Add(p.Label);
        YcPresetBox.SelectedIndex = 0;
        RefreshYcPresence();
    }

    private ExternalTool? YcTool => ExternalTool.Find("ycruncher");

    /// <summary>刷新「找到没找到」的状态与路径显示。</summary>
    private void RefreshYcPresence()
    {
        var tool = YcTool;
        string? exe = tool?.ResolvePath();
        if (exe == null)
        {
            YcStatusText.Text = UiLanguage.L("Status.YcNotFound");
            YcStatusText.Foreground = System.Windows.Media.Brushes.Firebrick;
            YcPathText.Text = UiLanguage.L("Yc.PathHint");
            YcRunButton.IsEnabled = false;
        }
        else
        {
            YcStatusText.Text = UiLanguage.L("Status.YcFound");
            YcStatusText.Foreground = System.Windows.Media.Brushes.SeaGreen;
            YcPathText.Text = exe;
        }
        RefreshYcRunButtonState();
        UpdateYcPresetDetail();
    }

    /// <summary>压测运行中、交叉验证排队或运行中时，禁止手动叠加 y-cruncher（避免抢内存与并发清理混淆）。</summary>
    private bool IsYcManualRunBlocked()
        => _running || _crossCheckQueued || _crossCheck.State == CrossCheckState.Running;

    private void RefreshYcRunButtonState()
    {
        if (YcRunButton == null) return;
        YcRunButton.IsEnabled = !IsYcManualRunBlocked() && YcTool?.ResolvePath() != null;
    }

    private void YcPreset_Changed(object sender, SelectionChangedEventArgs e)
    {
        int i = YcPresetBox.SelectedIndex;
        if (i >= 0 && i < YcPreset.All.Count) _ycPreset = YcPreset.All[i];
        UpdateYcPresetDetail();
    }

    /// <summary>把「会跑多久、用什么算法、吃多少内存」在选之前就摆出来。</summary>
    private void UpdateYcPresetDetail()
    {
        var p = _ycPreset;
        YcPresetDetail.Text = UiLanguage.L("Yc.PresetDetail",
            string.Join(" + ", p.Algorithms), p.PerTestSeconds, p.TotalSeconds / 60);

        // 内存量按物理总量 × 档位百分比，与 YcPreset.BuildArgs 生成 -M 的口径一致
        double totalGiB = Native.TotalPhysicalBytes() / 1073741824.0;
        YcMemoryText.Text = totalGiB > 0
            ? UiLanguage.L("Yc.MemoryAmount", $"{totalGiB * p.MemoryPercent:F1}", $"{p.MemoryPercent * 100:F0}", $"{totalGiB:F0}")
            : UiLanguage.L("Yc.Unknown");
    }

    private async void YcRun_Click(object sender, RoutedEventArgs e)
    {
        if (IsYcManualRunBlocked())
        {
            AppendLog("[参数] 压测或交叉验证进行中，已拦截手动启动 y-cruncher（避免两个大内存负载抢物理内存）");
            return;
        }

        var tool = YcTool;
        string? exe = tool?.ResolvePath();
        if (exe == null)
        {
            MessageBox.Show(this, UiLanguage.L("Dialog.YcNotFound"), "y-cruncher", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        YcRunButton.IsEnabled = false;
        YcStopButton.IsEnabled = true;
        YcLogBox.Clear();
        YcVerdictText.Text = UiLanguage.L("Yc.Running");
        YcVerdictText.Foreground = System.Windows.Media.Brushes.DarkSlateGray;
        YcVerdictDetail.Text = "";
        _ycStartedAt = DateTime.Now;
        _ycCts = new CancellationTokenSource();

        // 直接用目录实例（含 Presets/ArtifactGlobs），与交叉验证阶段同一来源，不再复制字段。
        // exe 非空即说明 tool 非空（exe 来自 tool?.ResolvePath()）；! 在这里明确表态。
        var runner = tool!;

        try
        {
            var result = await runner.RunYcPresetAsync(exe, _ycPreset, _log?.SessionDir ?? AppPaths.LogsRoot,
                line => Dispatcher.Invoke(() =>
                {
                    YcLogBox.AppendText(line + "\n");
                    YcLogBox.ScrollToEnd();
                }),
                status => Dispatcher.Invoke(() => YcIterText.Text = status),
                _ycCts.Token);

            ShowYcVerdict(result);
        }
        catch (Exception ex)
        {
            YcVerdictText.Text = UiLanguage.L("Yc.VerdictAbnormal");
            YcVerdictText.Foreground = System.Windows.Media.Brushes.Firebrick;
            YcVerdictDetail.Text = ex.Message;
        }
        finally
        {
            RefreshYcRunButtonState();
            YcStopButton.IsEnabled = false;
            _ycCts?.Dispose();
            _ycCts = null;
        }
    }

    /// <summary>
    /// 判定必须由程序给出，不能让用户从滚动日志里自己找 "Passed"。
    /// 三种结局分开写：正常通过 / 出现失败 / 被用户中止（中止不算通过）。
    /// </summary>
    private void ShowYcVerdict(ExternalTool.RunResult result)
    {
        double minutes = (DateTime.Now - _ycStartedAt).TotalMinutes;
        YcProgress.Value = result.TimedOut ? YcProgress.Value : 100;

        var outcome = YcVerdict.Classify(result);
        if (outcome == YcOutcome.Aborted)
        {
            YcVerdictText.Text = UiLanguage.L("Yc.VerdictAborted");
            YcVerdictText.Foreground = System.Windows.Media.Brushes.DarkOrange;
            // 外部终止/用户停止的细节在 Summary 里，展示出来用户才知道发生了什么
            YcVerdictDetail.Text = string.IsNullOrEmpty(result.Summary)
                ? UiLanguage.L("Yc.DetailAbortedNoSummary")
                : UiLanguage.L("Yc.DetailAborted", result.Summary);
        }
        else if (outcome == YcOutcome.Failed)
        {
            YcVerdictText.Text = UiLanguage.L("Yc.VerdictFailed");
            YcVerdictText.Foreground = System.Windows.Media.Brushes.Firebrick;
            YcVerdictDetail.Text = UiLanguage.L("Yc.DetailFailed", result.Iterations, $"{minutes:F1}")
                                 + (result.LogPath.Length > 0 ? "\n" + UiLanguage.L("Yc.LogPath", result.LogPath) : "");
        }
        else if (outcome == YcOutcome.Unknown)
        {
            // 无失败也无一轮 Passed：日志没给出任何证据（格式变了/空日志/强杀），
            // 不能宣布通过——宁可让用户去看日志，也不能假绿。
            YcVerdictText.Text = UiLanguage.L("Yc.VerdictUnknown");
            YcVerdictText.Foreground = System.Windows.Media.Brushes.DarkOrange;
            YcVerdictDetail.Text = UiLanguage.L("Yc.DetailUnknown")
                                 + (result.LogPath.Length > 0 ? "\n" + UiLanguage.L("Yc.LogPath", result.LogPath) : "");
        }
        else
        {
            YcVerdictText.Text = UiLanguage.L("Yc.VerdictPass");
            YcVerdictText.Foreground = System.Windows.Media.Brushes.SeaGreen;
            YcVerdictDetail.Text = UiLanguage.L("Yc.DetailPass", result.Iterations, $"{minutes:F1}")
                                 + (result.LogPath.Length > 0 ? "\n" + UiLanguage.L("Yc.LogPath", result.LogPath) : "");
        }
    }

    private void YcStop_Click(object sender, RoutedEventArgs e)
    {
        try { _ycCts?.Cancel(); } catch { }
        YcVerdictText.Text = UiLanguage.L("Yc.Stopping");
    }
}
