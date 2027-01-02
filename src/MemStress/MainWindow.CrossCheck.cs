namespace MemStress;

/// <summary>
/// 交叉验证阶段：自研压测自然跑完之后，可选地接着跑一次 y-cruncher。
///
/// 为什么是可选而不是必选：y-cruncher 三档分别要 15 分钟 / 1 小时 / 4 小时，
/// 把它塞进默认路径等于让每次快筛都多花一小时。所以默认关闭，用户显式勾选才跑。
///
/// 为什么单独一个分片：这段逻辑跨「界面状态 + 外部工具 + 报告三态」，
/// 混进压测启停分片会把那条已经很长的收尾路径撑爆。
/// </summary>
public partial class MainWindow
{
    private CrossCheckResult _crossCheck = new();

    /// <summary>交叉验证的取消源。与压测引擎分开：用户在 yc 阶段点停止，不该影响已结束的压测统计。</summary>
    private CancellationTokenSource _crossCheckCts = new();

    /// <summary>
    /// 初始化交叉验证开关：y-cruncher 不在位时置灰并说明原因，
    /// 不让用户点下去才看到报错。
    /// </summary>
    private void InitCrossCheckUi()
    {
        var tool = ExternalTool.Find("ycruncher");
        string? exe = tool?.ResolvePath();
        if (exe == null)
        {
            CrossCheckBox.IsEnabled = false;
            CrossCheckBox.IsChecked = false;
            CrossCheckPresetBox.IsEnabled = false;
            CrossCheckHint.Text = UiLanguage.L("CrossCheck.NotFoundHint");
            return;
        }

        // 档位下拉：把「选之前就知道要跑多久」写进条目文字，而不是让用户点开才知道。
        // 必须先清空：BrowseTool_Click 每次选完路径都会再调一次本方法，无条件 Add 会让下拉
        // 每点一次多 3 项（3 → 6 → 9），RestoreUi 用 Math.Min(索引, Items.Count-1) 夹索引，
        // 档位含义随项数漂移。同类初始化 InitYcTab 一直有 Items.Clear()。
        CrossCheckPresetBox.Items.Clear();
        foreach (var p in YcPreset.All)
            CrossCheckPresetBox.Items.Add(UiLanguage.L("YcPreset.ItemText", p.Label, p.TotalSeconds / 60));
        CrossCheckPresetBox.SelectedIndex = 0;   // 默认最快的档，避免误选 4 小时
    }

    /// <summary>读取用户选的交叉验证档位。</summary>
    private YcPreset SelectedCrossCheckPreset()
    {
        int i = CrossCheckPresetBox.SelectedIndex;
        return i >= 0 && i < YcPreset.All.Count ? YcPreset.All[i] : YcPreset.Quick;
    }

    /// <summary>
    /// 等自研压测的内存真正释放完，再启动交叉验证。
    ///
    /// 为什么必须等：两者都抢内存。压测占着 20 GiB 时 y-cruncher 去申请，
    /// 可能直接拿到「系统资源不足」，报告里写「分配失败」——
    /// 用户会以为内存有毛病，其实是程序没把自己的内存放掉。
    /// </summary>
    private async Task RunCrossCheckAfterReleaseAsync(TestOptions opt, Task released, CancellationToken ct)
    {
        AppendLog("[交叉验证] 等待压测内存释放…");
        try { await released.ConfigureAwait(true); }
        catch { /* 释放失败也要继续，下面会因为申请不到内存而如实报错 */ }
        // 等待期间用户可能已点停止取消：取消后不再启动外部工具，直接把结果写成「已取消」。
        if (ct.IsCancellationRequested)
        {
            _crossCheck = new CrossCheckResult
            {
                State = CrossCheckState.Completed,
                PresetLabel = _startedCrossCheckPreset?.Label ?? "",
                Cancelled = true
            };
            AppendLog("[交叉验证] 启动前已取消，未执行。");
            FinishCrossCheck();
            return;
        }
        await RunCrossCheckAsync(opt, ct).ConfigureAwait(true);
    }

