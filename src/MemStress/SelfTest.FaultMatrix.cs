using System.Numerics;
using MemStress.Core;

namespace MemStress;

/// <summary>新精确故障注入矩阵的单格结果（--faultmatrix）。</summary>
public sealed class FaultMatrixCellResult
{
    public string Category { get; set; } = "";
    public string Pattern { get; set; } = "";
    public string Fault { get; set; } = "";
    public int Segment { get; set; }
    public long TrueErrors { get; set; }
    public long ReportedErrors { get; set; }
    public bool Passed { get; set; }
    public string Reason { get; set; } = "";
    public double ElapsedMs { get; set; }

    public string Label => string.IsNullOrEmpty(Fault)
        ? $"{Category}:{Pattern}"
        : Segment > 0 ? $"{Pattern}/{Fault}/段{Segment}" : $"{Pattern}/{Fault}";
}

/// <summary>新精确故障注入矩阵的总报告（--faultmatrix --result-json）。</summary>
public sealed class FaultMatrixReport
{
    public bool Passed { get; set; }
    public int TotalCells { get; set; }
    public int PassedCells { get; set; }
    public int FailedCells { get; set; }
    public int CoreCells { get; set; }
    public int BaselineCells { get; set; }
    public int IntermittentCells { get; set; }
    public double ElapsedMs { get; set; }
    public List<FaultMatrixCellResult> Failures { get; set; } = new();
}

public static partial class SelfTest
{
    // 全部非 Retention 压测模式（8 个，含 RandomAddr）；Retention 静置物理下限 180s，不能假时钟加速，
    // 其读写边界与调度由单测覆盖（矩阵从来不注入 Retention，这里同样不假装覆盖）。
    private static readonly PatternKind[] FaultMatrixPatterns =
    {
        PatternKind.MovingInversion, PatternKind.AddressAsData, PatternKind.RandomFill,
        PatternKind.BlockCopy, PatternKind.WalkingOnes, PatternKind.Checkerboard, PatternKind.ModuloX, PatternKind.RandomAddr
    };

    private static readonly FaultKind[] FaultMatrixFaults =
    {
        FaultKind.ByteFlip, FaultKind.StuckAt, FaultKind.BitFlip, FaultKind.BusLane,
        FaultKind.AddressAlias, FaultKind.Coupling, FaultKind.RowStripe, FaultKind.Burst
    };

    private const long FaultMatrixBlockBytes = 2L * 1024 * 1024; // 2 MiB：小于 SliceBytes 下限 4 MiB，保证整块单切片

    public static int RunFaultMatrix(string[]? args = null) =>
        RunFaultMatrixCli(args ?? Array.Empty<string>());

