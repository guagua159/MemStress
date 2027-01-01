using System.Text;

namespace MemStress;

/// <summary>
/// 主窗口。按职责拆成 partial 文件，每个文件只放一类东西：
/// <list type="bullet">
/// <item>MainWindow.xaml.cs —— 字段、构造、自研压测的启停与轮询</item>
/// <item>MainWindow.Log.cs —— run.log 写入、报告导出、报告数据装配</item>
/// <item>MainWindow.Report.cs —— 报告页与收尾自动生成</item>
/// <item>MainWindow.ErrorBatch.cs —— 错误从 worker 线程批量上屏</item>
/// <item>MainWindow.CrossCheck.cs —— 压测收尾后的可选 y-cruncher 交叉验证</item>
/// <item>MainWindow.YcTab.cs —— y-cruncher 前端页（档位/进度/判定）</item>
/// <item>MainWindow.ToolLinks.cs —— 打开官网/工具目录/指定路径</item>
/// <item>MainWindow.Options.cs —— 参数收集（BuildOptions）与时长提交（CommitDuration）</item>
/// <item>MainWindow.Preference.cs —— 参数区设置的跨进程持久化（RestoreUi / SaveUi / TimingPreference）</item>
/// <item>MainWindow.Input.cs —— 参数区输入框的回车确认与越界纠正（NumericBox_KeyDown 等）</item>
/// <item>MainWindow.Language.cs —— 语言切换与「上次异常结束」横幅</item>
/// <item>MainWindow.Shutdown.cs —— 关窗确认（测试进行中问是/否）与关窗清理</item>
/// <item>MainWindow.Rows.cs —— ErrorRow 界面数据行</item>
/// </list>
/// 改界面控件行为看对应 partial；改压测内核看 Core/StressEngine.cs，不要在这里加算法。
/// </summary>
public partial class MainWindow : Window
{
    private readonly ObservableCollection<ErrorRow> _errors = new();
    private readonly DispatcherTimer _timer;
    private StressEngine? _engine;
    private WheaMonitor? _whea;
    private LogWriter? _log;
    private JsonObject? _systemInfo;
    /// <summary>后台 WMI 采集完成后要补写的会话头（Start 早于采集完成时先写快版）。</summary>
    private LogWriter? _headerPendingLog;
    private string _headerPendingOptions = "";
    private DateTime _startedAt;
    private TimeSpan _lastElapsed;
    private long _lastAllocatedBytes;
    /// <summary>停止后引擎会被释放，Arena 随之清空；分配方式与说明必须提前固化，
    /// 否则报告里只能写出「已释放」。</summary>
    private string _lastAllocationKind = "";
    private string _lastAllocationNote = "";
    private Metrics? _lastSnapshot;
    /// <summary>停止时固化的引擎错误总数。报告用它而不是界面窗口的条数——
    /// _errors 被裁剪到 5000 条，长跑后用它写报告会低报。</summary>
    private long _lastErrorCount;
    /// <summary>停止时固化的三口径：逐条记录数、同轮同地址去重数、超 200 条上限数。
    /// 引擎释放后报告仍要如实写出差额，不能只剩一个总数。</summary>
    private long _lastReportedErrors;
    private long _lastDedupedErrors;
    private long _lastTruncatedErrors;
    /// <summary>停止后冻结的错误样本（界面窗口里的那一批）。之后不再变化，
    /// 报告与分布统计都用这一份，不受继续到达的事件影响。</summary>
    private List<MemoryError> _finalErrorSample = new();
    private readonly List<WheaMonitor.WheaEvent> _wheaEvents = new();
    /// <summary>停止那一刻从监视器终态取到的全部 WHEA 事件。报告用它而不是界面队列：
    /// 界面队列每批只搬 200 条，事件风暴时报告会把末批写成「无事件」。</summary>
    private List<WheaMonitor.WheaEvent> _finalWheaEvents = new();
    /// <summary>停止那一刻的「事件日志是否可读」。监视器释放后报告仍要如实写出本轮结论。</summary>
private bool _finalWheaQueryable;
private bool _finalWheaMonitoringGap;
    /// <summary>
    /// 本轮终态快照（内存/监控/外部/执行完整性四维度）。收尾时由
    /// <see cref="SessionOutcome.Capture"/> 一次性取齐，之后所有导出都读它，
    /// 不再各自重算——命令行自检走的是同一个类型，两条路径不会得出两个结论。
    /// </summary>
    private SessionOutcome? _finalOutcome;
    private bool _running;
    /// <summary>本次是否跑满预定轮次/时长。只有它为 true 时报告才敢给「通过」结论。</summary>
    private bool _completedNaturally;
    private string _stopReason = "手动停止";
    /// <summary>
    /// 用户是否主动要求停止本次自研压测（含启动阶段点停止）。只由停止按钮置位、新测试开始时清零，
    /// 不能用 <c>_stopReason</c> 字符串前缀判断：既会漏掉「手动停止（启动阶段）」与 Report 页的精确相等不一致，
    /// 也会把「手动停止交叉验证」误判成手动停止压测。
    /// </summary>
    private bool _stopRequestedByUser;
    /// <summary>本轮启动时生效的错误阈值。收尾文案要用它而不是重新 BuildOptions()——
    /// 用户可能在跑测试期间改了输入框，那样写出的「达到上限 N」会与引擎实际用的 N 不一致。</summary>
    private int _startedStopOnErrors;
    /// <summary>本轮启动时生效的完整选项。收尾（Timer_Tick）必须用它而不是重新 BuildOptions()：
    /// 交叉验证、时长、模式组合都可能在跑测试期间被用户改动，重读会让「跑不跑第二工具」
    /// 与启动时的意图不一致——用户没决定过要跑 4 小时 y-cruncher。</summary>
    private TestOptions? _startedOptions;
    /// <summary>本轮启动任务（后台分配 + 启动 worker）。停止与关闭必须等它退出，
    /// 否则「已取消的分配」会在界面认为停止之后继续启动 worker。</summary>
    private Task? _startTask;
    /// <summary>本轮启动期间用户已点过停止。启动任务收尾时据此不再启动计时器与后续界面更新。</summary>
    private bool _stopRequestedDuringStart;
    /// <summary>本轮收尾时选定的交叉验证档位。交叉验证启动时不再重读界面，
    /// 否则用户在等待内存释放期间改了档位，跑出来的就不是收尾时看到的那一档。</summary>
    private YcPreset? _startedCrossCheckPreset;
    /// <summary>本轮收尾后是否排入了交叉验证。停止时据此把报告标成非终态，
    /// 而不是让早期的 report.md 永久留着「未启用」。</summary>
    private bool _crossCheckQueued;

