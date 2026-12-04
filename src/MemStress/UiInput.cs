using System.Windows.Controls;

namespace MemStress;

/// <summary>
/// 参数区数字输入框的统一解析原语：解析失败回退默认值，成功后夹到范围。
///
/// 此前「TryParse + 夹取」在 BuildOptions、NumericBox_KeyDown、SaveUi 三处各写一份，
/// 范围常量跟着散落。合并后范围只写在 <see cref="MainWindow.NumericRange"/>，
/// 本类只提供解析动作，不含任何 UI 状态（不写状态栏、不落盘）。
///
/// 注意 SaveUi 有意不同：它只做 Math.Max(0, …) 不夹上限——写入从宽、读取有校验，
/// 那是持久化层的取舍，不属于这里，也不在此统一。
/// </summary>
internal static class UiInput
{
    /// <summary>解析失败回退默认值，不做任何夹取。</summary>
    public static int ParseInt(TextBox box, int fallback) =>
        int.TryParse(box.Text.Trim(), out int v) ? v : fallback;

    /// <summary>只夹下限（轮数这类没有上限语义的框）。回退值同样过下限。</summary>
    public static int ParseInt(TextBox box, int fallback, int min) =>
        Math.Max(min, ParseInt(box, fallback));

    /// <summary>夹到 [min, max]。范围外的回退值同样被夹住，与旧 Math.Clamp 行为一致。</summary>
    public static int ParseInt(TextBox box, int fallback, int min, int max)
    {
        int v = int.TryParse(box.Text.Trim(), out int parsed) ? parsed : fallback;
        return v < min ? min : (v > max ? max : v);
    }
}
