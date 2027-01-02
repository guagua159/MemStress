using System.Text;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 报告导出：Markdown（贴论坛/工单）。结论先行：顶部直接给判定，再给证据。
///
/// 双语约定（2026-12-01）：**字段名一律保持中文**（「结论」「有效覆盖」「## 机器信息」
/// 以及表格列名），只翻译句子与说明。理由：下游可能按列名解析，
/// 中文用户与英文用户拿到的报告结构必须一致，否则同一份脚本只能解析其中一种。
/// 这也是设计文档里「报告正文随语言、字段名不变」那条约定的落地。
/// </summary>
public static class ReportWriter
{
    public sealed class ReportData
    {
        public required JsonObject SystemInfo { get; init; }
        public required string Options { get; init; }
        public required string SessionDir { get; init; }
        public required TimeSpan Elapsed { get; init; }
        public required long TotalBytes { get; init; }
        /// <summary>实际分配的内存量（不是读写量）。TotalBytes 是「分配量 × 模式数」。</summary>
        public long AllocationBytes { get; init; }
        public required long BytesDone { get; init; }
        public required long ErrorCount { get; init; }
        /// <summary>实际逐条记录的条数（受同轮地址去重与每范围 200 条上限影响）。</summary>
        public long ReportedErrorCount { get; init; }
        /// <summary>因同 (块, 模式, 地址) 同轮重复被去重的条数。</summary>
        public long DedupedErrorCount { get; init; }
        /// <summary>因每 (块, 模式) 超过 200 条上限而未逐条记录的条数。</summary>
        public long TruncatedErrorCount { get; init; }
        /// <summary>
        /// 真正写进 errors.csv 的条数。**-1 表示调用方给不出真值**（旧调用方），此时不渲染这一行，
        /// 行为与加这个字段之前完全一致。>=0 且与 ReportedErrorCount 不等时，报告多印一行差额。
        /// </summary>
        public long WrittenErrorCount { get; init; } = -1;
        /// <summary>最慢 worker 完成的整轮数（0 = 没有 worker 跑完一整轮）。</summary>
        public int SlowestWorkerPasses { get; init; }
        public required string AllocationNote { get; init; }
        public required string AllocationKind { get; init; }
        public required List<MemoryError> Errors { get; init; }
        public required List<WheaMonitor.WheaEvent> Whea { get; init; }

        /// <summary>交叉验证结果。默认未启用，保证旧调用方不受影响。</summary>
        public CrossCheckResult CrossCheck { get; init; } = new();
        /// <summary>事件日志能否读取。false 时报告必须写「未监控」，不能写成「无事件」。
        /// 默认 **false**：任何新增调用方忘了传值时得到的是「未监控」而不是「通过」，
        /// 方向上安全（宁可少给通过，不可把没看过说成没问题）。</summary>
        public bool WheaQueryable { get; init; } = false;
        /// <summary>WHEA 监控中途是否出现过间断（未排空回调、事件解析失败等）。为 true 时本轮并非全程受控，不能给通过结论。</summary>
        public bool WheaMonitoringGap { get; init; }
        public required bool Completed { get; init; }
        public required string StopReason { get; init; }

        /// <summary>run.log 路径。空串表示调用方未提供过程日志路径。</summary>
        public string RunLogPath { get; init; } = "";
        /// <summary>run.log 写入失败的原因。非空即在报告里提示。</summary>
        public string RunLogError { get; init; } = "";
        /// <summary>结构化日志（CSV/JSONL）写入失败的原因。非空同样要提示。</summary>
        public string LogWriteError { get; init; } = "";
        /// <summary>软件侧失败记录（启动失败、交叉验证异常等）。空表示没有。</summary>
        public List<string> SoftwareFailures { get; init; } = new();

        /// <summary>
        /// 上一次会话异常结束时的心跳。null 表示上次正常结束（或没有记录）。
        ///
        /// **只作为参考信息，绝不参与 <see cref="Verdict"/>**。它描述的是上一次会话，
        /// 而判定必须只针对本次——把上次的异常算进本次结论，等于让历史污染当前证据。
        /// 但它对判读有价值：若上次恰好是在压测中途死掉的，那本身是一条不稳定线索。
        /// </summary>
        public Heartbeat.Beat? PreviousSession { get; init; }

