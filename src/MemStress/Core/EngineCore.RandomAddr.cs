using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace MemStress.Core;

/// <summary>
/// 随机寻址（RandomAddr）内核：以 64 字节缓存行为单位做确定性 Fisher-Yates 乱序置换后跳行访问。
///
/// 为什么要有这个维度：其余模式大多顺序扫地址（RandomFill 也是「随机数值、顺序地址」），
/// 硬件预取器与 DRAM 行缓冲对顺序流最友好（行命中率高、tRC/tRRD 压力温和）。
/// 本模式按乱序页内/跨页缓存行次序访问，打破预取器行流预测，拉高跨页 TLB/行冲突与控制器调度压力；
/// 同时每个字的期望值是按字节偏移纯哈希计算的纯函数（与到达顺序无关），乱序下仍能精确核对 Expected/Actual。
/// </summary>
internal sealed unsafe partial class EngineCore
{
    private const int RandomAddrRowBytes = 64; // 恰好一条缓存行、2 个 Vector256<ulong>

    internal const ulong RandomAddrSalt1 = 0xA24BAED4963EE407UL;
    internal const ulong RandomAddrSalt2 = 0x9FB21C651E98DF25UL;

    private static void RandomAddrTestPattern(byte* p, long len, MemoryBlock block, int pass, CancellationToken ct, EngineCore owner)
    {
        int rows = (int)(len / RandomAddrRowBytes);
        if (rows < 2) return;
        ulong seed = ComputeRandomSeed(block.Index, pass, p - block.Base);

        // 段 1：置换轨迹 P1 + 盐 S1；段 2：不同种子得到另一张乱序表 P2 + 盐 S2，覆盖两条不同随机访问路径。
        RunRandomAddrSegment(p, len, rows, seed ^ 0x9E3779B97F4A7C15UL, RandomAddrSalt1, block, pass, ct, owner, segment: 1);
        RunRandomAddrSegment(p, len, rows, seed ^ 0xD1B54A32D192ED03UL, RandomAddrSalt2, block, pass, ct, owner, segment: 2);
    }

    private static void RunRandomAddrSegment(byte* p, long len, int rows, ulong permSeed, ulong valueSalt,
        MemoryBlock block, int pass, CancellationToken ct, EngineCore owner, int segment)
    {
        // 按线程复用乱序数组（一个 EngineCore 可被多 worker 线程并发调用，ThreadStatic 天然隔离无锁）；
        // 每次重新填 0..rows-1 再原地洗牌，热路径稳态 0 堆分配，不产生 GC 抖动干扰内存测量。
        if (_tRandAddrPerm == null || _tRandAddrPerm.Length < rows)
            _tRandAddrPerm = new int[Math.Max(rows, 65536)];
        int[] perm = _tRandAddrPerm;
        FillShufflePermutation(perm.AsSpan(0, rows), permSeed);

        for (int k = 0; k < rows; k++)
        {
            long off = (long)perm[k] * RandomAddrRowBytes;
            Vector256.StoreAlignedNonTemporal(ExpectedRowLo(off, valueSalt), (ulong*)(p + off));
            Vector256.StoreAlignedNonTemporal(ExpectedRowHi(off, valueSalt), (ulong*)(p + off + 32));
            if ((k & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
        }
        Sse.StoreFence();

        // 注入点在该段乱序 NT 写完成并 SFENCE 之后、同序回放读校验之前；两行各段独立注入一次。
        owner.ApplyFault(p, len);

        for (int k = 0; k < rows; k++)
        {
            long off = (long)perm[k] * RandomAddrRowBytes;
            byte* row = p + off;
            var gotLo = Unsafe.Read<Vector256<ulong>>(row);
            var gotHi = Unsafe.Read<Vector256<ulong>>(row + 32);
            var expLo = ExpectedRowLo(off, valueSalt);
            var expHi = ExpectedRowHi(off, valueSalt);
            if (!Vector256.EqualsAll(gotLo, expLo))
                ReportRandomAddrWords(row, off, valueSalt, 0, gotLo, block, pass, owner);
            if (!Vector256.EqualsAll(gotHi, expHi))
                ReportRandomAddrWords(row, off, valueSalt, 4, gotHi, block, pass, owner);
            if ((k & 0x3FFF) == 0) ct.ThrowIfCancellationRequested();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ExpectedRowLo(long off, ulong salt) => Vector256.Create(
        RandomAddrExpectedWord(off + 0, salt), RandomAddrExpectedWord(off + 8, salt),
        RandomAddrExpectedWord(off + 16, salt), RandomAddrExpectedWord(off + 24, salt));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector256<ulong> ExpectedRowHi(long off, ulong salt) => Vector256.Create(
        RandomAddrExpectedWord(off + 32, salt), RandomAddrExpectedWord(off + 40, salt),
        RandomAddrExpectedWord(off + 48, salt), RandomAddrExpectedWord(off + 56, salt));

    /// <summary>期望值纯函数：仅由字节偏移与段盐决定（splitmix64 终态雪崩混合），与访问顺序完全无关。</summary>
    internal static ulong RandomAddrExpectedWord(long byteOffset, ulong salt)
    {
        ulong z = ((ulong)byteOffset >> 3) ^ salt;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    private static void ReportRandomAddrWords(byte* row, long rowOff, ulong salt, int firstLane,
        Vector256<ulong> got, MemoryBlock block, int pass, EngineCore owner)
    {
        for (int j = 0; j < 4; j++)
        {
            long wOff = rowOff + (firstLane + j) * 8L;
            ulong expect = RandomAddrExpectedWord(wOff, salt);
            ulong actual = got.GetElement(j);
            if (actual != expect)
                owner.ReportError(Mk("RandomAddr", block, row + (firstLane + j) * 8, pass, expect, actual));
        }
    }

    [ThreadStatic]
    private static int[]? _tRandAddrPerm;

    /// <summary>确定性 Fisher-Yates 原地置换（供测试构造独立数组）。</summary>
    internal static int[] BuildShufflePermutation(int count, ulong seed)
    {
        var perm = new int[count];
        FillShufflePermutation(perm, seed);
        return perm;
    }

    /// <summary>确定性 Fisher-Yates 原地置换：同种子两次生成完全相同的排列，保证写与读回放同一路径。</summary>
    internal static void FillShufflePermutation(Span<int> perm, ulong seed)
    {
        for (int i = 0; i < perm.Length; i++) perm[i] = i;
        ulong s = seed == 0 ? 0x9E3779B97F4A7C15UL : seed;
        for (int i = perm.Length - 1; i > 0; i--)
        {
            ulong r = XorShift(ref s);
            int j = (int)(r % (ulong)(i + 1));
            (perm[i], perm[j]) = (perm[j], perm[i]);
        }
    }
}
