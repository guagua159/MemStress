namespace MemStress.Core;

/// <summary>
/// 按硬件配置推荐「块大小」。先说清楚块与切片的分工，这是理解全部约束的前提：
///
/// **检测力由 <see cref="StressEngine.SliceBytes"/>（4×L3）保证，不由块大小保证。**
/// 块 ≤ Slice 时每块恰好 1 个切片，块大小对「测的是缓存还是 DRAM」零影响，
/// 只影响 worker 之间的分配均匀度。真正需要「大于缓存」的是切片：
/// BlockCopy 用 Buffer.MemoryCopy 搬半个切片，目标区 = slice/2 必须 &gt; L3——
/// 本机 micro-bench（2026-12-02，L3=32 MiB）：half ≤ 16 MiB 时 fill+memcpy+verify
/// 跑到 52 GiB/s，half = 64 MiB 时 37 GiB/s；快的那 40% 不是更快，是校验时目标区
/// 还在缓存里、根本没碰 DRAM。2×L3 是 BlockCopy 的硬下限，4× 留 2 倍余量。
/// 其余五个模式用非临时写绕过缓存（Chipress《How to avoid cache interference in
/// SoC DRAM testing》给的第二种办法），不受此约束。
///
/// 块大小受三个约束拉扯，按固定优先级求解：
///
/// 1. **并行度**：WorkerLoop 按块号交错分片
///    （<c>for (i = workerIndex; i &lt; Blocks.Count; i += _threads.Length)</c>），
///    块数少于 worker 数就有 worker 分不到活。本机实测（9700X，8 物理核）：
///    3 块 → 9.35 GiB/s，6 块 → 10.23、49 块 → 10.13。**块数 ≥ worker 数之后不再有收益**，
///    所以上限取「每 worker 至少 1 块」而不是早期猜的「2 块/worker」。
/// 2. **上限 = Slice**：块超过 Slice 就要分多趟切片处理，没有收益还要多一层循环。
///    取 <see cref="StressEngine.SliceBytes"/>（4×L3，夹在 [4,256] MiB）而不是硬编码的
///    128 MiB：本机两者同值（L3=32 MB → 128 MiB），单机无法区分；选 Slice 是为了避免
///    两套常量——否则在 96 MB L3 的 X3D 上会出现「块上限 128 而切片 384」的内部矛盾。
/// 3. **下限 = 16 MiB**（MemTest86 的 MINMEMRANGEMB 同值）：防「块数爆炸」的极端输入，
///    不是防缓存。块太小时 Beat() 按块写心跳、_reportedPerScope 字典变大，开销随块数线性涨。
///    此前下限是 clamp(L3, 16, 512)，注释写的理由是「块必须大于缓存」——结论碰巧对
///    （常规机器上 hi 总是更小，下限不起作用），理由是错的；改成固定值后 8 组自检输出不变。
/// 4. **大页对齐**：大页要求分配大小是 lpMin 的整数倍。
///
/// L3 取**最小实例**而非总量：多 CCD（5950X = 2×32 MB）与不对称 X3D（96+32 MB）的缓存
/// 不共享，最小实例才是任何一次读写都可能遇到的缓存上界。
///
/// **已知盲区**：不感知 NUMA。MemoryArena 按 i % numaNodes 把块轮流分到各节点，
/// 本类用总内存 / 总核数，对称 NUMA 下每节点分到的块数刚好，非对称（如 64 GB + 128 GB）
/// 会在小节点上不够分。但引擎目前不绑核、worker 跨节点访问是常态，块大小按 NUMA
/// 优化没有意义——等 WorkerLoop 绑核后再做。
/// </summary>
public static class ChunkSizing
{
    /// <summary>向下对齐粒度。16 MiB 是好读的数字，且为多数页大小与大页尺寸的公倍数。</summary>
    private const int AlignMiB = 16;

    /// <summary>块大小的硬上限，任何情况下不超过它。防极端输入。</summary>
    private const int MaxChunkMiB = 1024;

    /// <summary>块大小下限（MiB）。与 MemTest86 的 MINMEMRANGEMB 同值。防块数爆炸，不防缓存——见类注释。</summary>
    private const int MinChunkMiB = 16;

    /// <summary>L3 取不到时的占位值（32 MiB）。覆盖绝大多数桌面 CPU，且不至于让下限过高。
    /// 必须与 <c>StressEngine.ComputeSlice</c> 的回退分支同源（那边直接引用本常量）。</summary>
    internal const long UnknownL3Bytes = 32L * 1024 * 1024;

    /// <summary>SliceBytes 的系数与夹取范围，必须与 StressEngine.ComputeSlice 保持一致。
    /// StressEngine 直接引用这三个常量，不再各写一份。</summary>
    internal const long SliceFactor = 4;
    internal const int SliceMinMiB = 4;
    internal const int SliceMaxMiB = 256;

    /// <summary>
    /// 推荐块大小（MiB）。<paramref name="targetBytes"/> 是压测打算分配的总内存，
    /// <paramref name="physicalCores"/> 是 worker 数（引擎按物理核开线程，不用 SMT——
    /// MemTest86 的 ENABLEHT 默认 0 且官方说明开启超线程会让测试变慢）。
    /// </summary>
    public static int RecommendChunkMiB(long targetBytes, int physicalCores)
        => RecommendChunkMiB(targetBytes, physicalCores, Native.LastLevelCacheInstances(), Native.LargePageMinimum);

