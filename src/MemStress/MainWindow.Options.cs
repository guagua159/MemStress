namespace MemStress;

/// <summary>
/// 从界面收集测试参数，以及时长单位的换算。
///
/// 为什么单独一个分片：界面上时长以**小时**输入（允许 1 位小数），
/// 而引擎与命令行都用**秒**。换算只发生在这一层，混在主分片里容易被误改到
/// TestOptions 里，导致「界面上填 0.5 结果跑了 0.5 秒」这类事故。
///
/// 轮数与时长互斥（2026-12-01 起）：引擎的语义是 <c>Passes &gt; 0</c> 时忽略时长，
/// 但界面此前两个框都能填、都显示着数字，用户看不出哪个在生效——填了「时长 0.5 小时」
/// 却只跑 1 轮，观感就是「时长没起作用」。现在改成填一栏则另一栏置灰并归零。
/// </summary>
public partial class MainWindow
{
    private const double DefaultHours = 0.5;
    private const double MinHours = TimingPreference.MinHours;   // 6 分钟，再短测不出什么
    private const double MaxHours = TimingPreference.MaxHours;

    /// <summary>
    /// 正在由程序改写两个时长框（置灰 / 归零 / 写回）。用于把「程序同步」与「用户输入」
    /// 区分开——两者都会触发 TextChanged，不区分会互相打架：程序把时长归零触发了
    /// DurationBox_TextChanged，后者又以为用户在填时长、于是把轮数置灰，来回死循环。
    /// </summary>
    private bool _syncingDuration;

    /// <summary>
    /// 当前是「按轮数」还是「按时长」模式。用显式状态而不是「看哪个框非零」：
    /// 切换的瞬间两个框都是 0（用户刚把它清空），从值推断会立刻反向切回、来回跳。
    /// </summary>
    private bool _byPasses = true;

    private TestOptions BuildOptions()
    {
        int Int(TextBox box, int def) => int.TryParse(box.Text.Trim(), out int v) ? v : def;
        return new TestOptions
        {
            MemoryPercent = MemPercentSlider.Value / 100.0,
            // 双保险：NumericBox_KeyDown 只在按 Enter 时 clamp，没按 Enter 就点「开始」时这里也要挡。
            Threads = Math.Clamp(Int(ThreadsBox, 0), 0, UiPreference.MaxThreads),
            // 块大小填 0 表示「放弃自定义，回到自动」。TextChanged 里会立即重算并写入
            // 真实数字，所以正常流程中这里读到的已是重算后的值。但若重算因故没发生
            // （例如硬件探针全失败），不能让 0 直接落到 Math.Max(16, 0) = 16 ——
            // 那会把「自动」静默变成「16 MiB」，比缓存还小。此时退回推荐值。
            ChunkMiB = ChunkFromUi(),
            // 互斥由界面保证：任一时刻最多一个框非零。这里仍按引擎语义取值——
            // 轮数 > 0 就按轮数跑，否则按秒数跑。
            Passes = Math.Max(0, Int(PassesBox, 0)),
            DurationSeconds = HoursToSeconds(DurationBox.Text),
            UseLargePages = LargePageCheck.IsChecked == true,
            // 故障注入只在命令行可用（--inject-error），界面上没有入口——
            // 那是维护自检用的开关，露给用户只会招来误操作（勾上之后满屏报错，
            // 用户会以为内存坏了）。CLI 路径见 SelfTest.cs。
            InjectError = false,
            CrossCheck = CrossCheckBox.IsChecked == true,
            StopOnErrors = StopOnErrorsFromUi(),
            // 保留时间测试现在是一个普通可勾选模式，不再独占整个测试。
            // 它含数分钟静置，与其它模式同跑时会拖慢整体，但语义仍然正确
            // （每个模式各自走完「写 → 静置 → 校验」）。
            RetentionSeconds = Math.Clamp(Int(RetentionBox, 300),
                StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds),
            Profile = (StressProfile)ProfileBox.SelectedIndex,
            // 自定义模式下用户勾选的模式。非自定义时这个字段被引擎忽略。
            CustomPatterns = CheckedPatterns()
        };
    }

