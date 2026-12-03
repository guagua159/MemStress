using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using MemStress.Core;

namespace MemStress;

/// <summary>
/// 「测试模式」勾选区的逻辑：建列表、档位联动、收集勾选结果。
///
/// **设计**：
/// - 档位（快速/彻底）只是**快捷设置**，选它们会把勾选框批量改成对应组合；
/// - 勾选框也始终可见——用户不必切到「自定义」才知道现在到底跑哪些模式；
/// - 一旦用户手动改过勾选，档位自动落到「自定义」（否则界面上显示的档位与实际跑的模式不符，
///   那是最容易误导人的一种不一致）。
///
/// 独立成文件是因为它有自己的状态（勾选集合、是否用户手改过），
/// 塞进 MainWindow.Options.cs 会让那个文件同时管三件事。
/// </summary>
public partial class MainWindow
{
    /// <summary>当前勾选的模式名集合（英文标识符）。</summary>
    private readonly HashSet<string> _checkedPatterns = new(StringComparer.Ordinal);

    /// <summary>程序批量改勾选时抑制事件。</summary>
    private bool _suppressPatternEvent;

    /// <summary>模式勾选区初始化。必须在 <c>_uiReady = true</c> 之后调用。</summary>
    private void InitPatternList()
    {
        var items = new ObservableCollection<PatternItem>();
        foreach (PatternKind k in Enum.GetValues<PatternKind>())
        {
            // 勾选框只显示短名，完整说明留给下方的「测试模式说明」区。
            items.Add(new PatternItem(Patterns.Name(k), Patterns.ShortName(k), Patterns.Description(k)));
        }
        PatternList.ItemsSource = items;

        // 事件在设置 IsChecked 时会触发，用这个标志挡掉——
        // 否则初始化过程会被当成「用户手动改」，档位就错了。
        _suppressPatternEvent = true;
        try
        {
            ApplyProfilePatterns((StressProfile)Math.Max(0, ProfileBox.SelectedIndex));
        }
        finally { _suppressPatternEvent = false; }

        // ItemsControl 的容器在 Loaded 之后才生成，此刻同步一个都找不到。
        // 排到 dispatcher 队列末尾再同步一次——那时已是首帧之后，容器已就绪。
        Dispatcher.BeginInvoke(new Action(SyncPatternChecks),
            System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    /// <summary>
    /// 按档位设置勾选组合。
    /// 「快速」3 种、「彻底」全部 8 种、「自定义」保持当前勾选不变。
    /// </summary>
    private void ApplyProfilePatterns(StressProfile profile)
    {
        _checkedPatterns.Clear();
        switch (profile)
        {
            case StressProfile.Quick:
                foreach (var p in new[] { "MovingInversion", "AddressAsData", "RandomFill" })
                    _checkedPatterns.Add(p);
                break;
            case StressProfile.Thorough:
                foreach (var p in TestOptions.AllPatterns) _checkedPatterns.Add(p);
                break;
            case StressProfile.Custom:
                // 自定义档不预置任何东西——保持用户上次的勾选。
                // 若一个都没勾，引擎会回退到全部模式（见 TestOptions.Patterns）。
                break;
        }
        SyncPatternChecks();
    }

    /// <summary>把勾选状态写回界面上的勾选框（不触发事件）。</summary>
    private void SyncPatternChecks()
    {
        if (PatternList == null) return;
        _suppressPatternEvent = true;
        try
        {
            foreach (var chk in FindCheckBoxes(PatternList))
            {
                string? tag = chk.Tag as string;
                chk.IsChecked = tag != null && _checkedPatterns.Contains(tag);
            }
        }
        finally { _suppressPatternEvent = false; }
    }

    /// <summary>
    /// 找出勾选区里的所有 CheckBox。
    ///
    /// **为什么不用 VisualTreeHelper**：那要等模板展开、容器生成之后才能找到子控件，
    /// 而 InitPatternList 是在 Loaded 里调用的，此时 ItemsControl 刚设好 ItemsSource，
    /// 视觉树里还没有勾选框——结果一个都找不到，勾选状态同步全落空
    /// （实测：档位显示「快速筛查」，8 个勾选框却全是未勾）。
    ///
    /// 现在用 ItemContainerGenerator 生成容器，再从容器里取 CheckBox，
    /// 它不依赖模板是否已展开。
    /// </summary>
    private static IEnumerable<CheckBox> FindCheckBoxes(ItemsControl list)
    {
        var gen = list.ItemContainerGenerator;
        if (gen == null) yield break;

        foreach (var item in list.Items)
        {
            var container = gen.ContainerFromItem(item) as DependencyObject;
            if (container == null) continue;
            var chk = FindCheckBoxIn(container);
            if (chk != null) yield return chk;
        }
    }

    /// <summary>在容器（含其后代）里找第一个 CheckBox。</summary>
    private static CheckBox? FindCheckBoxIn(DependencyObject root)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is CheckBox cb) return cb;
            var found = FindCheckBoxIn(child);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>某个勾选框被用户改动。</summary>
    private void PatternCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressPatternEvent) return;
        if (sender is not CheckBox cb) return;

        string? tag = cb.Tag as string;
        if (string.IsNullOrEmpty(tag)) return;

        if (cb.IsChecked == true) _checkedPatterns.Add(tag);
        else _checkedPatterns.Remove(tag);

        // 手动改过就不再是任何预设档位——把档位切到「自定义」，
        // 让界面如实反映「现在是自定义组合」。
        if (ProfileBox.SelectedIndex != (int)StressProfile.Custom)
        {
            _suppressPatternEvent = true;
            try { ProfileBox.SelectedIndex = (int)StressProfile.Custom; }
            finally { _suppressPatternEvent = false; }
        }
        UpdatePatternText();
        SaveUi();
    }

    /// <summary>档位切换：把该档位的组合写进勾选框。</summary>
    private void ProfileBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (PatternList == null) return;   // InitializeComponent 期间
        if (_suppressPatternEvent) return;

        var profile = (StressProfile)Math.Max(0, ProfileBox.SelectedIndex);
        if (profile != StressProfile.Custom)
        {
            ApplyProfilePatterns(profile);
        }
        UpdatePatternText();
        SaveUi();
    }

    /// <summary>当前勾选的模式名列表（给 TestOptions 用）。</summary>
    private string[] CheckedPatterns()
    {
        var list = new List<string>();
        // 按 TestOptions.AllPatterns 的顺序输出，保证报告与日志里的顺序稳定。
        foreach (var p in TestOptions.AllPatterns)
            if (_checkedPatterns.Contains(p)) list.Add(p);
        return list.ToArray();
    }

    /// <summary>恢复偏好里的勾选组合。</summary>
    private void RestorePatternChecks(string[] saved)
    {
        if (saved == null || saved.Length == 0)
        {
            ApplyProfilePatterns((StressProfile)Math.Max(0, ProfileBox.SelectedIndex));
            return;
        }
        _checkedPatterns.Clear();
        foreach (var p in saved)
            if (TestOptions.AllPatterns.Contains(p)) _checkedPatterns.Add(p);
        if (_checkedPatterns.Count == 0)
        {
            ApplyProfilePatterns((StressProfile)Math.Max(0, ProfileBox.SelectedIndex));
            return;
        }
        SyncPatternChecks();
        // 勾选与预设档位不一致时，档位显示为「自定义」。
        _suppressPatternEvent = true;
        try { ProfileBox.SelectedIndex = (int)StressProfile.Custom; }
        finally { _suppressPatternEvent = false; }
    }
}
