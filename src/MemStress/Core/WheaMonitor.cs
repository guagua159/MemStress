using System.Diagnostics.Eventing.Reader;

namespace MemStress.Core;

/// <summary>
/// WHEA 监控（顺序拉取 + 记录号游标）。
///
/// 模型：Start 时反向读到当前最新一条 WHEA 记录的 RecordId 作为起始游标（不引入测试前的历史事件），
/// 之后后台每秒反向分页扫描「RecordId 大于游标」的新事件，直到碰上旧游标为止，按时间正序入列并触发 WheaFound。
///
/// 为什么比「EventLogWatcher 推送 + flush 定时器 + 15 秒探针 + 唤醒补查 + 在途回调计数」简单且更可靠：
/// - 游标是显式前进的唯一位置：推送可能静默失效（订阅还在但投递停了），而主动查询每次都会真访问事件日志服务，
///   服务不可读当拍就抛异常（当拍发现、当拍记间断，而不是等 15 秒探针）。
/// - 睡眠唤醒不需要专门补偿：休眠期间写入的事件 RecordId 仍大于游标，唤醒后第一拍自然全部拉回。
/// - 覆盖/清空可检出：若还没扫到旧游标就先撞到日志头（说明中间记录被环形覆盖），或最新记录号小于旧游标
///   （日志被清空重建），都如实记 MonitoringGap，绝不把「可能漏看了」写成「全程受控零事件」。
/// </summary>
public sealed class WheaMonitor : IDisposable
{
    private const string Provider = "Microsoft-Windows-WHEA-Logger";
    private const string LogName = "System";
    private const string QueryXPath = $"*[System[Provider[@Name='{Provider}']]]";
    private const int MaxScanPerPull = 20000;
    private const int StopWaitMs = 2000;

    private readonly List<WheaEvent> _events = new();
    private readonly HashSet<long> _seenRecordIds = new();
    private readonly HashSet<string> _seenFallbackKeys = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    private Timer? _pullTimer;
    private DateTime _since;
    private long _watermark;
    private int _inPull;
    private volatile bool _stopping;
    private volatile bool _disposed;
    private volatile bool _queryable;
    private volatile bool _aliveConfirmed;
    private string _lastError = "";
    private bool _monitoringGap;
    private string _gapReason = "";

    public IReadOnlyList<WheaEvent> Events { get { lock (_lock) return _events.ToList(); } }
    public bool Queryable => _queryable;
    public string LastError { get { lock (_lock) return _lastError; } }
    public bool AliveConfirmed => _aliveConfirmed;
    public bool MonitoringGap { get { lock (_lock) return _monitoringGap; } }
    public string GapReason { get { lock (_lock) return _gapReason; } }
    public event Action<WheaEvent>? WheaFound;

