using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace MemStress.Core;

/// <summary>
/// 内存分配方式。**目前只有 <see cref="Normal"/>（4 KB 页）一种**——大页已于 2026-12-06 移除
/// （见 <see cref="MemoryArena"/> 的说明）。
///
/// 枚举本身保留：它进报告的「分配方式」字段（<c>AllocationKind</c>），下游可能按该列名解析，
/// 删掉会改报告结构。将来若要加回大页或别的方式，这里有现成的位置。
/// </summary>
public enum AllocationKind { Normal }

/// <summary>一块已分配并可直接读写的测试内存。</summary>
public sealed unsafe class MemoryBlock
{
    public int Index { get; init; }
    public byte* Base { get; init; }
    public long Size { get; init; }
    public AllocationKind Kind { get; init; }
    public int NumaNode { get; init; }
    private int _released;

    /// <summary>
    /// 释放本块。可重复调用，且并发调用安全——用 Interlocked 抢释放权。
    ///
    /// 这不是防御性编程：GUI 里「停止」会在后台线程 Dispose 引擎，而关窗时主线程又会 Dispose 一次，
    /// 两条路径都会走到这里。原先是 `if (Released) return;` 的 check-then-act，
    /// 两个线程同时通过检查就会对同一地址调用两次 VirtualFree——第二次释放的是已被回收的地址，
    /// 在开了「终止堆损坏」的调试环境里会直接崩。
    /// </summary>
    public bool Release()
    {
        if (Base == null) return true;
        if (Interlocked.Exchange(ref _released, 1) != 0) return true;
        // 返回值必须往上报：失败意味着这块内存没还回去，下一轮分配更容易失败，
        // 而早先这里丢弃结果，失败与成功在日志里长得一模一样。
        return Native.VirtualFree((IntPtr)Base, UIntPtr.Zero, Native.MEM_RELEASE);
    }

    public bool Released => Volatile.Read(ref _released) != 0;
}

/// <summary>
/// 内存分配器：按块分配，每块用 <c>VirtualAllocExNuma</c> 落在指定 NUMA 节点上。
///
/// **不使用大页**（2026-12-06 移除）。移除前的实测结论：
/// · 吞吐 16.52（大页）vs 16.14（4 KB）GiB/s——差异 2.3%，噪声级；
/// · 故障注入检出（BusLane）两者都是 200 条，无差异；
/// · 大页要求 <c>SeLockMemoryPrivilege</c>（管理员），让「普通用户可用」变成「管理员可用」；
/// · 大页要物理连续的区间，碎片化后失败 err=1450，整批释放重来一遍（分配变慢）；
/// · 还会与 y-cruncher 交叉验证抢大页（压测内存没放干净 → 对手直接分配失败）。
///
/// 而大页本来就不解决检测力问题：MemTest86 官方算法说明（memtest86.com/tech_memtest-algoritm.html）
/// 列出的干扰源是 caching / buffering / out-of-order execution，对应解法是 Modulo-X 与
/// 非临时写——本项目两者都已实现（<c>StressEngine.Patterns.cs</c> 的 nonTemporal、
/// <c>StressEngine.ModuloX.cs</c> 的跨步访问）。大页解决的是 TLB 压力，那是性能问题，
/// 不是「坏单元读不出来」的问题。
/// </summary>
public static unsafe class MemoryArena
{
    public sealed class Result
    {
        public List<MemoryBlock> Blocks { get; } = new();
        public AllocationKind Kind { get; set; } = AllocationKind.Normal;
        public string Note { get; set; } = "";
        public long TotalBytes => Blocks.Sum(b => b.Size);
    }

    /// <summary>
    /// 按块分配。每块 4 KB 页，落在指定 NUMA 节点上。
    /// </summary>
    public static Result Allocate(long totalBytes, int chunkBytes, int numaNodes,
        Action<long>? progress = null, CancellationToken ct = default)
    {
        // 块大小契约（审计 F 项，2026-12-01）：≥ 1 MiB 且为 32 的倍数。
        // 向量循环（Fill / WalkInvert / VerifyUniform 等）在 1.4 版删掉了所有「小长度兜底分支」，
        // 依据就是这个契约；此前它只散落在 5 处注释里，没有运行时保护。有人把下面的 Math.Max
        // 改小、或改 SliceBytes 的 Clamp 下限时，向量循环会读越界——那是静默的内存破坏。
        // 抛异常而不是静默夹紧：静默夹紧会让「用户要 1 MiB 块」悄悄变成别的值，
        // 报告里却仍写着他的输入。ParameterOutOfRange 会一路冒到 GUI 的启动失败分支。
        if (chunkBytes < (1 << 20) || (chunkBytes & 31) != 0)
            throw new ArgumentOutOfRangeException(nameof(chunkBytes), chunkBytes,
                $"块大小必须 ≥ 1 MiB 且为 32 字节的倍数，收到 {chunkBytes} B");
        chunkBytes = Math.Max(chunkBytes, 1 << 20);
        int chunkCount = (int)Math.Max(1, totalBytes / chunkBytes);

        var plain = TryAllocateChunks(chunkBytes, chunkCount, numaNodes, progress, ct, out string e4);
        if (plain == null) throw new OutOfMemoryException($"分配失败：{e4}");
        plain.Kind = AllocationKind.Normal;
        plain.Note = UiLanguage.L("Alloc.Plain4K");
        return plain;
    }

    private static Result? TryAllocateChunks(int chunkBytes, int chunkCount, int numaNodes,
        Action<long>? progress, CancellationToken ct, out string error)
    {
        error = "";
        var result = new Result();
        long size = chunkBytes;
        long done = 0;
        try
        {
            for (int i = 0; i < chunkCount; i++)
            {
                ct.ThrowIfCancellationRequested();
                uint flags = Native.MEM_COMMIT | Native.MEM_RESERVE;
                int node = numaNodes > 1 ? i % numaNodes : 0;
                IntPtr p = Native.VirtualAllocExNuma(Native.GetCurrentProcess(), IntPtr.Zero, (UIntPtr)(ulong)size,
                    flags, Native.PAGE_READWRITE, (uint)node);
                if (p == IntPtr.Zero)
                {
                    int code = Marshal.GetLastWin32Error();
                    error = $"VirtualAllocExNuma 失败，Win32 错误 {code}（{DescribeWin32(code)}），已分配 {done / 1048576} MiB";
                    foreach (var b in result.Blocks) b.Release();
                    result.Blocks.Clear();
                    return null;
                }
                var block = new MemoryBlock { Index = i, Base = (byte*)p, Size = size, NumaNode = node, Kind = AllocationKind.Normal };
                result.Blocks.Add(block);
                done += size;
                progress?.Invoke(done);
            }
            return result;
        }
        catch (Exception)
        {
            // 已提交的内存必须还回去，否则进程退出前这段时间里内存一直占着，
            // 下一轮分配会失败。一律先还再抛。
            foreach (var b in result.Blocks) b.Release();
            result.Blocks.Clear();
            throw;
        }
    }

    public static string DescribeWin32(int code) => code switch
    {
        5 => "拒绝访问",
        8 => "内存不足",
        87 => "参数错误",
        1450 => "系统资源不足：可用内存不足，或被其它进程占用",
        1455 => "页面文件太小",
        _ => "未知"
    };
}