    /// <summary>
    /// 应用一次「提交」后的互斥状态。只能由 <see cref="CommitDurationMode"/> 调用。
    ///
    /// 状态机：
    /// - 轮数模式：PassesBox 可填、DurationBox 置灰且显示 0；
    /// - 时长模式：DurationBox 可填、PassesBox 置灰且显示 0。
    ///
    /// 切换的唯一入口是「把当前可编辑那栏提交为 0」。
    ///
    /// 与上一版的区别：上一版在 TextChanged 里就切模式，导致轮数框的默认 1
    /// **按退格删不掉**——删空为 ""→解析失败→被当成非法值而补回 1。
    /// 现在 TextChanged 完全不干预，编辑期间用户可以自由清空、改数字，
    /// 只有按 Enter 或离开输入框才提交并切换。
    /// </summary>
    private void ApplyDurationMode()
    {
        _syncingDuration = true;
        try
        {
            if (_byPasses)
            {
                // 轮数模式：时长不参与，置灰并显示 0。
                DurationBox.IsEnabled = false;
                SetBoxTextSilently(DurationBox, "0");
                PassesBox.IsEnabled = true;
                DurationModeHint.Text = UiLanguage.L("Hint.ByPasses");
            }
            else
            {
                // 时长模式：轮数不参与，置灰并显示 0。
                PassesBox.IsEnabled = false;
                SetBoxTextSilently(PassesBox, "0");
                DurationBox.IsEnabled = true;
                DurationModeHint.Text = UiLanguage.L("Hint.ByDuration");
            }
        }
        finally { _syncingDuration = false; }
    }