    /// <summary>
    /// 软件侧失败记录（启动失败、交叉验证异常等）。只用于报告里的「异常诊断」段，
    /// 与内存错误严格分开：内存报错是被测对象的问题，不该被当成工具故障。
    /// </summary>
    private readonly List<string> _softwareFailures = new();

    /// <summary>用户是否亲手改过块大小。改过之后不再自动覆盖他的选择。</summary>
    private bool _chunkTouched;

    /// <summary>界面是否已初始化完成。XAML 里的 Text="256" 会在 InitializeComponent
    /// 期间触发 ChunkBox_TextChanged，那时收到的不是用户输入——用它把这些早期事件挡掉。</summary>
    private bool _uiReady;

    /// <summary>正在由程序写入 ChunkBox。用于把「程序赋值」与「用户输入」区分开——
    /// 两者都会触发 TextChanged，不区分就会把自己算的值当成用户输入。</summary>
    private bool _suppressChunkTouch;

    public MainWindow()
    {
        InitializeComponent();
        // InitializeComponent 期间 XAML 的 Text="256" 会触发 TextChanged，但那时 _uiReady
        // 还是 false，事件已被挡掉，_chunkTouched 不会被误置。这里显式清零是双保险：
        // 万一将来有人把 _uiReady 的赋值挪到构造里，这条仍能保证自动推荐生效。
        _chunkTouched = false;
        ErrorGrid.ItemsSource = _errors;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _timer.Tick += Timer_Tick;
        Loaded += MainWindow_Loaded;
        // 关窗清理走 OnClosing 重写（MainWindow.Shutdown.cs），不用 Closing += lambda：
        // lambda 丢弃了 CancelEventArgs，没有 e.Cancel 的路径，就无法在测试进行中弹确认。
        // y-cruncher 不在位时把交叉验证开关置灰并说明原因，别让用户点下去才报错
        InitCrossCheckUi();
        InitYcTab();
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // 从这里开始，输入框的变化才算用户操作。之前 InitializeComponent 期间的
        // Text="256" 不算——不隔开它会被当成手填值持久化（实测踩过）。
        _uiReady = true;
        // 恢复上次的轮数/时长选择与数值（含「按轮数还是按时长」这个模式）。
        // 必须在 _uiReady = true 之后：写输入框会触发 TextChanged，
        // 而 TextChanged 依赖 _uiReady 判断「这是不是用户操作」。
        RestoreTiming();
        // 建模式勾选区（8 个勾选框），并按当前档位预置。
        // 必须在 RestoreUi 之前——RestoreUi 会用偏好里的勾选组合覆盖它。
        InitPatternList();
        // 恢复档位、内存占比、线程数、错误上限与四个开关。
        RestoreUi();
        // 块大小立即填好：它只依赖偏好文件 + Native 快探针（可用内存/核数/L3/注册表 CPU 型号），
        // 与下面那 4 次慢 WMI 查询无关。此前放在 SystemInfo.Collect 的回调里，
        // 导致块大小框要等约 2 秒机器信息采集完才显示数字——像「卡顿一下才加载」。
        // 放在 RestoreUi 之后是因为要用恢复好的界面状态；内存目标现按物理总量 75% 自动算。
        ApplyChunkRecommendation();
        // 语言下拉框指向当前语言。语言包在 App.OnStartup 里已装好，
        // 这里只是把控件状态与之一致——不能反过来（由控件触发切换）。
        SyncLanguageBox();
        UpdatePatternText();
        UpdateLogDir();
        LoadTools();
        CheckUnfinishedSession();
        Task.Run(() =>
        {
            var info = SystemInfo.Collect();
            Dispatcher.Invoke(() =>
            {
                _systemInfo = info;
                // 若 Start 早于本次采集完成、当时用快版（skipSlow）写了会话头，
                // 现在把完整机器信息补写进去——session.json 最终内容与同步采集完全相同。
                if (_headerPendingLog != null)
                {
                    var fullHeader = info.DeepClone().AsObject();
                    fullHeader["options"] = _headerPendingOptions;
                    fullHeader["mode"] = "gui";
                    _headerPendingLog.WriteSessionHeader(fullHeader);
                    _headerPendingLog = null;
                }
                MachineText.Text =
                    UiLanguage.L("Label.MachineDetail", info["cpu"], info["physicalCores"], info["cpuThreads"]) + "\n" +
                    UiLanguage.L("Label.MainboardDetail", info["mainboard"], info["bios"]) + "\n" +
                    UiLanguage.L("Label.MemoryDetail", info["totalPhysicalMiB"], info["availablePhysicalMiB"]) + "\n" +
                    UiLanguage.L("Label.PageDetail", info["numaNodes"]);
                AppendLog($"[信息] {info["cpu"]} / {info["mainboard"]} / 可用 {info["availablePhysicalMiB"]} MiB");
                // 块大小已在上面同步填好，这里不再重复调用（此前它要等这一刻才显示）。
            });
        });
    }

