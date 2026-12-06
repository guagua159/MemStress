using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// WHEA 监控。业界共识：压测零错误但有 WHEA-Logger 事件，系统仍然判为不稳定。
/// 事件语义：17 = 已纠正的硬件错误，最常见于 PCIe Root Port；47 = 已纠正的内存/机器检查
///（Component: Memory，DIMM 定位藏在 CPER 结构里）；18/46 是不可纠正版本。
/// 这是纯内存校验类工具最常被漏掉的一环。
///
/// 实现方式：<see cref="EventLogWatcher"/> 订阅（推送），不再是每 15 秒起 powershell.exe
/// 轮询（拉取）。换掉轮询是因为它有一个真实的数据丢失窗口：查询脚本写的是
/// <c>Get-WinEvent ... -MaxEvents 20</c>，**没有时间过滤**，取回「最近 20 条」后在 C# 里按
/// 时间筛。机器真出问题时正好是 WHEA 事件风暴，15 秒内超过 20 条就会丢掉最早那批——
/// 丢的恰恰是最该留的证据。订阅没有这个上限。
///
/// 订阅顺带消灭一整类已真实发生过的故障：子进程管道死锁、门闩永久占用、孤儿 powershell、
/// 每次轮询的句柄开销。订阅模式下「子进程卡住」这件事不存在。
///
/// <b>三个必须成对实现的约束</b>（只换实现不做后两件，会把「轮询挂死」换成「订阅静默死亡」，
/// 是同一条红线的不同死法）：
/// <list type="number">
/// <item>事件必须批量聚合后再上屏（<see cref="Flush"/>），否则事件风暴会灌满 Dispatcher 队列。</item>
/// <item>订阅失败是**异步**上报的（<c>EventException</c>），<c>Enabled=true</c> 不抛异常
/// （本机实测：订阅不存在的日志名，<c>Enabled=true</c> 正常返回，随后回调里收到
/// 「句柄无效」）。因此 <see cref="Queryable"/> 必须由错误回调驱动，不能靠 try/catch。</item>
/// <item>存活性：<see cref="Queryable"/> 表达的是「订阅是否建立并存活」这个持续状态，
/// 而不是「上一次轮询的瞬时结果」。</item>
/// </list>
/// </summary>
public sealed class WheaMonitor : IDisposable
{
    private const string Provider = "Microsoft-Windows-WHEA-Logger";
    private const string LogName = "System";
    /// <summary>一次最多上屏的事件数。超过的留在队列里下一拍再来——完整数据在 <see cref="Events"/> 里。</summary>
    private const int FlushBatchCap = 200;

    private readonly List<WheaEvent> _events = new();
    private readonly object _lock = new();
    /// <summary>
    /// 事件订阅回调产生、还没交给 <see cref="WheaFound"/> 的事件。
    /// 无锁入队：回调跑在 EventLog 基础设施的线程上，不能在里面加锁或做 IO。
    /// </summary>
    private readonly ConcurrentQueue<WheaEvent> _pending = new();

    private EventLogWatcher? _watcher;
    private Timer? _flushTimer;
    private Timer? _livenessTimer;
    private DateTime _since;
    private volatile bool _disposed;
    /// <summary>
    /// 事件日志是否可读。不可读时报告里要写明「未监控」，不能写成「无事件」。
    /// 初值 **false**：订阅建立并确认存活之前，「没看过」与「看过且无事件」不可区分。
    /// </summary>
    private volatile bool _queryable;
    /// <summary>
    /// 订阅是否被确认过存活。**不是**「收到过回调」——本机实测：无新事件时
    /// <c>EventRecordWritten</c> 一次都不会触发（对照实验：往 Application 日志写一条
    /// <c>Id=1234</c> 后回调才来）。所以「回调没来」在正常机器上恒成立，
    /// 拿它判存活性会把所有正常机器误判成未监控。
    /// 存活性改由 <see cref="ProbeLogReadable"/> 的主动回读确认。
    /// </summary>
    private volatile bool _aliveConfirmed;
    /// <summary>最近一次订阅错误文本，供报告与日志诊断。</summary>
    private string _lastError = "";
    /// <summary>挂起（睡眠）时刻。唤醒时用它把时间窗口接上。</summary>
    private DateTime _suspendAt;

    public IReadOnlyList<WheaEvent> Events { get { lock (_lock) return _events.ToList(); } }
    /// <summary>事件日志是否可读。不可读时报告里要写明「未监控」，不能写成「无事件」。</summary>
    public bool Queryable => _queryable;
    /// <summary>最近一次订阅错误（空表示无）。诊断用。</summary>
    public string LastError { get { lock (_lock) return _lastError; } }
    public int NewEventCount { get { lock (_lock) return _events.Count; } }
    /// <summary>订阅建立后是否被主动回读确认过存活。诊断用。</summary>
    public bool AliveConfirmed => _aliveConfirmed;
    public event Action<WheaEvent>? WheaFound;