    public void Start()
    {
        Stop();
        _stopping = false;
        lock (_lock)
        {
            _events.Clear(); _seenRecordIds.Clear(); _seenFallbackKeys.Clear();
            _since = DateTime.Now.AddSeconds(-2); _lastError = "";
            _monitoringGap = false; _gapReason = ""; _watermark = 0;
        }
        _queryable = false;
        _aliveConfirmed = false;

        // 同步探一次日志并建立起始游标：读不到日志（权限/服务异常）直接按未监控处理，不开后台循环。
        try
        {
            using var reader = new EventLogReader(CreateReverseQuery());
            using var newest = reader.ReadEvent();
            if (newest != null) _watermark = newest.RecordId ?? 0;
            _aliveConfirmed = true;
            _queryable = true;
        }
        catch (Exception ex)
        {
            lock (_lock) _lastError = $"{ex.GetType().Name}: {ex.Message}";
            NoteGap(UiLanguage.L("Whea.Gap.InitialRead", ex.GetType().Name, ex.Message));
            _queryable = false;
            return;
        }

        _pullTimer = new Timer(_ => PullSafe(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
    }

    private static EventLogQuery CreateReverseQuery() =>
        new(LogName, PathType.LogName, QueryXPath) { ReverseDirection = true };

    public void Stop()
    {
        _stopping = true;
        var timer = _pullTimer;
        _pullTimer = null;
        try { timer?.Dispose(); } catch { }

        // 等在途拉取退出（超时如实记间断）。不重置 _queryable/_aliveConfirmed：停止后保留本轮已发生的事实。
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (Volatile.Read(ref _inPull) > 0 && sw.ElapsedMilliseconds < StopWaitMs) Thread.Sleep(20);
        if (Volatile.Read(ref _inPull) > 0)
            NoteGap(UiLanguage.L("Whea.Gap.PendingPullOnStop"));
    }

    /// <summary>立即同步拉取一批（若已有拉取在跑则本次让位）。公开方法与旧接口保持一致。</summary>
    public void Flush() => PullSafe();

    private void PullSafe()
    {
        if (_disposed || _stopping) return;
        if (Interlocked.CompareExchange(ref _inPull, 1, 0) != 0) return;

        try
        {
            long wm;
            DateTime since;
            lock (_lock) { wm = _watermark; since = _since; }

            var scanned = new List<WheaEvent>();
            bool reachedWatermark = false;
            bool capExceeded = false;
            long maxRecordId = 0;

            using (var reader = new EventLogReader(CreateReverseQuery()))
            {
                int count = 0;
                while (count < MaxScanPerPull)
                {
                    using var rec = reader.ReadEvent();
                    if (rec == null) break;   // 扫到该提供者的日志头都没碰到旧游标
                    count++;
                    long rid = rec.RecordId ?? 0;
                    if (rid > maxRecordId) maxRecordId = rid;
                    if (rid > 0 && wm > 0 && rid <= wm) { reachedWatermark = true; break; }

                    try
                    {
                        var ev = ParseEvent(rec);
                        scanned.Add(ev);
                    }
                    catch (Exception ex) { NoteGap(UiLanguage.L("Whea.Gap.ParseEvent", ex.GetType().Name)); }
                }
                if (count >= MaxScanPerPull)
                {
                    using var extra = reader.ReadEvent();
                    if (extra != null) capExceeded = true;
                }
            }

            var decision = EvaluateBatch(wm, since, maxRecordId, reachedWatermark, capExceeded,
                scanned.Count > 0 && scanned[0].RecordId < wm, scanned);

            List<WheaEvent> toFire = new();
            lock (_lock)
            {
                if (_stopping || _disposed) return;
                if (decision.NextWatermark != _watermark) _watermark = decision.NextWatermark;
                if (decision.GapReason != null) NoteGap(decision.GapReason);
                foreach (var ev in decision.EventsOldestFirst)
                {
                    if (AddIfNewLocked(ev)) toFire.Add(ev);
                }
            }

            foreach (var ev in toFire)
            {
                if (_stopping || _disposed) break;
                try { WheaFound?.Invoke(ev); } catch { }
            }
        }
        catch (Exception ex)
        {
            lock (_lock) { _lastError = $"{ex.GetType().Name}: {ex.Message}"; }
            NoteGap(UiLanguage.L("Whea.Gap.PullFailed", ex.GetType().Name, ex.Message));
            _queryable = false;
        }
        finally { Interlocked.Exchange(ref _inPull, 0); }
    }

    /// <summary>
    /// 纯函数游标判定：输入「最新在前」的本批扫描记录与扫描终点状态，算下一游标、要新增的事件序与间断原因。
    /// </summary>
    internal sealed record PullDecision(long NextWatermark, string? GapReason, List<WheaEvent> EventsOldestFirst);

    internal static PullDecision EvaluateBatch(long watermark, DateTime since, long maxRecordIdScanned,
        bool reachedWatermark, bool capExceeded, bool newestIdRegressed, List<WheaEvent> batchNewestFirst)
    {
        long next = Math.Max(watermark, maxRecordIdScanned);
        string? gap = null;

        if (newestIdRegressed && watermark > 0)
        {
            // 日志被清空重建，记录号从更小的值重新开始：把游标重置到新起点并如实记间断。
            next = maxRecordIdScanned;
            gap = UiLanguage.L("Whea.Gap.RecordIdRegressed");
        }
        else if (capExceeded)
        {
            gap = UiLanguage.L("Whea.Gap.PullOverflow", MaxScanPerPull);
        }
        else if (watermark > 0 && !reachedWatermark)
        {
            // 没有碰到旧游标却读到了空：游标到最新之间的旧记录已被环形缓冲覆盖挤出。
            gap = UiLanguage.L("Whea.Gap.RingOverwrite");
        }

        var oldestFirst = new List<WheaEvent>(batchNewestFirst.Count);
        for (int i = batchNewestFirst.Count - 1; i >= 0; i--)
        {
            var ev = batchNewestFirst[i];
            if (ev.Time >= since) oldestFirst.Add(ev);   // 早于起点的过滤掉，但游标仍前进（maxRecordIdScanned 不后退）
        }
        return new PullDecision(next, gap, oldestFirst);
    }

    private static WheaEvent ParseEvent(EventRecord rec) => new()
    {
        Time = rec.TimeCreated?.ToLocalTime() ?? DateTime.Now,
        EventId = rec.Id,
        Level = rec.LevelDisplayName ?? "",
        Message = Truncate(SafeMessage(rec)),
        RecordId = rec.RecordId ?? 0
    };

    private static string SafeMessage(EventRecord rec)
    {
        try { return rec.FormatDescription() ?? ""; }
        catch { }
        try { return rec.ToXml(); }
        catch { return ""; }
    }

    private bool AddIfNewLocked(WheaEvent ev)
    {
        // 调用方需持有 _lock。
        bool isNew;
        if (ev.RecordId > 0) isNew = _seenRecordIds.Add(ev.RecordId);
        else
        {
            string head = ev.Message.Length > 80 ? ev.Message[..80] : ev.Message;
            isNew = _seenFallbackKeys.Add($"{ev.Time.Ticks}|{ev.EventId}|{head}");
        }
        if (isNew) _events.Add(ev);
        return isNew;
    }

    private bool AddIfNew(WheaEvent ev)
    {
        lock (_lock) return AddIfNewLocked(ev);
    }

    private void NoteGap(string reason)
    {
        lock (_lock) { _monitoringGap = true; if (string.IsNullOrEmpty(_gapReason)) _gapReason = reason; }
    }

    private static string Truncate(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 400 ? s[..400] + "…" : s;
    }

    internal void InjectForTest(WheaEvent ev)
    {
        if (AddIfNew(ev) && !_disposed) WheaFound?.Invoke(ev);
    }

    public void Dispose()
    {
        _disposed = true;
        Stop();
    }

    public sealed class WheaEvent
    {
        public DateTime Time { get; init; }
        public int EventId { get; init; }
        public string Level { get; init; } = "";
        public string Message { get; init; } = "";
        public long RecordId { get; init; }
    }
}