    /// <summary>
    /// 按硬件填推荐块大小，并把结果跨进程保留。
    ///
    /// 三种情形（见 <see cref="ChunkPreference"/>）：
    /// - 用户上次手填过 → 直接用他填的数字，硬件变了也不动；
    /// - 硬件指纹与上次相同 → 沿用上次算出的值，**不重算**（推荐值只依赖硬件，
    ///   硬件不变结果必然相同，重算是无用功）；
    /// - 其余情况（首次启动 / 换过硬件）→ 重算并存盘。
    ///
    /// 启动时在 <c>RestoreUi</c> 之后同步调用（见 MainWindow_Loaded）：它只依赖偏好文件
    /// 与 Native 快探针，不必等 4 次慢 WMI 查询，所以块大小框能立即显示。
    /// 「运行信息」区（CPU/主板/内存条）仍由后台采集完后单独填，两者不再捆绑。
    /// </summary>
    private void ApplyChunkRecommendation()
    {
        try
        {
            // 按界面当前的内存占用比例估算目标，而不是用全部可用内存——
            // 用户把滑块拉到 20% 时，推荐值应当基于那 20%，否则块数会对不上。
            long target = AutoMemoryTargetBytes();
            int cores = Native.PhysicalCoreCount();
            string fp = ChunkPreference.CurrentFingerprint();

            var pref = ChunkPreference.Load();

            // 完整理由挂在 ToolTip 上：短版只留「推荐值 / 并行是否充足」，
            // 块数与硬件依据（内存、核数、L3）按需悬停查看。窄栏里放不下完整版。
            try { ChunkHint.ToolTip = ChunkSizing.ExplainFull(target, cores); }
            catch { /* 探针异常时不影响主提示 */ }

            if (pref.IsManual && pref.ChunkMiB > 0)
            {
                // 手填值优先于任何计算。提示仍显示硬件推荐，用户能看到「自动会给多少」。
                ChunkHint.Text = ChunkSizing.Explain(target, cores);
                ShowChunkSource("Chunk.SourceManual");
                SetChunkBoxText(pref.ChunkMiB);
                return;
            }

            bool hardwareChanged = pref.Fingerprint.Length == 0 || pref.Fingerprint != fp;
            int chunk;
            if (!hardwareChanged && pref.ChunkMiB > 0)
            {
                // 指纹一致：沿用上次的值，不重算。
                chunk = pref.ChunkMiB;
                ChunkHint.Text = ChunkSizing.Explain(target, cores);
                ShowChunkSource("Chunk.SourceReused");
            }
            else
            {
                chunk = ChunkSizing.RecommendChunkMiB(target, cores);
                ChunkHint.Text = ChunkSizing.Explain(target, cores);
                ShowChunkSource("Chunk.SourceAuto");
                pref.ChunkMiB = chunk;
                pref.Fingerprint = fp;
                pref.Save();
            }

            SetChunkBoxText(chunk);
        }
        catch (Exception ex)
        {
            // 推荐失败保持 XAML 里的 256，不弹窗、不阻断启动。
            ChunkHint.Text = UiLanguage.L("Chunk.RecommendFailed", ex.Message);
            ShowChunkSource("Chunk.SourceAuto");
        }
    }

