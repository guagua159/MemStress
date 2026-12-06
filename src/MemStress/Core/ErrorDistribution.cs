namespace MemStress.Core;

/// <summary>
/// 错误空间分布分析：把「一堆地址」变成一句可行动的诊断。
///
/// **为什么需要**：错误明细表列 200 行地址，用户看不出「这是一个坏页」
/// 还是「整个内存控制器都不稳」。这两者的处置方式完全不同：前者可以定位并隔离，
/// 后者要降频/加电压。
///
/// **它只能回答什么**（本文件刻意不越界）：
/// <list type="bullet">
/// <item>错误是否集中在少数几个 4 KiB 页 → 疑似少数坏单元，可定位。</item>
/// <item>错误是否散布在整个地址空间 → 疑似控制器 / 时序问题，不是某根条坏了。</item>
/// <item>错误集中在哪些块、哪些模式 → 缩小复现范围。</item>
/// </list>
///
/// **它不能回答什么**（写进报告里，避免用户过度解读）：
/// <list type="bullet">
/// <item>**哪根内存条坏了**。虚拟地址到 DIMM 的映射需要物理地址 + SMBIOS 交织几何，
/// 本工具目前拿不到物理地址（见 WinRing0/PawnIO 调研）。</item>
/// <item>**是否行锤（RowHammer）敏感**。DRAM 行几何取决于内存控制器，
/// 虚拟地址相邻不等于物理相邻——同一个物理坏页可能被映射到多个互不相邻的虚拟页。</item>
/// <item>**未检出率的置信上界**。Clopper-Pearson 在 k=0 时是解析解
/// <c>1 - α^(1/N)</c>，但内存测试的 N（读写字节数）量级在 1e9–1e13，
/// 算出来的上界约 3e-11，写进报告只会误导（看起来像「几乎不可能有问题」，
/// 而实际含义只是「跑得久」）。所以刻意不做这个统计量。</item>
/// </list>
///
/// **纯报告期计算**：只在生成报告时跑，不在压测热路径里调用任何东西。
/// </summary>
public static class ErrorDistribution
{
    /// <summary>页大小（4 KiB）。聚类粒度用页而不是缓存行：坏页是常见故障单元。</summary>
    private const long PageSize = 4096;

    public sealed class Result
    {
        /// <summary>分析的错误条数（受调用方给的列表长度限制）。</summary>
        public int Total { get; init; }
        /// <summary>涉及的不同页数。</summary>
        public int DistinctPages { get; init; }
        /// <summary>涉及的不同块数。</summary>
        public int DistinctBlocks { get; init; }
        /// <summary>涉及的不同模式数。</summary>
        public int DistinctPatterns { get; init; }
        /// <summary>错误最集中的页：页号与该页的错误数。</summary>
        public (long Page, int Count)? HottestPage { get; init; }
        /// <summary>错误最多的块。</summary>
        public (int Block, int Count)? HottestBlock { get; init; }
        /// <summary>
        /// 分布形态：<see cref="Shape.FewPages"/>（集中在少数页）、
        /// <see cref="Shape.Scattered"/>（散布）、<see cref="Shape.SinglePage"/>（全在一个页）。
        /// </summary>
        public Shape Distribution { get; init; }
        /// <summary>错误最多的模式。</summary>
        public (string Pattern, int Count)? HottestPattern { get; init; }

        public enum Shape { SinglePage, FewPages, Scattered }
    }

    /// <summary>
    /// 分析错误列表的空间分布。
    /// </summary>
    /// <param name="errors">错误列表。报告里通常只有前 200 条明细，
    /// 所以结果描述的是「已列出的这些」，报告里必须如实说明样本范围。</param>
    public static Result Analyze(IReadOnlyList<MemoryError> errors)
    {
        if (errors.Count == 0)
            return new Result { Total = 0, Distribution = Result.Shape.Scattered };

        // 页号 = 绝对地址 / 4 KiB。同一物理页在虚拟上可能分散，但「虚拟页相同」
        // 至少是「同一虚拟页」，仍是有信息量的聚合。
        var pageCounts = new Dictionary<long, int>();
        var blockCounts = new Dictionary<int, int>();
        var patternCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var e in errors)
        {
            long page = (long)(e.AbsoluteAddress / (ulong)PageSize);
            pageCounts[page] = pageCounts.GetValueOrDefault(page) + 1;
            blockCounts[e.BlockIndex] = blockCounts.GetValueOrDefault(e.BlockIndex) + 1;
            patternCounts[e.Pattern] = patternCounts.GetValueOrDefault(e.Pattern) + 1;
        }

        var hottestPage = pageCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
        var hottestBlock = blockCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key).First();
        var hottestPattern = patternCounts.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).First();

        // 形态判定：相对「每页只有 1 条」这个基线，看错误密度。
        // · 全部错误落在 1 个页 → SinglePage
        // · 页数远少于错误数（平均每页 ≥ 4 条）→ FewPages，疑似少数坏单元
        // · 否则 → Scattered
        var shape = pageCounts.Count == 1
            ? Result.Shape.SinglePage
            : (double)errors.Count / pageCounts.Count >= 4.0
                ? Result.Shape.FewPages
                : Result.Shape.Scattered;

        return new Result
        {
            Total = errors.Count,
            DistinctPages = pageCounts.Count,
            DistinctBlocks = blockCounts.Count,
            DistinctPatterns = patternCounts.Count,
            HottestPage = (hottestPage.Key, hottestPage.Value),
            HottestBlock = (hottestBlock.Key, hottestBlock.Value),
            HottestPattern = (hottestPattern.Key, hottestPattern.Value),
            Distribution = shape
        };
    }
}