    /// <summary>
    /// 提交用户在当前可编辑框里输入的值，必要时切换模式。
    /// 由 Enter 键与失焦两个事件调用；<c>TextChanged</c> 不调用它。
    ///
    /// 语义（按用户填的值判断，而不是按旧状态）：
    /// - 当前可编辑栏填 0（或非法/空）→ 切换模式，对侧补默认值；
    /// - 否则留在当前模式，把值规范化为合法范围。
    /// </summary>
    private void CommitDurationMode()
    {
        if (!_uiReady) return;

        if (_byPasses)
        {
            string text = PassesBox.Text.Trim();
            bool parsed = int.TryParse(text, out int p);

            // 三种输入分开处理（审计 G2/U6/U7，2026-12-02）。此前把「字面 0」「空串」「非法」
            // 全塞进一个 zeroOrInvalid 分支：abc 留在框里没被拒绝（点开始后 BuildOptions
            // 把它解析成 0 → 按时长跑，实测 session.json 记了 48 小时）；-5 被当成「切换模式」。
            //   字面 0  → 切换到时长模式（原语义）
            //   空串    → 切换到时长模式（用户清空了框，回到确定状态）
            //   其他    → 非法：留在轮数模式，填回上一个合法值，状态栏告知
            bool isZero = parsed && p == 0;
            bool isEmpty = text.Length == 0;
            bool isInvalid = !isZero && !isEmpty && (!parsed || p < 0);

            if (isInvalid)
            {
                int fallback = Math.Max(1, TimingPreference.Load().Passes);
                SetBoxTextSilently(PassesBox, fallback.ToString());
                string msg = UiLanguage.L("Status.NumberInvalid", text, fallback);
                StatusText.Text = msg;
                AppendLog($"[轮数] {msg}");
                ApplyDurationMode();
                return;
            }

            if (isZero || isEmpty)
            {
                // 0 是明确的「切换」意图；空串同样交棒给时长，回到确定状态。
                _byPasses = false;
                // 时长框此刻是 0（轮数模式下被置灰并清零），不能直接用它。
                // 先试着恢复用户上次填过的时长——否则「切回轮数再切回来」会把
                // 之前填的 2.5 小时弄丢，变成默认的 0.5（实测踩过）。
                if (!double.TryParse(DurationBox.Text.Trim(),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.CurrentCulture, out double h) || h <= 0)
                {
                    var prev = TimingPreference.Load();
                    if (double.TryParse(prev.Hours, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.CurrentCulture, out double ph) && ph > 0)
                        SetBoxTextSilently(DurationBox, prev.Hours);
                    else
                        SetBoxTextSilently(DurationBox, $"{DefaultHours:F1}");
                }
                ApplyDurationMode();
                // 记住「切到了时长模式」以及切过去后的时长值——不存的话重启又回轮数模式。
                SaveTiming(byPasses: false, passes: 0, hours: DurationBox.Text.Trim());
                if (text.Length > 0) { /* "0" 是正常切换，无需提示 */ }
                else AppendLog("[轮数] 输入为空，已改为按时长运行");
            }
            else
            {
                SetBoxTextSilently(PassesBox, p.ToString());   // 去掉前导零等
                ApplyDurationMode();
                SaveTiming(byPasses: true, passes: p, hours: "");
            }
        }
        else
        {
            string text = DurationBox.Text.Trim();
            bool parsed = double.TryParse(text,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out double h);

            // 与轮数分支对称：字面 0 / 空串 → 切模式；其他（非数字、负数、超过 MaxHours）
            // → 非法，留在时长模式，填回上一个合法值。此前 999 会被当成「切换」且原样存盘
            // （S1 根因：SaveTiming 原样保存，RestoreTiming 只查 h > 0）。
            bool isZero = parsed && h == 0;
            bool isEmpty = text.Length == 0;
            bool isInvalid = !isZero && !isEmpty && (!parsed || h < 0 || h > MaxHours);

            if (isInvalid)
            {
                double fallback = DefaultHours;
                var prevT = TimingPreference.Load();
                if (double.TryParse(prevT.Hours, System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.CurrentCulture, out double ph) && ph >= MinHours && ph <= MaxHours)
                    fallback = ph;
                SetBoxTextSilently(DurationBox, $"{fallback:F1}");
                string msg = UiLanguage.L("Status.NumberInvalid", text, $"{fallback:F1}");
                StatusText.Text = msg;
                AppendLog($"[时长] {msg}");
                ApplyDurationMode();
                return;
            }

            if (isZero || isEmpty)
            {
                // 用户把时长清零 → 交棒给轮数。
                _byPasses = true;
                // 同理：轮数框此刻是 0（时长模式下被置灰并清零），先试着恢复上次轮数。
                var prev = TimingPreference.Load();
                int restore = prev.Passes > 0 ? prev.Passes : 1;
                SetBoxTextSilently(PassesBox, restore.ToString());
                ApplyDurationMode();
                SaveTiming(byPasses: true, passes: restore, hours: "");
                if (text.Length > 0 && text != "0")
                {
                    StatusText.Text = UiLanguage.L("Status.DurationInvalid", text);
                    AppendLog($"[时长] 时长输入「{text}」无效，已改为按轮数运行");
                }
            }
            else
            {
                SetBoxTextSilently(DurationBox, text);
                ApplyDurationMode();
                // 原样保存用户输入的文本，不经过 double 往返：
                // "0.1" 若转成 double 再 ToString 会变成 "0.1"（幸运）或
                // "0.10000000000000001"（某些值），而界面上显示的就是这段字面量。
                SaveTiming(byPasses: false, passes: 0, hours: text);
            }
        }
    }

    /// <summary>程序改写输入框内容，不触发 TextChanged 里的处理。</summary>
    private void SetBoxTextSilently(TextBox box, string text)
    {
        if (box.Text == text) return;
        bool prev = _syncingDuration;
        _syncingDuration = true;
        try { box.Text = text; }
        finally { _syncingDuration = prev; }
    }