    /// <summary>
    /// 标注当前块大小的来源，并在手填时显示「恢复自动」按钮。
    ///
    /// 为什么要单独标注：此前的提示行尾巴上只有一个「· 手填」，用户扫一眼会以为
    /// 输入框里那个数字是程序算出来的。块大小直接决定块数与检测精度，
    /// 「这个数是哪来的」必须是可读的事实，而不是靠一个灰字后缀暗示。
    ///
    /// 「恢复自动」做成按钮而不是只写「填 0 可恢复」：后者是隐藏规则，
    /// 用户得先知道它存在才用得上。填 0 的路径保留（命令行与老习惯仍可用）。
    /// </summary>
    private void ShowChunkSource(string sourceKey)
    {
        bool manual = sourceKey == "Chunk.SourceManual";
        ResetChunkButton.Visibility = manual ? Visibility.Visible : Visibility.Collapsed;

        // 标签与来源同一行：`块大小(MiB) · 手动填写` / `块大小(MiB) · 自动计算`。
        // 「沿用上次」不在这里显示——下方提示行已有「· 沿用上次」，标签行重复一遍既冗长又挤。
        // 来源用醒目色区分手填/自动，前缀保持常规灰——颜色只是加速识别，不靠它单独传达状态。
        string sourceText = sourceKey == "Chunk.SourceReused"
            ? UiLanguage.L("Chunk.SourceAuto")
            : UiLanguage.L(sourceKey);
        var label = new System.Windows.Documents.Run(UiLanguage.L("Label.ChunkShort"));
        label.Foreground = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromRgb(0x6B, 0x76, 0x84));
        var source = new System.Windows.Documents.Run(" · " + sourceText);
        source.Foreground = new System.Windows.Media.SolidColorBrush(manual
            ? System.Windows.Media.Color.FromRgb(0xB2, 0x6A, 0x00)
            : System.Windows.Media.Color.FromRgb(0x6B, 0x76, 0x84));
        ChunkSourceText.Inlines.Clear();
        ChunkSourceText.Inlines.Add(label);
        ChunkSourceText.Inlines.Add(source);
    }

    /// <summary>「恢复自动」：清掉手填偏好并立即重算块大小；线程数一并回到默认。</summary>
    private void ResetChunkButton_Click(object sender, RoutedEventArgs e)
    {
        var pref = ChunkPreference.Load();
        pref.IsManual = false;
        pref.ChunkMiB = 0;
        pref.Fingerprint = "";      // 强制重算（不能沿用旧指纹的缓存值）
        pref.Save();

        // 线程数一并恢复默认：0 = 按物理核数，与 XAML 初值、UiPreference.Threads 默认值一致。
        // 写 TextBox 会触发既有的 UiTextChanged → SaveUi() 链路把 threads=0 持久化，
        // 不必在这里另写偏好文件；也不新增语言键（按钮标签仍是「恢复自动」，语义自洽）。
        ThreadsBox.Text = "0";

        // 用户在本次会话里可能改过输入框，_chunkTouched 会是 true，
        // 不重置的话 SetChunkBoxText 会拒绝写入，按钮看起来点了没反应。
        _chunkTouched = false;
        ApplyChunkRecommendation();
    }

    /// <summary>程序写入输入框，不触发「用户改过」标志。</summary>
    private void SetChunkBoxText(int chunk)
    {
        if (_chunkTouched) return;   // 用户在本进程内改过：不覆盖
        _suppressChunkTouch = true;
        try { ChunkBox.Text = chunk.ToString(); }
        finally { _suppressChunkTouch = false; }
    }

    private void ChunkBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        // 程序自己赋值也会触发本事件。不跳过的话，推荐值会被当成「用户输入」，
        // 第一次采集完成后 _chunkTouched 就永久为真，之后换硬件也不再更新。
        if (_suppressChunkTouch) return;

        // 界面还没初始化完（XAML 的 Text="256" 在 InitializeComponent 期间触发本事件）
        // 时收到的不是用户输入。把它当成手填会把 256 写进偏好文件，
        // 导致「首次启动就被判为手填值」，自动推荐永远不生效（实测踩过）。
        if (!_uiReady) return;

        _chunkTouched = true;

        // 填 0 = 放弃自定义，回到自动模式并立即重算。这条路径保留
        // （命令行 / 老习惯仍可用），但界面上也有「恢复自动」按钮，不必知道这个规则。
        if (int.TryParse(ChunkBox.Text.Trim(), out int v) && ChunkPreference.RequestsAuto(v))
        {
            var pref = ChunkPreference.Load();
            pref.IsManual = false;
            pref.ChunkMiB = 0;
            pref.Fingerprint = "";      // 强制下次重算
            pref.Save();
            _chunkTouched = false;      // 允许自动值写回来
            ApplyChunkRecommendation();
            return;
        }

        // 正常的手填数字：记下并持久化，重启后仍用它。
        if (int.TryParse(ChunkBox.Text.Trim(), out int manual) && manual > 0)
        {
            var pref = ChunkPreference.Load();
            pref.IsManual = true;
            pref.ChunkMiB = manual;
            pref.Fingerprint = ChunkPreference.CurrentFingerprint();
            pref.Save();
            // 立刻把来源标注切成「手动填写」：用户刚打完字就该看到状态变了，
            // 而不是等下次 ApplyChunkRecommendation（那要等到重启或换硬件）。
            ShowChunkSource("Chunk.SourceManual");

            // 提示行同步换成「自动会给多少」——否则它还停留在手填之前的那句，
            // 与「手动填写」的状态自相矛盾。
            try
            {
                long target = AutoMemoryTargetBytes();
                int cores = Native.PhysicalCoreCount();
                ChunkHint.Text = ChunkSizing.Explain(target, cores);
                ChunkHint.ToolTip = ChunkSizing.ExplainFull(target, cores);
            }
            catch { /* 探针异常时保留原提示 */ }
        }
    }

    /// <summary>
    /// 建立外部工具的投放点与说明文件。用户不知道该放哪是这类工具最常见的失败点，
    /// 所以启动时就把 tools\<id>\ 和说明建出来。
    /// </summary>
    private static void LoadTools() => ExternalTool.SeedDropInFolders();


    private async void StartButton_Click(object sender, RoutedEventArgs e)
    {
        if (_running) return;
        if (_engine != null && _engine.IsRunning && _engine.StopTimedOut)
        {
            StatusText.Text = "上一轮压测线程尚未完全退出，请稍候再开始";
            AppendLog("[启动拦截] 上一轮 worker 未在停止预算内退出，拒绝叠加新会话");
            return;
        }
        // 交叉验证在等内存释放（Pending）或正在跑（Running）时，本轮会话还没结束：
        // 允许开始会把新一轮的引擎、日志与交叉验证结果混进同一个会话目录。
        if (_crossCheck.State is CrossCheckState.Running or CrossCheckState.Pending) return;
        // 参数校验放在最前面：自定义模式一个模式都没勾时弹窗说明并直接返回，
        // 不开日志、不分配内存。详见 ValidateBeforeStart 的说明。
        if (!ValidateBeforeStart()) return;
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
        _engine.HeartbeatDir = _log.SessionDir;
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
        AppendLog($"[日志] {_log.SessionDir}");

        // 本轮对象在 try **之前**绑定：catch 里只能碰它们。
        // 早先 catch 直接读 _engine / _whea 字段——若等待期间已点过停止或已开始下一轮，
        // 那两个字段可能已经指向别的会话，清理会误伤。
        var sessionEngine = _engine;
        var sessionWhea = _whea;
        var sessionLog = _log;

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
            var startTask = Task.Run(() => engine.Start());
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
            AllocText.Text = UiLanguage.L("Alloc.Done", engine.TotalBytes / 1048576, engine.Arena?.Note);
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
            // 启动阶段被用户取消不是故障：分配器按取消令牌抛出，不弹错误框、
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

    private void StopButton_Click(object sender, RoutedEventArgs e)
    {
        // 顶部这个「停止」只停自研压测。外部工具各有自己的二合一按钮，
        // 不再从这里连带停止，避免用户分不清到底停了什么。
        //
        // 例外：交叉验证阶段（_running 已为 false，压测已收尾）这个按钮被
        // MainWindow.CrossCheck.cs 重新启用，此时它是中止 y-cruncher 的唯一入口——
        // 取消 _crossCheckCts，让 RunYcPresetAsync 走用户停止分支并清理进程树。
        if (!_running)
        {
            // 只中止交叉验证，不能改写 _stopReason（它是自研压测报告的停止原因字段）；
            // 交叉验证自身的取消已由 _crossCheck.Cancelled / Verdict.CrossCheckCancelled 如实表达。
            AppendLog("[停止] 中止交叉验证…");
            try { _crossCheckCts.Cancel(); } catch { }
            return;
        }
        _stopReason = "手动停止";
        _stopRequestedByUser = true;
        // 启动阶段（分配中）引擎还没置 _running：Stop() 那时只能取消令牌。
        // 这里只发取消并记账，等启动任务退出后由它自己走统一的停止路径，
        // 避免在 UI 线程上等一次可能很长的分配。
        if (_startTask is { IsCompleted: false })
        {
            _stopRequestedDuringStart = true;
            try { _engine?.RequestStop(); } catch { }
            StatusText.Text = UiLanguage.L("Status.Stopped");
            return;
        }
        // 生成报告前先排空积压：错误只在 500ms 定时器里上屏，手动停止直接进 StopInternal，
        // 不排空的话 _pendingErrors 里还没上屏的错误不会进报告——错误风暴中点停止，
        // 报告可能写「错误数 0」而 CSV 里几百行。
        DrainPendingErrors();
        StopInternal();
    }

    private Task StopInternal()
    {
        if (!_running) return Task.CompletedTask;
        _running = false;
        RefreshYcRunButtonState();
        _timer.Stop();
        // 每轮捕获本轮自己的对象：下面的后台释放只能作用于它们。
        // 早先释放任务直接读 _engine / _whea 字段，若用户已重新开始下一轮，
        // 旧会话的释放会把**新一轮**的引擎与监视器清掉。
        var engine = _engine;
        var whea = _whea;
        // 交叉验证已排入本轮：先把外部维度置成「待执行」，再取终态快照——
        // 否则快照里的外部维度会停在旧值，与随后写下的非终态报告不一致。
        if (_crossCheckQueued)
            _crossCheck = new CrossCheckResult
            {
                State = CrossCheckState.Pending,
                PresetLabel = _startedCrossCheckPreset?.Label ?? ""
            };
        // 顺序：先停引擎，再停监视器。
        // engine.Stop() 要等 worker 退出（StopJoinBudget = 5 秒），这段时间内存仍在被压，
        // 正是最可能出 WHEA 事件的窗口；先拆订阅会让这段变成盲区，而报告照旧写
        // 「测试期间未捕获到 WHEA 事件」——把「没看」写成「没有」。
        try { engine?.Stop(); } catch { }

        // Stop() 现在自己停生产、等在途回调并全量排空（见 WheaMonitor.Stop），
        // 这里不再额外 Flush——那只会重复排空，且仍受 200 条上限。
        whea?.Stop();
        // WheaMonitor.Stop() 已全量排空它内部的 _pending 并触发 WheaFound（入 _pendingWhea），
        // 这里必须把 UI 队列剩余项循环搬空，否则超过一批 200 条的尾部事件不会写进 run.log。
        while (!_pendingWhea.IsEmpty) DrainPendingWhea();
        // 固化监视器终态：事件与「是否可读」都取 Stop 之后的值（Stop 已全量排空并冻结）。
        // 之后监视器会被释放，报告仍必须如实写出本轮结论，不能退回界面队列或默认值。
        if (whea != null)
        {
            _finalWheaEvents = whea.Events.ToList();
            _finalWheaQueryable = whea.Queryable;
            _finalWheaMonitoringGap = whea.MonitoringGap;
        }
        // 终态只在这里取一次。手动停止时引擎可能还没跑满，
        // 所以「是否完成」由快照的四个维度算，而不是由 _completedNaturally 单独决定。
        if (engine != null)
        {
            _finalOutcome = SessionOutcome.Capture(engine,
                _finalWheaQueryable, _finalWheaEvents.Count,
                crossCheck: _crossCheck,
                // 用户手动停止 = 执行不完整，必须显式置位：Completed 只由
                // ExecutionComplete 与覆盖进度算，而「首轮已覆盖」在停止时恒成立，
                // 不置这一维就会得出「通过」而页脚写着「手动停止」。
                // 判 _stopReason 而不是看 _completedNaturally：后者只是界面旧状态，
                // 自然收尾那条路径把原因写成「时长到」，手动停止写「手动停止」，
                // 启动阶段取消写「手动停止（启动阶段）」。
                interruptedEarly: _stopRequestedByUser);
        }
        _lastElapsed = engine?.Snapshot().Elapsed ?? DateTime.Now - _startedAt;
        _lastAllocatedBytes = engine?.TotalBytes ?? 0;
        _lastAllocationKind = engine?.Arena?.Kind.ToString() ?? "";
        _lastAllocationNote = engine?.Arena?.Note ?? "";
        // 引擎随后会在后台线程被释放，Snapshot() 就取不到了。这里先把最终统计固化下来，
        // 否则停止后再「导出报告」会写出 0 读写量（界面上明明跑了几百 GiB）。
        _lastSnapshot = engine?.Snapshot();
        // 报告的「错误数」必须用引擎真值固化下来：_errors 是被裁剪到 5000 条的界面滚动窗口，
        // 直接拿它写报告会在长跑后低报错误数，与 CSV/JSONL 的真实行数不一致。
        _lastErrorCount = _finalOutcome?.ErrorCount ?? engine?.Errors ?? 0;
        _lastReportedErrors = _finalOutcome?.ReportedErrorCount ?? engine?.ReportedErrors ?? 0;
        _lastDedupedErrors = _finalOutcome?.DedupedErrorCount ?? engine?.DedupedErrors ?? 0;
        _lastTruncatedErrors = _finalOutcome?.TruncatedErrorCount ?? engine?.TruncatedErrors ?? 0;
        // 冻结样本：engine.Stop() 之后 worker 已退出（Join 超时的情况由 Dispose 的
        // AllWorkersExited 兜住），此刻把积压搬完再快照，报告拿到的就是终态样本。
        DrainPendingErrors();
        _finalErrorSample = _errors.Select(r => r.Error).ToList();
        // 空模式组合时不能重新启用「开始」：见 UpdatePatternText——空选择会让引擎
        // 回退到全部 8 种模式，与界面显示的「未选择任何模式」相反。
        StartButton.IsEnabled = CheckedPatterns().Length > 0;
        StopButton.IsEnabled = false;
        StatusText.Text = UiLanguage.L("Status.Stopped");
        // 复用上面刚取到的 _lastSnapshot：再调一次 Snapshot() 拿到的是同一时刻的同一组数，
        // 而引擎马上要在后台线程被释放，多取一次既浪费也可能取到 null。
        // 错误数用引擎真值，不用 _errors.Count：界面列表被裁剪到 5000 条，
        // 错误风暴时这一行会写成比实际少得多的数字，与报告和 CSV 对不上。
        AppendLog($"[停止] {_stopReason}，累计 {Metrics.FormatBytes(_lastSnapshot?.BytesDone ?? 0)}，错误 {_lastErrorCount}");
        if (_lastSnapshot is { } snap) UpdateProgress(snap);
        // 自动生成报告（方案 B/C）：用户不必再点「查看报告」。
        // 位置必须在释放内存之前——BuildReportData 读 _engine.Arena 拿分配方式与说明，
        // 释放后 Arena 为 null，只能退回「已释放」这类固化文案。
        // 这一步只在收尾路径跑，不进热路径。
        AutoGenerateReport();
        // 释放内存，任务管理器里应能看到回落
        // 返回释放任务：交叉验证要等它完成才能启动。
        // 两者都抢内存：压测内存没放干净就去申请，y-cruncher 可能直接分配失败，
        // 报告里出现「分配失败」而不是「内存有问题」——误导性很强。
        return Task.Run(() =>
        {
            try { engine?.Dispose(); } catch { }
            // WheaMonitor 必须在这里 Dispose：它在构造函数里订阅**静态**事件
            // SystemEvents.PowerModeChanged（只在 Dispose 退订），静态事件是 GC root。
            // 早先这里只 Dispose engine、把 _whea 置 null——下一轮 StartButton_Click 的
            // _whea?.Dispose() 面对 null 什么也不做，于是每轮 GUI 会话泄漏一个监视器实例，
            // 其静态订阅永不解退。用捕获的局部变量 whea（不是字段），新一轮已开始也不误伤。
            try { whea?.Dispose(); } catch { }
            // 只在「窗口上挂着的仍是本轮引擎」时才置空；新一轮已经开始就一根手指都不碰。
            Dispatcher.Invoke(() =>
            {
                if (ReferenceEquals(_engine, engine)) _engine = null;
                if (ReferenceEquals(_whea, whea)) _whea = null;
                AllocText.Text = UiLanguage.L("Alloc.Released");
            });
        });
    }

    private void Timer_Tick(object? sender, EventArgs e)
    {
        if (_engine == null) return;
        DrainPendingErrors();
        DrainPendingWhea();
        var m = _engine.Snapshot();
        _lastElapsed = m.Elapsed;
        ElapsedValue.Text = m.Elapsed.ToString(@"hh\:mm\:ss");
        ThroughputValue.Text = $"{m.GigaBytesPerSecond:F2} GiB/s";
        BytesValue.Text = Metrics.FormatBytes(m.BytesDone);
        UpdateProgress(m);

        if (!_engine.IsRunning && _running)
        {
            // 收尾时刻不再重新 BuildOptions()：用户在跑测试期间可能改了输入框，
            // 阈值已为此固化（_startedStopOnErrors），交叉验证与时长也必须同样处理。
            // 重读会让「启动时明确要了交叉验证、跑的过程中取消勾选」变成不跑，
            // 或「启动时没勾、跑的过程中才勾上」变成自动开始最长 4 小时的 y-cruncher。
            // 另外 BuildOptions() 会顺带执行 MinutesToSeconds / StopOnErrorsFromUi 里的
            // AppendLog，收尾那一拍还会往 run.log 追加一条与本次收尾无关的「已按 N 分钟计」。
            var opt = _startedOptions;
            // 阈值停止先判：引擎被取消后 IsRunning 同样是 false，若直接落到下面那行，
            // 「错误数达到上限」会被记成「全部轮次完成 / 时长到」，报告里就是把中止说成跑完。
            if (_engine.StoppedByErrorLimit)
            {
                _stopReason = $"错误数达到上限 {_startedStopOnErrors}，自动停止";
                _completedNaturally = false;
                // 不在这里 AppendLog：紧接着的 StopInternal 会统一写一行
                // 「[停止] 原因，累计 N GiB，错误 M」——那里已含原因，再写一次会重复。
            }
            else if (_engine.StoppedByWorkerFault)
            {
                // worker 抛异常中止同样不是「跑完」。它与阈值停止是两条独立的路：
                // 只判阈值会把异常中止写成「时长到 / 通过」。
                _stopReason = "worker 异常中止（未跑完）";
                _completedNaturally = false;
            }
            else if (_engine.RetentionCoverageIncomplete)
            {
                // 静置不足的块没有校验也没有覆盖：这不是「跑完」，报告不能给通过。
                _stopReason = $"Retention 有 {_engine.RetentionIncompleteBlocks} 个块静置不足，未计入覆盖";
                _completedNaturally = false;
            }
            else if (_engine.CoverageIncomplete)
            {
                // 有 worker 没跑完首轮全部 (模式, 块)：覆盖不完整，同样不是「跑完」。
                _stopReason = $"有 {_engine.WorkersWithoutFullPass} 个 worker 未跑完首轮全部（模式, 块）";
                _completedNaturally = false;
            }
            else
            {
                _stopReason = "时长到";
                _completedNaturally = true;
            }
            // 必须在 StopInternal **之前**定下来：它生成报告时要用这个标志决定
            // 写不写「结论待定」的非终态报告。触发条件与改动前保持一致
            // （启动时勾了交叉验证就排入），不在本轮改变「何时跑第二工具」。
            _crossCheckQueued = opt?.CrossCheck == true;
            RefreshYcRunButtonState();
            var released = StopInternal();

            // 自研压测自然跑完后，若用户勾了交叉验证，接着跑第二工具。
            // 只在「自然收尾」时触发：用户手动停止说明他不想要更多测试了。
            // _startedOptions 为 null 只可能是构造函数路径走到这里（StartButton_Click 之前），
            // 那时 _running 必为 false，这个分支进不来；仍用 ?. 保守处理。
            if (_crossCheckQueued)
                _ = RunCrossCheckAfterReleaseAsync(opt!, released, _crossCheckCts.Token);
        }
    }

    /// <summary>
    /// 刷新进度条与说明行。<paramref name="m"/> 由调用方传入而不是在这里重新 Snapshot()——
    /// Snapshot 要读多个 Interlocked 计数并算一次百分比，500ms 定时器里取两次是白算。
    /// </summary>
    private void UpdateProgress(Metrics m)
    {
        Progress.Value = m.Percent;
        ProgressText.Text = BuildProgressLine(m, _running,
            (key, args) => UiLanguage.L(key, args), Patterns.ShortName);
    }

    /// <summary>
    /// 进度条下方小字：当前轮进度 + 当前实际在跑的模式（多个 worker 错峰时用「 / 」并列去重）。
    /// 不再重复顶部「已运行」时长；Retention 静置段追加本批静置的结束倒计时，
    /// 让用户看得出软件正在按秒推进而不是卡死。停止后如实写「已停止」，不冒充仍在跑。
    /// </summary>
    internal static string BuildProgressLine(Metrics m, bool uiRunning,
        Func<string, object?[], string> loc, Func<PatternKind, string> patternName)
    {
        if (!uiRunning)
            return loc("Progress.Stopped", new object?[] { m.Percent, m.BytesTotal / Metrics.BytesPerGiB });

        string status = m.RunningPatterns.Length == 0
            ? loc("Progress.ModePending", Array.Empty<object?>())
            : string.Join(" / ", m.RunningPatterns.Select(patternName));

        string line = loc("Progress.Current", new object?[] { m.Percent, m.BytesTotal / Metrics.BytesPerGiB, status });
        if (uiRunning && m.RetentionSettling && m.RetentionSettleRemainingSeconds > 0)
        {
            int sec = m.RetentionSettleRemainingSeconds;
            string countdown = TimeSpan.FromSeconds(sec).ToString(sec >= 3600 ? @"hh\:mm\:ss" : @"mm\:ss");
            line += " · " + loc("Progress.SettleCountdown", new object[] { countdown });
        }
        return line;
    }

    /// <summary>
    /// 刷新「当前会跑哪些模式」的说明文字。
    ///
    /// 现在模式是逐个勾选的（档位只是快捷设置），所以这里按**勾选状态**生成，
    /// 而不是按档位——否则用户手动改过勾选后，这段文字会与实际跑的模式不符。
    /// </summary>
    private void UpdatePatternText()
    {
        // SelectionChanged 在 InitializeComponent 期间就会触发，此时控件还没建好
        if (PatternText == null || ProfileBox == null) return;

        var selected = CheckedPatterns();
        if (selected.Length == 0)
        {
            // 界面不能只写「未选择任何模式」：TestOptions 对空 CustomPatterns 直接抛 ArgumentException，
            // 若不在这里禁用开始按钮，用户只能在点开始后吃一个弹窗——界面提示必须与引擎行为一致。
            // 空选择时直接禁用「开始」，让「未选择」真的等于不跑。
            PatternText.Text = UiLanguage.L("Pattern.NoneSelected");
            PatternSummary.Text = UiLanguage.L("Pattern.NoneSelected");
            // StartButton 在 XAML 里声明于 PatternList 之后，InitializeComponent 期间的
            // SelectionChanged 可能先触发；控件还没建好时不能碰它。
            if (StartButton != null)
            {
                StartButton.IsEnabled = !_running;
                StartButton.ToolTip = UiLanguage.L("Pattern.NoneSelected");
            }
            return;
        }
        if (StartButton != null) StartButton.ToolTip = null;

        // 完整说明（含每个模式压什么）——自定义档下勾选框旁边就有，
        // 下面是「测试模式说明」卡片，按勾选状态列出。
        var sb = new StringBuilder();
        foreach (var p in selected)
        {
            if (!Patterns.TryParse(p, out var k)) continue;
            sb.AppendLine($"• {Patterns.ShortName(k)}（{Patterns.Name(k)}）");
            sb.AppendLine($"  {Patterns.Description(k)}");
        }
        PatternText.Text = sb.ToString();

        // 摘要：非自定义档时勾选区是折叠的，这里用一行告诉用户跑的是哪几种。
        var names = new List<string>();
        foreach (var p in selected)
            if (Patterns.TryParse(p, out var k)) names.Add(Patterns.ShortName(k));
        PatternSummary.Text = UiLanguage.L("Pattern.Summary", string.Join("、", names));
    }
}
