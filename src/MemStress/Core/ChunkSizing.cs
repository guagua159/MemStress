namespace MemStress.Core;

/// <summary>
/// 按硬件配置推荐「块大小」。块大小受三个约束拉扯，按固定优先级求解：
///
/// 1. **并行度**：WorkerLoop 按块号交错分片
///    （<c>for (i = workerIndex; i &lt; Blocks.Count; i += _threads.Length)</c>），
///    块数少于 worker 数就有 worker 分不到活。本机实测（9700X，8 物理核）：
///    3 块 → 9.35 GiB/s，6 块 → 10.23、49 块 → 10.13。**块数 ≥ worker 数之后不再有收益**，
///    所以下限取「1 块/worker」而不是早期猜的「2 块/worker」。
/// 2. **缓存干扰**：块必须大于 L3，否则「写完回读」的读端可能全程命中缓存。
///    六个模式里五个用非临时写绕过缓存，但 BlockCopy 走 Buffer.MemoryCopy（会占缓存）。
/// 3. **大页对齐**：大页要求分配大小是 lpMin 的整数倍。
///
/// 上限取 <see cref="StressEngine.SliceBytes"/>（4×L3，夹在 [4,256] MiB）而不是硬编码的
/// 128 MiB。实测证明两者在本机同值（L3=32 MB → 128 MiB），单机无法区分；
/// 选 Slice 的理由是**避免两套常量**——否则在 96 MB L3 的 X3D 上会出现
/// 「块上限 128 而切片 384」的内部矛盾。
///
/// L3 取**最小实例**而非总量：多 CCD（5950X = 2×32 MB）与不对称 X3D（96+32 MB）的缓存
/// 不共享，最小实例才是任何一次读写都可能遇到的缓存上界。
/// </summary>
public static class ChunkSizing
{
    /// <summary>向下对齐粒度。16 MiB 是好读的数字，且为多数页大小与大页尺寸的公倍数。</summary>
    private const int AlignMiB = 16;

    /// <summary>块大小的硬上限，任何情况下不超过它。防极端输入。</summary>
    private const int MaxChunkMiB = 1024;

    /// <summary>下限的夹取范围。下界与 MemTest86 的 MINMEMRANGEMB=16 MB 同量级。</summary>
    private const int MinFloorMiB = 16;
    private const int MaxFloorMiB = 512;

    /// <summary>L3 取不到时的占位值（32 MiB）。覆盖绝大多数桌面 CPU，且不至于让下限过高。</summary>
    private const long UnknownL3Bytes = 32L * 1024 * 1024;

    /// <summary>SliceBytes 的系数与夹取范围，必须与 StressEngine.ComputeSlice 保持一致。</summary>
    private const long SliceFactor = 4;
    private const int SliceMinMiB = 4;
    private const int SliceMaxMiB = 256;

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

        // 第 3 步：下限 = 最小 L3 实例，夹到 [16, 512] MiB。块必须大于缓存。
        long lo = Math.Clamp((p0 + 1024 * 1024 - 1) / (1024 * 1024), MinFloorMiB, MaxFloorMiB);

        // 第 4 步：上限 = min(Slice, 每 worker 至少 1 块)。
        // 块数下限取 1 而不是 2：实测块数 6→49 吞吐不变，只有 <worker 时才劣化。
        long byCount = targetBytes / ((long)physicalCores * 1024 * 1024);
        long hi = Math.Min(sliceMiB, byCount);

        // 第 5 步：向下对齐后夹紧。hi < lo（内存太小）时落到 lo——
        // 保「块 > 缓存」比保并行度更重要：块小于缓存会静默测错东西，块数不足只是慢。
        long chunk = hi / AlignMiB * AlignMiB;
        chunk = Math.Clamp(chunk, lo, MaxChunkMiB);
        if (chunk < lo) chunk = lo;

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
