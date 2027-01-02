namespace MemStress.Core;

/// <summary>
/// 故障类型。每种对应真实的 DRAM / IMC 失效模式，依据见各类注释中的 URL。
///
/// 分类学依据：[Memory Fault Models, Complete: From Stuck-At to NPSF](https://www.vlsi.kr/en/memory-fault-models-mbist-matrix-en/)
/// 给出的经典集合是 stuck-at / transition / address decoder / 三类耦合故障（CFst、CFid、CFin）。
/// 本枚举在此基础上补充了总线、突发、间歇三类偏系统侧的失效。
/// </summary>
public enum FaultKind
{
    /// <summary>单字节取反（原有行为，保留兼容）。</summary>
    ByteFlip,
    /// <summary>固定位：某一位恒为 0 或恒为 1。</summary>
    StuckAt,
    /// <summary>单比特翻转：一次读回时某一位取反。</summary>
    BitFlip,
    /// <summary>数据总线 lane 故障：整个 64 位 beat 中同一条 lane 出错。</summary>
    BusLane,
    /// <summary>地址译码故障：写入 A 却出现在 B（别名）。</summary>
    AddressAlias,
    /// <summary>方向性相邻单元耦合：只在邻居为 1 时把目标位拉偏。</summary>
    Coupling,
    /// <summary>整行故障：同一 word-line 上连续一段一起坏。</summary>
    RowStripe,
    /// <summary>多比特突发：连续 8–32 字节同时损坏。</summary>
    Burst,
    /// <summary>间歇性：随机时刻才出现，模拟时序临界。</summary>
    Intermittent
}
