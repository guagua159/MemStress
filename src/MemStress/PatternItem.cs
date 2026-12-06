using System.ComponentModel;
using System.Runtime.CompilerServices;
using MemStress.Core;

namespace MemStress;

/// <summary>
/// 「测试模式」勾选区的一项。
///
/// 为什么要自己一个类而不是直接用字符串：勾选框要显示**中文说明**（模式名 + 它压什么），
/// 而存进 <see cref="TestOptions.CustomPatterns"/> 的必须是**英文标识符**
/// （MovingInversion 等，与 Patterns 枚举对应）。两者不能是同一个字符串。
/// </summary>
public sealed class PatternItem : INotifyPropertyChanged
{
    /// <summary>
    /// 界面语言变了就发通知，让 WPF 重新读 <see cref="Title"/> / <see cref="Description"/>。
    ///
    /// 这两个属性按当前语言现算（不缓存），但 WPF 的绑定**不会**因为普通属性变了就刷新——
    /// 它只在对象发出 PropertyChanged 时才重新取值。所以切语言后必须由
    /// <c>RefreshRuntimeStrings</c> 调用 <see cref="RefreshLanguage"/>。
    /// </summary>
    public event PropertyChangedEventHandler? PropertyChanged;

    /// <summary>语言切换后调用：通知 UI 重新读取本地化文案。</summary>
    public void RefreshLanguage()
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Title)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Description)));
    }

    /// <summary>模式标识符（英文），与 <see cref="PatternKind"/> 的枚举名一致。</summary>
    public string Name { get; }

    /// <summary>
    /// 勾选框上显示的文字：**只有模式名**，不含说明。
    ///
    /// 为什么不给完整说明：参数栏只有 330px 宽，说明文字有 60~76 字，
    /// 放进勾选框会被裁掉一半（「移动反转：走到哪先校验该位置再写补码，正…」），
    /// 读到的都是残句。完整说明在下方「测试模式说明」区按勾选状态列出。
    ///
    /// **不缓存**：每次读取都按当前界面语言现算。早先把本地化文案在构造时固化，
    /// 结果切换语言后勾选框仍显示旧语言（中文界面显示英文、英文界面显示中文）。
    /// XAML 里那些用 DynamicResource 绑定的文案会随语言包替换自动刷新，
    /// 这里这些是代码生成的，必须自己跟着变——否则同一个界面里两种语言并存。
    /// </summary>
    public string Title => Patterns.ShortName(Kind);

    /// <summary>模式种类。由 <see cref="Name"/> 推出（名称与枚举名一致）。</summary>
    public PatternKind Kind { get; }

    /// <summary>说明文字（下方「测试模式说明」区用）。同样不缓存。</summary>
    public string Description => Patterns.Description(Kind);

    public PatternItem(string name)
    {
        Name = name;
        Kind = Patterns.Parse(name);
    }
}