    /// <summary>
    /// 在自研压测收尾后调用。只有用户勾选时才真正启动外部工具。
    /// 返回的 <see cref="CrossCheckResult"/> 会被写进报告的三态之一。
    /// </summary>
    private async Task RunCrossCheckAsync(TestOptions opt, CancellationToken ct)
    {
        if (!opt.CrossCheck)
        {
            _crossCheck = new CrossCheckResult { State = CrossCheckState.NotRequested };
            FinishCrossCheck();
            return;
        }

        var tool = ExternalTool.Find("ycruncher");
        string? exe = tool?.ResolvePath();
        if (exe == null)
        {
            // 界面上已置灰，但用户可能在运行期间删掉了文件——仍然要如实记成「没测」
            _crossCheck = new CrossCheckResult { State = CrossCheckState.ToolNotFound };
            AppendLog("[交叉验证] 未找到 y-cruncher.exe，跳过。本次结论仅基于自研算法。");
            FinishCrossCheck();
            return;
        }

        // 档位取收尾时固化的那一份：等待内存释放期间用户可能已经改了界面。
        var preset = _startedCrossCheckPreset ?? SelectedCrossCheckPreset();
        AppendLog($"[交叉验证] 启动 y-cruncher（{preset.Label}），预计 {preset.TotalSeconds / 60} 分钟…");
        StatusText.Text = UiLanguage.L("Status.CrossCheckRunning", $"y-cruncher {preset.Label}…");

        // 直接用目录里的完整定义（含 Presets/ArtifactGlobs），不再复制出第二个实例——
        // 此前 new 出来的 runner 只抄了四个字段，目录一改（比如加 ArtifactGlobs）它就静默过时。
        // exe 非空即说明 tool 非空（exe 来自 tool?.ResolvePath()）；! 在这里明确表态。
        var runner = tool!;

        // 立刻标记「进行中」：用户可能在交叉验证跑到一半时导出报告，
        // 那一刻若仍是默认的 NotRequested，报告会写成「未启用」——把「正在测」说成「没测」。
        _crossCheck = new CrossCheckResult
        {
            State = CrossCheckState.Running,
            PresetLabel = preset.Label
        };

        // 「开始测试」要禁（审计 G1，2026-12-02）：StopInternal 在压测收尾时把它置回可用，
        // 而此刻 _running 已是 false，StartButton_Click 的 if (_running) return 守卫不住。
        // 交叉验证期间点开始 = 新压测与 y-cruncher 同时抢内存，
        // StartButton_Click 会 Dispose 掉本方法正持有的 _crossCheckCts、本方法的 finally
        // 还会把新压测的 StopButton/StatusText 覆盖掉。
        StartButton.IsEnabled = false;
        RefreshYcRunButtonState();

        // 重新启用停止按钮：StopInternal 在压测收尾时把它置灰了，但交叉验证可能
        // 跑十几分钟（深度档更久），期间用户没有任何办法中止 y-cruncher，只能关窗口。
        // 关窗口会走 Shutdown 的清理路径，虽然也能收掉进程，但那是「被迫退出」不是
        // 「停止测试」——报告里会缺一次正常的收尾记录。
        StopButton.IsEnabled = true;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        int iterations = 0;
        string logPath = "";
        try
        {
            var result = await runner.RunYcPresetAsync(exe, preset, _log?.SessionDir ?? AppPaths.LogsRoot,
                line => Dispatcher.Invoke(() => AppendLog($"[yc] {line}")),
                status => Dispatcher.Invoke(() => StatusText.Text = UiLanguage.L("Status.CrossCheckRunning", status)),
                ct);

            sw.Stop();
            logPath = result.LogPath ?? "";
            iterations = result.Iterations;
            bool cancelled = ct.IsCancellationRequested;
            var ycOutcome = YcVerdict.Classify(result);
            bool sawFailure = ycOutcome == YcOutcome.Failed;
            _crossCheck = new CrossCheckResult
            {
                State = CrossCheckState.Completed,
                PresetLabel = preset.Label,
                Iterations = iterations,
                // 通过条件只写在 YcVerdict 一处，独立工具页用的是同一个入口，
                // 两边不会再对同一组输入给出不同结论。
                Passed = !cancelled && ycOutcome == YcOutcome.Pass,
                // 纯取消什么都没验完，不能记成「第二工具判定不通过」；
                // 但取消前已经抓到失败措辞时必须按失败处理，Cancelled 不能再把失败盖掉。
                Cancelled = cancelled && !sawFailure,
                Outcome = ycOutcome,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                LogPath = logPath
            };
            AppendLog($"[交叉验证] {(_crossCheck.Cancelled ? "已取消" : "完成")}：{_crossCheck.Describe()}");
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            _crossCheck = new CrossCheckResult
            {
                State = CrossCheckState.Completed,
                PresetLabel = preset.Label,
                Cancelled = true,
                ElapsedSeconds = sw.Elapsed.TotalSeconds
            };
            AppendLog("[交叉验证] 已取消，未完成验证。");
        }
        catch (Exception ex)
        {
            sw.Stop();
            // 跑了但出错 ≠ 没跑。记成已完成但判定不通过，不要退回「未启用」。
            _crossCheck = new CrossCheckResult
            {
                State = CrossCheckState.Completed,
                PresetLabel = preset.Label,
                Iterations = iterations,
                Passed = false,
                ElapsedSeconds = sw.Elapsed.TotalSeconds,
                LogPath = logPath
            };
            AppendLog($"[交叉验证] 异常：{ex.Message}（按不通过计）");
            _softwareFailures.Add(new SoftwareFailureNote($"交叉验证异常：{ex.Message}（按不通过计）", "Diag.CrossException", ex.Message));
        }
        finally
        {
            FinishCrossCheck();
        }
    }

    /// <summary>
    /// 交叉验证进入终态后统一收尾：重写**同一会话**的 report.md。
    /// 早先只在压测停止时写一次报告，交叉验证的结论（通过 / 不通过 / 缺工具 / 取消 /
    /// 异常）永远不会落到磁盘上——自动报告永久停留在「未启用」或「进行中」。
    /// </summary>
    private void FinishCrossCheck()
    {
        _crossCheckQueued = false;
        // 外部维度进入终态：换一份快照副本，内存/监控/执行完整性三个维度原样保留。
        if (_finalOutcome != null) _finalOutcome = _finalOutcome.WithCrossCheck(_crossCheck);
        StartButton.IsEnabled = CheckedPatterns().Length > 0;
        RefreshYcRunButtonState();
        // 交叉验证结束后停止按钮回到禁用态：压测已经停了，没有东西可停。
        StopButton.IsEnabled = false;
        StatusText.Text = UiLanguage.L("Status.Stopped");
        // 只重写本会话：日志目录若已被新一轮替换，就不拿新会话的数据去写旧结论。
        // 机器信息未就绪时 BuildReportData 会弹窗，交叉验证收尾不该因此打断用户。
        if (_log != null && _systemInfo != null) AutoGenerateReport();
    }
}
