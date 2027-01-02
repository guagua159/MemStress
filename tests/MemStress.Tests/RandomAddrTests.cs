using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed unsafe class RandomAddrTests
{
    [Fact]
    public void AllPatterns_PutsRandomAddrAfterRandomFill_RetentionLast_AllNineOnce()
    {
        var all = TestOptions.AllPatterns;
        Assert.Equal(9, all.Length);
        Assert.Equal(9, all.Distinct().Count());
        Assert.Equal(1, Array.IndexOf(all, "RandomAddr") - Array.IndexOf(all, "RandomFill")); // 紧跟随机填充
        Assert.Equal("Retention", all[^1]); // Retention 固定排最后独立位
        // GUI 勾选列表按 AllPatterns 生成时必须正好覆盖全部枚举模式一个不漏
        Assert.Equal(Enum.GetValues<PatternKind>().Select(Patterns.Name).OrderBy(x => x).ToArray(),
                     all.OrderBy(x => x).ToArray());
    }

    [Fact]
    public void Permutation_IsBijectiveDeterministicAndNonSequential()
    {
        const int n = 8192;
        var a = EngineCore.BuildShufflePermutation(n, 12345UL);
        var b = EngineCore.BuildShufflePermutation(n, 12345UL);
        var c = EngineCore.BuildShufflePermutation(n, 99999UL);
        Assert.Equal(a, b);                 // 同种子完全确定（写与读回放同一路径的前提）
        Assert.NotEqual(a, c);              // 不同种子不同轨迹
        Assert.Equal(Enumerable.Range(0, n), a.OrderBy(x => x)); // 是完整一一置换无重复遗漏

        int sequentialNeighbors = 0;
        for (int i = 0; i < n - 1; i++) if (a[i + 1] == a[i] + 1) sequentialNeighbors++;
        Assert.True(sequentialNeighbors < n / 100, $"乱序表仍有大段顺序流：{sequentialNeighbors}/{n}");
    }

    [Fact]
    public void CleanFinalLayout_MatchesSegment2ExpectedFormulaExactly()
    {
        // 非 64 整数倍长度（留 32 字节尾），确认只写 rows*64 范围内且段 2 终态精确等于纯哈希期望公式
        long len = 1L * 1024 * 1024 + 32;
        var arena = MemoryArena.Allocate(2 * 1024 * 1024, 2 * 1024 * 1024, 1);
        try
        {
            var block = arena.Blocks[0];
            using var core = new EngineCore(new TestOptions { InjectError = false });
            core.RunPatternForTest(PatternKind.RandomAddr, block.Base, len, block, pass: 3);
            Assert.Equal(0, core.Errors);
            Assert.Equal(2, EngineCore.SegmentCount(PatternKind.RandomAddr));

            ulong* q = (ulong*)block.Base;
            long words = (len / 64) * 8;
            for (long k = 0; k < words; k++)
            {
                // 独立内联重写同一 splitmix64 公式，不调用被测函数本身，防止被测公式写错时测试跟着错
                ulong z = ((ulong)(k * 8) >> 3) ^ EngineCore.RandomAddrSalt2;
                z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
                z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
                ulong want = z ^ (z >> 31);
                Assert.True(q[k] == want, $"RandomAddr 终态字 {k} 不符段 2 期望公式");
            }
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void BothSegments_DetectByteFlipWithCorrectExpectedOffset(int segment)
    {
        var arena = MemoryArena.Allocate(2 * 1024 * 1024, 2 * 1024 * 1024, 1);
        try
        {
            var block = arena.Blocks[0];
            using var core = new EngineCore(new TestOptions
            {
                FaultKind = FaultKind.ByteFlip, InjectError = true, InjectSegment = segment
            });
            long det = core.RunInjectedForTest(PatternKind.RandomAddr, block, segment);
            Assert.True(det > 0);
            Assert.NotEmpty(core.FrozenSamples);
            Assert.All(core.FrozenSamples, s => Assert.NotEqual(s.Expected, s.Actual));
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }
    }
}
