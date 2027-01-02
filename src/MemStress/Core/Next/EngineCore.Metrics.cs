using System.Diagnostics;
namespace MemStress.Core.Next;

/// <summary>指标快照与 worker 进度槽位（纯派生只读计算，轮询取数，不推送）。</summary>
internal sealed unsafe partial class EngineCore
{
    public int SlowestWorkerPasses
    {
        get
        {
            var arr = _passesPerWorker;
            int min = int.MaxValue;
            for (int i = 0; i < arr.Length; i++)
            {
                int cur = Volatile.Read(ref arr[i]);
                if (cur < min) min = cur;
            }
            return min == int.MaxValue ? 0 : min;
        }
    }

    public void SetWorkerProgress(int workerIndex, PatternKind? pattern, long settleDeadlineTimestamp = 0)
    {
        if ((uint)workerIndex >= (uint)_workerPatterns.Length) return;
        Volatile.Write(ref _workerPatterns[workerIndex], pattern.HasValue ? (int)pattern.Value : -1);
        Volatile.Write(ref _workerSettleDeadlines[workerIndex], settleDeadlineTimestamp);
    }

    private long PassEffectiveBytes()
    {
        int patternCount;
        try { patternCount = _opt.Patterns.Length; }
        catch (InvalidOperationException) { patternCount = 1; }
        return Math.Max(1, TotalBytes * patternCount);
    }

    public Metrics Snapshot()
    {
        bool active = IsRunning;
        var runningPatterns = new List<PatternKind>();
        bool settling = false;
        int settleRemaining = 0;
        if (active)
        {
            var pats = _workerPatterns;
            for (int i = 0; i < pats.Length; i++)
            {
                int p = Volatile.Read(ref pats[i]);
                if (p >= 0 && p <= (int)PatternKind.Retention)
                {
                    var k = (PatternKind)p;
                    if (!runningPatterns.Contains(k)) runningPatterns.Add(k);
                }
            }
            var deadlines = _workerSettleDeadlines;
            long now = Stopwatch.GetTimestamp();
            for (int i = 0; i < deadlines.Length; i++)
            {
                long leftTicks = Volatile.Read(ref deadlines[i]) - now;
                if (leftTicks <= 0) continue;
                settling = true;
                int sec = (int)Math.Ceiling(leftTicks / (double)Stopwatch.Frequency);
                if (sec > settleRemaining) settleRemaining = sec;
            }
        }
        return new Metrics
        {
            Elapsed = active ? _clock.Elapsed : TimeSpan.FromTicks(Volatile.Read(ref _finalElapsedTicks)),
            BytesDone = Interlocked.Read(ref _bytesDone),
            BytesTotal = PassEffectiveBytes(),
            Errors = Errors,
            SlowestWorkerPasses = SlowestWorkerPasses,
            RunningPatterns = runningPatterns.ToArray(),
            RetentionSettling = settling,
            RetentionSettleRemainingSeconds = settleRemaining
        };
    }
}