    private static int RunFaultMatrixCli(string[] args)
    {
        string resultJson = GetString(args, "--result-json", "");
        FaultMatrixReport report;
        try
        {
            report = RunFaultMatrixCore();
        }
        catch (Exception ex)
        {
            report = new FaultMatrixReport
            {
                Passed = false,
                FailedCells = 1,
                TotalCells = 1,
                Failures = { new FaultMatrixCellResult { Category = "exception", Reason = ex.ToString(), Passed = false } }
            };
        }

        Console.WriteLine($"[faultmatrix] 核心段×故障格 {report.CoreCells}，清洁基线格 {report.BaselineCells}，间歇精确序列格 {report.IntermittentCells}");
        foreach (var f in report.Failures)
            Console.WriteLine($"[faultmatrix] FAIL {f.Label}：{f.Reason}（true={f.TrueErrors} reported={f.ReportedErrors}）");

        Console.WriteLine(report.Passed
            ? $"[faultmatrix] PASS {report.PassedCells}/{report.TotalCells}（{report.ElapsedMs / 1000.0:F2}s）"
            : $"[faultmatrix] FAIL {report.FailedCells}/{report.TotalCells}（{report.ElapsedMs / 1000.0:F2}s）");

        int code = FaultMatrixExitCode(report);
        if (resultJson.Length > 0)
        {
            try
            {
                string full = Path.GetFullPath(resultJson);
                string? dir = Path.GetDirectoryName(full);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = full + ".tmp";
                File.WriteAllText(tmp, System.Text.Json.JsonSerializer.Serialize(report,
                    new System.Text.Json.JsonSerializerOptions { WriteIndented = true }), new System.Text.UTF8Encoding(false));
                File.Move(tmp, full, overwrite: true);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"[faultmatrix] 结果 JSON 写入失败：{ex.Message}");
                if (code == 0) code = 2;
            }
        }
        return code;
    }

    internal static int FaultMatrixExitCode(FaultMatrixReport report) => report.Passed ? 0 : 2;

    /// <summary>
    /// 执行新精确故障注入矩阵（纯进程内内存操作，不写日志文件、不改全局语言、不留子进程）。
    /// 三部分：① 全模式全段×8 确定性故障逐样本偏移与掩码核对；② 全模式不注入清洁基线零误报；
    /// ③ 间歇故障 90 次连续武装逐次严格序列核对（精确匹配 serial%3==0 跳过，不再用真睡+宽窗口）。
    /// cellRunnerForTest 仅供负向自测替换单格运行结果以模拟「引擎漏检」；生产调用传 null 走真实内核。
    /// </summary>
    internal static unsafe FaultMatrixReport RunFaultMatrixCore(
        IReadOnlyList<PatternKind>? patterns = null,
        Func<EngineCore, FaultKind, PatternKind, MemoryBlock, int, long>? cellRunnerForTest = null)
    {
        var patternList = patterns ?? FaultMatrixPatterns;
        var report = new FaultMatrixReport();
        var allCells = new List<FaultMatrixCellResult>();
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var arena = MemoryArena.Allocate(FaultMatrixBlockBytes, (int)FaultMatrixBlockBytes, 1);
        var intArena = MemoryArena.Allocate(1024 * 1024, 1024 * 1024, 1);
        try
        {
            var block = arena.Blocks[0];
            // 单切片前提（PointAt 偏移换算依赖整块一个切片）：2 MiB 小于 SliceBytes 下限 4 MiB。
            if (block.Size > EngineCore.SliceBytes)
                throw new InvalidOperationException($"矩阵块大小 {block.Size} 超过切片大小 {EngineCore.SliceBytes}，偏移位置假设不成立");

            // ① 全段 × 全确定性故障精确格
            foreach (var kind in patternList)
            {
                int segments = EngineCore.SegmentCount(kind);
                foreach (int seg in Enumerable.Range(1, segments))
                {
                    foreach (var fault in FaultMatrixFaults)
                    {
                        var cs = System.Diagnostics.Stopwatch.StartNew();
                        FaultMatrixCellResult cell;
                        try
                        {
                            using var eng = new EngineCore(new TestOptions
                            {
                                FaultKind = fault, InjectError = true, InjectSegment = seg
                            });
                            long delta = cellRunnerForTest != null
                                ? cellRunnerForTest(eng, fault, kind, block, seg)
                                : eng.RunInjectedForTest(kind, block, seg);
                            var samples = eng.FrozenSamples;
                            string? err = ValidateCellSamples(fault, block.Size, samples, delta, eng.ReportedErrors);
                            // 再把偏移相对块基址核对到「该模式该段实际传给 ApplyFault 的区间」：
                            // BlockCopy 第 1 段在 p+half（长 half）、第 2 段在 p（长 half），其余在 p（长 block.Size）。
                            if (err == null)
                                err = ValidateInjectionOffsetsOnly(fault, kind, block.Size, seg, samples);
                            cell = new FaultMatrixCellResult
                            {
                                Category = "core", Pattern = Patterns.Name(kind), Fault = fault.ToString(), Segment = seg,
                                TrueErrors = delta, ReportedErrors = eng.ReportedErrors,
                                Passed = err == null, Reason = err ?? "", ElapsedMs = cs.Elapsed.TotalMilliseconds
                            };
                        }
                        catch (Exception ex)
                        {
                            cell = new FaultMatrixCellResult
                            {
                                Category = "core", Pattern = Patterns.Name(kind), Fault = fault.ToString(), Segment = seg,
                                Passed = false, Reason = "执行异常：" + ex.Message, ElapsedMs = cs.Elapsed.TotalMilliseconds
                            };
                        }
                        allCells.Add(cell);
                    }
                }
            }

            // ② 清洁基线：不注入时整模式跑一趟必须零误报
            foreach (var kind in patternList)
            {
                var cs = System.Diagnostics.Stopwatch.StartNew();
                FaultMatrixCellResult cell;
                try
                {
                    using var eng = new EngineCore(new TestOptions { InjectError = false });
                    eng.RunPatternForTest(kind, block.Base, block.Size, block, pass: 1);
                    long errCount = eng.Errors;
                    cell = new FaultMatrixCellResult
                    {
                        Category = "baseline", Pattern = Patterns.Name(kind), TrueErrors = errCount,
                        ReportedErrors = eng.ReportedErrors,
                        Passed = errCount == 0, Reason = errCount == 0 ? "" : $"不注入时基线出现 {errCount} 条误报",
                        ElapsedMs = cs.Elapsed.TotalMilliseconds
                    };
                }
                catch (Exception ex)
                {
                    cell = new FaultMatrixCellResult
                    {
                        Category = "baseline", Pattern = Patterns.Name(kind), Passed = false,
                        Reason = "执行异常：" + ex.Message, ElapsedMs = cs.Elapsed.TotalMilliseconds
                    };
                }
                allCells.Add(cell);
            }

            // ③ 间歇精确序列：90 次武装（serial 从 1 开始，每 3 次跳一次），逐次核对且核对引擎累计计数 60/30
            {
                var cs = System.Diagnostics.Stopwatch.StartNew();
                FaultMatrixCellResult cell;
                try
                {
                    using var eng = new EngineCore(new TestOptions
                    {
                        FaultKind = FaultKind.Intermittent, InjectError = true
                    });
                    var iblock = intArena.Blocks[0];
                    var deltas = new List<long>(90);
                    for (int i = 0; i < 90; i++)
                        deltas.Add(eng.RunInjectedForTest(PatternKind.MovingInversion, iblock, segment: 1));

                    string? err = ValidateIntermittentSequence(deltas);
                    if (err == null && (eng.IntermittentApplied != 60 || eng.IntermittentSkipped != 30))
                        err = $"引擎间歇累计计数不符：applied={eng.IntermittentApplied}（应 60） skipped={eng.IntermittentSkipped}（应 30）";
                    cell = new FaultMatrixCellResult
                    {
                        Category = "intermittent", Pattern = Patterns.Name(PatternKind.MovingInversion),
                        Fault = FaultKind.Intermittent.ToString(),
                        TrueErrors = deltas.Count(d => d > 0), ReportedErrors = eng.IntermittentApplied,
                        Passed = err == null, Reason = err ?? "", ElapsedMs = cs.Elapsed.TotalMilliseconds
                    };
                }
                catch (Exception ex)
                {
                    cell = new FaultMatrixCellResult
                    {
                        Category = "intermittent", Passed = false, Reason = "执行异常：" + ex.Message,
                        ElapsedMs = cs.Elapsed.TotalMilliseconds
                    };
                }
                allCells.Add(cell);
            }
        }
        finally
        {
            foreach (var b in arena.Blocks) b.Release();
            arena.Blocks.Clear();
            foreach (var b in intArena.Blocks) b.Release();
            intArena.Blocks.Clear();
        }

        sw.Stop();
        FillSummary(report, allCells);
        report.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        return report;
    }

    private static void FillSummary(FaultMatrixReport report, List<FaultMatrixCellResult> allCells)
    {
        report.TotalCells = allCells.Count;
        report.PassedCells = allCells.Count(c => c.Passed);
        report.FailedCells = allCells.Count(c => !c.Passed);
        report.CoreCells = allCells.Count(c => c.Category == "core");
        report.BaselineCells = allCells.Count(c => c.Category == "baseline");
        report.IntermittentCells = allCells.Count(c => c.Category == "intermittent");
        report.Passed = report.FailedCells == 0;
        report.Failures = allCells.Where(c => !c.Passed).ToList();
    }

    private static long PointAtOffset(long len, int i, int total) =>
        total <= 0 ? 0 : Math.Clamp(len * i / total + (long)i * 37, 0, Math.Max(0, len - 1));

    private static void InjectionGeometry(PatternKind pattern, long blockSize, int segment, out long baseOffset, out long segLen)
    {
        if (pattern == PatternKind.BlockCopy)
        {
            long half = blockSize / 2 & ~31L;
            if (segment == 1) { baseOffset = half; segLen = half; }
            else { baseOffset = 0; segLen = half; }
        }
        else
        {
            baseOffset = 0;
            segLen = blockSize & ~7L;
        }
    }

    private static HashSet<long> BuildAllowedOffsets(FaultKind fault, long baseOffset, long segLen)
    {
        var set = new HashSet<long>();
        if (fault is FaultKind.BusLane)
        {
            const long spanBytes = 4096;
            long span = Math.Min(segLen, spanBytes) & ~7L;
            for (long off = 0; off + 8 <= span; off += 8) set.Add(baseOffset + off + 3);
            return set;
        }
        if (fault == FaultKind.RowStripe)
        {
            const long stripe = 256;
            for (int i = 0; i < 64 / 4; i++)
            {
                long start = PointAtOffset(segLen, i * 4, 64);
                long end = Math.Min(segLen, start + stripe);
                for (long off = start; off < end; off++) set.Add(baseOffset + off);
            }
            return set;
        }
        if (fault == FaultKind.Burst)
        {
            const long burst = 32;
            for (int i = 0; i < 64 / 4; i++)
            {
                long start = PointAtOffset(segLen, i * 4, 64) + 24;
                long end = Math.Min(segLen, start + burst);
                for (long off = start; off < end; off++) set.Add(baseOffset + off);
            }
            return set;
        }

        for (int i = 0; i < 64; i++)
        {
            long off = PointAtOffset(segLen, i, 64);
            set.Add(baseOffset + off);
            if (fault == FaultKind.Coupling && off + 1 < segLen)
                set.Add(baseOffset + off + 1); // 侵略位（bit0 可能改变）与受害位（+1 字节）
        }
        return set;
    }

    private static string? ValidateInjectionOffsetsOnly(
        FaultKind fault, PatternKind pattern, long blockSize, int segment, IReadOnlyList<MemoryError> samples)
    {
        InjectionGeometry(pattern, blockSize, segment, out long baseOffset, out long segLen);
        var allowed = BuildAllowedOffsets(fault, baseOffset, segLen);
        foreach (var e in samples)
        {
            for (int j = 0; j < 8; j++)
            {
                byte expB = (byte)(e.Expected >> (8 * j));
                byte actB = (byte)(e.Actual >> (8 * j));
                if (expB == actB) continue;
                long pos = e.OffsetInBlock + j;
                if (!allowed.Contains(pos))
                    return $"偏移 {pos} 不在该模式第 {segment} 段注入区间内（疑跨段污染或误报）";
            }
        }
        return null;
    }

    /// <summary>
    /// 纯函数判据：核对某注入格的检出样本列表、真值计数与逐条上报计数是否满足该故障的物理特征。
    /// 通过返回 null，失败返回具体原因——单独拆成纯函数便于负向变异测试直接验证判据本身不瞎。
    /// </summary>
    internal static string? ValidateCellSamples(
        FaultKind fault, long blockSize, IReadOnlyList<MemoryError> samples, long trueErrors, long reportedErrors)
    {
        if (trueErrors <= 0) return $"真值检出计数为 {trueErrors}（漏检）";
        if (reportedErrors <= 0 || samples.Count == 0) return "逐条上报样本为 0（漏检或未记录）";
        if (trueErrors < reportedErrors) return $"账本口径异常：真值 {trueErrors} < 逐条上报 {reportedErrors}";
        if (samples.Count != reportedErrors) return $"样本快照 {samples.Count} 与逐条上报 {reportedErrors} 不一致";

        foreach (var e in samples)
        {
            if (e.OffsetInBlock < 0 || e.OffsetInBlock + 8 > blockSize)
                return $"样本块内偏移越界：OffsetInBlock={e.OffsetInBlock}，块大小={blockSize}";

            if (fault == FaultKind.BitFlip || fault == FaultKind.Intermittent)
            {
                int bits = BitOperations.PopCount(e.Expected ^ e.Actual);
                if (bits != 1) return $"单比特翻转样本的实际差异位数为 {bits}（期望 1）";
            }

            int changedBytes = 0;
            for (int j = 0; j < 8; j++)
            {
                byte expB = (byte)(e.Expected >> (8 * j));
                byte actB = (byte)(e.Actual >> (8 * j));
                if (expB == actB) continue;
                changedBytes++;
                byte diff = (byte)(expB ^ actB);

                bool signatureOk = fault switch
                {
                    FaultKind.ByteFlip or FaultKind.RowStripe or FaultKind.Burst => diff == 0xFF,
                    FaultKind.Coupling => diff == 0x01,
                    FaultKind.BitFlip or FaultKind.Intermittent => (diff & (diff - 1)) == 0,
                    FaultKind.StuckAt => (actB & expB) == actB || (expB == 0 && actB == 0xFF),
                    FaultKind.BusLane => actB is 0x00 or 0xFF,
                    _ => true, // AddressAlias 只核位置集合与确有差异，值由别名地址内容决定
                };
                if (!signatureOk)
                    return $"样本偏移 {e.OffsetInBlock + j} 的差异掩码 0x{diff:X2}（exp=0x{expB:X2}, act=0x{actB:X2}）不符合 {fault} 故障特征";
            }
            if (changedBytes == 0)
                return $"样本偏移 {e.OffsetInBlock} 的 8 字节内零差异（假错误）";
        }
        return null;
    }

    /// <summary>
    /// 纯函数判据：间歇序列第 k 次（1-based）武装在 serial%3==0 时必须检出 0（跳过），其余必须检出 >0（落地）。
    /// 逐次核对而非统计窗口——把周期从 %3 改成 %4 或单次错跳都会被当场抓住。
    /// </summary>
    internal static string? ValidateIntermittentSequence(IReadOnlyList<long> deltas)
    {
        if (deltas == null || deltas.Count == 0) return "间歇序列为空";
        for (int i = 0; i < deltas.Count; i++)
        {
            int callNo = i + 1;
            bool expectSkip = callNo % 3 == 0;
            long d = deltas[i];
            if (expectSkip && d != 0)
                return $"第 {callNo} 次武装应周期跳过，却产生 {d} 条检出";
            if (!expectSkip && d <= 0)
                return $"第 {callNo} 次武装应落地注入，却产生 {d} 条检出";
        }
        return null;
    }
}
