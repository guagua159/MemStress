using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 错误空间分布分析测试。
///
/// 守两件事：
/// ① 形态判定的边界（同一个页 / 少数页 / 散布）；
/// ② <b>「不能回答什么」必须在报告里出现</b>——这一节最容易被过度解读成
/// 「哪根内存条坏了」，而它只有虚拟地址，根本做不到那件事。
/// </summary>
public sealed class ErrorDistributionTests
{
    /// <summary>构造一条错误：<paramref name="offset"/> 是块内偏移，绝对地址由此推出。</summary>
    private static MemoryError Err(long offset, string pattern = "MovingInversion", int block = 0) => new()
    {
        Pass = 1, Pattern = pattern, BlockIndex = block,
        OffsetInBlock = offset,
        AbsoluteAddress = (ulong)(0x1_0000_0000L + offset),
        Expected = 0xAA, Actual = 0x55
    };

    [Fact]
    public void EmptyInput_ReturnsZero()
    {
        var r = ErrorDistribution.Analyze(Array.Empty<MemoryError>());
        Assert.Equal(0, r.Total);
        Assert.Equal(0, r.DistinctPages);
    }

    /// <summary>全部错误落在同一个 4 KiB 页内 → SinglePage。</summary>
    [Fact]
    public void AllErrorsInOnePage_IsSinglePage()
    {
        var errors = new[] { Err(0), Err(64), Err(128), Err(4095) };
        var r = ErrorDistribution.Analyze(errors);
        Assert.Equal(4, r.Total);
        Assert.Equal(1, r.DistinctPages);
        Assert.Equal(ErrorDistribution.Result.Shape.SinglePage, r.Distribution);
        Assert.Equal(4, r.HottestPage!.Value.Count);
    }

    /// <summary>少数页、平均每页 ≥ 4 条 → FewPages。</summary>
    [Fact]
    public void ClusteredInFewPages_IsFewPages()
    {
        // 2 个页，各 8 条
        var errors = Enumerable.Range(0, 8).Select(i => Err(i * 8))
            .Concat(Enumerable.Range(0, 8).Select(i => Err(4096 + i * 8)))
            .ToArray();
        var r = ErrorDistribution.Analyze(errors);
        Assert.Equal(2, r.DistinctPages);
        Assert.Equal(ErrorDistribution.Result.Shape.FewPages, r.Distribution);
    }

    /// <summary>每页只有 1 条 → Scattered（这是「散布」的判定依据）。</summary>
    [Fact]
    public void OneErrorPerPage_IsScattered()
    {
        var errors = Enumerable.Range(0, 16).Select(i => Err(i * 4096L)).ToArray();
        var r = ErrorDistribution.Analyze(errors);
        Assert.Equal(16, r.DistinctPages);
        Assert.Equal(ErrorDistribution.Result.Shape.Scattered, r.Distribution);
    }

    /// <summary>
    /// 边界：平均每页恰好 4 条算 FewPages，3 条算 Scattered。
    /// 这个阈值是「少数坏单元」与「整体不稳」的分界，必须钉住。
    ///
    /// 注意必须把错误分散到**多个页**：全落在一个页里会先命中 SinglePage 分支，
    /// 根本到不了密度判定（第一版测试就是这么写错的）。
    /// </summary>
    [Theory]
    [InlineData(4, ErrorDistribution.Result.Shape.FewPages)]
    [InlineData(3, ErrorDistribution.Result.Shape.Scattered)]
    public void DensityThreshold_IsExactlyFourPerPage(int perPage, ErrorDistribution.Result.Shape expected)
    {
        // 固定 4 个页，每页 perPage 条 → 平均每页正好是 perPage
        var errors = Enumerable.Range(0, 4)
            .SelectMany(page => Enumerable.Range(0, perPage).Select(i => Err(page * 4096L + i * 8)))
            .ToArray();
        var r = ErrorDistribution.Analyze(errors);
        Assert.Equal(4, r.DistinctPages);
        Assert.Equal(expected, r.Distribution);
    }

    /// <summary>块与模式的最热项统计。</summary>
    [Fact]
    public void HottestBlockAndPattern_AreCounted()
    {
        var errors = new[]
        {
            Err(0, "MovingInversion", 0), Err(8, "MovingInversion", 0),
            Err(16, "Checkerboard", 1)
        };
        var r = ErrorDistribution.Analyze(errors);
        Assert.Equal(2, r.HottestBlock!.Value.Count);
        Assert.Equal(0, r.HottestBlock.Value.Block);
        Assert.Equal(2, r.HottestPattern!.Value.Count);
        Assert.Equal("MovingInversion", r.HottestPattern.Value.Pattern);
        Assert.Equal(2, r.DistinctBlocks);
        Assert.Equal(2, r.DistinctPatterns);
    }

    /// <summary>
    /// 报告里必须出现「不能回答什么」——这是本节最重要的约束。
    ///
    /// 缺了它，用户看到「错误集中在少数页」很容易理解成「第 2 根条坏了」，
    /// 而这一节只有虚拟地址，做不到那件事。
    /// </summary>
    [Fact]
    public void Report_StatesWhatDistributionCannotAnswer()
    {
        var data = NewReport(new[] { Err(0), Err(64), Err(128), Err(192) });
        string md = ReportWriter.BuildMarkdown(data);

        Assert.Contains(UiLanguage.L("Rpt.DistLimitDimm"), md);
        Assert.Contains(UiLanguage.L("Rpt.DistLimitRow"), md);
    }

    /// <summary>无错误时不出现这一节（留空标题是噪音）。</summary>
    [Fact]
    public void NoErrors_OmitsDistributionSection()
    {
        var data = NewReport(Array.Empty<MemoryError>());
        string md = ReportWriter.BuildMarkdown(data);
        Assert.DoesNotContain(UiLanguage.L("Rpt.SecDist"), md);
    }

    /// <summary>有错误时形态判断必须与错误明细口径一致。</summary>
    [Fact]
    public void WithErrors_IncludesShapeLine()
    {
        var data = NewReport(Enumerable.Range(0, 8).Select(i => Err(i * 8)).ToArray());
        string md = ReportWriter.BuildMarkdown(data);
        Assert.Contains(UiLanguage.L("Rpt.SecDist"), md);
        Assert.Contains(UiLanguage.L("Rpt.DistShapeSinglePage"), md);
    }

    private static ReportWriter.ReportData NewReport(IReadOnlyList<MemoryError> errors) => new()
    {
        SystemInfo = new System.Text.Json.Nodes.JsonObject { ["sessionStart"] = "2026-12-06 13:00:00" },
        Options = "test",
        SessionDir = "C:\\tmp\\session",
        Elapsed = TimeSpan.FromSeconds(1),
        TotalBytes = 1 << 20,
        BytesDone = 1 << 20,
        ErrorCount = errors.Count,
        AllocationNote = "",
        AllocationKind = "Test",
        Errors = errors.ToList(),
        Whea = new List<WheaMonitor.WheaEvent>(),
        WheaQueryable = true,
        Completed = true,
        StopReason = "test"
    };
}
