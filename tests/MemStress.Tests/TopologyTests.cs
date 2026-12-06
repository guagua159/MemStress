using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// L3 拓扑枚举测试。
///
/// 这一层只验「读出来的数据自洽」，不验具体数值：拓扑随机器而变，
/// 断言写死「32 MiB × 16 线程」会让测试在别的机器上假红。
///
/// 自洽性判据：
/// ① 各域的逻辑处理器数之和 == Environment.ProcessorCount（除非跨 processor group）；
/// ② 同一个组内，不同域的掩码不能重叠（一个处理器不能属于两个 L3）；
/// ③ 枚举出的最小容量必须与 LastLevelCacheBytes() 一致（两者同源，不该打架）。
/// </summary>
public sealed class TopologyTests
{
    [Fact]
    public void L3Domains_AreSelfConsistent()
    {
        var domains = Native.L3Domains();
        if (domains.Length == 0)
        {
            // 虚拟机或未上报 L3 的 CPU 会走到这里。这不是缺陷——
            // 代码必须能如实返回空而不是编造一个拓扑。空拓扑时没有可断言的东西，
            // 交给 TopologySummary_NeverInventsData 验证「如实报告读不到」。
            // （这里曾写过 `Assert.True(LastLevelCacheBytes() == 0 || true)`，
            //   那是个恒为真的占位断言，等于没有断言。）
            return;
        }

        // ② 掩码不重叠（同组内）
        for (int i = 0; i < domains.Length; i++)
            for (int j = i + 1; j < domains.Length; j++)
            {
                if (domains[i].Group != domains[j].Group) continue;   // 不同组可以重合编号
                Assert.True((domains[i].Mask & domains[j].Mask) == 0,
                    $"域 {i} 与域 {j} 的掩码重叠：0x{domains[i].Mask:X} vs 0x{domains[j].Mask:X}");
            }

        // ① 线程数之和必须**等于**系统总数，不是「不超过」。
        // 变异测试的教训：只断言 `total <= ProcessorCount` 时，把 GroupMask 偏移
        // 从 +40 改成 +32 会让掩码读到 Reserved 区的垃圾（实测 0x1000000000000，
        // 只覆盖 1 个处理器），此时 total=1 既不超限、掩码也不为 0、不与别的域重叠——
        // 三条断言全部通过。改成等号后这种「读到了垃圾但非零」会被抓住。
        int total = domains.Sum(d => d.LogicalProcessorCount);
        Assert.Equal(Environment.ProcessorCount, total);

        // ③ 与 LastLevelCacheBytes 同源，必须一致
        long minDomain = domains.Min(d => d.Size);
        Assert.Equal(Native.LastLevelCacheBytes(), minDomain);
    }

    [Fact]
    public void EveryDomain_HasPositiveSizeAndAtLeastOneProcessor()
    {
        foreach (var d in Native.L3Domains())
        {
            Assert.True(d.Size > 0, "L3 域容量必须为正");
            // 这条是变异测试补上的：把 GroupMask 的偏移从 +40 改成 +32（第一版探测时
            // 我算错的那个值）后，掩码读出来是 0——而「掩码为 0」既不与别的域重叠、
            // 线程数之和也不超限，于是 L3Domains_AreSelfConsistent 全部通过。
            // 零掩码意味着「这个域不覆盖任何处理器」，是结构解析错误的直接证据，
            // 必须单独断言。
            Assert.True(d.Mask != 0,
                $"L3 域的掩码为 0（组 {d.Group}）：结构偏移解析错误，GroupMask 应在 +40 而非 +32");
            Assert.True(d.LogicalProcessorCount > 0, "L3 域至少覆盖一个逻辑处理器");
        }
    }

    /// <summary>
    /// 摘要必须如实反映「读不到」的情况，不能在空拓扑时返回看似正常的文本。
    /// 这是红线 2（测不到就说测不到）在拓扑这一层的落地。
    /// </summary>
    [Fact]
    public void TopologySummary_NeverInventsData()
    {
        string s = Native.TopologySummary();
        Assert.False(string.IsNullOrWhiteSpace(s));
        if (Native.L3Domains().Length == 0)
            Assert.Contains("未读到", s);
        else
            Assert.Contains("L3 实例", s);
    }

    /// <summary>采集的机器信息里必须带拓扑字段，报告表格才能展示它。</summary>
    [Fact]
    public void SystemInfo_IncludesL3Domains()
    {
        var info = SystemInfo.Collect(skipSlow: true);
        Assert.NotNull(info["l3Domains"]);
        Assert.False(string.IsNullOrWhiteSpace(info["l3Domains"]!.ToString()));
    }
}
