using MemStress.Core;

namespace MemStress;

/// <summary>
/// 「测试模式」勾选区的一项。
///
/// 为什么要自己一个类而不是直接用字符串：勾选框要显示**中文说明**（模式名 + 它压什么），
/// 而存进 <see cref="TestOptions.CustomPatterns"/> 的必须是**英文标识符**
/// （MovingInversion 等，与 Patterns 枚举对应）。两者不能是同一个字符串。
/// </summary>
public sealed class PatternItem
{
    /// <summary>模式标识符（英文），与 <see cref="PatternKind"/> 的枚举名一致。</summary>
    public string Name { get; }

    /// <summary>
    /// 勾选框上显示的文字：**只有模式名**，不含说明。
    ///
    /// 为什么不给完整说明：参数栏只有 330px 宽，说明文字有 60~76 字，
    /// 放进勾选框会被裁掉一半（「移动反转：走到哪先校验该位置再写补码，正…」），
    /// 读到的都是残句。完整说明在下方「测试模式说明」区按勾选状态列出。
    /// </summary>
    public string Title { get; }

    /// <summary>说明文字（下方「测试模式说明」区用）。</summary>
    public string Description { get; }

    public PatternItem(string name, string title, string description)
    {
        Name = name;
        Title = title;
        Description = description;
    }
}
