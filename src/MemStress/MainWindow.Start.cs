namespace MemStress;

/// <summary>
/// 启动流程的装配分片：从 <c>StartButton_Click</c> 纯提取的五个阶段方法。
/// 只做方法边界切分，调用顺序、字段赋值顺序、事件封送方式与异常 catch 范围保持原样。
/// </summary>
public partial class MainWindow
{
    /// <summary>启动前的四道守卫：运行中、上一轮停止超时、交叉验证占会话、参数合法性。</summary>
    private bool CanStartSession()
    {
        if (_running) return false;
        if (_engine != null && _engine.IsRunning && _engine.StopTimedOut)
        {
            StatusText.Text = "上一轮压测线程尚未完全退出，请稍候再开始";
            AppendLog("[启动拦截] 上一轮 worker 未在停止预算内退出，拒绝叠加新会话");
            return false;
        }
        // 交叉验证在等内存释放（Pending）或正在跑（Running）时，本轮会话还没结束：
        // 允许开始会把新一轮的引擎、日志与交叉验证结果混进同一个会话目录。
        if (_crossCheck.State is CrossCheckState.Running or CrossCheckState.Pending) return false;
        // 参数校验放在最前面：自定义模式一个模式都没勾时弹窗说明并直接返回，
        // 不开日志、不分配内存。详见 ValidateBeforeStart 的说明。
        if (!ValidateBeforeStart()) return false;
        return true;
    }

