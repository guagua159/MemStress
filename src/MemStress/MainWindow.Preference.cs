using System.Windows;
using System.Windows.Controls;

namespace MemStress;

/// <summary>
/// 参数区设置的跨进程持久化：保存、恢复、以及「哪个控件变化时该保存」的接线。
///
/// 从 MainWindow.Options.cs 拆出（审计 M3，2026-12-02）：Options 原本 566 行，混了参数收集、
/// 轮数/时长状态机、偏好持久化、键盘处理四件事——G2/S1/S2 三个缺陷都在同一个文件里，
/// 说明它的职责边界已经模糊。本分片只管「把界面状态写盘 / 从盘读回」，
/// 不碰 BuildOptions 与 CommitDurationMode 的语义。
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 记住用户提交的轮数/时长选择与数值。只在 CommitDurationMode 成功提交后调用，
    /// 编辑中途（TextChanged）不写盘——那会把半截输入也存下来。
    /// </summary>
    private static void SaveTiming(bool byPasses, int passes, string hours)
    {
        var p = TimingPreference.Load();
        p.ByPasses = byPasses;
        if (byPasses) p.Passes = passes;
        else p.Hours = hours;
        p.Save();
    }

    /// <summary>
    /// 启动时把上次的选择与数值填回界面。
    ///
    /// 必须在 <c>_uiReady = true</c> 之后调用：写输入框会触发 TextChanged，
    /// 而 TextChanged 的处理依赖 _uiReady 判断「是不是用户操作」。
    ///
    /// 恢复的值要过一遍合法化，不能盲信偏好文件：
    /// 用户可能手改过 JSON，或者上次存的是旧版本的范围。
    /// </summary>
    private void RestoreTiming()
    {
        var p = TimingPreference.Load();

        // 轮数：合法范围 1..100000（与 BuildOptions 的 Math.Max(0,...) 不冲突，
        // 这里只保证填回去的是个能用的数字）。
        // 范围与 CommitDurationMode 的非法判定一致（审计 S1）：此前只查 > 0，
        // timing-pref.json 里的 "99999999" 会被原样采用，下次启动直接是 48 小时。
        int passes = TimingPreference.IsValidPasses(p.Passes) ? p.Passes : 1;

        // 时长：必须落在 [MinHours, MaxHours] 才采用，否则退回默认。
        string hours = TimingPreference.IsValidHours(p.Hours) ? p.Hours : $"{DefaultHours:F1}";

        _byPasses = p.ByPasses;
        _syncingDuration = true;
        try
        {
            PassesBox.Text = passes.ToString();
            DurationBox.Text = hours;
        }
        finally { _syncingDuration = false; }

        ApplyDurationMode();
    }

    /// <summary>
    /// 启动时把上次的参数区设置填回界面（档位、内存占比、线程数、错误上限、四个开关）。
    ///
    /// 必须在控件建好之后调用（`MainWindow_Loaded`），且要在 <c>_uiReady = true</c>
    /// 之后——这些控件的事件处理器有些会写回偏好，早于 _uiReady 会被当成用户操作。
    ///
    /// 只做「填值」，不改变互斥状态机（轮数/时长由 <see cref="RestoreTiming"/> 负责），
    /// 也不写盘——恢复本身不该产生新的偏好写入。
    /// </summary>
    private void RestoreUi()
    {
        var p = UiPreference.Load();

        // 模式勾选与档位：由 RestorePatternChecks 一并决定——它恢复勾选组合后
        // 会判断该组合对应哪个档位（正好等于某个预设就显示那个，否则显示「自定义」）。
        // 这里不再单独设 ProfileBox.SelectedIndex，否则会覆盖掉它的判定。
        RestorePatternChecks(p.Patterns, p.ProfileIndex);

        MemPercentSlider.Value = p.MemPercent;
        // Slider 的 ValueChanged 会更新标签，但只在控件已建好时；这里显式再刷一次，
        // 避免「值变了而文字还写着 85%」。
        MemPercentLabel.Text = UiLanguage.L("Label.MemPercent", $"{p.MemPercent:F0}");

        ThreadsBox.Text = p.Threads.ToString();
        StopOnErrorsBox.Text = p.StopOnErrors.ToString();

        // 注入错误的勾选不恢复（见 UiPreference 注释），每次启动从不勾开始。
        RetentionBox.Text = p.RetentionSeconds.ToString();

        LargePageCheck.IsChecked = p.LargePages;
        InjectCheck.IsChecked = false;

        // 交叉验证档位：控件项由 InitCrossCheckUi 填充，可能还没填好，所以包一层。
        try
        {
            if (CrossCheckPresetBox.Items.Count > 0)
                CrossCheckPresetBox.SelectedIndex =
                    Math.Min(p.CrossCheckPreset, CrossCheckPresetBox.Items.Count - 1);
        }
        catch { /* 档位列表未就绪：保持默认索引 */ }

        // 交叉验证整体：y-cruncher 不在位时 InitCrossCheckUi 会强制取消勾选并置灰，
        // 那种情况下不能把偏好里的 true 填回去（会让用户看到勾着却点不动的框）。
        if (CrossCheckBox.IsEnabled)
            CrossCheckBox.IsChecked = p.CrossCheck;
    }

    /// <summary>
    /// 把参数区当前状态写回偏好。由各控件的事件在用户改动时调用。
    ///
    /// 与 <see cref="SaveTiming"/> 分开：轮数/时长有自己的文件，
    /// 且它们的提交时机（Enter/失焦）与本类控件的即时生效不同。
    /// </summary>
    private void SaveUi()
    {
        // 启动恢复期间不写盘：否则恢复动作本身会把「默认值」当成用户选择再存一遍，
        // 在「文件损坏 → 回退默认」这类场景下会覆盖掉本可恢复的旧值。
        if (!_uiReady) return;

        var p = new UiPreference
        {
            ProfileIndex = Math.Max(0, ProfileBox.SelectedIndex),
            // 存勾选的模式列表而不只是档位：档位只是快捷设置，
            // 用户手动改过勾选后，档位会变成「自定义」，只存档位就丢了具体组合。
            Patterns = CheckedPatterns(),
            MemPercent = (int)Math.Round(MemPercentSlider.Value),
            Threads = int.TryParse(ThreadsBox.Text.Trim(), out int t) ? Math.Max(0, t) : 0,
            StopOnErrors = int.TryParse(StopOnErrorsBox.Text.Trim(), out int s) ? Math.Max(0, s) : 0,
            RetentionSeconds = int.TryParse(RetentionBox.Text.Trim(), out int rs)
                ? Math.Clamp(rs, StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds)
                : 300,
            LargePages = LargePageCheck.IsChecked == true,
            CrossCheck = CrossCheckBox.IsChecked == true,
            CrossCheckPreset = Math.Max(0, CrossCheckPresetBox.SelectedIndex)
        };
        p.Save();
    }

    /// <summary>交叉验证档位变化：记住选择。</summary>
    private void CrossCheckPreset_SelectionChanged(object sender, SelectionChangedEventArgs e) => SaveUi();

    /// <summary>勾选框/下拉框变化时调用（RoutedEventArgs）。</summary>
    private void UiChanged(object sender, RoutedEventArgs e) => SaveUi();

    /// <summary>文本框变化时调用（TextChangedEventArgs）。</summary>
    private void UiTextChanged(object sender, TextChangedEventArgs e) => SaveUi();
}
