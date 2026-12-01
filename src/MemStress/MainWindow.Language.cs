using System.Windows;
using System.Windows.Controls;
using MemStress.Core;

namespace MemStress;

/// <summary>
/// 界面语言切换。语言包用 ResourceDictionary + DynamicResource 实现
/// （理由见 <see cref="UiLanguage"/>），所以切换是替换一本合并字典，
/// 所有 {DynamicResource} 引用自动刷新——不用重建窗口。
///
/// 不能重建窗口：MainWindow 持有压测引擎、日志句柄、WHEA 监控与外部进程登记表，
/// 重建等于把正在跑的测试连根拔掉。
/// </summary>
public partial class MainWindow
{
    /// <summary>正在由程序设置语言下拉框。避免 SelectionChanged 把程序赋值当成用户选择。</summary>
    private bool _suppressLanguageEvent;

    /// <summary>
    /// 把下拉框指到当前语言。启动时与手动切换后都调用。
    /// 语言名固定写「中文 / English」，不随界面语言翻译——
    /// 界面变成英文后，用户仍能认出「中文」这一项。
    /// </summary>
    private void SyncLanguageBox()
    {
        _suppressLanguageEvent = true;
        try
        {
            LanguageBox.SelectedIndex = UiLanguage.IsChinese ? 0 : 1;
        }
        finally { _suppressLanguageEvent = false; }
    }

    private void LanguageBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressLanguageEvent) return;

        string lang = (LanguageBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "en";
        if (lang == UiLanguage.Current) return;

        UiLanguage.Apply(lang);
        UiLanguage.SavePreference(lang);

        // 切换后有些字符串是代码里 set 的，不是 DynamicResource，必须重刷：
        // 状态栏、内存占用标签、模式说明、块大小提示、时长模式提示。
        RefreshRuntimeStrings();
    }

    /// <summary>
    /// 重刷「由代码写入、不是 DynamicResource 绑定」的文本。
    ///
    /// 为什么需要：XAML 里能用 {DynamicResource} 的都已自动刷新；
    /// 但下面这些是运行时按数据拼出来的（含数字、含硬件信息），只能重新算一遍。
    /// 漏掉任何一个，切换语言后界面上就会留着一句上一个语言的句子。
    /// </summary>
    private void RefreshRuntimeStrings()
    {
        MemPercentSlider_ValueChanged(MemPercentSlider, new RoutedPropertyChangedEventArgs<double>(
            MemPercentSlider.Value, MemPercentSlider.Value));

        // 时长/轮数的提示句随模式变化，:由 ApplyDurationMode 统一写。
        ApplyDurationMode();

        // 块大小提示含硬件数据（核数、L3、块数），重新生成。
        if (_systemInfo != null) ApplyChunkRecommendation();

        // 模式说明随档位变化。
        UpdatePatternText();

        // 机器信息与分配状态是数据拼的，重新渲染。
        if (_systemInfo is { } info)
        {
            MachineText.Text =
                UiLanguage.L("Label.MachineDetail", info["cpu"], info["physicalCores"], info["cpuThreads"]) + "\n" +
                UiLanguage.L("Label.MainboardDetail", info["mainboard"], info["bios"]) + "\n" +
                UiLanguage.L("Label.MemoryDetail", info["totalPhysicalMiB"], info["availablePhysicalMiB"]) + "\n" +
                UiLanguage.L("Label.PageDetail", info["largePageMinimumKB"], info["numaNodes"]);
        }
        LogDirText.Text = UiLanguage.L("Label.LogRoot") + $": {AppPaths.LogsRoot}";
    }

    /// <summary>取字符串的短别名，带默认值兜底（键漏配时至少显示 fallback 而非 !key!）。</summary>
    private static string T(string key, string fallback)
    {
        string v = UiLanguage.L(key);
        return v.StartsWith('!') ? fallback : v;
    }

    /// <summary>启动时检测到的「上次异常结束」的会话。存下来供报告引用——
    /// 报告生成时不应重新扫目录，否则长会话结束后会报出本次自己。</summary>
    private Heartbeat.Beat? _previousSession;
    private string _previousSessionDir = "";

    /// <summary>
    /// 启动时检查上次是否非正常结束，若有则在状态栏与日志里说明。
    ///
    /// **只陈述事实，不推断原因**。「异常结束」可能是蓝屏、断电、用户强杀、
    /// 甚至上一次是本功能的旧版本（没有心跳文件）。所以文案用「异常结束」，
    /// 绝不能说「上次崩溃了」。
    /// </summary>
    private void CheckUnfinishedSession()
    {
        var found = Heartbeat.FindUnfinished(AppPaths.LogsRoot);
        if (found is not { } f) return;

        _previousSession = f.Last;
        _previousSessionDir = f.SessionDir;

        string when = f.Last.Time == default
            ? UiLanguage.L("Heartbeat.UnknownTime")
            : f.Last.Time.ToString("yyyy-MM-dd HH:mm:ss");

        string where = f.Last.Pattern.Length == 0
            ? UiLanguage.L("Heartbeat.UnknownPlace")
            : UiLanguage.L("Heartbeat.Place", f.Last.Pattern, f.Last.BlockIndex, StateText(f.Last.State));

        UnfinishedText.Text = UiLanguage.L("Heartbeat.Banner", when, where);
        UnfinishedBanner.Visibility = Visibility.Visible;
        AppendLog($"[上次会话] {when} {where}");
    }

    private static string StateText(Heartbeat.State s) => s switch
    {
        Heartbeat.State.Settling => UiLanguage.L("Heartbeat.StateSettling"),
        Heartbeat.State.Verifying => UiLanguage.L("Heartbeat.StateVerifying"),
        _ => UiLanguage.L("Heartbeat.StateRunning")
    };

    private void DismissUnfinishedBanner_Click(object sender, RoutedEventArgs e) =>
        UnfinishedBanner.Visibility = Visibility.Collapsed;
}
