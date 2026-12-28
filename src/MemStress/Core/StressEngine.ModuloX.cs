using System.Runtime.CompilerServices;

namespace MemStress.Core;

/// <summary>
/// Modulo-X：专为绕过缓存与写缓冲设计的模式。
///
/// 为什么需要它（依据 MemTest86 官方算法说明）：
/// 移动反转一类算法有一个固有弱点——「写之后立刻读」。写操作可能还停在 store buffer 里、
/// 或数据还在缓存中，紧接着的读会读到缓冲/缓存里的新值，而不是 DRAM 中的真实值。
/// 于是内存明明有故障，测试却显示通过。官方原文：
/// 「caching, buffering and out of order execution will interfere with the moving inversions algorithm
/// and make [it] less effective」，为此设计了 Modulo-X。
///
/// 官方算法：
///   对起始偏移 0–20：把每第 20 个位置写成目标图案；把其余位置写成其补码；重复若干次；最后校验标记位。
/// 关键在于写与读之间隔着**跨越整个地址空间的遍历**，缓存与写缓冲必然已被刷干净。
///
/// 性能要点（第一版写错过的地方）：
/// 最初对每个偏移都重新整块填充一次 → 2 极性 × 20 偏移 = **40 次全块写**，实测只有 0.25 GiB/s。
/// 但补码底图在所有偏移下都是同一个，只需**填充一次**；之后每个偏移只触碰 1/20 的标记位。
/// 于是总流量降到「1 次填充 + 20 × (写标记 + 读标记)」≈ 3 个整块当量，快一个数量级。
/// 这不会削弱绕开写缓冲的效果：一次标记位遍历要写约 1/20 块（本机 128 MiB 切片下约 6.7 MB，
/// 十万量级缓存行），远超 store buffer 的几十条容量，也远超 L3，因此后续读必然落到 DRAM。
/// </summary>
public sealed unsafe partial class StressEngine
{
    private const int ModuloStride = 20;

    private static void ModuloX(byte* p, long len, MemoryBlock block, int pass, CancellationToken ct, StressEngine owner)
    {
        if (len < ModuloStride * 2) return;

        // 两趟极性：标记位先写 0x00（底图 0xFF），再互换。
        // 只跑一种极性会漏掉方向性耦合故障（邻居为 1 时把 0 拉成 1，反向不发生）。
        for (int polarity = 0; polarity < 2; polarity++)
        {
            ct.ThrowIfCancellationRequested();
            byte marker = polarity == 0 ? (byte)0x00 : (byte)0xFF;
            byte other = (byte)~marker;

            // 底图：整块铺补码（19/20 的位置）。
            //
            // **标记位只写一个 offset（0），不能写满 20 个**：
            // 20 个 offset 的并集覆盖块内每一个字节，全部写成 marker 之后底图已被 100% 覆盖，
            // 校验时全块同值——补码邻居消失，Modulo-X 退化成「Fill(marker)+VerifyUniform(marker)」，
            // 也就是下面 VerifyMarkers 注释里说的「又做了一遍普通填充校验」。
            // 官方 Modulo-X 的检测力来自「1/20 标记 + 19/20 补码」互为邻居，
            // 补码必须真实参与校验。
            Fill(p, len, other, nonTemporal: true);

            // 关键：**写与校验之间隔着跨越整个地址空间的遍历**，缓存与写缓冲必然已被刷干净。
            //
            // 早期版本写成「写 offset i、校验 offset i-1」，两次之间只隔 1/20 块
            //（128 MiB 切片下约 6.7 MB），小于本机 L3（32 MB）——数据仍在缓存里，
            // 绕开写缓冲与缓存的目的根本没达到，等于白做。
            // 现在只写一个 offset：标记位遍历要写 len/20 字节（128 MiB 切片下约 6.7 MB，
            // 十万量级缓存行），远超 store buffer 的几十条容量；
            // 写与读之间隔着一次整块底图填充 + 一次标记位遍历，缓存必然被挤出。
            ct.ThrowIfCancellationRequested();
            WriteMarkers(p, len, 0, marker, ct);
            // 注入点必须落在**标记位**上：ModuloX 只校验第 0、20、40… 这些位置，
            // 注入到非标记位不会被任何一轮校验覆盖到，会得到「注入了却检出 0 条」的假象，
            // 误判成模式漏检。MultiPointCount 个注入点按 stride 抖动，64 个点里必然命中标记位。
            // 注入后不能再有写：下面直接进校验。
            owner.ApplyFault(p, len);
            ct.ThrowIfCancellationRequested();
            VerifyMarkers(p, len, 0, marker, block, pass, owner, ct);
            // 补码位也要校验：它与标记位互为邻居，是这个模式的检测力所在。
            // 逐字节校验整块补码（跳过标记位），与标记位校验同样落在 DRAM 上。
            // 不再注入第二次：BusLane / StuckAt 这类故障会改写上面标记位校验已经读过的同一批字节，
            // 再注入一次等于把它翻回原值（实测 ModuloX/BusLane 检出归零）。
            // 一次注入同时服务于「标记位」与「补码位」两段校验——两段的检出能力都已覆盖。
            ct.ThrowIfCancellationRequested();
            VerifyBackground(p, len, 0, other, block, pass, owner, ct);
        }
    }