        /// <summary>上一次异常结束的会话目录。空串表示无。</summary>
        public string PreviousSessionDir { get; init; } = "";

        /// <summary>
        /// 结论的资源键（不含语言）。界面行为（是否自动切到报告页）只能看它，
        /// 不能看 <see cref="Verdict"/> 的文案——早先用 <c>StartsWith("通过")</c> 判断，
        /// 中文界面能匹配、英文界面（"PASS…"）永不匹配，同一份结论两种行为。
        /// </summary>
        public string VerdictKey
        {
            get
            {
                if (Whea.Count > 0) return "Verdict.Whea";
                if (ErrorCount > 0) return "Verdict.Errors";
                // 日志写失败是工具自身故障，不能被「未完成」或监控不可用等泛化结论盖掉：
                // 覆盖不全（如短时长自检未跑完首轮）时同样必须明示证据未完整落盘。
                if (!string.IsNullOrEmpty(LogWriteError) || !string.IsNullOrEmpty(RunLogError)) return "Verdict.LogWriteFailed";
                if (!Completed) return "Verdict.Incomplete";
                // 已抓到失败证据（Outcome=Failed）优先于 Cancelled：取消/超时前的真实报错不能被洗成「用户取消」。
                if (CrossCheck.State == CrossCheckState.Completed && CrossCheck.Outcome == YcOutcome.Failed)
                    return "Verdict.CrossCheckFailed";
                // 用户取消（无失败证据）：什么都没验，不能写成「第二工具判定不通过」。
                if (CrossCheck.State == CrossCheckState.Completed && CrossCheck.Cancelled)
                    return "Verdict.CrossCheckCancelled";
                // 交叉验证判不通过时，顶部不能写「通过」：自研算法零错误只说明这一半没抓到，
                // 第二工具明说了不通过，结论必须反映它。早先 Verdict 完全不看 CrossCheck，
                // 只有正文小节写「不通过」——顶部一行「通过」就是用户带走的结论。
                if (CrossCheck.State == CrossCheckState.Completed && !CrossCheck.Passed)
                    return "Verdict.CrossCheckFailed";
                // 交叉验证仍在跑：此刻导出报告，结论待定，不能先给「通过」。
                // 进行中与待执行都是非终态：此刻导出的报告不能给「通过」。
                if (CrossCheck.State is CrossCheckState.Running or CrossCheckState.Pending)
                    return "Verdict.CrossCheckRunning";
                // 勾了交叉验证却没找到工具：那不是「没问题」，是「没测」。
                // 这一支落到最后的 Pass 会让顶部写「通过」、正文写「未找到」，
                // 用户带走的正是顶部那行——与本方法上面几处同一原则。
                if (CrossCheck.State == CrossCheckState.ToolNotFound) return "Verdict.NoCrossCheck";
                // WHEA 读不到时不能给「通过」：内存校验零错误只证明压测没抓到，
                // 而 WHEA 那一半（硬件是否报过错）根本没看。给「通过」等于把「没看」说成「没问题」。
                if (WheaMonitoringGap) return "Verdict.WheaGap";
                if (!WheaQueryable) return "Verdict.NoWhea";
                return "Verdict.Pass";
            }
        }

        /// <summary>当前语言下的结论文案。</summary>
        public string Verdict => UiLanguage.L(VerdictKey);

        /// <summary>
        /// 结论是否是「通过」。界面跳转只读这个布尔量，与语言无关。
        /// </summary>
        public bool IsPass => VerdictKey == "Verdict.Pass";
    }

    private static string L(string key) => UiLanguage.L(key);
    private static string L(string key, params object?[] args) => UiLanguage.L(key, args);

