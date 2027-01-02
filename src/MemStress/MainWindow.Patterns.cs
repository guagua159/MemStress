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

    /// <summary>
    /// 已排队了一个延迟同步。延迟期间用户若自己动了勾选框，
    /// 就取消那个待执行的同步——否则它会把用户的改动覆盖掉。
    /// </summary>
    private bool _pendingSync;

    /// <summary>
    /// 安排一次延迟同步（等 ItemsControl 的容器生成后再刷勾选状态）。
    /// </summary>
    private void ScheduleSync()
    {
        _pendingSync = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_pendingSync) return;   // 期间用户改过勾选，跳过
            _pendingSync = false;
            SyncPatternChecks();
        }), System.Windows.Threading.DispatcherPriority.ContextIdle);
    }

    /// <summary>模式勾选区初始化。必须在 <c>_uiReady = true</c> 之后调用。</summary>
    private void InitPatternList()
    {
        var items = new ObservableCollection<PatternItem>();
        // 顺序与报告、说明卡片、执行顺序一致按 TestOptions.AllPatterns（Retention 固定排最后独立位）。
        foreach (string name in TestOptions.AllPatterns)
        {
            PatternKind k = Patterns.Parse(name);
            // 勾选框只显示短名，完整说明留给下方的「测试模式说明」区。
            // 文案不固化在构造时——见 PatternItem.Title 的说明（切语言要跟着变）。
            items.Add(new PatternItem(Patterns.Name(k)));
        }
        PatternList.ItemsSource = items;

        // 事件在设置 IsChecked 时会触发，用这个标志挡掉——
        // 否则初始化过程会被当成「用户手动改」，档位就错了。
        _suppressPatternEvent = true;
        try
        {
            var profile = (StressProfile)Math.Max(0, ProfileBox.SelectedIndex);
            ApplyProfilePatterns(profile);
            UpdatePatternVisibility(profile);
        }
        finally { _suppressPatternEvent = false; }

        // ItemsControl 的容器在 Loaded 之后才生成，此刻同步一个都找不到。
        // 排到 dispatcher 队列末尾再同步一次——那时已是首帧之后，容器已就绪。
        ScheduleSync();
    }

    /// <summary>
    /// 按档位设置勾选组合。
    /// 「快速」3 种、「彻底」全部 9 种、「自定义」保持当前勾选不变。
    /// </summary>
    private void ApplyProfilePatterns(StressProfile profile)
    {
        switch (profile)
        {
            case StressProfile.Quick:
                _checkedPatterns.Clear();
                foreach (var p in TestOptions.QuickPatterns)
                    _checkedPatterns.Add(p);
                break;
            case StressProfile.Thorough:
                _checkedPatterns.Clear();
                foreach (var p in TestOptions.AllPatterns) _checkedPatterns.Add(p);
                break;
            case StressProfile.Custom:
                // 自定义档**保持当前勾选不变**——所以这里不能先 Clear。
                // （早先 Clear 写在 switch 之前，导致「保持不变」从不生效：
                //  从「快速筛查」切到「自定义」时勾选被清空，用户以为设置丢了。）
                //
                // 若一个都没勾，引擎会报错而不是回退到全部模式（2026-12-06 改，
                // 见 TestOptions.Patterns）。界面侧则由 ValidateBeforeStart 弹窗拦住。
                break;
        }
        SyncPatternChecks();
        // 勾选组合变了，可能含/不含 Retention → 静置时长可见性随之改变。
        UpdateRetentionVisibility();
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

        // 用户已经动了勾选，之前排队的延迟同步不能再执行——
        // 它会把用户的改动覆盖回旧状态。
        _pendingSync = false;

        // 勾了/取消了「保留时间」→ 静置时长的可见性随之改变。
        UpdateRetentionVisibility();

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
        else
        {
            // 切到自定义：勾选组合保持不变，但要把它刷到界面上——
            // 否则勾选框还停留在上一个档位刚设好的状态，与内部记录不一致。
            //
            // 但此刻面板刚展开，ItemsControl 的容器还没生成，
            // ContainerFromItem 全返回 null，SyncPatternChecks 一个都找不到。
            // 所以排到 dispatcher 队列末尾再刷——那时布局已完成、容器已就绪。
            ScheduleSync();
        }
        UpdatePatternVisibility(profile);
        UpdatePatternText();
        SaveUi();
    }

    /// <summary>
    /// 按档位显示或隐藏模式勾选区。
    ///
    /// 只有「自定义」档才暴露勾选框：其它档已经用档位名说明了跑哪几种模式，
    /// 再摆一排勾选框是冗余，还会让用户以为「这些勾选框没勾满所以少跑了几个」。
    /// 非自定义档时改用一行摘要列出该档包含哪些模式——信息不丢，但不再占版面。
    /// </summary>
    private void UpdatePatternVisibility(StressProfile profile)
    {
        bool custom = profile == StressProfile.Custom;
        PatternPanel.Visibility = custom ? Visibility.Visible : Visibility.Collapsed;
        PatternSummary.Visibility = custom ? Visibility.Collapsed : Visibility.Visible;
        UpdateRetentionVisibility();
    }

    /// <summary>
    /// 静置时长只在**会跑保留时间测试**时显示。
    ///
    /// 判定依据是「勾选组合里有没有 Retention」，不是「档位是不是自定义」——
    /// 「彻底」档也含 Retention，那个档位下静置时长同样要能调。
    ///
    /// 位置（2026-12-06）：在「测试模式」勾选区的**下面**，但不在 <c>PatternPanel</c> 里面。
    /// 之前它放在档位下方，与「测试强度」标题相邻，读起来像是强度档的一个参数——
    /// 其实它是 Retention 这个具体模式的参数，放在模式列表正下方才对得上语境。
    /// 放在 <c>PatternPanel</c> 之外是必须的：那个面板只在自定义档显示，而静置时长
    /// 在「彻底」档也要能调（那里同样含 Retention）。
    /// </summary>
    private void UpdateRetentionVisibility()
    {
        if (RetentionPanel == null) return;
        bool uses = _checkedPatterns.Contains("Retention");
        RetentionPanel.Visibility = uses ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 界面语言切换后刷新模式勾选区的文案。
    ///
    /// 勾选框的文字是代码生成的（不是 XAML 里的 DynamicResource），语言包替换不会自动刷新它们——
    /// 不调这里就会出现「中文界面显示英文模式名、英文界面显示中文模式名」。
    /// </summary>
    private void RefreshPatternListLanguage()
    {
        if (PatternList?.ItemsSource is not System.Collections.IEnumerable list) return;
        foreach (var item in list)
            if (item is PatternItem pi) pi.RefreshLanguage();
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
    private void RestorePatternChecks(string[] saved, int fallbackProfileIndex)
    {
        var profile = (StressProfile)Math.Clamp(fallbackProfileIndex, 0, 2);
        if (saved == null || saved.Length == 0)
        {
            // 没有勾选记录（首次运行、或偏好来自旧版本）：按档位兜底。
            //
            // **必须同时设 ProfileBox.SelectedIndex**：否则下拉框停在 XAML 默认的
            // 「快速筛查」，而下面的勾选区按 profile（可能是「自定义」）显示——
            // 用户会看到「档位写着快速筛查、下面却摆着一排自定义勾选框」的矛盾状态。
            // （实测：偏好里 profileIndex=2 而 patterns=[] 时就是这个现象；
            //   那份偏好是「取消全部勾选」时存下来的。）
            ApplyProfilePatterns(profile);
            SetProfileIndex(profile);
            UpdatePatternVisibility(profile);
            return;
        }
        _checkedPatterns.Clear();
        foreach (var p in saved)
            if (TestOptions.AllPatterns.Contains(p)) _checkedPatterns.Add(p);
        if (_checkedPatterns.Count == 0)
        {
            ApplyProfilePatterns(profile);
            SetProfileIndex(profile);
            UpdatePatternVisibility(profile);
            return;
        }
        SyncPatternChecks();
        UpdateRetentionVisibility();

        // 恢复的组合若正好等于某个预设档位，就显示那个档位而不是一律「自定义」——
        // 用户上次用的是「快速筛查」，重启后不该看到「自定义」这种让人以为
        // 自己的设置没被记住的标签。
        var matched = MatchProfile();
        SetProfileIndex(matched);
        UpdatePatternVisibility(matched);
    }

    /// <summary>
    /// 设置档位下拉框，且不触发「档位切换」的副作用（不重写勾选组合）。
    ///
    /// 用 <c>_suppressPatternEvent</c> 挡掉 SelectionChanged 里的
    /// <c>ApplyProfilePatterns</c>——那个方法会**覆盖**当前勾选组合，
    /// 而这里只是想改下拉框显示的值（勾选已经由调用方设好了）。
    ///
    /// 不设下拉框会造成「下拉框显示的档位」与「下面勾选区是否可见」不一致：
    /// 用户看到「快速筛查」却摊着一排自定义勾选框。
    /// </summary>
    private void SetProfileIndex(StressProfile profile)
    {
        _suppressPatternEvent = true;
        try { ProfileBox.SelectedIndex = (int)profile; }
        finally { _suppressPatternEvent = false; }
    }

    /// <summary>
    /// 当前勾选组合对应哪个档位。完全匹配某个预设就返回那个；否则是「自定义」。
    /// 「彻底」匹配全部 9 种——注意自定义也可能正好勾满 9 种，那它与「彻底」无差别，
    /// 显示「彻底」更准确。
    /// </summary>
    private StressProfile MatchProfile()
    {
        var cur = CheckedPatterns();
        // 预设组合取 TestOptions 的共享列表，不再为此临时构造一个 TestOptions——
        // 列表本身一份，比较逻辑不变（长度 + 排序后逐项相等）。
        foreach (var profile in new[] { StressProfile.Quick, StressProfile.Thorough })
        {
            var preset = profile == StressProfile.Quick
                ? TestOptions.QuickPatterns
                : TestOptions.AllPatterns;
            if (preset.Length == cur.Length && preset.OrderBy(x => x).SequenceEqual(cur.OrderBy(x => x)))
                return profile;
        }
        return StressProfile.Custom;
    }
}
