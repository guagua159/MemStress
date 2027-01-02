using System.Diagnostics;

namespace MemStress.Core;

/// <summary>
/// 引擎排程时钟抽象：生产默认始终是真实 Stopwatch 时钟（行为与原先逐字一致）；
/// 纯计时/预算排程单测可注入步进时钟，把「睡 8~10 秒等时长到点」变成毫秒级确定性验证。
/// 注意只驱动 DurationReached / 预算判断等排程逻辑；DRAM Retention 物理静置睡眠仍走真实时间。
/// </summary>
internal interface IEngineClock
{
    bool IsRunning { get; }
    TimeSpan Elapsed { get; }
    void Start();
    void Stop();
    void Restart();
}

internal sealed class StopwatchEngineClock : IEngineClock
{
    private readonly Stopwatch _sw = new();
    public bool IsRunning => _sw.IsRunning;
    public TimeSpan Elapsed => _sw.Elapsed;
    public void Start() => _sw.Start();
    public void Stop() => _sw.Stop();
    public void Restart() => _sw.Restart();
}
