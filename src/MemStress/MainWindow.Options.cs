namespace MemStress;

/// <summary>
/// 从界面收集测试参数，以及时长单位的换算。
///
/// 为什么单独一个分片：界面上时长以**分钟整数**输入，
/// 而引擎与命令行都用**秒**。换算只发生在这一层，混在主分片里容易被误改到
/// TestOptions 里，导致「界面上填 30 结果跑了 30 秒」这类事故。
///
/// 压测总是按时长运行——已删除原「按轮数运行」模式及轮数/时长互斥状态机。
/// 时长是唯一的时间输入，回车/失焦时规范化（去前导零、越界夹取），
/// 编辑期间不干预（避免退格删空时被自动补值）。
/// </summary>
public partial class MainWindow
{
    private const int DefaultMinutes = 30;
    private const int MinMinutes = TimingPreference.MinMinutes;   // 1 分钟（正数语义）
    private const int MaxMinutes = TimingPreference.MaxMinutes;   // int.MaxValue/60（换算成秒不溢出）
    private const int DefaultRetentionSeconds = 300;
    /// <summary>界面固定按「物理总量 × 75%」分配，不暴露滑块（实测该比例不触发换页）。</summary>
    private const double AutoMemoryFractionOfTotal = 0.75;

    private TestOptions BuildOptions()
    {
        // 范围与 NumericBox_KeyDown 共用 NumericRange 这一份（见其注释）。
        var (threadsLo, threadsHi, _) = NumericRange(ThreadsBox);
        var (retLo, retHi, retFallback) = NumericRange(RetentionBox);
        return new TestOptions
        {
            // 界面不再让用户调占比：按物理总量 75% 算固定 MiB，引擎走 FixedMiB 分支。
            // 用 FixedMiB 而不是 MemoryPercent，因为引擎的百分比口径是「可用内存」，
            // 与本次「物理总量 75%」的口径不同（详见 CHANGELOG）。
            FixedMiB = (int)(Native.TotalPhysicalBytes() / 1048576 * AutoMemoryFractionOfTotal),
            // 双保险：DurationBox_KeyDown 只在按 Enter 时 clamp，没按 Enter 就点「开始」时这里也要挡。
            Threads = UiInput.ParseInt(ThreadsBox, 0, threadsLo, threadsHi),
            // 块大小填 0 表示「放弃自定义，回到自动」。TextChanged 里会立即重算并写入
            // 真实数字，所以正常流程中这里读到的已是重算后的值。但若重算因故没发生
            // （例如硬件探针全失败），不能让 0 直接落到 Math.Max(16, 0) = 16 ——
            // 那会把「自动」静默变成「16 MiB」，比缓存还小。此时退回推荐值。
            ChunkMiB = ChunkFromUi(),
            DurationSeconds = MinutesToSeconds(DurationBox.Text),
            // 故障注入只在命令行可用（--inject-error），界面上没有入口——
            // 那是维护自检用的开关，露给用户只会招来误操作（勾上之后满屏报错，
            // 用户会以为内存坏了）。CLI 路径见 SelfTest.cs。
            InjectError = false,
            CrossCheck = CrossCheckBox.IsChecked == true,
            StopOnErrors = StopOnErrorsFromUi(),
            // 保留时间测试现在是一个普通可勾选模式，不再独占整个测试。
            // 它含数分钟静置，与其它模式同跑时会拖慢整体，但语义仍然正确
            // （每个模式各自走完「写 → 静置 → 校验」）。
            RetentionSeconds = UiInput.ParseInt(RetentionBox, retFallback, retLo, retHi),
            Profile = (StressProfile)ProfileBox.SelectedIndex,
            // 自定义模式下用户勾选的模式。非自定义时这个字段被引擎忽略。
            CustomPatterns = CheckedPatterns()
        };
    }

    /// <summary>
    /// 开始前的参数校验。返回 false 表示**已经弹窗告知用户**，调用方应当直接返回、
    /// 不要开始测试。
    ///
    /// 目前只挡一件事：自定义模式下**一个模式都没勾**（2026-12-06）。
    /// 引擎侧对这种情况是抛异常（<see cref="TestOptions.Patterns"/>），
    /// 但引擎抛出的异常会落到「启动失败」分支里，那个文案说的是「分配失败」——
    /// 原因完全不同，混在一起会让人以为是内存不够。所以在这里提前拦、给准确的提示。
    ///
    /// 为什么不能让「全不勾 = 全都跑」：用户取消所有勾选，心里预期的是「那就别跑那几个」，
    /// 实际跑的是全部 8 种，其中 Retention 要静置 5 分钟起步——比最慢的档还慢，
    /// 而且完全违背用户的明确操作。宁可报错让人再点一次。
    ///
    /// **弹窗文案只写「请至少勾选一种测试模式再开始」**，不解释过去的行为。
    /// 「过去会按全部模式跑」是变更说明，给维护者看，放在用户弹窗里只会让人困惑
    /// （用户从没经历过旧行为，这段话对他没有意义）。理由留在本注释里。
    /// </summary>
    private bool ValidateBeforeStart()
    {
        if ((StressProfile)ProfileBox.SelectedIndex != StressProfile.Custom) return true;
        if (CheckedPatterns().Length > 0) return true;

        MessageBox.Show(this, UiLanguage.L("Dialog.NoPatternSelectedBody"),
            UiLanguage.L("Dialog.NoPatternSelectedTitle"),
            MessageBoxButton.OK, MessageBoxImage.Information);
        AppendLog("[错误] 未勾选任何测试模式，已阻止开始");
        return false;
    }

