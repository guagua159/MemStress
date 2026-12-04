using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace MemStress;

/// <summary>
/// 参数区输入框的即时反馈：回车确认、越界纠正、勾选联动。
///
/// 从 MainWindow.Options.cs 拆出（审计 M3，2026-12-02）。与 Options 的边界：
/// Options 决定「值是什么、合不合法」（BuildOptions / CommitDuration / MinutesToSeconds），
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

        // 范围与非法回退值取 NumericRange 这一份：与 BuildOptions 的兜底口径同一来源，
        // 两处不可能再各写一份（此前 256 与 300 的字面量散在两个文件里）。
        var (lo, hi, invalidFallback) = NumericRange(box);

        string msg;
        if (!int.TryParse(raw, out int v))
        {
            // 非法输入退回该框的默认值（线程数/错误上限 0、静置秒数 300），并明确告知，
            // 而不是留下一个读不出数字的框让人以为生效了。
            v = invalidFallback;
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
        // 不在状态栏回显「已确认 X」：值已显示在输入框里、焦点已释放，回显是冗余的临时消息，
        // 还会覆盖报告写入失败等真正需要用户看到的状态。日志里保留一行供排查。
        AppendLog($"[参数] {msg}");
        SaveUi();
        // 确认后交还焦点：蓝框与闪烁的竖线是「还在编辑」的视觉信号，
        // 回车已表示确认，留着它们会让用户以为没生效。
        ReleaseAfterCommit(box);
    }

    /// <summary>
    /// 回车确认后释放输入框焦点，去掉蓝框与光标。
    ///
    /// 用 <see cref="Keyboard.ClearFocus"/> 而不是把焦点转给某个按钮：转给按钮会让
    /// 随后敲的空格误触发该按钮，而 ClearFocus 只是不再编辑当前框，语义最轻。
    /// 注意时长框的 LostFocus 会再调一次 CommitDuration——它是幂等的（合法值规范化后写回，
    /// 不会变），所以这里不额外屏蔽。
    /// </summary>
    private static void ReleaseAfterCommit(TextBox box)
    {
        box.CaretIndex = box.Text.Length;
        Keyboard.ClearFocus();
    }

    /// <summary>
    /// 各输入框的合法范围与「解析失败时回填什么」。
    ///
    /// 与 <see cref="UiInput"/> 的关系：BuildOptions 用 <see cref="UiInput"/> 解析时传的
    /// 就是这里的范围，所以「回车 clamp」与「点开始兜底」不会漂移——
    /// 此前 256（线程上限）与 300（静置回退值）两处字面量必须人工保持一致。
    /// 新增参数框时在这里登记一行即可两处生效。
    /// </summary>
    /// <returns>下限、上限、非法输入回填值。</returns>
    private (int lo, int hi, int invalidFallback) NumericRange(TextBox? box)
    {
        if (box == RetentionBox)
            return (StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds,
                MainWindow.DefaultRetentionSeconds);
        if (box == ThreadsBox)
            return (0, UiPreference.MaxThreads, 0);
        // 默认（含 StopOnErrorsBox 与将来未登记的框）：无上限语义，非法回 0。
        return (0, int.MaxValue, 0);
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
            AppendLog($"[参数] 块大小输入「{raw}」无法识别");
            return;
        }

        // 填 0 由 TextChanged 里的逻辑改写成推荐值，这里读回改写后的结果再报告。
        int shown = int.TryParse(ChunkBox.Text.Trim(), out int after) ? after : v;
        string msg = v == 0
            ? UiLanguage.L("Status.ChunkBackToAuto", shown)
            : UiLanguage.L("Status.NumberAccepted", shown);
        // 同 NumericBox_KeyDown：不在状态栏回显，只在日志留痕。
        AppendLog($"[参数] {msg}");
        SaveUi();
        ReleaseAfterCommit(ChunkBox);
    }
}
