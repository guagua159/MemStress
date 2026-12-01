using MemStress.Core;

namespace MemStress;

/// <summary>
/// 块大小推荐的自检。显式传入 L3 与大页尺寸，不用本机探针——
/// 这样同一组输入在任意机器上得到同一组输出，CI 里也能跑。
/// </summary>
public static partial class SelfTest
{
    internal static int RunChunkSizingTest()
    {
        const long MiB = 1024L * 1024;
        const long GiB = 1024L * MiB;
        const uint Lp2M = 2u * 1024 * 1024;

        // 任务里指定的 5 组输入。判据来自 RecommendChunkMiB 的算法契约：
        //   结果 ≥ L3（不测缓存）、结果 ≤ 1024（并行度不归零）、
        //   目标内存/结果 ≥ 物理核×2（每个 worker 至少 2 块），
        //   内存太小达不到最后一条时，必须正落在下限 lo 上。
        (long Mem, int Cores, long L3, string Name)[] cases =
        {
            (32 * GiB,   8, 32 * MiB,  "32 GB / 8 核 / L3 32 MB"),
            ( 4 * GiB,   4,  8 * MiB,  " 4 GB / 4 核 / L3  8 MB"),
            ( 8 * GiB,   6, 16 * MiB,  " 8 GB / 6 核 / L3 16 MB"),
            (128 * GiB, 32, 128 * MiB, "128 GB / 32 核 / L3 128 MB"),
            ( 2 * GiB,   2,  4 * MiB,  " 2 GB / 2 核 / L3  4 MB"),
        };

        Console.WriteLine("[chunksizing] 输入的 L3 与内存用固定值，验证算法本身；本机实际值另见末尾");
        int fail = 0;
        foreach (var c in cases)
        {
            int got = ChunkSizing.RecommendChunkMiB(c.Mem, c.Cores, c.L3, Lp2M);

            long l3MiB = Math.Clamp((c.L3 + MiB - 1) / MiB, 16, 512);
            long blocks = Math.Max(1, c.Mem / ((long)got * MiB));
            long needBlocks = (long)c.Cores * 2;

            bool geL3 = got >= l3MiB;                 // 不小于 L3 下限
            bool leMax = got <= 1024;                 // 不超过硬上限
            bool enough = blocks >= needBlocks;       // 每核至少 2 块
            bool atFloor = got == l3MiB;              // 是否恰好停在下限
            // 内存太小时允许达不到 needBlocks，前提是结果确实落在下限上。
            bool ok = geL3 && leMax && (enough || atFloor);

            Console.WriteLine($"[chunksizing] {(ok ? "OK  " : "FAIL")} {c.Name} -> {got} MiB"
                + $"（块数 {blocks}，需 {needBlocks}；L3 下限 {l3MiB} MiB"
                + $"{(enough ? "" : atFloor ? "，内存不足已保下限" : "，内存不足但未落在下限")}）");
            if (!ok) fail++;
        }

        // 本机真实值：不算判据，只打印出来供对照，避免「自检全绿但装上就是错的」。
        long realL3 = Native.LastLevelCacheBytes();
        long avail = (long)(Native.AvailablePhysicalBytes() * 0.85);
        int real = ChunkSizing.RecommendChunkMiB(avail, Native.PhysicalCoreCount());
        Console.WriteLine($"[chunksizing] 本机：L3={realL3 / MiB} MiB，可用约 {avail / GiB} GiB，"
            + $"{Native.PhysicalCoreCount()} 物理核 -> 推荐 {real} MiB");
        Console.WriteLine($"[chunksizing] 说明：{ChunkSizing.Explain(avail, Native.PhysicalCoreCount())}");

        bool pass = fail == 0;
        Console.WriteLine(pass ? "[chunksizing] PASS" : $"[chunksizing] FAIL（{fail} 组不满足）");
        return pass ? 0 : 2;
    }
}