    /// <summary>
    /// 可测试的重载：显式传入 L3 实例数组，不碰 Native 探针。
    /// 这样 <c>--chunksizingtest</c> 能在任意机器上验证同一组输入得到同一组输出。
    /// </summary>
    public static int RecommendChunkMiB(long targetBytes, int physicalCores, long[] l3Instances, uint largePageMin)
    {
        if (physicalCores < 1) physicalCores = 1;
        if (targetBytes < 1) targetBytes = 1;

        // 第 1 步：取最小 L3 实例。空数组或全为 0 时用占位值。
        long p0 = UnknownL3Bytes;
        if (l3Instances is { Length: > 0 })
        {
            long min = long.MaxValue;
            foreach (var s in l3Instances) if (s > 0 && s < min) min = s;
            if (min != long.MaxValue) p0 = min;
        }

        // 第 2 步：与 SliceBytes 同口径（4×P0）。块 ≤ Slice 时 RunOne 每块一趟处理完。
        long sliceMiB = Math.Clamp(p0 * SliceFactor / (1024 * 1024), SliceMinMiB, SliceMaxMiB);

        // 第 3 步：下限 = 固定 16 MiB。检测力由 Slice 保证，块不需要大于缓存；
        // 这个下限只防「块数爆炸」的极端输入（见类注释第 3 条）。
        const long lo = MinChunkMiB;

        // 第 4 步：上限 = min(Slice, 每 worker 至少 1 块)。
        // 块数下限取 1 而不是 2：实测块数 6→49 吞吐不变，只有 <worker 时才劣化。
        long byCount = targetBytes / ((long)physicalCores * 1024 * 1024);
        long hi = Math.Min(sliceMiB, byCount);

        // 第 5 步：向下对齐后夹紧到 [lo, 1024]。hi < lo（内存太小，如 2 GB / 4 核 = 512 MiB
        // 还够，但 1 GB / 8 核 = 128 MiB 对齐后可能低于 lo）时落到 lo：此时块数会少于 worker，
        // 有些 worker 分不到活——接受这个劣化，因为 16 MiB 的块再小就是「块数爆炸」。
        long chunk = Math.Clamp(hi / AlignMiB * AlignMiB, lo, MaxChunkMiB);

        // 第 6 步：大页开启时向上对齐到 lpMin。lpMin 为 0 表示不支持大页，跳过。
        if (largePageMin > 1)
        {
            long alignMiB = (largePageMin + 1024 * 1024 - 1) / (1024 * 1024);
            if (alignMiB > 1) chunk = (chunk + alignMiB - 1) / alignMiB * alignMiB;
        }
        return (int)chunk;
    }

    /// <summary>
    /// 给界面看的推荐理由（**短版**，一行放得下）。
    ///
    /// 完整理由（内存/核数/L3/块数）在 <see cref="ExplainFull"/>，挂在 ToolTip 上。
    /// 为什么分两份：这段文字在 330px 窄栏里，完整版要占 4–5 行，把下面的
    /// 「轮数/时长」挤出可视区（实测截图确认）。短版只保留「推荐多少 + 能分几块 +
    /// 并行是否充足」——这三个数就够用户核对，其余按需悬停查看。
    /// </summary>
    public static string Explain(long targetBytes, int physicalCores)
        => Build(targetBytes, physicalCores, full: false);

    /// <summary>完整理由，供 ToolTip。三行：推荐值 / 硬件依据 / 块数结论。</summary>
    public static string ExplainFull(long targetBytes, int physicalCores)
        => Build(targetBytes, physicalCores, full: true);

    private static string Build(long targetBytes, int physicalCores, bool full)
    {
        var instances = Native.LastLevelCacheInstances();
        uint lpMin = Native.LargePageMinimum;
        int chunk = RecommendChunkMiB(targetBytes, physicalCores, instances, lpMin);

        long chunkBytes = (long)chunk * 1024 * 1024;
        long blocks = Math.Max(1, targetBytes / chunkBytes);

        string memText = targetBytes >= 1024L * 1024 * 1024
            ? $"{targetBytes / (double)(1024L * 1024 * 1024):F0} GB"
            : $"{targetBytes / (1024 * 1024)} MB";

        string l3Text;
        if (instances.Length == 0)
        {
            l3Text = UiLanguage.L("Chunk.L3Unknown");
        }
        else
        {
            long min = long.MaxValue;
            foreach (var s in instances) if (s > 0 && s < min) min = s;
            int minMiB = (int)(min == long.MaxValue ? 0 : min / (1024 * 1024));
            l3Text = instances.Length == 1
                ? UiLanguage.L("Chunk.L3", minMiB)
                : UiLanguage.L("Chunk.L3Multi", minMiB, instances.Length);
        }

        double perWorker = blocks / (double)Math.Max(1, physicalCores);
        string verdict = perWorker >= 1 ? UiLanguage.L("Chunk.ParallelOk") : UiLanguage.L("Chunk.ParallelShort");

        return UiLanguage.L(full ? "Chunk.ExplainFull" : "Chunk.Explain",
            chunk, memText, physicalCores, l3Text, blocks, verdict);
    }
}