    /// <summary>
    /// 新建本轮日志、解析并冻结参数、清空上一轮界面与报告残留、套用 Retention 预算保护并写会话头。
    /// </summary>
    private TestOptions ResetSessionForNewRun()
    {
        // 先开日志再解析参数：BuildOptions() 里解析时长/阈值时会写 AppendLog，
        // 而 AppendLog 现在写的是 _log。若仍按原顺序（先 BuildOptions 后 new LogWriter），
        // 那些「输入无效，回退到 X」的提示会落进**上一轮**的 run.log，
        // 本轮日志里看不到导致结果不同的真正原因。
        //
        // 覆盖前必须先 Dispose 上一轮：LogWriter 持有 3 个 FileStream，
        // 直接覆盖会每轮泄漏 3 个句柄；被泄漏的实例仍以 FileShare.Read 占着旧会话的
        // errors.csv/errors.jsonl/run.log，AppPaths.PruneOldSessions 的 Directory.Delete
        // 对这些目录静默失败，logs 目录于是无界增长。全工程只有 Shutdown 释放 _log，
        // 而它只释放最后一个。
        try { _log?.Dispose(); } catch { }
        _log = new LogWriter(AppPaths.LogsRoot, "gui");
        var opt = BuildOptions();
        _errors.Clear();
        _pendingErrors.Clear();  // 上一轮可能还有没来得及上屏的错误，不清会串到这一轮的界面
        _lastErrorCount = 0;     // 同理：上一轮固化的错误数不能串到这一轮的报告里
        _lastReportedErrors = 0;
        _lastDedupedErrors = 0;
        _lastTruncatedErrors = 0;
        _finalErrorSample = new List<MemoryError>();
        _wheaEvents.Clear();
        _finalWheaEvents = new List<WheaMonitor.WheaEvent>();
        _finalWheaQueryable = false;
        _finalWheaMonitoringGap = false;
        _finalOutcome = null;
        _stopRequestedByUser = false;
        while (_pendingWhea.TryDequeue(out _)) { }   // 上一轮没上屏的 WHEA 事件不能串到这一轮
        WheaBanner.Visibility = Visibility.Collapsed;
        ReportBanner.Visibility = Visibility.Collapsed;   // 上一轮的报告提示不能串到这一轮
        ErrorValue.Foreground = new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32));
        // GUI 原先不跑 Retention 最小预算保护：用户选 5~10 分钟跑含 Retention 的组合时，
        // 每块两趟静置必然超出时长而「静置不足 → 覆盖不完整」，白跑一场才发现。
        // 这里与 CLI 自检共用同一个预算纯函数，不足时自动抬升时长并写醒目日志（不改用户勾选的静置时长）。
        if (opt.Patterns.Any(p => p.Equals("Retention", StringComparison.OrdinalIgnoreCase)))
        {
            long targetBytes = opt.FixedMiB > 0
                ? (long)opt.FixedMiB * 1048576L
                : (long)(Native.AvailablePhysicalBytes() * opt.MemoryPercent);
            long chunkBytes = (long)Math.Max(1, opt.ChunkMiB) * 1048576L;
            long estBlocks = Math.Max(1, (targetBytes + chunkBytes - 1) / chunkBytes);
            int budget = TestOptions.ComputeRetentionMinimumBudget(opt.DurationSeconds, opt.RetentionSeconds,
                estBlocks, opt.Threads > 0 ? opt.Threads : Native.PhysicalCoreCount());
            if (budget > opt.DurationSeconds)
            {
                int requestedSec = opt.DurationSeconds;
                opt.DurationSeconds = budget;
                AppendLog($"[预算] 已勾选 Retention（每块 2 趟 × 静置 {opt.RetentionSeconds}s），首轮完整覆盖预计最少需要 {budget}s（约 {budget / 60} 分钟）；"
                          + $"原设定 {requestedSec}s 不足以跑完静置，已自动上调压测时长至 {budget}s。若不想要长静置可取消勾选 Retention。");
            }
        }
        _stopReason = opt.DurationSeconds % 60 == 0
            ? $"{SecondsToMinutesText(opt.DurationSeconds)} 分钟到"
            : $"{opt.DurationSeconds} 秒到";
        _completedNaturally = false;
        _startedStopOnErrors = opt.StopOnErrors;
        // 参数只在这里冻结一次：存一份**深拷贝**，之后所有导出（自动报告、手工导出、
        // 交叉验证终态重写）都读它，不再调用 BuildOptions() 重读输入框。
        // 必须用 Freeze() 而不是 Clone()：Clone 是浅拷贝，CustomPatterns 数组与原对象
        // 共享引用，后续任何改写都会沿引用漏进冻结值。
        _startedOptions = opt.Freeze();
        _startedCrossCheckPreset = opt.CrossCheck ? SelectedCrossCheckPreset() : null;
        _crossCheckQueued = false;
        _softwareFailures.Clear();   // 上一轮的失败不能串到这一轮的报告里

        // 会话头不再同步等 4 次 WMI（本机约 1.25s，用户刚开窗口就点开始时会卡住「分配」）。
        // 已采完就用完整信息；没采完先用 BCL/Win32 快版写头，后台采集完成后自动补写完整版，
        // session.json 的最终内容与以前完全一致（见 MainWindow_Loaded 的后台回调）。
        bool wmiPending = _systemInfo == null;
        var headerSource = _systemInfo ?? SystemInfo.Collect(skipSlow: true);
        var header = headerSource.DeepClone().AsObject();
        header["options"] = opt.Describe();
        header["mode"] = "gui";
        // WMI 未就绪时只写 session.json，不写 JSONL：完整信息到达后由后台回调补写一次 header 行，
        // 避免同一个会话在 errors.jsonl 里出现两条 header（下游按行解析会当成两条头记录）。
        _log.WriteSessionHeader(header, writeJsonl: !wmiPending);
        if (wmiPending)
        {
            _headerPendingLog = _log;
            _headerPendingOptions = header["options"]!.ToString();
        }

        return opt;
    }

    /// <summary>
    /// 重建本轮 WHEA 监视器与压测引擎，并订阅批量上屏/状态回调（全部 BeginInvoke 防与 Join 死锁）。
    /// </summary>
    private void WireSessionEvents(TestOptions opt)
    {
        // 同样必须先 Dispose 上一轮：WheaMonitor 在构造函数里订阅**静态**事件
        // SystemEvents.PowerModeChanged（只在 Dispose 退订），静态事件是 GC root，
        // 旧实例永不回收；而且每次系统从睡眠唤醒，每个泄漏实例的 OnPowerModeChanged
        // 都会各起一次 Poll()，各拉一个 powershell.exe。
        try { _whea?.Dispose(); } catch { }
        _whea = new WheaMonitor();
        _whea.WheaFound += w =>
        {
            // 必须 BeginInvoke，不能 Invoke：StopInternal 在 **UI 线程**上同步调 _engine.Stop()，
            // 而 Stop() 是逐个 t.Join(5s)。若 worker 或 Poll 线程此刻正卡在同步 Dispatcher.Invoke
            // 里等 UI 线程，UI 线程又在 Join 里等它 —— 两边互等，界面冻结到 Join 超时为止
            //（16 线程机器上最坏 16×5 = 80 秒无响应，期间 AppendLog 也停摆）。
            // WHEA 事件是低频事件（15 秒一拍），异步封送不影响它上屏的及时性。
            // 事件必须批量上屏：订阅模式下事件以突发形式到达（WheaMonitor 内部已做去重与
            // 批量出队，但 WheaFound 仍逐条回调）。逐条 BeginInvoke + 写 run.log（AutoFlush）
            // + AppendLog 会让事件风暴灌满 Dispatcher 队列、全局日志锁成为瓶颈。
            // 这里先入队，由定时器一次搬上屏（见 MainWindow.ErrorBatch.cs）。
            _pendingWhea.Enqueue(w);
        };

        // 本轮日志句柄在订阅闭包之前捕获：闭包在 worker 线程上跑，可能晚于本轮收尾，
        // 读可变字段 _log 会把上一轮的错误写进**新一轮**的 errors.csv / errors.jsonl。
        var sessionLogForEvents = _log;
        _engine = new StressEngine(opt);
        // 心跳目录：引擎只认这一个字符串，不自己去拼日志路径。
        // 放在 new LogWriter 之后（上面已建），此时 SessionDir 已确定。
        _engine.HeartbeatDir = _log!.SessionDir;
        // 错误风暴走批量：worker 线程只入队 + 写日志文件，界面由 500ms 定时器一次取走。
        // 早先是每条错误一次 Dispatcher.Invoke 同步封送—— WalkingOnes 单字节坏点在链式
        // 校验下每秒能报上百条，UI 线程被 marshaling 打满，界面冻结、压测吞吐也跟着失真。
        _engine.ErrorFound += err =>
        {
            sessionLogForEvents?.WriteError(err);
            _pendingErrors.Enqueue(err);
        };
        // StatusChanged 同样必须 BeginInvoke：worker 抛异常（StressEngine.cs 的 worker catch）
        // 或某 (块,模式) 错误数越过 MaxReportsPerScope 时会在 worker 线程上触发它，
        // 若用同步 Invoke，就与 StopInternal 的 UI 线程 Join 形成互等（见上面 WheaFound 的说明）。
        // 分配阶段的进度也是它——MemoryArena 每分配一块就 Invoke 一次，同步封送会让
        // 75% 物理内存的分配吞吐被 UI 线程节奏决定。
        _engine.StatusChanged += s => Dispatcher.BeginInvoke(() =>
        {
            StatusText.Text = s;
            // 内存分配进度只在状态栏显示，不落 run.log：它是每 64 MiB 一条的瞬时反馈，
            // 一条 4 GiB 的分配就是 66 行噪声，会把真正有价值的事件（开始/停止/报告）
            // 淹掉。日志里只保留「正在分配 …」的起始行与「分配完成」的结论行。
            if (!s.StartsWith("已分配 ", StringComparison.Ordinal) && !s.StartsWith("正在分配 ", StringComparison.Ordinal))
                AppendLog($"[状态] {s}");
        });
    }

    /// <summary>置运行标志与按钮态、重置交叉验证 CTS 与进度条、写开始日志。</summary>
    private void MarkSessionStartingUi(TestOptions opt)
    {
        StartButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        _running = true;
        RefreshYcRunButtonState();
        _stopRequestedDuringStart = false;
        _startedAt = DateTime.Now;
        // 新一轮开始：清掉上一轮的交叉验证结论，否则报告会混进上一次的结果。
        // StartButton 在交叉验证期间已禁用（CrossCheck.cs），这里不会再撞上正在用的 CTS；
        // 仍保留一道判断，防将来有人把 StartButton 的禁用挪走。
        if (_crossCheck.State is not (CrossCheckState.Running or CrossCheckState.Pending))
        {
            _crossCheckCts.Dispose();
            _crossCheckCts = new CancellationTokenSource();
        }
        _crossCheck = new CrossCheckResult();
        Progress.Value = 0;
        AppendLog($"[开始] {opt.Describe()}");
        AppendLog($"[日志] {_log!.SessionDir}");
    }

    /// <summary>
    /// 后台启动引擎（先开 WHEA 再分配内存）并处理启动取消/正常进入轮询/启动失败回滚。
    /// 只操作传入的本轮捕获对象，不读可能已被下一轮替换的字段。
    /// </summary>
    private async Task StartEngineSessionAsync(TestOptions opt, StressEngine? sessionEngine, WheaMonitor? sessionWhea, LogWriter? sessionLog)
    {
        try
        {
            // WHEA 监控必须在**分配之前**就开始：分配 75% 物理内存本身就是极重的内存/IMC 压力，
            // 那段时间的 WHEA 17/47 事件是本次测试的证据。
            // 早先写在 _engine.Start() 之后，Start() 又把窗口起点设为「现在 −2 秒」，
            // 分配期间的 WHEA 事件因 ev.Time < _since 全部被丢弃，而报告照常写
            // 「测试期间未捕获到 WHEA 事件」——压力最重的那一段零覆盖。
            sessionWhea!.Start();
            // 每轮捕获本轮自己的 engine / log：之后任何异步收尾都只作用于它，
            // 不通过可变字段去碰「此刻窗口上挂着的那个」（可能是下一轮）。
            var engine = sessionEngine;
            var log = sessionLog;
            var startTask = Task.Run(() => engine!.Start());
            _startTask = startTask;
            await startTask;
            // 启动期间用户已点停止：启动任务可能因为取消抛出，也可能刚好跑完并启动了 worker。
            // 两种情况都按「已停止」收尾——不启动计时器，交给下面统一的停止路径。
            if (_stopRequestedDuringStart)
            {
                _stopReason = "手动停止（启动阶段）";
                _stopRequestedByUser = true;
                _completedNaturally = false;
                if (_running) _ = StopInternal();
                return;
            }
            // 启动期间窗口被关闭或已开始下一轮：这轮不再碰界面状态。
            if (!_running || !ReferenceEquals(_engine, engine)) return;
            _timer.Start();
            AllocText.Text = UiLanguage.L("Alloc.Done", engine!.TotalBytes / 1048576, engine.Arena?.Note);
            AppendLog($"[分配] {engine.TotalBytes / 1048576} MiB，{engine.Arena?.Note}");
            // 分配方式必须落进日志：事后翻日志时必须能看出那次用的哪种分配方式与说明，
            // 否则同一台机器两次结果不一致时无从解释。此前只打在界面上，关掉就没了。
            log?.WriteNote("allocation", $"{engine.Arena?.Kind} | {engine.TotalBytes / 1048576} MiB | {engine.Arena?.Note}");
            // 实际跑哪些模式必须落进日志：档位名只是快捷设置，用户可能自己勾过组合。
            // 事后翻日志时若看不出「那次到底跑了哪几种模式」，就没法判断结果对应什么配置——
            // 这与分配方式必须记录是同一个理由（都是「关掉就没了、事后要能解释」）。
            AppendLog($"[模式] {string.Join(", ", opt.Patterns)}");
        }
        catch (Exception ex)
        {
            // 启动失败必须把本轮已经建起来的东西都收掉：WHEA 订阅、引擎线程与内存、
            // 启动任务本身。只复位按钮会留下一个仍在订阅事件日志的监视器与一个
            // 可能已经启动 worker 的引擎——下一轮开始时它们会继续往新会话里写。
            // 只清理本轮对象：变量在 try 之前捕获，不读可变字段。
            var failedEngine = sessionEngine;
            var failedWhea = sessionWhea;
            _running = false;
            RefreshYcRunButtonState();
            _timer.Stop();
            // 只有窗口上挂着的仍是本轮对象才置空；新一轮已经开始就一根手指都不碰。
            if (ReferenceEquals(_engine, failedEngine)) _engine = null;
            if (ReferenceEquals(_whea, failedWhea)) _whea = null;
            _startTask = null;
            try { failedWhea?.Stop(); } catch { }
            // 固化终态：启动阶段取消也要让报告如实写出本轮 WHEA 看到了什么，
            // 否则监视器释放后报告只能退回默认值「未监控」。
            if (failedWhea != null)
            {
                _finalWheaEvents = failedWhea.Events.ToList();
                _finalWheaQueryable = failedWhea.Queryable;
                _finalWheaMonitoringGap = failedWhea.MonitoringGap;
            }
            try { failedWhea?.Dispose(); } catch { }
            try { failedEngine?.Stop(); } catch { }
            // 引擎字段即将置空：先固化快照与计数，供随后的终态快照与报告使用（否则 ErrorCount 会退回旧轮值）。
            if (failedEngine != null)
            {
                try
                {
                    var s = failedEngine.Snapshot();
                    _lastSnapshot = s; _lastElapsed = s.Elapsed; _lastErrorCount = s.Errors;
                    _lastAllocatedBytes = failedEngine.TotalBytes;
                    _lastAllocationKind = failedEngine.Arena?.Kind.ToString() ?? "已释放";
                    _lastAllocationNote = failedEngine.Arena?.Note ?? "";
                    _finalOutcome = SessionOutcome.Capture(failedEngine, _finalWheaQueryable, _finalWheaEvents.Count,
                        crossCheck: _crossCheck, interruptedEarly: true);
                }
                catch { }
            }
            _ = Task.Run(() => { try { failedEngine?.Dispose(); } catch { } });
            StartButton.IsEnabled = true;
            StopButton.IsEnabled = false;
            // 启动阶段被用户取消不是故障：分配器按取消令牌抛出，不弹框、
            // 不记成「启动失败」——那会让一次正常的停止在日志与报告里看起来像故障。
            if (_stopRequestedDuringStart)
            {
                _stopRequestedByUser = true;
                _stopReason = "手动停止（启动阶段）";
                StatusText.Text = UiLanguage.L("Status.Stopped");
                AppendLog("[停止] 启动阶段已取消，未开始压测。");
                // 取消也要留下结论：会话目录已经建了，不能只留一个没有 report.md 的空目录。
                // 机器信息未就绪时 BuildReportData 会弹窗打断用户，所以只在已就绪时生成。
                if (_systemInfo != null) AutoGenerateReport();
            }
            else
            {
                // 启动真失败：原先只弹框和写一行日志，_finalOutcome 留空、会话目录里没有 report.md，
                // StopReason 还残留旧值。现在明确写成非通过的启动失败终态，并尽力把报告落到会话目录。
                _stopReason = $"启动失败：{ex.Message}";
                _completedNaturally = false;
                _stopRequestedByUser = false;
                StatusText.Text = UiLanguage.L("Status.StartFailed", ex.Message);
                AppendLog($"[错误] 启动失败：{ex.Message}");
                _softwareFailures.Add($"启动失败：{ex.Message}");
                try { if (_systemInfo != null) AutoGenerateReport(); } catch (Exception repEx) { try { AppendLog($"[错误] 启动失败后写出报告失败：{repEx.Message}"); } catch { } }
                MessageBox.Show(this, UiLanguage.L("Dialog.StartFailedBody", ex.Message),
                    UiLanguage.L("Dialog.StartFailedTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }
}
