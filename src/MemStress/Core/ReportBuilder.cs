using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 报告数据统一装配入口：GUI（MainWindow）与命令行自检（SelfTest）都经由此处生成 <see cref="ReportWriter.ReportData"/>。
///
/// <para>为什么集中在这里：<see cref="ReportWriter.ReportData.VerdictKey"/> 的判定依赖
/// <c>Whea</c>、<c>WheaQueryable</c>、<c>WheaMonitoringGap</c>、<c>CrossCheck</c>、<c>Completed</c>、
/// <c>LogWriteError</c>、<c>RunLogError</c> 等字段——过去两处各自写对象初始化器，
/// 任何一处漏填 <c>WheaMonitoringGap</c> 或写错日志错误来源都会把「未测全/写盘失败」静默变成「通过」。
/// 在这里，判定相关字段全部在工厂内部统一映射；调用方只传入已取好的快照事实
/// （不在工厂内部访问可能已被 Dispose 的 <see cref="WheaMonitor"/>，避免释放期竞态）。</para>
/// </summary>
public static class ReportBuilder
{
    public sealed class Inputs
    {
        public required JsonObject SystemInfo { get; init; }
        public required string Options { get; init; }
        public required string SessionDir { get; init; }
        public required TimeSpan Elapsed { get; init; }
        public required long TotalBytes { get; init; }
        public long AllocationBytes { get; init; }
        public required long BytesDone { get; init; }
        public required long ErrorCount { get; init; }
        public long ReportedErrorCount { get; init; }
        public long DedupedErrorCount { get; init; }
        public long TruncatedErrorCount { get; init; }
        public int SlowestWorkerPasses { get; init; }
        public required string AllocationKind { get; init; }
        public required string AllocationNote { get; init; }
        public required List<MemoryError> Errors { get; init; }

        /// <summary>WHEA 终态快照（已停止排空后取出的列表快照，非活引用）。</summary>
        public List<WheaMonitor.WheaEvent>? WheaEvents { get; init; }
        public bool WheaQueryable { get; init; }
        public bool WheaMonitoringGap { get; init; }

        /// <summary>日志写入器（可为 null：尚未开日志的失败路径），写盘错误与计数由它统一派生。</summary>
        public LogWriter? Log { get; init; }

        public required bool Completed { get; init; }
        public CrossCheckResult? CrossCheck { get; init; }
        public string StopReason { get; init; } = "";
        public List<string>? SoftwareFailures { get; init; }
        public Heartbeat.Beat? PreviousSession { get; init; }
        public string PreviousSessionDir { get; init; } = "";
    }

    /// <summary>装配完整报告数据。判定字段（Whea / 日志错误 / Completed / CrossCheck）在此一次映射到位。</summary>
    public static ReportWriter.ReportData Build(Inputs i) => new()
    {
        SystemInfo = i.SystemInfo,
        Options = i.Options,
        SessionDir = i.SessionDir,
        Elapsed = i.Elapsed,
        TotalBytes = i.TotalBytes,
        AllocationBytes = i.AllocationBytes,
        BytesDone = i.BytesDone,
        ErrorCount = i.ErrorCount,
        ReportedErrorCount = i.ReportedErrorCount,
        DedupedErrorCount = i.DedupedErrorCount,
        TruncatedErrorCount = i.TruncatedErrorCount,
        SlowestWorkerPasses = i.SlowestWorkerPasses,
        WrittenErrorCount = i.Log?.WrittenErrors ?? -1,
        AllocationKind = i.AllocationKind,
        AllocationNote = i.AllocationNote,
        Errors = i.Errors,
        Whea = i.WheaEvents?.ToList() ?? new List<WheaMonitor.WheaEvent>(),
        CrossCheck = i.CrossCheck ?? new CrossCheckResult(),
        WheaQueryable = i.WheaQueryable,
        WheaMonitoringGap = i.WheaMonitoringGap,
        Completed = i.Completed,
        StopReason = i.StopReason,
        RunLogPath = i.Log?.RunLogPath ?? "",
        RunLogError = i.Log?.RunLogFailed == true ? (i.Log.LastRunLogError ?? UiLanguage.L("Rpt.UnknownReason")) : "",
        LogWriteError = i.Log?.WriteFailed == true ? (i.Log.LastWriteError ?? UiLanguage.L("Rpt.UnknownReason")) : "",
        SoftwareFailures = i.SoftwareFailures?.ToList() ?? new List<string>(),
        PreviousSession = i.PreviousSession,
        PreviousSessionDir = i.PreviousSessionDir
    };
}