    /// <summary>
    /// 提交时长输入框的值：合法则规范化写回并持久化，非法则回填默认值。
    /// 由 Enter 与失焦调用；TextChanged 不调用（编辑期不干预，避免退格删空被补值）。
    /// </summary>
    private void CommitDuration()
    {
        if (!_uiReady) return;

        string text = DurationBox.Text.Trim();
        // 分钟是整数：只认纯整数（int.TryParse），小数、空串、越界、负数一律非法。
        bool parsed = int.TryParse(text, out int m);
        bool invalid = !parsed || m < MinMinutes || m > MaxMinutes;
        int value = invalid ? DefaultMinutes : m;
        if (invalid)
        {
            // 非法时优先恢复上次合法输入；没有则用默认。
            var prevT = TimingPreference.Load();
            if (int.TryParse(prevT.Minutes, out int pm) && pm >= MinMinutes && pm <= MaxMinutes)
                value = pm;
            string msg = UiLanguage.L("Status.NumberInvalid", text, value.ToString());
            // 不在状态栏回显：输入框已显示纠正后的值，回显只会覆盖真实状态。日志留痕。
            AppendLog($"[时长] {msg}");
        }

        DurationBox.Text = value.ToString();
        SaveTiming(DurationBox.Text.Trim());
    }

    /// <summary>
    /// 编辑期不干预。判断留到 Enter / 失焦，避免退格删空立刻被补值。
    /// </summary>
    private void DurationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 留空：编辑期不干预。
    }

    /// <summary>Enter 键 = 确认。确认后释放焦点，蓝框与光标一起消失。</summary>
    private void DurationBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 主键盘 Enter 是 Key.Return，小键盘是 Key.Enter——两个都要认。
        if (e.Key is not (System.Windows.Input.Key.Return or System.Windows.Input.Key.Enter)) return;
        CommitDuration();
        e.Handled = true;
        ReleaseAfterCommit(DurationBox);
    }

    /// <summary>失焦 = 隐式确认。用户点了别处（比如「开始测试」）时不该丢掉刚输入的值。</summary>
    private void DurationBox_LostFocus(object sender, System.Windows.RoutedEventArgs e)
    {
        CommitDuration();
    }

    /// <summary>界面内存目标字节数：物理总量 × 75%（自动档，无滑块）。</summary>
    internal static long AutoMemoryTargetBytes() =>
        (long)(Native.TotalPhysicalBytes() * AutoMemoryFractionOfTotal);

    /// <summary>
    /// 从输入框取块大小。0 或非法值时不静默落到下限 16 MiB（那比部分 CPU 的 L3 还小，
    /// 会测到缓存），而是退回当前硬件的推荐值。
    /// </summary>
    private int ChunkFromUi()
    {
        if (int.TryParse(ChunkBox.Text.Trim(), out int v) && v >= 16)
        {
            // 上限必须在这里就挡住：引擎按 int 算块字节数，2048 MiB 以上会溢出，
            // 4097 MiB 回绕成 1 MiB 后仍合法，等于静默把「大块」变成「测缓存」。
            if (v > TestOptions.MaxChunkMiB)
            {
                AppendLog($"[块] 输入 {v} MiB 超过上限 {TestOptions.MaxChunkMiB} MiB，已按上限计");
                return TestOptions.MaxChunkMiB;
            }
            return v;
        }
        try
        {
            return ChunkSizing.RecommendChunkMiB(AutoMemoryTargetBytes(), Native.PhysicalCoreCount());
        }
        catch { return 256; }   // 探针全失败：退回 XAML 的默认值
    }

    /// <summary>
    /// 把界面输入的分钟整数换成秒。非法或越界时回退，并同时写状态栏与日志——
    /// 静默变成 0 会让测试立刻结束，用户还以为跑过了。
    /// </summary>
    private int MinutesToSeconds(string text)
    {
        int Clamp(int used, string why)
        {
            string msg = $"{why}，已按 {used} 分钟计";
            // 不在状态栏回显：BuildOptions 在「点开始」时调用，此时状态栏该显示的是测试状态，
            // 而不是一条临时输入提示（还会在测试启动后被立刻覆盖）。日志留痕。
            AppendLog($"[时长] {msg}");
            return used * 60;
        }

        if (!int.TryParse(text.Trim(), out int minutes))
            return Clamp(DefaultMinutes, $"时长输入「{text.Trim()}」无效，回退到 {DefaultMinutes} 分钟");
        if (minutes < MinMinutes)
            return Clamp(MinMinutes, $"时长必须为正整数分钟，已按 {MinMinutes} 分钟计");
        if (minutes > MaxMinutes)
            return Clamp(MaxMinutes, $"时长超出可表示范围（{MaxMinutes} 分钟），已按上限计");
        return minutes * 60;
    }

    /// <summary>
    /// 解析「错误数达到 N 时自动停止」。0 = 不自动停止（默认）。
    /// 非整数、越界、负数一律回退 0 并同时写状态栏与日志。
    /// </summary>
    private int StopOnErrorsFromUi()
    {
        int Reject(string why)
        {
            string msg = $"{why}，已按 0（不自动停止）计";
            // 同上：状态栏留给真实运行状态，输入回显只在日志留痕。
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

    /// <summary>秒 → 界面用的分钟整数文本（与输入框一致）。</summary>
    private static string SecondsToMinutesText(int seconds) => (seconds / 60).ToString();
}
