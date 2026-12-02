namespace MemStress;

public partial class MainWindow
{
    /// <summary>
    /// 关窗入口（审计 U1/U2/U3，2026-12-02）。此前是 <c>Closing += (_, _) => Shutdown()</c>，
    /// lambda 丢弃了 CancelEventArgs，没有 e.Cancel 的路径——压测、交叉验证、y-cruncher
    /// 任何一种在跑时点 X 都直接杀进程，实测 2 秒内消失、无确认、无报告。
    ///
    /// 只在「有东西在跑」时问，空闲关窗不打扰。三个状态任一为真即算在跑：
    ///   _running（自研压测）/ _crossCheck.State == Running（交叉验证）/ _ycCts != null（y-cruncher 页）。
    /// 用「是/否」而不是「确定/取消」：「否 = 不退出」比「取消」歧义小。
    /// 用户选否 → e.Cancel = true，什么都不动，测试继续。
    /// </summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        bool busy = _running
                    || _crossCheck.State == CrossCheckState.Running
                    || _ycCts != null;
        if (busy)
        {
            var r = MessageBox.Show(this,
                UiLanguage.L("Dialog.QuitConfirm"),
                UiLanguage.L("Dialog.QuitTitle"),
                MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
        }
        base.OnClosing(e);
        if (e.Cancel) return;
        Shutdown();
    }

    private void Shutdown()
    {
        _timer.Stop();
        _whea?.Stop();
        try { _engine?.Stop(); } catch { }
        try { _engine?.Dispose(); } catch { }
        // 外部工具是独立进程：主程序退出不会带走它，会变成孤儿继续吃内存，
        // 而且归档逻辑再也不会执行。逐个发取消信号，再统一兜底杀进程树。
        try { _ycCts?.Cancel(); } catch { }
        try { _crossCheckCts.Cancel(); } catch { }
        try { ExternalTool.KillRunning(); } catch { }
        try { _log?.Dispose(); } catch { }
        try { _whea?.Dispose(); } catch { }
    }
}
