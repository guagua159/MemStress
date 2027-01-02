using MemStress.Core;

namespace MemStress.Tests;

/// <summary>
/// 步进虚拟时钟（仅测试用）：每次在运行态读取 Elapsed 前进固定步长；Stop 后冻结不再前进。
/// 因此 CompleteRun 捕获的 o.Elapsed 与停后读取的 ElapsedSeconds 完全一致，
/// 断言直接针对虚拟时长，不受 CI 共享机 CPU/内存负载影响。
/// </summary>
internal sealed class StepEngineClock : IEngineClock
{
    private readonly object _gate = new();
    private readonly TimeSpan _step;
    private long _ticks;
    private bool _running;

    public StepEngineClock(TimeSpan step)
    {
        if (step <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(step));
        _step = step;
    }

    public bool IsRunning { get { lock (_gate) return _running; } }

    public TimeSpan Elapsed
    {
        get
        {
            lock (_gate)
            {
                if (_running) _ticks += _step.Ticks;
                return TimeSpan.FromTicks(_ticks);
            }
        }
    }

    public void Start() { lock (_gate) _running = true; }

    public void Stop() { lock (_gate) _running = false; }

    public void Restart()
    {
        lock (_gate) { _ticks = 0; _running = true; }
    }
}
