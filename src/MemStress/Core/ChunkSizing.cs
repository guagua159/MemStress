namespace MemStress.Core;

/// <summary>
/// 按硬件配置推荐「块大小」。块大小同时受三个约束拉扯，这里按固定优先级求解：
///
/// 1. **并行度**（最重要，代价最大）：WorkerLoop 按块号交错分片
///    （<c>for (i = workerIndex; i &lt; Blocks.Count; i += _threads.Length)</c>），
///    块数少于 worker 数就有 worker 分不到活。本机实测（8 物理核、L3 32 MB、
///    目标约 512 MiB）：256 MiB → 2 块 → 6.75 GiB/s；64 MiB → 16 块 → 10.27 GiB/s。
///    同样是这份内存，默认值就损失了约 35% 的吞吐。
/// 2. **缓存干扰**：块必须大于 L3，否则「写完回读」的读端可能全程命中缓存，
///    测的是缓存不是内存。六个模式里五个用非临时写绕过缓存，但 BlockCopy 走
///    Buffer.MemoryCopy（会占缓存），块小于 L3 时它尤其失真。
/// 3. **大页对齐**：大页要求分配大小是 lpMin 的整数倍，不对齐会让分配器内部的
///    AlignUp 造成块数比预期少一块（MemoryArena 里踩过：请求 1216 MiB / 1 MiB 块
///    实际分配了 2432 MiB）。
///
/// 覆盖不了的场景：内存太小、两个约束打架。此时按 1 → 2 的优先级保并行度，
/// 因为「测不准但并行」还能反映真实负载，「准但只用一个核」连压力都不够。
/// </summary>
public static class ChunkSizing
{
    /// <summary>向下对齐粒度。16 MiB 是常见页大小与缓存行数的公倍数，也是界面上好看的数字。</summary>
    private const int AlignMiB = 16;

    /// <summary>
    /// 块大小的实用上限。
    ///
    /// 为什么不能只按「每核 2 块」推上限：内存充裕时 targetBytes /(核数×2) 会算出很大的块，
    /// 本机 17 GiB 可用 / 8 核就得到 1024 MiB。而实测（percent 0.05，约 1.6 GiB 目标）：
    /// 32 MiB → 10.38、64 → 10.28、128 → 10.29、256 → 9.89、512 → 6.36、1024 → 3.77 GiB/s。
    /// 1024 MiB 只剩最优值的三分之一——块太大时单块处理期间没有其它块可并行，
    /// worker 之间的负载也更容易不均（块数是核数的整数倍时最整齐，余数块会成为尾部）。
    ///
    /// 128 MiB 是本机实测的拐点：再往小吞吐不再涨，再往大开始掉。取它作为绝对上限。
    /// </summary>
    private const int PracticalMaxMiB = 128;

    /// <summary>块大小的硬上限，任何情况下不超过它。</summary>
    private const int MaxChunkMiB = 1024;

    /// <summary>L3 取不到时的占位值。取 32 MiB——覆盖绝大多数桌面 CPU 的 L3，且不至于让下限过高。</summary>
    private const long UnknownL3Bytes = 32L * 1024 * 1024;

    /// <summary>
    /// 推荐块大小（MiB）。<paramref name="targetBytes"/> 是压测打算分配的总内存，
    /// <paramref name="physicalCores"/> 是 worker 数（引擎按物理核开线程）。
    /// </summary>
    public static int RecommendChunkMiB(long targetBytes, int physicalCores)
    {
        long l3 = Native.LastLevelCacheBytes();
        if (l3 <= 0) l3 = UnknownL3Bytes;
        return RecommendChunkMiB(targetBytes, physicalCores, l3, Native.LargePageMinimum);
    }

