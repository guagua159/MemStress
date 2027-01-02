namespace MemStress.Core;

public enum PatternKind
{
    MovingInversion,
    AddressAsData,
    RandomFill,
    BlockCopy,
    WalkingOnes,
    Checkerboard,
    ModuloX,
    /// <summary>
    /// 保留时间测试：写完 → 静置 N 秒不访问 → 回读校验。
    /// 抓的是「单元漏电 / 刷新不足」——现有 7 种模式全是写完立即回读，
    /// 电荷还没来得及泄漏，结构上测不到这一类故障。
    /// 必须显式选择，不进档位（见 <see cref="Patterns.All"/> 的注释）。
    /// </summary>
    Retention,
    /// <summary>随机寻址：按乱序缓存行置换访问，打破预取器与顺序行命中（含反向/第二乱序轨迹两段）。</summary>
    RandomAddr
}

/// <summary>
/// 测试模式的元数据。按四类故障模型组织：
/// 数据完整性（写非常量 pattern 后回读校验）、通用读写打满内存 I/O、
/// 块搬运（把测试块里外翻转、按奇偶条纹多趟搬运，破坏控制器对访问模式的自适应）、
/// 地址译码。本项目对应关系：MovingInversion/Checkerboard ≈ 通用读写，RandomFill ≈ 数据完整性，
/// AddressAsData 抓地址译码，BlockCopy ≈ 块搬运。所有模式都在本进程内做完整回读校验。
/// </summary>
public static class Patterns
{
    /// <summary>
    /// 「所有常规模式」（6 种）。**刻意不含 Retention，也不含 ModuloX**：
    /// Retention 会阻塞数分钟（静置），ModuloX 是专项重模式；若被常规数组自动选中，
    /// 普通测试会大幅变慢。需要包含全部常规与专项模式的列表（不含 Retention 的见 All）见 TestOptions.AllPatterns（Thorough 档）。
    /// </summary>
    public static readonly PatternKind[] All =
    {
        PatternKind.MovingInversion, PatternKind.AddressAsData, PatternKind.RandomFill,
        PatternKind.BlockCopy, PatternKind.WalkingOnes, PatternKind.Checkerboard
    };

    public static string Name(PatternKind k) => k switch
    {
        PatternKind.MovingInversion => "MovingInversion",
        PatternKind.AddressAsData => "AddressAsData",
        PatternKind.RandomFill => "RandomFill",
        PatternKind.BlockCopy => "BlockCopy",
        PatternKind.WalkingOnes => "WalkingOnes",
        PatternKind.Checkerboard => "Checkerboard",
        PatternKind.ModuloX => "ModuloX",
        PatternKind.Retention => "Retention",
        PatternKind.RandomAddr => "RandomAddr",
        _ => k.ToString()
    };

    /// <summary>
    /// 模式的短名（本地化）。用于勾选框——参数栏只有 330px 宽，
    /// 完整说明有 60~76 字，放进勾选框会被裁成残句。完整说明在下方「测试模式说明」区。
    /// </summary>
    public static string ShortName(PatternKind k)
    {
        string key = "Pattern.Name." + Name(k);
        string localized = UiLanguage.L(key);
        // 键漏配时退回英文标识符：至少是个能认的名字。
        return localized.StartsWith('!') ? Name(k) : localized;
    }

    /// <summary>
    /// 每个模式压什么，界面上直接展示，避免用户只看进度不懂含义。
    /// 随界面语言切换：这段文字在「测试模式说明」卡片里，是纯界面文案，
    /// 但它也会进报告——所以英文界面上跑出来的报告里，模式说明也是英文。
    /// </summary>
    public static string Description(PatternKind k)
    {
        string key = "Pattern.Desc." + Name(k);
        string localized = UiLanguage.L(key);
        // 键漏配时退回中文原文：Core 层不该因为少一条翻译就显示 "!key!"。
        return localized.StartsWith('!') ? DescriptionZh(k) : localized;
    }

    /// <summary>中文原文。作为 <see cref="Description"/> 的兜底，也是翻译时的对照基准。</summary>
    internal static string DescriptionZh(PatternKind k) => k switch
    {
        PatternKind.MovingInversion => "移动反转：走到哪先校验该位置再写补码，正反各一趟，压数据总线与写缓冲",
        PatternKind.AddressAsData => "地址即数据：把块内偏移写进内存再校验，专抓地址译码错误（错误会指出错在哪一行）",
        PatternKind.RandomFill => "随机填充：用种子生成随机字节流写入后整块比对，覆盖面最广，最慢",
        PatternKind.BlockCopy => "块间搬运：相邻块互为源和目的整块拷贝再校验，压内存控制器与缓存一致性",
        PatternKind.WalkingOnes => "走 1：单个比特位在字节内依次置位并覆盖整块，压位线故障与相邻位串扰",
        PatternKind.Checkerboard => "棋盘格：0x55/0xAA 交替填充并跑正反两种极性，抓方向性相邻单元耦合故障",
        PatternKind.ModuloX => "模 20 错位：写与读之间隔开整块遍历，绕开缓存与写缓冲的干扰，专抓移动反转漏掉的错误",
        PatternKind.Retention => "保留时间：写完静置一段时间再回读，专抓单元漏电与刷新不足（其余模式都是写完立即读，测不到这一类）",
        PatternKind.RandomAddr => "随机寻址：以缓存行为单位打乱地址访问顺序再逐行校验，打断硬件预取与顺序行命中，专压页冲突与控制器调度余量",
        _ => ""
    };

    /// <summary>严格解析：既要是合法枚举名（大小写不敏感），也必须落在已定义枚举值内。</summary>
    public static bool TryParse(string? name, out PatternKind kind) =>
        Enum.TryParse<PatternKind>(name, true, out kind) && Enum.IsDefined(kind);

    /// <summary>
    /// 严格解析模式名：未知名字或未定义枚举值（如 --pattern 99）抛 <see cref="ArgumentException"/>。
    /// 原先静默回退 MovingInversion、且数字串可解析成未定义枚举值，导致 0 内存读写却计满字节 PASS。
    /// </summary>
    public static PatternKind Parse(string name) =>
        TryParse(name, out var k) ? k : throw new ArgumentException($"未知测试模式：{name}", nameof(name));
}
