using MemStress.Core;

namespace MemStress;

/// <summary>
/// 块大小推荐的自检。显式传入 L3 实例数组与大页尺寸，不用本机探针——
/// 这样同一组输入在任意机器上得到同一组输出，CI 里也能跑。
/// 机型与期望值见 docs/chunk-sizing-design.md 第 6.3 节。
/// </summary>
public static partial class SelfTest
{
    internal static int RunChunkSizingTest()
    {
        const long MiB = 1024L * 1024;
        const long GiB = 1024L * MiB;
        const uint Lp2M = 2u * 1024 * 1024;

        // 每组：(机型, targetBytes 即可用内存×0.85, 物理核, L3 实例数组, 期望 MiB)
        // 期望值来自设计文档的推导，不是从实现里抄的——否则自检只会复述实现。
        (string Name, long Target, int Cores, long[] L3, int Expect)[] cases =
        {
            ("5600H 移动 L3 16MB",      8 * GiB,    6, new[] { 16 * MiB },          64),
            ("5950X 双CCD 32x2",       32 * GiB,   16, new[] { 32 * MiB, 32 * MiB }, 128),
            ("7950X3D 96+32 不对称",    32 * GiB,   16, new[] { 96 * MiB, 32 * MiB }, 128),
            ("5800X3D 单CCD 96MB",     16 * GiB,    8, new[] { 96 * MiB },           256),
            ("12900K 大小核 L3 30MB",  32 * GiB,   16, new[] { 30 * MiB },           112),
            ("1260P 移动 L3 18MB",     16 * GiB,   12, new[] { 18 * MiB },            64),
            ("2GB 小内存 下限主导",      2 * GiB,    4, new[] {  4 * MiB },            16),
            ("9700X 本机 L3 32MB",   27200 * MiB,   8, new[] { 32 * MiB },           128),
        };

        Console.WriteLine("[chunksizing] 用固定输入验证算法；本机实际值另见末尾");
        int fail = 0;
        foreach (var c in cases)
        {
            int got = ChunkSizing.RecommendChunkMiB(c.Target, c.Cores, c.L3, Lp2M);

            // 下限自 2026-12-02 起是固定 16 MiB（与 MemTest86 MINMEMRANGEMB 同值），
            // 不再随 L3 变——检测力由 Slice 保证，下限只防块数爆炸。见 ChunkSizing 类注释。
            const long lo = 16;
            long blocks = Math.Max(1, c.Target / ((long)got * MiB));

            // 四条判据：不小于下限、不超过硬上限、16 的整数倍、块数够用（或恰在下限）。
            bool geFloor = got >= lo;
            bool leMax = got <= 1024;
            bool aligned = got % 16 == 0;
            bool enough = blocks >= c.Cores || got == lo;
            bool matches = got == c.Expect;
            bool ok = geFloor && leMax && aligned && enough && matches;

            Console.WriteLine($"[chunksizing] {(ok ? "OK  " : "FAIL")} {c.Name,-24} -> {got,4} MiB"
                + $"（期望 {c.Expect}，块数 {blocks}，需 {c.Cores}，下限 {lo}）");
            if (!ok) fail++;
        }

        // 本机真实值：不算判据，只打印出来供对照，避免「自检全绿但装上就是错的」。
        var real = Native.LastLevelCacheInstances();
        long avail = (long)(Native.AvailablePhysicalBytes() * 0.85);
        int cores = Native.PhysicalCoreCount();
        int recommended = ChunkSizing.RecommendChunkMiB(avail, cores);
        string instText = real.Length == 0 ? "读取失败" : string.Join(" + ", Array.ConvertAll(real, b => $"{b / MiB}"));
        Console.WriteLine($"[chunksizing] 本机：L3 实例 [{instText}] MiB，可用约 {avail / GiB} GiB，"
            + $"{cores} 物理核 -> 推荐 {recommended} MiB");
        Console.WriteLine($"[chunksizing] 切片：{StressEngine.SliceBytes / MiB} MiB（应为 4×最小 L3，夹在 4..256）");
        Console.WriteLine($"[chunksizing] 说明：{ChunkSizing.Explain(avail, cores)}");

        bool pass = fail == 0;
        Console.WriteLine(pass ? "[chunksizing] PASS" : $"[chunksizing] FAIL（{fail} 组不符）");
        return pass ? 0 : 2;
    }
}
