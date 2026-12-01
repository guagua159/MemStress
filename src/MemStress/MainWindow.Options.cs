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
            Profile = (StressProfile)ProfileBox.SelectedIndex
        };
    }

    /// <summary>
    /// 同步轮数与时长的互斥状态。
    ///
    /// 规则：
    /// - 轮数 &gt; 0 → 时长框置灰并归零；
    /// - 轮数 == 0 → 时长框可填；若时长也为 0，填入默认值（否则引擎会按 0 秒立即结束）。
    ///
    /// <paramref name="fromPasses"/> 表示这次是被轮数框的变化触发的，
    /// 用来决定提示文案说「按轮数运行」还是「按时长运行」。
    /// </summary>
    private void SyncDurationMode(bool fromPasses)
    {
        if (_syncingDuration) return;
        _syncingDuration = true;
        try
        {
            bool byPasses = int.TryParse(PassesBox.Text.Trim(), out int passes) && passes > 0;

            if (byPasses)
            {
                // 按轮数：时长框置灰并归零，用户看得见「它不参与」。
                if (DurationBox.Text.Trim() != "0")
                {
                    _suppressDurationTouch = true;
                    try { DurationBox.Text = "0"; }
                    finally { _suppressDurationTouch = false; }
                }
                DurationBox.IsEnabled = false;
                DurationModeHint.Text = "按轮数运行；轮数填 0 可改为按时长。";
            }
            else
            {
                DurationBox.IsEnabled = true;
                // 刚切到时长模式且时长还是 0：填默认值，否则引擎按 0 秒立刻结束。
                if (!double.TryParse(DurationBox.Text.Trim(), out double h) || h <= 0)
                {
                    _suppressDurationTouch = true;
                    try { DurationBox.Text = $"{DefaultHours:F1}"; }
                    finally { _suppressDurationTouch = false; }
                }
                DurationModeHint.Text = "按时长运行；时长填 0 可改为按轮数。";
            }
        }
        finally { _syncingDuration = false; }
    }

    private void PassesBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady || _syncingDuration) return;
        SyncDurationMode(fromPasses: true);
    }

    /// <summary>
    /// 时长框的手动输入。用户把时长也填 0 时，两个框都是 0 —— 引擎会按 0 秒立即结束，
    /// 用户看到的是「点了开始但什么都没发生」。此时补回默认时长，避免落入这个死状态。
    /// 注意：这里不反向把轮数改成非零，因为「轮数 0」正是本次切换的入口。
    /// </summary>
    private void DurationBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!_uiReady || _syncingDuration || _suppressDurationTouch) return;

        string text = DurationBox.Text.Trim();
        bool zeroOrInvalid = !double.TryParse(text, out double h) || h <= 0;
        if (zeroOrInvalid)
        {
            _suppressDurationTouch = true;
            try { DurationBox.Text = $"{DefaultHours:F1}"; }
            finally { _suppressDurationTouch = false; }
            StatusText.Text = $"时长不能为 0，已按 {DefaultHours:F1} 小时计";
            AppendLog($"[时长] 时长输入「{text}」无效，已按 {DefaultHours} 小时计");
        }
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
