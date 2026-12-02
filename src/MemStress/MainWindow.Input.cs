using System.Windows;
using System.Windows.Controls;

namespace MemStress;

/// <summary>
/// 参数区输入框的即时反馈：回车确认、越界纠正、勾选联动。
///
/// 从 MainWindow.Options.cs 拆出（审计 M3，2026-12-02）。与 Options 的边界：
/// Options 决定「值是什么、合不合法」（BuildOptions / CommitDurationMode / HoursToSeconds），
/// 本分片决定「用户敲下去那一刻界面怎么回应」。NumericBox_KeyDown 的 clamp 范围要与
/// UiPreference.Load 的范围校验一致（Threads ≤ 256，RetentionSeconds 在 180–3600）。
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 参数区普通输入框（线程数、错误上限、静置秒数）的回车处理。
    ///
    /// **解决什么**：这些框此前没有任何 KeyDown 处理器。值虽然会被读走
    /// （TextChanged 触发 SaveUi 持久化），但按回车**没有任何反馈**——
    /// 光标不动、文字不变、状态栏没消息，用户无法判断输入是否被接受。
    /// 轮数/时长框有明确的「回车确认」语义（提交并切换模式），
    /// 其余框却是死键，两者并存时更让人困惑。
    ///
    /// 这里统一做三件事：把内容规范化后写回（去掉前导零、纠正越界到边界）、
    /// 持久化、在状态栏给一句确认。不改变任何测试参数的含义。
    /// </summary>
    private void NumericBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 主键盘 Enter 在 WPF 里是 Key.Return，Key.Enter 是小键盘的——两个都要认。
        // 另一个根因在 XAML：参数区的 TextBox 禁用了 IME，否则中文输入法把 Enter 当
        // 「确认候选」吃掉，连窗口级 PreviewKeyDown 都收不到（2026-12-02 实测）。
        if (e.Key is not (System.Windows.Input.Key.Return or System.Windows.Input.Key.Enter)) return;
        e.Handled = true;
        if (sender is not TextBox box) return;

        // 空值不算确认：用户可能正在清空重打。留给他一个空框，不强行填默认值——
        // 强行回填会把「我刚清空就按下回车」变成一次意外的值覆盖。
        string raw = box.Text.Trim();
        if (raw.Length == 0) return;

        int lo = 0, hi = int.MaxValue;
        if (box == StopOnErrorsBox) { lo = 0; hi = int.MaxValue; }
        else if (box == RetentionBox)
        {
            lo = StressEngine.RetentionMinSeconds;
            hi = StressEngine.RetentionMaxSeconds;
        }
        else if (box == ThreadsBox) { lo = 0; hi = 256; }

        string msg;
        if (!int.TryParse(raw, out int v))
        {
            // 非法输入退回 0（线程数/错误上限）或默认值，并明确告知，
            // 而不是留下一个读不出数字的框让人以为生效了。
            v = box == RetentionBox ? 300 : 0;
            msg = UiLanguage.L("Status.NumberInvalid", raw, v);
        }
        else
        {
            int clamped = v < lo ? lo : (v > hi ? hi : v);
            msg = clamped != v
                ? UiLanguage.L("Status.NumberClamped", v, clamped, lo, hi)
                : UiLanguage.L("Status.NumberAccepted", clamped);
            v = clamped;
        }

        box.Text = v.ToString();
        StatusText.Text = msg;
        AppendLog($"[参数] {msg}");
        SaveUi();
        // 光标移到末尾：确认后继续微调时不用先按 End。
        box.CaretIndex = box.Text.Length;
    }

    /// <summary>
    /// 块大小框的回车处理。不能直接复用 <see cref="NumericBox_KeyDown"/>：
    /// 块大小有「填 0 = 回到自动」的语义，会被改写成推荐值，
    /// 所以确认消息要说明最终落到了哪个数，而不是简单回一句「已确认 0」。
    /// </summary>
    private void ChunkBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        // 主键盘 Enter 在 WPF 里是 Key.Return，Key.Enter 是小键盘的——两个都要认。
        // 另一个根因在 XAML：参数区的 TextBox 禁用了 IME，否则中文输入法把 Enter 当
        // 「确认候选」吃掉，连窗口级 PreviewKeyDown 都收不到（2026-12-02 实测）。
        if (e.Key is not (System.Windows.Input.Key.Return or System.Windows.Input.Key.Enter)) return;
        e.Handled = true;

        string raw = ChunkBox.Text.Trim();
        if (raw.Length == 0) return;

        if (!int.TryParse(raw, out int v))
        {
            StatusText.Text = UiLanguage.L("Status.NumberInvalid", raw, ChunkBox.Text);
            AppendLog($"[参数] 块大小输入「{raw}」无法识别");
            return;
        }

        // 填 0 由 TextChanged 里的逻辑改写成推荐值，这里读回改写后的结果再报告。
        int shown = int.TryParse(ChunkBox.Text.Trim(), out int after) ? after : v;
        string msg = v == 0
            ? UiLanguage.L("Status.ChunkBackToAuto", shown)
            : UiLanguage.L("Status.NumberAccepted", shown);
        StatusText.Text = msg;
        AppendLog($"[参数] {msg}");
        SaveUi();
        ChunkBox.CaretIndex = ChunkBox.Text.Length;
    }

    /// <summary>勾选「保留时间测试」时才显示静置时长输入框。</summary>
    private void RetentionCheck_Changed(object sender, System.Windows.RoutedEventArgs e)
    {
        if (RetentionPanel == null) return;   // InitializeComponent 期间可能还没建好
        RetentionPanel.Visibility = RetentionCheck.IsChecked == true
            ? System.Windows.Visibility.Visible
            : System.Windows.Visibility.Collapsed;
        SaveUi();   // 勾选状态也要记住（SaveUi 内部会挡掉启动恢复期）
    }
}
