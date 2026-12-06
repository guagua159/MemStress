using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 校验覆盖范围测试：模式声称校验的范围必须与它实际校验的范围一致。
///
/// 守的是「声称 1/20、实际全块同值」这类缺陷——ModuloX 曾把 20 个 offset 全部写成 marker，
/// 20 个 offset 的并集覆盖块内每个字节，补码底图在校验前已被 100% 覆盖，
/// 于是 Modulo-X 退化成「Fill(marker) + VerifyUniform(marker)」，
/// 也就是它自己的注释里声称要避免的那件事。
///
/// 这类缺陷**不会越界、不会崩、64 格矩阵也全绿**（矩阵验的是「注入能否检出」，
/// 不是「校验范围是否与声称一致」），只有把「声称校验了什么」写成断言才能抓住。
///
/// <b>本文件的第一版是假测试</b>：它统计的是「有多少个位置属于补码位」（纯算术，恒为真）
/// 而不是「补码位上的值是否等于补码」。用变异测试（把 <c>WriteMarkers</c> 临时改回
/// 20 个 offset 全写）验证时，它在缺陷复现的状态下**依然通过**。断言必须比
/// 「位置计数」更严格：要比对**值**。
/// </summary>
public sealed unsafe class PatternCoverageTests
{
    private const int Stride = 20;

    /// <summary>
    /// 跑完 ModuloX 后，标记位与补码位的**取值必须不同**。
    ///
    /// 这是「标记位 + 补码位互为邻居」这个检测力前提的直接断言：
    /// 若两者同值，说明补码底图在校验前已被完全覆盖，模式退化成普通整块填充校验。
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(65536)]
    [InlineData(1 << 20)]
    public void ModuloX_MarkerAndBackgroundHoldDifferentValues(long len)
    {
        using var buf = new GuardedBuffer(len);
        var engine = NewEngine();
        engine.RunPatternForTest(PatternKind.ModuloX, buf.Base, len, buf.Block, pass: 1);

        // 模式跑两趟极性，最后留下的是第二趟：marker = 0xFF，other = 0x00。
        // 不硬编码极性，只断言「两种位置取值不同」这个不变量。
        byte? markerValue = null, backgroundValue = null;
        long markers = 0, backgrounds = 0, invalid = 0;

        for (long i = 0; i < len; i++)
        {
            byte v = buf.Base[i];
            if (v != 0x00 && v != 0xFF) { invalid++; continue; }
            if (i % Stride == 0) { markerValue ??= v; markers++; if (v != markerValue) invalid++; }
            else { backgroundValue ??= v; backgrounds++; if (v != backgroundValue) invalid++; }
        }

        Assert.True(invalid == 0,
            $"len={len}: 有 {invalid} 个字节取值异常（既不是 0x00/0xFF，或同类位置取值不一致）");
        Assert.True(markers > 0, $"len={len}: 没有任何标记位（i % {Stride} == 0）");
        Assert.True(backgrounds > 0, $"len={len}: 没有任何补码位");

        // 核心断言：标记位与补码位必须**取值不同**。
        // 20 个 offset 全写时全块同为 marker，两者相等 → 这条会失败。
        Assert.True(markerValue != backgroundValue,
            $"len={len}: 标记位与补码位取值相同（都是 0x{markerValue:X2}），" +
            "补码底图在校验前已被完全覆盖——ModuloX 退化为普通整块填充校验");
    }

    /// <summary>
    /// 标记位与补码位的比例必须是 1:19，且两者**各占一种取值**。
    ///
    /// 上一条只断言「取值不同」，这里再钉住比例：退化成「只写 1 个 offset、
    /// 底图也只覆盖 1/20」的中间态会被这条抓住。
    /// </summary>
    [Theory]
    [InlineData(4096)]
    [InlineData(65536)]
    [InlineData(1 << 20)]
    public void ModuloX_OneMarkerInTwentyPositions(long len)
    {
        using var buf = new GuardedBuffer(len);
        var engine = NewEngine();
        engine.RunPatternForTest(PatternKind.ModuloX, buf.Base, len, buf.Block, pass: 1);

        long expectedMarkers = (len + Stride - 1) / Stride;   // i = 0, 20, 40, ... < len
        long expectedBackground = len - expectedMarkers;

        // 按**取值**分类，而不是按位置：marker 值出现的位置必须正好是 i % 20 == 0。
        byte? markerValue = null;
        for (long i = 0; i < len; i++) { if (i % Stride == 0) { markerValue = buf.Base[i]; break; } }
        Assert.NotNull(markerValue);

        long markerValueCount = 0, backgroundValueCount = 0;
        for (long i = 0; i < len; i++)
        {
            if (buf.Base[i] == markerValue) markerValueCount++;
            else backgroundValueCount++;
        }

        Assert.Equal(expectedMarkers, markerValueCount);
        Assert.Equal(expectedBackground, backgroundValueCount);
    }

    private static StressEngine NewEngine() => new(new TestOptions
    {
        DurationSeconds = 1,
        RetentionSeconds = 1,
        OnlyPattern = "ModuloX"
    });
}
