using System.Windows;
using System.Windows.Controls;

namespace MemStress;

/// <summary>
/// 参数区设置的跨进程持久化：保存、恢复、以及「哪个控件变化时该保存」的接线。
///
/// 从 MainWindow.Options.cs 拆出（审计 M3，2026-12-02）：Options 原本 566 行，混了参数收集、
/// 轮数/时长状态机、偏好持久化、键盘处理四件事——G2/S1/S2 三个缺陷都在同一个文件里，
/// 说明它的职责边界已经模糊。本分片只管「把界面状态写盘 / 从盘读回」，
/// 不碰 BuildOptions 与 CommitDuration 的语义。
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// 记住用户提交的时长。只在 CommitDuration 成功提交后调用，
    /// 编辑中途（TextChanged）不写盘——那会把半截输入也存下来。
    /// </summary>
    private static void SaveTiming(string minutes)
    {
        var p = TimingPreference.Load();
        p.Minutes = minutes;
        p.Save();
    }

    /// <summary>
    /// 启动时把上次的时长填回界面。必须在 <c>_uiReady = true</c> 之后调用。
    /// 恢复的值要过一遍合法化，不能盲信偏好文件（手改过的 JSON 或旧版本范围）。
    /// </summary>
    private void RestoreTiming()
    {
        var p = TimingPreference.Load();
        // 时长必须是合法整数且落在 [MinMinutes, MaxMinutes]，否则退回默认。
        DurationBox.Text = TimingPreference.IsValidMinutes(p.Minutes) ? p.Minutes : DefaultMinutes.ToString();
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

        ThreadsBox.Text = p.Threads.ToString();
        StopOnErrorsBox.Text = p.StopOnErrors.ToString();

        // 静置秒数要恢复（它是 Retention 模式的参数，用户可能特意调过）。
        RetentionBox.Text = p.RetentionSeconds.ToString();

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
            // 存「实际匹配到的档位」而不是下拉框当前值。
            //
            // 两者在「自定义」档且一个都没勾时不同：下拉框会被切到「自定义」，
            // 但勾选组合为空。下次启动时 RestorePatternChecks 走「patterns 为空」的兜底路径，
            // 用 profileIndex 决定显示哪个档——若那里存的是「自定义」，就会出现
            // 「下拉框写着快速筛查、下面却摊着一排自定义勾选框」的矛盾状态
            // （实测：取消全部勾选后存盘，重启即复现）。
            //
            // 存 MatchProfile() 的结果：它按**实际勾选组合**判定档位，
            // 组合为空时返回 Custom，而空组合的兜底路径会按 profileIndex 重新选档。
            ProfileIndex = (int)MatchProfile(),
            // 存勾选的模式列表而不只是档位：档位只是快捷设置，
            // 用户手动改过勾选后，档位会变成「自定义」，只存档位就丢了具体组合。
            Patterns = CheckedPatterns(),
            Threads = int.TryParse(ThreadsBox.Text.Trim(), out int t) ? Math.Max(0, t) : 0,
            StopOnErrors = int.TryParse(StopOnErrorsBox.Text.Trim(), out int s) ? Math.Max(0, s) : 0,
            RetentionSeconds = int.TryParse(RetentionBox.Text.Trim(), out int rs)
                ? Math.Clamp(rs, StressEngine.RetentionMinSeconds, StressEngine.RetentionMaxSeconds)
                : 300,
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
