using MemStress.Core;

namespace MemStress;

/// <summary>
/// 块大小契约的自检（审计 F 项，2026-12-01）。
///
/// 守什么：<see cref="MemoryArena.Allocate"/> 要求 chunkBytes ≥ 1 MiB 且为 32 的倍数。
/// 向量循环在 1.4 版删掉了「小长度兜底分支」，依据就是这个契约。此前它只散落在
/// 5 处注释里，没有运行时保护——有人把 Allocate 里的 Math.Max 改小时，
/// 向量循环会越界读，那是静默的内存破坏。
///
/// 为什么单独一项自检：契约从「注释」变成「断言」后，必须有一条能到达它的测试，
/// 否则断言本身就是没验证过的代码。
///
/// 验三件事：
///   1) 小于 1 MiB 的块被拒（抛 ArgumentOutOfRangeException）；
///   2) 非 32 倍数的块被拒；
///   3) 合法值照常放行（防止断言写过头，把正常请求也拒掉）。
/// 第 3 项用最小合法值直接调 Win32 分配 1 MiB，立即释放。
/// </summary>
public static partial class SelfTest
{
    internal static int RunArenaGuardTest()
    {
        int fail = 0;
        Console.WriteLine("[arena-guard] 1) 小于 1 MiB 的块大小必须被拒绝");
        if (!ExpectRejected(64 * 1024, "64 KiB")) fail++;

        Console.WriteLine("[arena-guard] 2) 非 32 字节倍数的块大小必须被拒绝");
        if (!ExpectRejected(1 << 20 | 1, "1 MiB + 1 B")) fail++;

        Console.WriteLine("[arena-guard] 3) 合法值（最小 1 MiB）必须放行");
        try
        {
            var r = MemoryArena.Allocate(1 << 20, 1 << 20, 1);
            bool ok = r.Blocks.Count == 1 && r.Blocks[0].Size == (1 << 20);
            foreach (var b in r.Blocks) b.Release();
            string firstInfo = r.Blocks.Count > 0 ? $"{r.Blocks[0].Size / 1024} KiB" : "块列表为空";
            Console.WriteLine($"[arena-guard]   {(ok ? "OK  " : "FAIL")} 分配到 {r.Blocks.Count} 块，首块 {firstInfo}");
            if (!ok) fail++;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[arena-guard]   FAIL 合法值被拒：{ex.GetType().Name}: {ex.Message}");
            fail++;
        }

        Console.WriteLine(fail == 0 ? "[arena-guard] PASS" : $"[arena-guard] FAIL（{fail} 项）");
        return fail == 0 ? 0 : 2;
    }

    /// <summary>断言 Allocate 对这个 chunkBytes 抛 ArgumentOutOfRangeException。返回 true 表示被正确拒绝。</summary>
    private static bool ExpectRejected(int chunkBytes, string label)
    {
        try
        {
            // totalBytes 给够，确保被拒的原因只能是 chunkBytes 而不是总量。
            var r = MemoryArena.Allocate(4L << 20, chunkBytes, 1);
            foreach (var b in r.Blocks) b.Release();
            Console.WriteLine($"[arena-guard]   FAIL {label} 未被拒绝（分到了 {r.Blocks.Count} 块）");
            return false;
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Console.WriteLine($"[arena-guard]   OK   {label} 已拒绝：{ex.Message}");
            return true;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[arena-guard]   FAIL {label} 抛了别的异常：{ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }
}
