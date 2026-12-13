using System.Reflection;
using System.Runtime.CompilerServices;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 回归测试：WalkingOnes 的链式遍历 <c>WalkSet</c> 必须用**首次读到的向量**定位失配 lane。
///
/// 缺陷（A04）：<c>WalkSet</c> 先读 4 个 Vector256 并判等，随即 <c>Unsafe.Write</c> 写入 next，
/// 然后对失败向量调用 <c>ScanByteRun</c> 从**原地址重读**。此时地址上已经是 next，
/// 于是一次单字节故障被放大成整段 32 条假错误，且 OffsetInBlock / Actual 全部指向被覆盖后的数据。
/// 实测：128 字节、仅偏移 7 为 0x80、expected=0x00、next=0x01 时，Errors 从 1 变成 32。
///
/// 这里直接对私有静态 <c>WalkSet</c> 发反射调用：<c>RunPatternForTest</c> 入口会先整块 Fill，
/// 任何预先写进缓冲区的坏字节都会被抹掉，构不出「首次读到一个坏字节」的场景；
/// 而构造 StressEngine / MemoryBlock / GuardedBuffer 的方式与 PatternBoundsTests、
/// PatternCoverageTests 保持一致。
/// </summary>
public sealed unsafe class WalkingOnesFirstReadTests
{
    private const int Len = 128;
    private const byte Expected = 0x00;
    private const byte Next = 0x01;

    private static readonly MethodInfo WalkSet =
        typeof(StressEngine).GetMethod("WalkSet", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("找不到 StressEngine.WalkSet");

    /// <summary>
    /// 只破坏一个字节时，必须恰好报 1 条错误，且偏移/期望/实际对应**首次读到的原始数据**。
    /// 四个偏移分别落在一次展开的 4 个向量里，验证 lane 提取映射到正确的向量。
    /// </summary>
    [Theory]
    [InlineData(7)]
    [InlineData(39)]
    [InlineData(71)]
    [InlineData(103)]
    public void WalkSet_SingleCorruptByte_ReportsExactlyOnceFromFirstRead(int badOffset)
    {
        using var buf = new GuardedBuffer(Len);
        buf.Fill(Expected);
        buf.Base[badOffset] = 0x80;   // 唯一被破坏的字节

        var engine = NewEngine();
        var errors = new List<MemoryError>();
        engine.ErrorFound += e => errors.Add(e);

        InvokeWalkSet(engine, buf);

        Assert.True(errors.Count == 1,
            $"期望恰好 1 条错误，实际 {errors.Count} 条" +
            (errors.Count == 0 ? "" :
                $"（首条：偏移 0x{errors[0].OffsetInBlock:X} 期望 0x{errors[0].Expected:X2} 实际 0x{errors[0].Actual:X2}）"));
        Assert.Equal(1L, engine.Errors);

        var e0 = errors[0];
        Assert.Equal("WalkingOnes", e0.Pattern);
        Assert.Equal(badOffset, e0.OffsetInBlock);
        Assert.Equal((ulong)Expected, e0.Expected);
        Assert.Equal(0x80UL, e0.Actual);   // 首次读到的原始坏值，不是被覆盖后的 next
        Assert.Equal((ulong)(buf.Base + badOffset), e0.AbsoluteAddress);

        // 写入语义不变：整段仍然被写成 next（无错误热路径的写入次数不受影响）。
        for (int i = 0; i < Len; i++)
            Assert.Equal(Next, buf.Base[i]);
    }

    /// <summary>无错误输入不得产生任何错误。</summary>
    [Fact]
    public void WalkSet_CleanBuffer_ReportsNothing()
    {
        using var buf = new GuardedBuffer(Len);
        buf.Fill(Expected);

        var engine = NewEngine();
        var errors = new List<MemoryError>();
        engine.ErrorFound += e => errors.Add(e);

        InvokeWalkSet(engine, buf);

        Assert.Equal(0L, engine.Errors);
        Assert.Empty(errors);
        for (int i = 0; i < Len; i++)
            Assert.Equal(Next, buf.Base[i]);
    }

    /// <summary>
    /// 完整 WalkingOnes 路径（Fill → 8 次链式遍历 → 收尾校验）在干净内存上不报错误，
    /// 且不越过缓冲区尾部——哨兵页会把越界变成进程终止。
    /// </summary>
    [Fact]
    public void WalkingOnes_CleanBuffer_ReportsNothing()
    {
        using var buf = new GuardedBuffer(4096);
        var engine = NewEngine();
        var errors = new List<MemoryError>();
        engine.ErrorFound += e => errors.Add(e);

        engine.RunPatternForTest(PatternKind.WalkingOnes, buf.Base, buf.Length, buf.Block, pass: 1);

        Assert.Equal(0L, engine.Errors);
        Assert.Empty(errors);
    }

    private static void InvokeWalkSet(StressEngine engine, GuardedBuffer buf) =>
        WalkSet.Invoke(null, new object?[]
        {
            Pointer.Box(buf.Base, typeof(byte*)),
            buf.Length,
            Expected,
            Next,
            buf.Block,
            1,
            CancellationToken.None,
            engine
        });

    private static StressEngine NewEngine() => new(new TestOptions
    {
        DurationSeconds = 1,
        RetentionSeconds = 1,
        OnlyPattern = "WalkingOnes"
    });
}
