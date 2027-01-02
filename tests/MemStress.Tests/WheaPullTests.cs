using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed class WheaPullTests
{
    private static WheaMonitor.WheaEvent Ev(long id, DateTime time) =>
        new() { RecordId = id, EventId = 47, Level = "Warning", Time = time, Message = "m" + id };

    [Fact]
    public void NormalBatch_AdvancesWatermarkAndOrdersOldestFirst()
    {
        var now = DateTime.Now;
        var batch = new List<WheaMonitor.WheaEvent> { Ev(103, now.AddSeconds(3)), Ev(102, now.AddSeconds(2)), Ev(101, now.AddSeconds(1)) };
        var d = WheaMonitor.EvaluateBatch(100, now, 103, reachedWatermark: true, false, false, batch);

        Assert.Null(d.GapReason);
        Assert.Equal(103, d.NextWatermark);
        Assert.Equal(new long[] { 101, 102, 103 }, d.EventsOldestFirst.Select(e => e.RecordId).ToArray());
    }

    [Fact]
    public void OldTimeRecordFilteredOut_ButWatermarkStillMovesForward()
    {
        var now = DateTime.Now;
        var batch = new List<WheaMonitor.WheaEvent> { Ev(105, now.AddSeconds(2)), Ev(104, now.AddSeconds(-30)) };
        var d = WheaMonitor.EvaluateBatch(100, now, 105, true, false, false, batch);

        Assert.Equal(105, d.NextWatermark);
        Assert.Equal(new long[] { 105 }, d.EventsOldestFirst.Select(e => e.RecordId).ToArray());
    }

    [Fact]
    public void InitialZeroWatermarkWithEmptyPriorLog_DoesNotFlagGap()
    {
        // 初始日志里没有任何 WHEA（游标=0）时第一次拉到新事件，扫到头是正常的，不是覆盖。
        var now = DateTime.Now;
        var batch = new List<WheaMonitor.WheaEvent> { Ev(42, now) };
        var d = WheaMonitor.EvaluateBatch(0, now.AddSeconds(-1), 42, reachedWatermark: false, false, false, batch);
        Assert.Null(d.GapReason);
        Assert.Single(d.EventsOldestFirst);
    }

    [Fact]
    public void MissingMiddleRecordsBeforeWatermark_FlagsOverwriteGap()
    {
        var now = DateTime.Now;
        var batch = new List<WheaMonitor.WheaEvent> { Ev(120, now) };
        var d = WheaMonitor.EvaluateBatch(100, now.AddSeconds(-60), 120, reachedWatermark: false, false, false, batch);
        Assert.NotNull(d.GapReason);
        Assert.Contains("覆盖", d.GapReason);
        Assert.Equal(120, d.NextWatermark);
    }

    [Fact]
    public void ClearedLogRecordIdRegression_ResetsCursorAndFlagsGap()
    {
        var now = DateTime.Now;
        var batch = new List<WheaMonitor.WheaEvent> { Ev(12, now) };
        var d = WheaMonitor.EvaluateBatch(500, now.AddSeconds(-60), 12, reachedWatermark: false, false, newestIdRegressed: true, batch);
        Assert.NotNull(d.GapReason);
        Assert.Equal(12, d.NextWatermark);   // 重置到新基准，避免永远空转
        Assert.Single(d.EventsOldestFirst);
    }

    [Fact]
    public void CapExceeded_ReportsGapAndAdvancesCursor()
    {
        var now = DateTime.Now;
        var d = WheaMonitor.EvaluateBatch(10, now, 20050, false, true, false, new List<WheaMonitor.WheaEvent>());
        Assert.NotNull(d.GapReason);
        Assert.Equal(20050, d.NextWatermark);
    }
}