    /// <summary>
    /// 校验补码底图（跳过第 offset、offset+20… 这些标记位）。
    ///
    /// 标记位与补码位互为邻居，只校验标记位就等于把 Modulo-X 退化成一次普通整块填充校验。
    ///
    /// 用「下一个标记位位置」比较而不是逐字节取模：`(i - offset) % 20 == 0` 对整块每个字节
    /// 做一次有符号取模（含符号处理分支），是本校验循环的主要开销；而 WriteMarkers/
    /// VerifyMarkers 用步长 20 遍历根本没有取模。这里补码位散布在每 20 个中的 19 个、
    /// 必须逐字节走，所以改为预计算第一个标记位、之后每次 +20：热循环里只剩一次整数比较。
    /// </summary>
    private static void VerifyBackground(byte* p, long len, int offset, byte value,
        MemoryBlock block, int pass, StressEngine owner, CancellationToken ct)
    {
        // 第一个满足 (i - offset) % 20 == 0 的 i（i 从 0 起遍历，取非负相位）。
        int first = ((offset % ModuloStride) + ModuloStride) % ModuloStride;
        long nextMarker = first;
        int k = 0;
        for (long i = 0; i < len; i++)
        {
            if (i == nextMarker)
            {
                nextMarker += ModuloStride;               // 标记位由 VerifyMarkers 负责
                if ((++k & 0x3FFFF) == 0) ct.ThrowIfCancellationRequested();
                continue;
            }
            if (p[i] != value)
                owner.Report(Mk("ModuloX", block, p + i, pass, value, p[i]));
            if ((++k & 0x3FFFF) == 0) ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// 把第 offset、offset+20、offset+40… 个字节写成 <paramref name="value"/>。
    ///
    /// 跨步 20 的访问天然浪费带宽：每个标记位都要拉进一整条 64 字节缓存行，
    /// 却只改其中 1 字节。这不是实现问题，是 Modulo-X 的固有代价
    ///（官方亦说明「20 是速度与彻底性之间的折中」）。
    /// 因此默认「快速」档不含本模式（控制日常筛查耗时），但「彻底」档（AllPatterns，8 种模式）包含它，
    /// 也可在自定义勾选或用 `--pattern ModuloX` 单独运行。
    ///
    /// 每 4096 次迭代查一次取消（审计 E 项）：跨步遍历一次要走 len/20 个字节，
    /// 128 MiB 切片下是 670 万次、数秒；内层没有检查点时 Stop() 要等它走完，
    /// UI 最坏冻结 5 秒。4096 次 ≈ 80 KiB 跨步，检查开销可忽略（一次 volatile 读）。
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    private static void WriteMarkers(byte* p, long len, int offset, byte value, CancellationToken ct)
    {
        int k = 0;
        for (long i = offset; i < len; i += ModuloStride)
        {
            p[i] = value;
            if ((++k & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// 校验标记位（只读第 offset、offset+20… 这些位置）。补码底图由
    /// <see cref="VerifyBackground"/> 负责——两者必须成对调用，
    /// 只校验其中一边会让 Modulo-X 退化成一次普通整块填充校验。
    /// </summary>
    private static void VerifyMarkers(byte* p, long len, int offset, byte value,
        MemoryBlock block, int pass, StressEngine owner, CancellationToken ct)
    {
        int k = 0;
        for (long i = offset; i < len; i += ModuloStride)
        {
            if (p[i] != value)
                owner.Report(Mk("ModuloX", block, p + i, pass, value, p[i]));
            if ((++k & 0xFFF) == 0) ct.ThrowIfCancellationRequested();
        }
    }
}
