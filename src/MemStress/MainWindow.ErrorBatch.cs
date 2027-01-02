using System.Collections.Specialized;

namespace MemStress;

/// <summary>
/// 支持批量更新合并通知的集合：批量期间不逐条发 CollectionChanged，结束时只发一次 Reset。
/// 错误风暴时每拍 2000 次 Add + 数千次 RemoveAt(0)，逐条通知会让 DataGrid 做数千次重排。
/// </summary>
internal sealed class BulkObservableCollection<T> : ObservableCollection<T>
{
    private int _suppress;

    public void BeginBulk() => _suppress++;

    public void EndBulk()
    {
        if (_suppress > 0) _suppress--;
        if (_suppress == 0)
            OnCollectionChanged(new NotifyCollectionChangedEventArgs(NotifyCollectionChangedAction.Reset));
    }

    protected override void OnCollectionChanged(NotifyCollectionChangedEventArgs e)
    {
        if (_suppress == 0) base.OnCollectionChanged(e);
    }
}

public partial class MainWindow
{
    /// <summary>worker 线程产生的、还没上屏的错误。Enqueue 无锁，只有定时器线程出队。</summary>
    private readonly ConcurrentQueue<MemoryError> _pendingErrors = new();

    /// <summary>
    /// 把积压的错误一次性搬上界面。500ms 一次、至多搬 2000 条——
    /// 上限是防错误风暴时单帧插入过重；搬不完的留在队列里下一拍再来，
    /// 完整数据始终在日志文件里，界面只是个滚动窗口。
    /// </summary>
    private void DrainPendingErrors()
    {
        if (_pendingErrors.IsEmpty) return;

        int n = 0;
        bool hitCap = false;
        _errors.BeginBulk();
        try
        {
            while (n < 2000 && _pendingErrors.TryDequeue(out var err))
            {
                _errors.Add(new ErrorRow(err));
                n++;
            }
            hitCap = n >= 2000 && !_pendingErrors.IsEmpty;

            // 超过 5000 条裁掉最旧的（数量口径不变，只合并成一次 Reset 通知）
            while (_errors.Count > 5000) _errors.RemoveAt(0);
        }
        finally
        {
            _errors.EndBulk();
        }

        ErrorValue.Text = _engine!.Errors.ToString();
        ErrorValue.Foreground = new SolidColorBrush(Color.FromRgb(0xC6, 0x28, 0x28));
        ErrorHint.Text = hitCap
            ? UiLanguage.L("Error.HintCatchingUp", _pendingErrors.Count)
            : UiLanguage.L("Error.HintWindow", _errors.Count);
    }

    /// <summary>订阅回调产生的、还没上屏的 WHEA 事件。Enqueue 无锁，只有 UI 线程出队。</summary>
    private readonly ConcurrentQueue<WheaMonitor.WheaEvent> _pendingWhea = new();

    /// <summary>
    /// 把积压的 WHEA 事件搬上界面并写日志。
    ///
    /// 为什么必须批量：订阅模式下事件以突发形式到达（真实故障时就是事件风暴）。
    /// 逐条 BeginInvoke + 写 run.log（AutoFlush）+ AppendLog 会让 Dispatcher 队列被灌满、
    /// 全局日志锁成为瓶颈——把「轮询丢数据」换成「风暴时界面卡死」是更糟的交换。
    /// 完整数据始终在 <see cref="WheaMonitor.Events"/> 里，界面横幅只显示最新一条。
    /// </summary>
    private void DrainPendingWhea()
    {
        if (_pendingWhea.IsEmpty) return;

        WheaMonitor.WheaEvent? latest = null;
        int n = 0;
        while (n < 200 && _pendingWhea.TryDequeue(out var w))
        {
            _wheaEvents.Add(w);
            // 日志逐条写：每条都是独立证据，不能因为批量上屏就丢。
            _log?.WriteNote("whea", $"事件 {w.EventId} {w.Message}");
            latest = w;
            n++;
        }

        if (latest == null) return;
        WheaBanner.Visibility = Visibility.Visible;
        // 横幅只显示最新一条：多条同时到达时，逐条刷横幅没有信息量，
        // 「共 N 条」由报告与日志承载。
        WheaText.Text = n > 1
            ? UiLanguage.L("Whea.EventLine", latest.EventId, latest.Level, latest.Time, latest.Message)
              + UiLanguage.L("Whea.BatchNote", n)
            : UiLanguage.L("Whea.EventLine", latest.EventId, latest.Level, latest.Time, latest.Message);
        AppendLog($"[WHEA] 事件 {latest.EventId} {latest.Level} {latest.Message}");
    }
}