    /// <summary>
    /// 编辑期间**什么都不做**。这是修「默认 1 删不掉」的关键：
    /// 旧实现在这里立刻补值，所以退格删空后又被写回 1。
    /// 现在只记录「用户在编辑」，真正的判断留到 Enter / 失焦（<see cref="CommitDurationMode"/>）。
    /// </summary>
    private void PassesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 留空：编辑期不干预。
    }

    /// <summary>同上，编辑期不干预。</summary>
    private void DurationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 留空：编辑期不干预。
    }

    /// <summary>Enter 键 = 确认。两个框共用。</summary>
    private void DurationBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 主键盘 Enter 在 WPF 里是 Key.Return，Key.Enter 是小键盘的——两个都要认。
        // 另一个根因在 XAML：参数区的 TextBox 禁用了 IME，否则中文输入法把 Enter 当
        // 「确认候选」吃掉，连窗口级 PreviewKeyDown 都收不到（2026-12-02 实测）。
        if (e.Key is not (System.Windows.Input.Key.Return or System.Windows.Input.Key.Enter)) return;
        CommitDurationMode();
        e.Handled = true;
        // 提交后把焦点留在可编辑那栏的末尾，方便继续改。
        var editable = _byPasses ? PassesBox : DurationBox;
        editable.Focus();
        editable.CaretIndex = editable.Text.Length;
    }

    /// <summary>失焦 = 隐式确认。用户点了别处（比如「开始测试」）时不该丢掉刚输入的值。</summary>
    private void DurationBox_LostFocus(object sender, System.Windows.RoutedEventArgs e)
    {
        CommitDurationMode();
    }

    /// <summary>
    /// 从输入框取块大小。0 或非法值时不静默落到下限 16 MiB（那比部分 CPU 的 L3 还小，
    /// 会测到缓存），而是退回当前硬件的推荐值。
    /// </summary>
    private int ChunkFromUi()
    {
        if (int.TryParse(ChunkBox.Text.Trim(), out int v) && v >= 16) return v;
        try
        {
            long target = (long)(Native.AvailablePhysicalBytes() * (MemPercentSlider.Value / 100.0));
            return ChunkSizing.RecommendChunkMiB(target, Native.PhysicalCoreCount());
        }
        catch { return 256; }   // 探针全失败：退回 XAML 的默认值
    }

    /// <summary>
    /// 把界面输入的小时数换成秒。非法或越界时回退，并同时写状态栏与日志——
    /// 静默变成 0 会让测试立刻结束，用户还以为跑过了。
    /// 状态栏是单行、会被启动/停止流程立刻覆盖，所以必须也写日志。
    /// </summary>
    private int HoursToSeconds(string text)
    {
        int Clamp(double used, string why)
        {
            string msg = $"{why}，已按 {used} 小时计";
            StatusText.Text = msg;
            AppendLog($"[时长] {msg}");
            return (int)(used * 3600);
        }

        if (!double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out double hours) || hours <= 0)
            return Clamp(DefaultHours, $"时长输入「{text.Trim()}」无效，回退到 {DefaultHours} 小时");
        if (hours < MinHours)
            return Clamp(MinHours, $"时长下限 {MinHours} 小时（{MinHours * 60:F0} 分钟）");
        if (hours > MaxHours)
            return Clamp(MaxHours, $"时长上限 {MaxHours} 小时");
        return (int)Math.Round(hours * 3600);
    }

    /// <summary>
    /// 解析「错误数达到 N 时自动停止」。0 = 不自动停止（默认）。
    /// 非整数、越界、负数一律回退 0 并同时写状态栏与日志——静默变成 0 会让用户
    /// 以为开了这个功能，实际一次都不会停，与 HoursToSeconds 的处理保持一致。
    /// </summary>
    private int StopOnErrorsFromUi()
    {
        int Reject(string why)
        {
            string msg = $"{why}，已按 0（不自动停止）计";
            StatusText.Text = msg;
            AppendLog($"[自动停止] {msg}");
            return 0;
        }

        string text = StopOnErrorsBox.Text.Trim();
        if (!int.TryParse(text, out int n))
            return Reject($"自动停止阈值「{text}」不是整数");
        if (n < 0)
            return Reject($"自动停止阈值不能为负数（{n}）");
        return n;
    }

    /// <summary>秒 → 界面用的小时文本，保留 1 位小数（与输入框一致）。</summary>
    private static string SecondsToHoursText(int seconds) => $"{seconds / 3600.0:F1}";
}