    public WheaMonitor()
    {
        // 睡眠唤醒补偿（audit P3-2）：挂起时订阅也挂起，唤醒后系统时钟不走但事件日志的
        // TimeCreated 用的是唤醒后校正过的时间，两条时间线的交接处最易漏。
        // SystemEvents 是 .NET 标准订阅点，无 Win32 依赖。
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Suspend)
        {
            _suspendAt = DateTime.Now;
        }
        else if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            // 把时间窗口拨回「挂起前 2 秒」
            lock (_lock)
            {
                if (_suspendAt != default && _suspendAt < _since) _since = _suspendAt.AddSeconds(-2);
            }
        }
    }

    public sealed class WheaEvent
    {
        public DateTime Time { get; init; }
        public int EventId { get; init; }
        public string Level { get; init; } = "";
        public string Message { get; init; } = "";
        /// <summary>事件日志里的记录号，去重的主要依据。取不到时为 0。</summary>
        public long RecordId { get; init; }
    }

    /// <summary>
    /// 建立订阅并记录起始时间，之后只报告新事件——跑之前就有的旧事件不算本次测试的责任。
    ///
    /// 不在这里做一次回溯查询：订阅只推送「订阅之后」的事件，而 <c>_since</c> 设为
    /// 「现在 − 2 秒」只为覆盖订阅建立到第一条事件之间的缝隙。回溯历史事件是旧轮询方案
    /// 的产物（它每次都要重查），订阅不需要。
    /// </summary>
    public void Start()
    {
        lock (_lock) { _events.Clear(); _since = DateTime.Now.AddSeconds(-2); _lastError = ""; }
        while (_pending.TryDequeue(out _)) { }

        try
        {
            var query = new EventLogQuery(LogName, PathType.LogName,
                $"*[System[Provider[@Name='{Provider}']]]");
            var watcher = new EventLogWatcher(query);
            watcher.EventRecordWritten += OnEventRecordWritten;
            watcher.Enabled = true;
            _watcher = watcher;
        }
        catch (Exception ex)
        {
            // 同步失败（权限、类型初始化等）：订阅根本没建立，如实记为未监控。
            lock (_lock) { _lastError = $"{ex.GetType().Name}: {ex.Message}"; }
            _queryable = false;
            _watcher = null;
            return;
        }

        // 订阅建立不等于订阅在工作，也不等于事件日志可读：
        // ① 订阅错误是异步上报的（本机实测：订阅不存在的日志名，Enabled=true 正常返回，
        //    随后回调里收到「句柄无效」）；
        // ② 无新事件时回调一次都不会来，所以「回调没来」不能证明任何事。
        // 因此主动回读一次事件日志：能读到才算「已监控」。
        _queryable = ProbeLogReadable();

        // 批量上屏：1 秒一拍。事件风暴时回调线程只入队，不阻塞 EventLog 基础设施线程。
        _flushTimer = new Timer(_ => Flush(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        // 存活性复查：订阅可能静默失效（事件日志服务重启等），而失效**不一定**有错误回调。
        // 每 15 秒主动回读一次日志，行为与旧的 15 秒轮询同周期，但只读 1 条、代价可忽略。
        _livenessTimer = new Timer(_ =>
        {
            if (_disposed) return;
            // 只有回读失败才改写状态：成功不代表订阅一定活着（订阅失效与日志可读是两件事），
            // 但失败一定意味着「未监控」。成功时保持订阅错误回调已设定的状态。
            if (!ProbeLogReadable()) _queryable = false;
        }, null, TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(15));
    }

    /// <summary>
    /// 主动回读一次事件日志，确认它确实可读。
    ///
    /// 这是存活性判据的**唯一**来源。不用「是否收到过回调」：本机实测无新事件时
    /// <c>EventRecordWritten</c> 一次都不触发，拿它判存活会把所有正常机器误判成未监控。
    /// 只取 1 条、读完立即 Dispose，代价可忽略（Start 时一次 + 定时复查）。
    /// </summary>
    private bool ProbeLogReadable()
    {
        try
        {
            var query = new EventLogQuery(LogName, PathType.LogName, "*");
            using var reader = new EventLogReader(query);
            using var rec = reader.ReadEvent();
            // 读到 null = 日志存在且可读，只是没有事件；这与「读不了」是两回事。
            _aliveConfirmed = true;
            return true;
        }
        catch (Exception ex)
        {
            lock (_lock) { _lastError = $"{ex.GetType().Name}: {ex.Message}"; }
            _aliveConfirmed = false;
            return false;
        }
    }

    public void Stop()
    {
        try { _flushTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try { _livenessTimer?.Change(Timeout.Infinite, Timeout.Infinite); } catch { }
        try
        {
            if (_watcher != null)
            {
                _watcher.Enabled = false;
                _watcher.EventRecordWritten -= OnEventRecordWritten;
                _watcher.Dispose();
            }
        }
        catch { }
        _watcher = null;
        // 停止后必须如实变成「未监控」：订阅已拆掉，此刻之后的事件收不到。
        // 留着 true 会让「停止后再导出报告」得到「无事件」——把没看说成没问题。
        _queryable = false;
        _aliveConfirmed = false;
    }

    /// <summary>
    /// 立即把积压事件交给 <see cref="WheaFound"/>。自检用它替代原来的同步 PollNow。
    /// </summary>
    public void Flush()
    {
        if (_disposed) return;
        int n = 0;
        while (n < FlushBatchCap && _pending.TryDequeue(out var ev))
        {
            if (AddIfNew(ev)) WheaFound?.Invoke(ev);
            n++;
        }
    }

    /// <summary>
    /// 订阅回调。跑在 EventLog 基础设施的线程上：**只做解析 + 入队**，不加锁、不做 IO、
    /// 不调用 <see cref="WheaFound"/>（那会阻塞事件投递，风暴时会让事件日志积压）。
    /// </summary>
    private void OnEventRecordWritten(object? sender, EventRecordWrittenEventArgs e)
    {
        if (e.EventException != null)
        {
            // 订阅失效（事件日志服务重启、句柄失效等）。这正是「读不到事件日志必须写未监控」
            // 的场景：订阅不会主动告诉你它停了，只有这个错误回调能发现。
            lock (_lock) { _lastError = $"{e.EventException.GetType().Name}: {e.EventException.Message}"; }
            _queryable = false;
            return;
        }
        if (_disposed) return;

        var rec = e.EventRecord;
        if (rec == null) return;
        try
        {
            var ev = new WheaEvent
            {
                Time = rec.TimeCreated?.ToLocalTime() ?? DateTime.Now,
                EventId = rec.Id,
                Level = rec.LevelDisplayName ?? "",
                Message = Truncate(SafeMessage(rec)),
                RecordId = rec.RecordId ?? 0
            };
            // 时间过滤放这里而不是入队之后：订阅推送的是「订阅之后」的事件，
            // 正常都晚于 _since；睡眠唤醒后的边界才需要这道闸。
            lock (_lock) { if (ev.Time < _since) return; }
            _pending.Enqueue(ev);
        }
        catch { /* 单条解析失败不影响订阅继续工作 */ }
        finally { rec.Dispose(); }
    }

    /// <summary>
    /// 取事件消息文本。格式化可能抛（事件描述依赖的注册表项缺失时），
    /// 这时退回原始 XML 里的摘要，绝不能让一条消息格式化失败带走整个回调。
    /// </summary>
    private static string SafeMessage(EventRecord rec)
    {
        try { return rec.FormatDescription() ?? ""; }
        catch { }
        try { return rec.ToXml(); }
        catch { return ""; }
    }

    /// <summary>去重后加入列表。返回是否真的新增。</summary>
    private bool AddIfNew(WheaEvent ev)
    {
        lock (_lock)
        {
            // 去重优先用事件日志记录号（唯一且稳定）。没有记录号时退回「时间+ID+消息前 80 字」，
            // 因为同一秒内可能有多条同 ID 事件，只用「时间+ID」会误判成同一条而漏报。
            bool isNew = ev.RecordId > 0
                ? _events.All(x => x.RecordId != ev.RecordId)
                : _events.All(x => x.Time != ev.Time || x.EventId != ev.EventId || !SameHead(x.Message, ev.Message));
            if (isNew) _events.Add(ev);
            return isNew;
        }
    }

    /// <summary>
    /// 自检专用：把一条事件直接送进「去重 → WheaFound」链路，绕开事件日志订阅。
    ///
    /// 取代原来的 <c>MEMSTRESS_WHEA_SCRIPT</c> 环境变量钩子——那个钩子指向一个 powershell
    /// 脚本输出合成 JSON，订阅模式下没有「子进程输出」这个注入点了。真实机器未必有 WHEA 事件
    ///（本机 2026-11-25 那条是历史事件，跑自检时不会有新的），所以这条链路必须能被喂数据，
    /// 否则「解析 → 去重 → 时间过滤 → 判定不通过 → 落盘」就完全没有自动化保障。
    ///
    /// 只喂数据、不改状态：<see cref="Queryable"/> 由真实的订阅建立过程决定，
    /// 自检另外单独断言它——这样能同时覆盖「订阅能否建立」与「事件链路是否正确」。
    /// </summary>
    internal void InjectForTest(WheaEvent ev)
    {
        if (AddIfNew(ev)) WheaFound?.Invoke(ev);
    }

    private static bool SameHead(string a, string b) =>
        string.CompareOrdinal(a.Length > 80 ? a[..80] : a, b.Length > 80 ? b[..80] : b) == 0;

    private static string Truncate(string s)
    {
        s = s.Replace("\r", " ").Replace("\n", " ").Trim();
        return s.Length > 400 ? s[..400] + "…" : s;
    }

    public JsonArray ToJson()
    {
        var arr = new JsonArray();
        foreach (var e in Events)
            arr.Add(new JsonObject { ["time"] = e.Time.ToString("O"), ["eventId"] = e.EventId, ["level"] = e.Level, ["message"] = e.Message });
        return arr;
    }

    public void Dispose()
    {
        _disposed = true;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        Stop();
        try { _flushTimer?.Dispose(); } catch { }
        try { _livenessTimer?.Dispose(); } catch { }
        _flushTimer = null;
        _livenessTimer = null;
    }
}
