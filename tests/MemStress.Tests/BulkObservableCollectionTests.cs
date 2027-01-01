using System.Collections.Specialized;
using MemStress;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 错误列表批量通知合并（<c>BulkObservableCollection&lt;T&gt;</c>）：风暴拍内无论多少增删只发一次 Reset，
/// 普通模式仍按正常 Add 通知；内容顺序与容量裁剪口径不变。
/// </summary>
public sealed class BulkObservableCollectionTests
{
    [Fact]
    public void BulkAddAndTrim_RaisesSingleResetAndKeepsTailItems()
    {
        var col = new BulkObservableCollection<int>();
        for (int i = 0; i < 4900; i++) col.Add(i);

        var events = new List<NotifyCollectionChangedEventArgs>();
        col.CollectionChanged += (_, e) => events.Add(e);

        col.BeginBulk();
        try
        {
            for (int i = 4900; i < 7000; i++) col.Add(i);
            while (col.Count > 5000) col.RemoveAt(0);
        }
        finally
        {
            col.EndBulk();
        }

        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Reset, events[0].Action);
        Assert.Equal(5000, col.Count);
        Assert.Equal(2000, col[0]);
        Assert.Equal(6999, col[^1]);
    }

    [Fact]
    public void OutsideBulk_StillNotifiesNormally()
    {
        var col = new BulkObservableCollection<int>();
        var events = new List<NotifyCollectionChangedEventArgs>();
        col.CollectionChanged += (_, e) => events.Add(e);

        col.Add(1);
        Assert.Single(events);
        Assert.Equal(NotifyCollectionChangedAction.Add, events[0].Action);
    }
}