    /// <summary>
    /// 可测试的重载：显式传入 L3 与大页尺寸，不碰 Native 探针。
    /// 这样 <c>--chunksizingtest</c> 能在任意机器上验证同一组输入得到同一组输出。
    /// </summary>
    public static int RecommendChunkMiB(long targetBytes, int physicalCores, long l3Bytes, uint largePageMin)
    {
        if (physicalCores < 1) physicalCores = 1;
        if (targetBytes < 1) targetBytes = 1;
        if (l3Bytes <= 0) l3Bytes = UnknownL3Bytes;

        // 第 1 步：下限 = L3，夹在 [16, 512] MiB。
        // 用 1×L3 而不是 StressEngine 的 4×L3——那 4 倍是「切片」的口径
        //（保证同一块内存分多次处理时每次都不命中缓存），拿来当块下限会让
        // 小块配置直接翻四倍，反而破坏并行度。
        long lo = (l3Bytes + 1024 * 1024 - 1) / (1024 * 1024);
        lo = Math.Clamp(lo, 16, 512);

        // 第 2、3 步：上限 = 每核至少 2 块，但不超过实测拐点 128 MiB。
        // 两个上限取小值：内存少时由「每核 2 块」约束（保证 worker 有活干），
        // 内存多时由 128 MiB 约束（避免大块退化成串行）。两者都必要——
        // 只留前者会在内存充裕时给出 1024 MiB（实测仅 3.77 GiB/s），
        // 只留后者会让 4 GB 机器的块数掉到个位数。
        long byCores = targetBytes / ((long)physicalCores * 2) / (1024 * 1024);
        long hi = Math.Min(byCores, PracticalMaxMiB);

        // 第 4 步：取 hi 向下对齐到 16 MiB，再夹到 [lo, MaxChunkMiB]。
        long candidate = hi / AlignMiB * AlignMiB;
        long result = Math.Clamp(candidate, lo, MaxChunkMiB);
        if (result < lo) result = lo;   // Math.Clamp 已保证，留着表明「内存太小保下限」的意图

        // 第 5 步：大页开启时向上对齐到 lpMin。只在大页确实可用时做——
        // lpMin 为 0 表示这台机器不支持大页，此时多对齐一次没有意义。
        if (largePageMin > 1)
        {
            long alignMiB = (largePageMin + 1024 * 1024 - 1) / (1024 * 1024);
            if (alignMiB > 1) result = (result + alignMiB - 1) / alignMiB * alignMiB;
        }
        return (int)result;
    }

    /// <summary>
    /// 给界面看的推荐理由。必须带实际块数，用户才能核对——
    /// 只说「推荐 128 MiB」而不说能分几块，等于让他相信一个无法验证的数字。
    ///
    /// 写成一行紧凑格式：这段文字放在「块大小」输入框下方、参数栏只有 330px 宽，
    /// 分行太多会把下面的「轮数/时长」挤出可视区（实测 5 行就发生）。
    /// </summary>
    public static string Explain(long targetBytes, int physicalCores)
    {
        long l3 = Native.LastLevelCacheBytes();
        long l3Shown = l3 > 0 ? l3 : UnknownL3Bytes;
        uint lpMin = Native.LargePageMinimum;
        int chunk = RecommendChunkMiB(targetBytes, physicalCores, l3Shown, lpMin);

        long chunkBytes = (long)chunk * 1024 * 1024;
        long blocks = Math.Max(1, targetBytes / chunkBytes);

        string memText = targetBytes >= 1024L * 1024 * 1024
            ? $"{targetBytes / (double)(1024L * 1024 * 1024):F0} GB"
            : $"{targetBytes / (1024 * 1024)} MB";
        string l3Text = l3 > 0 ? $"L3 {l3Shown / (1024 * 1024)} MB" : "L3 未知";

        double perWorker = blocks / (double)Math.Max(1, physicalCores);
        string verdict = perWorker >= 2 ? "并行充足" : perWorker >= 1 ? "每核 1 块" : "部分 worker 空闲";

        return $"推荐 {chunk} MiB（{memText}/{physicalCores} 核/{l3Text}，可分 {blocks} 块，{verdict}）";
    }
}
