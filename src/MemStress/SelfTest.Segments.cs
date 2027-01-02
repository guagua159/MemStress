using MemStress.Core;

namespace MemStress;

/// <summary>
/// 逐段注入自检（--segmenttest）。
///
/// 解决什么：注入矩阵每格只跑一个模式，默认注入落在**第 1 段**校验之前。于是
/// Checkerboard / ModuloX 的第二极性、MovingInversion 的反向遍历、WalkingOnes 的收尾
/// 整块校验、BlockCopy 的反向搬运——这些段即使校验逻辑写错，矩阵照样全绿。
///
/// 做法：对每个模式的每一段，单独武装该段并断言检出，走的是与生产完全相同的
/// RunPattern 内核（RunInjectedForTest），不另写一套校验；否则测的就不是生产逻辑。
///
/// 不覆盖 Retention：它按 worker 批量静置驻留（静置时长默认 10 秒、1~60 秒可调）并受整轮预算闸约束，
/// 它的两段结构与 Checkerboard/ModuloX 同构（写 → 注入 → 静置 → 校验，两种极性），
/// 静置路径另由手工 --pattern Retention 验证。
/// </summary>
public static partial class SelfTest
{
    internal static int RunSegmentTest()
    {
        Console.WriteLine("[segmenttest] 逐段注入：每个模式的每一段校验都必须能检出故障");

        var patterns = new[]
        {
            PatternKind.MovingInversion, PatternKind.AddressAsData, PatternKind.RandomFill, PatternKind.RandomAddr,
            PatternKind.BlockCopy, PatternKind.WalkingOnes, PatternKind.Checkerboard, PatternKind.ModuloX
        };
        // Intermittent 排除：它的语义是「有时注入有时不注入」（按整次执行决定），
        // 逐段断言没有稳定期望；间歇的「时有时无」由矩阵第 64 格单独验证。
        var faults = new[]
        {
            FaultKind.ByteFlip, FaultKind.StuckAt, FaultKind.BitFlip, FaultKind.BusLane,
            FaultKind.AddressAlias, FaultKind.Coupling, FaultKind.RowStripe, FaultKind.Burst
        };

        var arena = MemoryArena.Allocate(1 << 20, 1 << 20, 1);
        int cells = 0, failed = 0;
        try
        {
            var block = arena.Blocks[0];
            foreach (var kind in patterns)
            {
                int segments = StressEngine.SegmentCount(kind);
                for (int seg = 1; seg <= segments; seg++)
                {
                    int segFailed = 0;
                    foreach (var fault in faults)
                    {
                        cells++;
                        // 每个单元格新建引擎：Report 的跨轮去重字典按实例存，
                        // 复用会把第二次同地址注入当成「重复」而报 0 条。
                        using var engine = new StressEngine(new TestOptions
                        {
                            FaultKind = fault,
                            InjectError = true,
                            InjectSegment = seg
                        });
                        long detections = engine.RunInjectedForTest(kind, block, seg);
                        if (detections > 0) continue;
                        segFailed++;
                        failed++;
                        Console.WriteLine($"[segmenttest] FAIL {Patterns.Name(kind)} 段{seg}/{segments} {fault}：检出 0 条");
                    }
                    if (segFailed == 0)
                        Console.WriteLine($"[segmenttest]   OK   {Patterns.Name(kind)} 段{seg}/{segments}：{faults.Length} 类故障均检出");
                }
            }
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
        }

        Console.WriteLine(failed == 0
            ? $"[segmenttest] PASS {cells}/{cells}"
            : $"[segmenttest] FAIL {failed}/{cells}");
        return failed == 0 ? 0 : 2;
    }
}