    public static string BuildMarkdown(ReportData d)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L("Rpt.Title"));
        sb.AppendLine();
        sb.AppendLine(L("Rpt.Verdict", d.Verdict));
        sb.AppendLine();
        sb.AppendLine(L("Rpt.StartTime", d.SystemInfo["sessionStart"]));
        sb.AppendLine(L("Rpt.Elapsed", $"{d.Elapsed:hh\\:mm\\:ss}"));
        sb.AppendLine(L("Rpt.Options", d.Options));
        sb.AppendLine(L("Rpt.Allocation", d.AllocationKind, d.AllocationNote));
        // 注意：TotalBytes 是「分配量 × 模式数」，即跑满一轮需要读写的字节总量，
        // 不是分配了多少内存。早先这里写成「GiB 分配」，在 100 GiB 的机器上会写出不可能的数字。
        // 三个量都用 FormatBytes 自适应单位：长跑时累计读写会到几十 TiB，
        // 固定 GiB 会让「有效覆盖」那行出现 6 位整数，与旁边「单轮 16.0 GiB」量级悬殊却同单位。
        string allocText = Metrics.FormatBytes(d.AllocationBytes);
        string roundText2 = Metrics.FormatBytes(d.TotalBytes);
        sb.AppendLine(L("Rpt.MemoryUsed", allocText));
        // 压测按时长跑，覆盖率按「累计读写 / 单轮总量」的百分比表述。
        string roundText = d.TotalBytes > 0
            ? L("Rpt.RoundsPercent", $"{d.BytesDone * 100.0 / d.TotalBytes:F0}")
            : L("Rpt.NoIO");
        sb.AppendLine(L("Rpt.Coverage", Metrics.FormatBytes(d.BytesDone), roundText2, roundText));
        // 吞吐口径必须写明：这是「累计读写字节 ÷ 墙钟时间」的逻辑速率，不是实测 DRAM 带宽；
        // 缓存行为、非临时写与内存控制器流量均未计入，物理指标需要硬件计数器。
        sb.AppendLine(L("Rpt.ThroughputNote"));
        sb.AppendLine(L("Rpt.SlowestWorker", d.SlowestWorkerPasses));
        sb.AppendLine(L("Rpt.Errors", d.ErrorCount));
        // 三个口径必须写进报告：只写「错误数 N」会让人以为明细表里有 N 行，
        // 而去重与 200 条上限会让明细少于 N。差额在这里说清楚，完整记录在 CSV/JSONL。
        if (d.ReportedErrorCount > 0 || d.DedupedErrorCount > 0 || d.TruncatedErrorCount > 0)
            sb.AppendLine(L("Rpt.ErrorsScope", d.ReportedErrorCount, d.DedupedErrorCount, d.TruncatedErrorCount));
        // 「逐条记录 N 条」里的 N 是交给写盘链路的次数，写盘失败时会大于真实行数。
        // 只有调用方能给出真值（>=0）且两者不等时才多印一行——旧调用方行为不变。
        if (d.WrittenErrorCount >= 0 && d.WrittenErrorCount != d.ReportedErrorCount)
            sb.AppendLine(L("Rpt.ErrorsWritten", d.WrittenErrorCount, d.ReportedErrorCount));
        // 摘要行按「可读性」分两态：读不到时写「未监控」，不能写「WHEA 事件：0」——
        // 那正是把「没看」读成「看过且没有」。正文的 WHEA 段与本行必须同一口径。
        if (!d.WheaQueryable) sb.AppendLine(L("Rpt.WheaUnmonitored"));
        else sb.AppendLine(L("Rpt.WheaCount", d.Whea.Count));
        sb.AppendLine(L("Rpt.LogDir", d.SessionDir));
        sb.AppendLine();

        sb.AppendLine(L("Rpt.SecMachine"));
        sb.AppendLine();
        sb.AppendLine(L("Rpt.TblItemValue"));
        sb.AppendLine("|---|---|");
        foreach (var kv in d.SystemInfo)
        {
            if (kv.Key == "memoryModules") continue;
            sb.AppendLine($"| {kv.Key} | {kv.Value?.ToString()?.Replace("\n", " ")} |");
        }
        if (d.SystemInfo["memoryModules"] is JsonArray mods && mods.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine(L("Rpt.TblModules"));
            sb.AppendLine("|---|---|---|---|---|---|");
            foreach (var m in mods)
            {
                if (m is not JsonObject mo) continue;
                sb.AppendLine($"| {mo["slot"]} | {mo["capacityMiB"]} | {mo["ratedSpeed"]} | {mo["configuredSpeed"]} | {mo["manufacturer"]} | {mo["partNumber"]} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine(L("Rpt.SecErrors"));
        sb.AppendLine();
        if (d.Errors.Count == 0)
        {
            sb.AppendLine(L("Rpt.None"));
        }
        else
        {
            sb.AppendLine(L("Rpt.TblErrors"));
            sb.AppendLine("|---|---|---|---|---|---|---|---|");
            foreach (var e in d.Errors.Take(200))
                sb.AppendLine($"| {e.Timestamp:HH:mm:ss.fff} | {e.Pass} | {e.Pattern} | {e.BlockIndex} | {e.OffsetInBlock} | 0x{e.AbsoluteAddress:X16} | 0x{e.Expected:X16} | 0x{e.Actual:X16} |");
            if (d.Errors.Count > 200) sb.AppendLine($"\n{L("Rpt.ErrorsTruncated")}");

            // 错误空间分布：把「一堆地址」变成一句可行动的诊断。
            // 只在有错误时出现（无错误时这一节没有任何信息量，留着是噪音）。
            // 用与明细表**同一批**错误（Take(200)），保证报告里两节口径一致，
            // 并在正文里如实说明样本范围不是全部错误。
            var listed = d.Errors.Take(200).ToList();
            var dist = ErrorDistribution.Analyze(listed);
            sb.AppendLine();
            sb.AppendLine(L("Rpt.SecDist"));
            sb.AppendLine();
            sb.AppendLine(L("Rpt.DistIntro"));
            sb.AppendLine(L("Rpt.DistPages", dist.DistinctPages, dist.DistinctBlocks, dist.DistinctPatterns));
            if (dist.HottestPage is { } hp) sb.AppendLine(L("Rpt.DistHottestPage", hp.Page, hp.Count));
            if (dist.HottestBlock is { } hb) sb.AppendLine(L("Rpt.DistHottestBlock", hb.Block, hb.Count));
            if (dist.HottestPattern is { } hpt) sb.AppendLine(L("Rpt.DistHottestPattern", hpt.Pattern, hpt.Count));
            sb.AppendLine(L(dist.Distribution switch
            {
                ErrorDistribution.Result.Shape.SinglePage => "Rpt.DistShapeSinglePage",
                ErrorDistribution.Result.Shape.FewPages => "Rpt.DistShapeFewPages",
                _ => "Rpt.DistShapeScattered"
            }));
            // 必须写出「不能回答什么」：这一节很容易被过度解读成「哪根条坏了」。
            sb.AppendLine();
            sb.AppendLine(L("Rpt.DistLimitsTitle"));
            sb.AppendLine(L("Rpt.DistLimitDimm"));
            sb.AppendLine(L("Rpt.DistLimitRow"));
            
            
            if (d.Errors.Count > 200 || d.ReportedErrorCount > d.Errors.Count)
                sb.AppendLine(L("Rpt.DistLimitSample"));
        }

        sb.AppendLine();
        sb.AppendLine(L("Rpt.SecWhea"));
        sb.AppendLine();
        // 事件优先于「可读性」：已经有事件时，把它印出来才是证据。监控若曾间断，
        // 在事件表之后补一行「未监控」，而不是把事件表整段藏掉——旧写法会让顶部判
        // 「不通过（WHEA）」而正文只剩「未监控」，用户拿不到支撑结论的事件 ID 与时间。
        if (d.Whea.Count == 0)
        {
            sb.AppendLine(L(d.WheaQueryable ? "Rpt.WheaNone" : "Rpt.WheaUnmonitored"));
        }
        else
        {
            sb.AppendLine(L("Rpt.TblWhea"));
            sb.AppendLine("|---|---|---|---|");
            foreach (var w in d.Whea)
                sb.AppendLine($"| {w.Time:HH:mm:ss} | {w.EventId} | {w.Level} | {w.Message.Replace("\n", " ").Replace("|", "\\|")} |");
            sb.AppendLine();
            sb.AppendLine(L("Rpt.WheaIdsTitle"));
            sb.AppendLine();
            sb.AppendLine(L("Rpt.WheaId19"));
            sb.AppendLine(L("Rpt.WheaId18"));
            sb.AppendLine(L("Rpt.WheaId47"));
            sb.AppendLine(L("Rpt.WheaEvidence"));
            if (!d.WheaQueryable) sb.AppendLine(L("Rpt.WheaUnmonitored"));
        }

        sb.AppendLine();
        sb.AppendLine(L("Rpt.SecCross"));
        sb.AppendLine();
        sb.AppendLine(d.CrossCheck.DescribeLocalized());
        if (d.CrossCheck.State == CrossCheckState.Completed)
        {
            sb.AppendLine();
            sb.AppendLine(L("Rpt.CrossPreset", d.CrossCheck.PresetLabel));
            sb.AppendLine(L("Rpt.CrossIter", d.CrossCheck.Iterations));
            sb.AppendLine(L("Rpt.CrossElapsed", $"{d.CrossCheck.ElapsedSeconds / 60:F1}"));
            sb.AppendLine(d.CrossCheck.Cancelled
                ? L("Rpt.CrossCancelled")
                : L("Rpt.CrossVerdict", d.CrossCheck.Passed ? L("Rpt.CrossPass") : L("Rpt.CrossFail")));
            if (d.CrossCheck.LogPath.Length > 0)
                sb.AppendLine(L("Rpt.CrossLog", d.CrossCheck.LogPath));
        }
        else if (d.CrossCheck.State == CrossCheckState.ToolNotFound)
        {
            sb.AppendLine();
            sb.AppendLine(L("Rpt.CrossNotFound"));
        }

        sb.AppendLine();
        // 异常诊断只在「软件自身出问题」时出现。内存校验报错不算——那是被测对象的
        // 问题，正是这个工具要测出来的东西，不该和「工具自己没记全」混为一谈。
        // 没有异常时整节省略，不留空标题。
        bool hasDiagnosis = d.RunLogError.Length > 0 || d.LogWriteError.Length > 0 || d.SoftwareFailures.Count > 0;
        if (hasDiagnosis)
        {
            sb.AppendLine(L("Rpt.SecDiagnosis"));
            sb.AppendLine();
            sb.AppendLine(L("Rpt.DiagIntro"));
            sb.AppendLine();
            if (d.LogWriteError.Length > 0)
                sb.AppendLine(L("Rpt.DiagLogFailed", d.LogWriteError));
            if (d.RunLogError.Length > 0)
                sb.AppendLine(L("Rpt.DiagRunLogFailed", d.RunLogError));
            foreach (var f in d.SoftwareFailures)
                sb.AppendLine($"- {f}");
            if (d.RunLogPath.Length > 0)
            {
                sb.AppendLine();
                // 只有 run.log 确实写成功过，「去看它」才是个有效建议。
                // 写失败时它可能根本不存在，还叫用户去看等于把一个死胡同当成解决方案。
                sb.AppendLine(d.RunLogError.Length > 0
                    ? L("Rpt.DiagRunLogMissing", d.RunLogPath)
                    : L("Rpt.DiagViewRunLog", d.RunLogPath));
            }
            sb.AppendLine();
        }

        // 上一次会话异常结束：单独一节、明确标注「不影响本次判定」。
        // 若把它混进「异常诊断」或让它参与 Verdict，就是让历史污染当前证据。
        if (d.PreviousSession is { } prev)
        {
            sb.AppendLine(L("Rpt.SecPrevious"));
            sb.AppendLine();
            sb.AppendLine(L("Rpt.PrevIntro"));
            sb.AppendLine();
            string when = prev.Time == default
                ? L("Heartbeat.UnknownTime")
                : prev.Time.ToString("yyyy-MM-dd HH:mm:ss");
            sb.AppendLine(L("Rpt.PrevWhen", when));
            if (prev.Pattern.Length > 0)
            {
                sb.AppendLine(L("Rpt.PrevWhere", prev.Pattern, prev.BlockIndex,
                    L(prev.State switch
                    {
                        Heartbeat.State.Settling => "Heartbeat.StateSettling",
                        Heartbeat.State.Verifying => "Heartbeat.StateVerifying",
                        _ => "Heartbeat.StateRunning"
                    })));
            }
            if (d.PreviousSessionDir.Length > 0)
                sb.AppendLine(L("Rpt.PrevDir", d.PreviousSessionDir));
            sb.AppendLine();
        }

        sb.AppendLine(L("Rpt.SecBasis"));
        sb.AppendLine(L("Rpt.Basis1"));
        sb.AppendLine(L("Rpt.Basis2"));
        sb.AppendLine(L("Rpt.Basis3"));
        sb.AppendLine();
        sb.AppendLine(L("Rpt.Footer", $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}", d.StopReason));
        return sb.ToString();
    }
}
