using System.Windows.Controls;
using MemStress.Core;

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
    private const double MinHours = 0.1;     // 6 分钟，再短测不出什么
    private const double MaxHours = 48;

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
            Threads = Math.Max(0, Int(ThreadsBox, 0)),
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
            InjectError = InjectCheck.IsChecked == true,
            CrossCheck = CrossCheckBox.IsChecked == true,
            StopOnErrors = StopOnErrorsFromUi(),
            // 保留时间测试：勾选后只跑这一个模式（它含数分钟阻塞等待，
            // 与其它模式混跑会让「一轮」的含义变得不可预期）。
            OnlyPattern = RetentionCheck.IsChecked == true ? "Retention" : null,
            RetentionSeconds = Math.Clamp(Int(RetentionBox, 300),
                StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds),
            Profile = (StressProfile)ProfileBox.SelectedIndex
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
            bool zeroOrInvalid = !int.TryParse(text, out int p) || p <= 0;

            if (zeroOrInvalid)
            {
                // 用户把轮数清零 → 交棒给时长。0 是明确的「切换」意图；
                // 空串/非法文本也走这里：比起保留一个读不出来的值，回到确定状态更有用。
                _byPasses = false;
                if (!double.TryParse(DurationBox.Text.Trim(),
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.CurrentCulture, out double h) || h <= 0)
                    SetBoxTextSilently(DurationBox, $"{DefaultHours:F1}");
                ApplyDurationMode();
                if (text.Length > 0) { /* "0" 是正常切换，无需提示 */ }
                else AppendLog("[轮数] 输入为空，已改为按时长运行");
            }
            else
            {
                SetBoxTextSilently(PassesBox, p.ToString());   // 去掉前导零等
                ApplyDurationMode();
            }
        }
        else
        {
            string text = DurationBox.Text.Trim();
            bool zeroOrInvalid = !double.TryParse(text,
                System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out double h) || h <= 0;

            if (zeroOrInvalid)
            {
                // 用户把时长清零 → 交棒给轮数。
                _byPasses = true;
                SetBoxTextSilently(PassesBox, "1");
                ApplyDurationMode();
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
        if (e.Key != System.Windows.Input.Key.Enter) return;
        CommitDurationMode();
        e.Handled = true;
        // 提交后把焦点留在可编辑那栏的末尾，方便继续改。
        var editable = _byPasses ? PassesBox : DurationBox;
        editable.Focus();
        editable.CaretIndex = editable.Text.Length;
    }

    /// <summary>勾选「保留时间测试」时才显示静置时长输入框。</summary>
    private void RetentionCheck_Changed(object sender, System.Windows.RoutedEventArgs e)
    {
        if (RetentionPanel == null) return;   // InitializeComponent 期间可能还没建好
        RetentionPanel.Visibility = RetentionCheck.IsChecked == true
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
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
