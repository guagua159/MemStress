using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// 引擎内核骨架单测：显式状态机与唯一不可变终态、Arena 全局 Join 预算与未全退绝不释放、
/// 按实例隔离的错误账本（同轮去重 / 200 截断 / 阈值停止）、心跳协议与并发 Snapshot 一致性。
/// 所有超时测试均用宽松墙钟上界（≥5 秒），不依赖窄墙钟窗口，避免共享 CI 机器抖动误报。
/// </summary>
public sealed class EngineCoreSkeletonTests
{
    private sealed class FakeWorker : IWorkerHandle
    {
        public volatile bool Alive = true;
        public TimeSpan MaxJoinSleep = TimeSpan.Zero;
        public List<TimeSpan> JoinCalls { get; } = new();
        public bool IsAlive => Alive;

        public bool Join(TimeSpan timeout)
        {
            lock (JoinCalls) JoinCalls.Add(timeout);
            if (!Alive) return true;
            if (timeout > TimeSpan.Zero)
                Thread.Sleep(timeout < MaxJoinSleep || MaxJoinSleep <= TimeSpan.Zero ? timeout : MaxJoinSleep);
            return !Alive;
        }
    }

    private static TestOptions Opt(int stopOnErrors = 0) => new()
    {
        FixedMiB = 64,
        ChunkMiB = 64,
        DurationSeconds = 5,
        StopOnErrors = stopOnErrors,
        Profile = StressProfile.Quick
    };

    private static MemoryError Err(int block = 0, string pattern = "MovingInversion", ulong addr = 0x1000, int pass = 1) =>
        new() { BlockIndex = block, Pattern = pattern, AbsoluteAddress = addr, OffsetInBlock = (long)addr, Pass = pass };

    // ---------- 1. 状态迁移与终态 Outcome.Kind ----------

    [Fact]
    public void NaturalCompletion_ReachesTerminalWithCompletedDuration()
    {
        var core = new EngineCore(Opt());
        Assert.Equal(RunPhase.Idle, core.Phase);
        Assert.False(core.IsRunning);

        core.BeginAllocation();
        Assert.Equal(RunPhase.Allocating, core.Phase);
        Assert.True(core.IsRunning);

        core.BeginRunning();
        Assert.Equal(RunPhase.Running, core.Phase);
        core.AddBytesDone(123456);

        var outcome = core.CompleteRun();
        Assert.Equal(RunPhase.Terminal, core.Phase);
        Assert.False(core.IsRunning);
        Assert.Equal(RunOutcomeKind.CompletedDuration, outcome.Kind);
        Assert.False(outcome.StopTimedOut);
        Assert.False(outcome.CoverageIncomplete);
        Assert.False(outcome.RetentionIncomplete);
        Assert.True(core.CtsDisposed);
        Assert.True(outcome.Elapsed >= TimeSpan.Zero);
        Assert.Equal(outcome.Elapsed, core.Snapshot().Elapsed);
        Assert.Equal(123456, core.Snapshot().BytesDone);
    }

    [Fact]
    public void UserStop_TransitionsToStoppingThenTerminalUserRequested()
    {
        var core = new EngineCore(Opt());
        core.BeginAllocation();
        core.BeginRunning();

        core.RequestUserStop();
        Assert.Equal(RunPhase.Stopping, core.Phase);
        Assert.True(core.IsRunning);
        Assert.True(core.CancellationToken.IsCancellationRequested);

        var o = core.CompleteRun();
        Assert.Equal(RunOutcomeKind.UserRequested, o.Kind);
        Assert.False(core.StoppedByErrorLimit);
        Assert.False(core.StoppedByWorkerFault);
        Assert.False(core.StopTimedOut);
    }

    [Fact]
    public void RetentionIncompleteAndCoverageIncomplete_FlagsIndependentOfKind()
    {
        // 自然完成时 Kind 反映覆盖缺口
        var core = new EngineCore(Opt());
        core.ConfigureWorkerSlots(4);
        core.BeginAllocation();
        core.BeginRunning();
        core.MarkWorkerAssignedBlocks();
        core.MarkWorkerAssignedBlocks();
        core.MarkWorkerCompletedFirstPass(); // 还有 1 个 worker 没跑完首轮
        Assert.Equal(1, core.WorkersWithoutFullPass);
        Assert.True(core.CoverageIncomplete);

        core.NotifyRetentionIncomplete(3);
        var natural = core.CompleteRun();
        Assert.Equal(RunOutcomeKind.RetentionIncomplete, natural.Kind);
        Assert.True(natural.RetentionIncomplete);
        Assert.Equal(3, natural.RetentionIncompleteBlocks);
        Assert.True(natural.CoverageIncomplete);
        Assert.Equal(1, natural.WorkersWithoutFullPass);
        Assert.True(core.RetentionCoverageIncomplete);
        Assert.True(core.CoverageIncomplete);

        // 用户停止时 Kind 记 UserRequested，但 Retention/覆盖缺口标志仍为 true
        var stopped = new EngineCore(Opt());
        stopped.BeginAllocation();
        stopped.BeginRunning();
        stopped.MarkWorkerAssignedBlocks();
        stopped.NotifyRetentionIncomplete(2);
        stopped.RequestUserStop();
        var o = stopped.CompleteRun();
        Assert.Equal(RunOutcomeKind.UserRequested, o.Kind);
        Assert.True(o.RetentionIncomplete);
        Assert.True(o.CoverageIncomplete);
        Assert.True(stopped.RetentionCoverageIncomplete);
        Assert.True(stopped.CoverageIncomplete);
    }

    [Fact]
    public void AllocationFailure_RollbackReleasesPartialArenaAndTerminates()
    {
        int released = 0;
        var core = new EngineCore(Opt(), releaseArenaOverride: () => released++);
        core.BeginAllocation();
        Assert.Equal(RunPhase.Allocating, core.Phase);

        var o = core.CompleteAllocationFailure();
        Assert.Equal(RunPhase.Terminal, core.Phase);
        Assert.Equal(RunOutcomeKind.AllocationFailed, o.Kind);
        Assert.False(core.IsRunning);
        Assert.Equal(1, released);
        Assert.True(core.CtsDisposed);
    }

    [Fact]
    public void StateMachine_DirectAllocatingTerminalOnlyAllowsAllocationFailed()
    {
        var fsm = new EngineStateMachine();
        Assert.Throws<InvalidOperationException>(() => fsm.EnterTerminal(() => new RunOutcome { Kind = RunOutcomeKind.CompletedDuration }));
        Assert.Throws<InvalidOperationException>(() => fsm.EnterTerminal(() => new RunOutcome { Kind = RunOutcomeKind.UserRequested }));
        Assert.Equal(RunPhase.Idle, fsm.Phase);

        fsm.BeginAllocation();
        Assert.Throws<InvalidOperationException>(() => fsm.EnterTerminal(() => new RunOutcome { Kind = RunOutcomeKind.UserRequested }));
        Assert.Equal(RunPhase.Allocating, fsm.Phase);

        var o = fsm.EnterTerminal(() => new RunOutcome { Kind = RunOutcomeKind.AllocationFailed });
        Assert.Equal(RunOutcomeKind.AllocationFailed, o.Kind);
        Assert.Equal(RunPhase.Terminal, fsm.Phase);
    }

    // ---------- 2. 终态唯一锁定与不可变 ----------

    [Fact]
    public void Outcome_LockedOnce_NeverRewrittenByLateCalls()
    {
        var core = new EngineCore(Opt());
        core.BeginAllocation();
        core.BeginRunning();
        core.ReportError(Err(addr: 0x2000));
        var first = core.CompleteRun();

        var again = core.CompleteRun();
        Assert.Same(first, again);
        Assert.Same(first, core.Outcome);

        core.RequestUserStop();
        core.NotifyWorkerFault();
        core.ReportError(Err(addr: 0x3000));

        Assert.Equal(RunPhase.Terminal, core.Phase);
        Assert.Same(first, core.Outcome);
        Assert.Equal(RunOutcomeKind.CompletedDuration, core.Outcome!.Kind);
        Assert.Equal(1L, core.Outcome.Errors);
        Assert.Equal(1L, core.Errors);
        Assert.False(core.StoppedByWorkerFault);
        Assert.False(core.StoppedByErrorLimit);
        Assert.True(core.Ledger.SamplesSnapshot().SequenceEqual(core.FrozenSamples));
    }

    [Fact]
    public void StateMachine_ConcurrentEnterTerminal_LocksSingleInstance()
    {
        var fsm = new EngineStateMachine();
        fsm.BeginAllocation();
        fsm.BeginRunning();
        Assert.True(fsm.BeginReleasing());

        RunOutcome?[] results = new RunOutcome[16];
        Parallel.For(0, results.Length, i =>
        {
            results[i] = fsm.EnterTerminal(() => new RunOutcome { Kind = RunOutcomeKind.UserRequested, Errors = i });
        });

        for (int i = 1; i < results.Length; i++)
            Assert.Same(results[0], results[i]);
        Assert.Same(results[0], fsm.Outcome);
    }

    // ---------- 3. 错误账本：去重 / 200 截断 / 实例隔离 / 样本冻结 ----------

    [Fact]
    public void Ledger_DedupesSamePassAndReReportsNextPass()
    {
        var core = new EngineCore(Opt());
        int events = 0;
        core.ErrorFound += _ => Interlocked.Increment(ref events);

        core.BeginAllocation();
        core.BeginRunning();
        for (int i = 0; i < 5; i++) core.ReportError(Err(addr: 0x5000, pass: 1));

        Assert.Equal(5, core.Errors);
        Assert.Equal(1, core.ReportedErrors);
        Assert.Equal(4, core.DedupedErrors);
        Assert.Equal(0, core.TruncatedErrors);
        Assert.Equal(1, events);

        core.ReportError(Err(addr: 0x5000, pass: 2));
        Assert.Equal(6, core.Errors);
        Assert.Equal(2, core.ReportedErrors);
        Assert.Equal(4, core.DedupedErrors);
        Assert.Equal(2, events);

        core.CompleteRun();
        Assert.Equal(2, core.Outcome!.ReportedErrors);
        Assert.Equal(2, core.FrozenSamples.Count);
    }

    [Fact]
    public void Ledger_TruncatesAt200PerBlockAndPattern_ButCountsAllErrors()
    {
        var core = new EngineCore(Opt());
        int statusNotes = 0;
        core.StatusChanged += _ => statusNotes++;
        core.BeginAllocation();
        core.BeginRunning();

        for (ulong i = 0; i < 205; i++)
            core.ReportError(Err(block: 1, pattern: "Checkerboard", addr: 0x10000 + i * 8));

        Assert.Equal(205, core.Errors);
        Assert.Equal(200, core.ReportedErrors);
        Assert.Equal(0, core.DedupedErrors);
        Assert.Equal(5, core.TruncatedErrors);
        Assert.Equal(1, statusNotes); // 只在第 201 条提示一次
        Assert.Equal(200, core.FrozenSamples.Count);

        // 换一个块或换一个模式不受前者的 200 条额度影响
        core.ReportError(Err(block: 2, pattern: "Checkerboard", addr: 0x10000));
        core.ReportError(Err(block: 1, pattern: "RandomFill", addr: 0x10000));
        Assert.Equal(202, core.ReportedErrors);
        Assert.Equal(5, core.TruncatedErrors);
        core.CompleteRun();
    }

    [Fact]
    public void Ledger_DedupDictionaryIsPerInstance_NotSharedAcrossEngines()
    {
        // --segmenttest 每个单元格新建引擎并反复注入同一地址：第二个实例也必须检出。
        for (int instance = 0; instance < 3; instance++)
        {
            var ledger = new ErrorLedger();
            ledger.Report(Err(block: 0, pattern: "ModuloX", addr: 0xDEADBEEF, pass: 1));
            Assert.Equal(1, ledger.Errors);
            Assert.Equal(1, ledger.ReportedErrors);
            Assert.Equal(0, ledger.DedupedErrors);
        }
    }

    [Fact]
    public void FrozenSamples_AreFrozenAtTerminal_NotAffectedByLaterReports()
    {
        var ledger = new ErrorLedger(sampleCap: 10);
        for (ulong i = 0; i < 50; i++)
            ledger.Report(Err(addr: 0x800000 + i * 8));
        Assert.Equal(10, ledger.SamplesSnapshot().Count); // 样本上限只限样本数，不限制真值与 ReportedErrors
        Assert.Equal(50, ledger.Errors);
        Assert.Equal(50, ledger.ReportedErrors);

        var frozen = ledger.FreezeSamples();
        Assert.Equal(10, frozen.Count);
        ledger.Report(Err(addr: 0x900000)); // 冻结后新增地址不会改样本列表
        Assert.Equal(51, ledger.Errors);
        Assert.Equal(51, ledger.ReportedErrors);
        Assert.Same(frozen, ledger.FreezeSamples());
        Assert.Equal(10, ledger.FreezeSamples().Count);
    }

    // ---------- 4. 停止意图：错误阈值 / 首错即停 / worker 异常 ----------

    [Fact]
    public void ErrorLimit_TransitionsToStoppingAndRecordsErrorLimitOutcome()
    {
        var core = new EngineCore(Opt(stopOnErrors: 3));
        core.BeginAllocation();
        core.BeginRunning();

        // 阈值按原始错误真值计：同地址重复 3 次同样触发停止
        core.ReportError(Err(addr: 0xAA));
        core.ReportError(Err(addr: 0xAA));
        Assert.False(core.StoppedByErrorLimit);
        Assert.Equal(RunPhase.Running, core.Phase);

        core.ReportError(Err(addr: 0xAA));
        Assert.True(core.StoppedByErrorLimit);
        Assert.Equal(RunPhase.Stopping, core.Phase);
        Assert.True(core.CancellationToken.IsCancellationRequested);

        // 门闩后后续错误直接丢弃，真值停在阈值上
        core.ReportError(Err(addr: 0xBB));
        Assert.Equal(3, core.Errors);

        var o = core.CompleteRun();
        Assert.Equal(RunOutcomeKind.ErrorLimitReached, o.Kind);
        Assert.Equal(3, o.Errors);
        Assert.Equal(1, o.ReportedErrors);
        Assert.Equal(2, o.DedupedErrors);
        Assert.True(core.StoppedByErrorLimit);
        Assert.False(core.StoppedByWorkerFault);
    }

    [Fact]
    public void StopOnFirstError_LedgerOption_TriggersErrorLimitStop()
    {
        var ledger = new ErrorLedger(stopOnFirstError: true);
        int stops = 0;
        ledger.StopRequested += r =>
        {
            Assert.Equal(StopReason.ErrorLimitReached, r);
            Interlocked.Increment(ref stops);
        };
        ledger.Report(Err());
        ledger.Report(Err(addr: 0x9999));
        Assert.Equal(1, stops);
        Assert.Equal(1, ledger.Errors);
        Assert.Equal(1, ledger.ReportedErrors);
    }

    [Fact]
    public void WorkerFault_RecordsWorkerFaulted_AndHasPriorityOverUserStop()
    {
        var core = new EngineCore(Opt());
        core.BeginAllocation();
        core.BeginRunning();
        core.RequestUserStop();
        Assert.False(core.StoppedByWorkerFault);

        // 用户停止后 worker 又抛出未处理异常：不能被 UserRequested 掩盖成正常停止
        core.NotifyWorkerFault();
        Assert.True(core.StoppedByWorkerFault);
        var o = core.CompleteRun();
        Assert.Equal(RunOutcomeKind.WorkerFaulted, o.Kind);
        Assert.True(core.StoppedByWorkerFault);
        Assert.False(core.StoppedByErrorLimit);
    }

    // ---------- 5. ArenaOwner：释放入口与全局 Join 预算 ----------

    [Fact]
    public void ArenaOwner_ReleaseRejectedBeforeReleasingPhase()
    {
        int released = 0;
        var owner = new ArenaOwner(releaseOverride: () => released++);
        var fsm = new EngineStateMachine();
        Assert.Throws<InvalidOperationException>(() =>
            owner.ReleaseIfSafe(fsm, Array.Empty<IWorkerHandle>(), TimeSpan.FromMilliseconds(50)));
        fsm.BeginAllocation();
        fsm.BeginRunning();
        Assert.Throws<InvalidOperationException>(() =>
            owner.ReleaseIfSafe(fsm, Array.Empty<IWorkerHandle>(), TimeSpan.FromMilliseconds(50)));
        Assert.Equal(0, released);
        Assert.False(owner.MemoryReleased);
    }

    [Fact]
    public void ArenaOwner_AllWorkersExited_ReleasesExactlyOnce()
    {
        int released = 0;
        var owner = new ArenaOwner(releaseOverride: () => Interlocked.Increment(ref released));
        var fsm = new EngineStateMachine();
        fsm.BeginAllocation();
        fsm.BeginRunning();
        fsm.RequestStop(StopReason.UserRequested);
        Assert.True(fsm.BeginReleasing());

        var workers = new[] { new FakeWorker { Alive = false }, new FakeWorker { Alive = false } };
        var r1 = owner.ReleaseIfSafe(fsm, workers, TimeSpan.FromSeconds(1));
        Assert.True(r1.AllWorkersExited);
        Assert.True(r1.MemoryReleased);
        Assert.Equal(1, released);

        // 重入幂等：不会二次释放底层块
        var r2 = owner.ReleaseIfSafe(fsm, workers, TimeSpan.FromSeconds(1));
        Assert.True(r2.MemoryReleased);
        Assert.Equal(1, released);
    }

    [Fact]
    public void ArenaOwner_StuckWorkers_NeverReleaseAndRespectGlobalJoinBudget()
    {
        // 16 个永不退出的 worker。若错误地每个各等 400ms，总 Join 需要 ≥6.4 秒；
        // 全局预算 400ms 下应在远小于 6.4 秒内返回（断言上界放宽到 5s 防 CI 抖动）。
        var workers = Enumerable.Range(0, 16)
            .Select(_ => new FakeWorker { Alive = true, MaxJoinSleep = TimeSpan.FromSeconds(30) })
            .ToArray();

        int released = 0;
        var owner = new ArenaOwner(releaseOverride: () => Interlocked.Increment(ref released));
        var fsm = new EngineStateMachine();
        fsm.BeginAllocation();
        fsm.BeginRunning();
        fsm.BeginReleasing();

        var sw = Stopwatch.StartNew();
        var r = owner.ReleaseIfSafe(fsm, workers, TimeSpan.FromMilliseconds(400));
        sw.Stop();

        Assert.False(r.AllWorkersExited);
        Assert.False(r.MemoryReleased);
        Assert.False(owner.MemoryReleased);
        Assert.Equal(0, released); // 只要还有 worker 活着，绝不释放内存
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"全局 Join 预算失效：耗时 {sw.Elapsed.TotalSeconds:F2}s");
        Assert.True(sw.Elapsed >= TimeSpan.FromMilliseconds(200), $"Join 预算未生效即返回：{sw.Elapsed.TotalMilliseconds:F0}ms");

        // 模拟 worker 稍后自行退出：仍处于 Releasing 时可安全完成释放
        foreach (var w in workers) w.Alive = false;
        var r2 = owner.ReleaseIfSafe(fsm, workers, TimeSpan.FromMilliseconds(400));
        Assert.True(r2.AllWorkersExited);
        Assert.True(owner.MemoryReleased);
        Assert.Equal(1, released);
    }

    [Fact]
    public void EngineCore_StopTimeout_SetsStopTimedOutAndKeepsArenaAndCts()
    {
        int released = 0;
        var workers = new[] { new FakeWorker { Alive = true }, new FakeWorker { Alive = true } };
        var core = new EngineCore(Opt(), stopJoinBudget: TimeSpan.FromMilliseconds(250), releaseArenaOverride: () => released++);
        core.AttachWorkers(workers);

        core.BeginAllocation();
        core.BeginRunning();
        core.RequestUserStop();

        var sw = Stopwatch.StartNew();
        var o = core.CompleteRun();
        sw.Stop();

        Assert.True(o.StopTimedOut);
        Assert.True(core.StopTimedOut);
        Assert.Equal(RunOutcomeKind.UserRequested, o.Kind);
        Assert.Equal(0, released);
        Assert.False(core.ArenaOwner.MemoryReleased);
        Assert.False(core.CtsDisposed); // worker 仍在用 Token，绝不能提前 Dispose CTS
        Assert.Equal(RunPhase.Terminal, core.Phase);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));

        // 终态后即使 worker 才退出也不再改写 Outcome，也不偷偷释放
        foreach (var w in workers) w.Alive = false;
        core.CompleteRun();
        Assert.Equal(0, released);
        Assert.Same(o, core.Outcome);
    }

    [Fact]
    public void EngineCore_RealCooperativeWorker_AllowsReleaseAndCtsDispose()
    {
        int released = 0;
        var core = new EngineCore(Opt(), stopJoinBudget: TimeSpan.FromSeconds(10), releaseArenaOverride: () => released++);
        core.BeginAllocation();

        var thread = new Thread(() =>
        {
            while (!core.CancellationToken.IsCancellationRequested)
                Thread.Sleep(5);
        });
        thread.IsBackground = true;
        core.AttachWorkers(new IWorkerHandle[] { new ThreadWorkerHandle(thread) });
        thread.Start();
        core.BeginRunning();

        core.RequestUserStop();
        var o = core.CompleteRun();
        Assert.False(o.StopTimedOut);
        Assert.Equal(1, released);
        Assert.True(core.CtsDisposed);
        Assert.False(thread.IsAlive);
    }

    // ---------- 6. 心跳契约与并发 Snapshot ----------

    [Fact]
    public void Heartbeat_WrittenOnBlockSwitch_NotInReport_ClearedOnFinish_KeptOnWorkerFault()
    {
        string root = Path.Combine(Path.GetTempPath(), "MemStress.NextBeat." + Guid.NewGuid().ToString("N"));
        string dirOk = Path.Combine(root, "ok");
        string dirFault = Path.Combine(root, "fault");
        Directory.CreateDirectory(dirOk);
        Directory.CreateDirectory(dirFault);
        try
        {
            var core = new EngineCore(Opt());
            core.HeartbeatDir = dirOk;
            core.BeginAllocation();
            core.BeginRunning();

            Assert.False(File.Exists(Heartbeat.PathIn(dirOk)));
            core.SetBeatState(Heartbeat.State.Running);
            core.NotifyBlockSwitch(1, PatternKind.MovingInversion, 3);
            string path = Heartbeat.PathIn(dirOk);
            Assert.True(File.Exists(path));

            byte[] raw = File.ReadAllBytes(path);
            Assert.False(raw.Length >= 3 && raw[0] == 0xEF && raw[1] == 0xBB && raw[2] == 0xBF, "心跳不应带 BOM");
            string[] parts = File.ReadAllText(path).Trim().Split('|');
            Assert.Equal(6, parts.Length);
            Assert.Equal("1", parts[1]);
            Assert.Equal(Patterns.Name(PatternKind.MovingInversion), parts[2]);
            Assert.Equal("3", parts[3]);
            Assert.Equal("running", parts[5]);

            string beforeReport = File.ReadAllText(path);
            for (ulong i = 0; i < 250; i++)
                core.ReportError(Err(addr: 0x100000 + i * 8));
            Assert.Equal(beforeReport, File.ReadAllText(path)); // Report 绝不写心跳

            core.CompleteRun();
            Assert.False(File.Exists(path)); // 正常结束 Clear

            var fault = new EngineCore(Opt()) { HeartbeatDir = dirFault };
            fault.BeginAllocation();
            fault.BeginRunning();
            fault.NotifyBlockSwitch(2, PatternKind.Checkerboard, 0);
            fault.NotifyWorkerFault();
            fault.CompleteRun();
            Assert.True(File.Exists(Heartbeat.PathIn(dirFault))); // worker 异常保留现场心跳
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void Snapshot_ReportsRunningPatternsAndSettleDeadline_AndClearsAfterTerminal()
    {
        var core = new EngineCore(Opt());
        core.ConfigureWorkerSlots(2);
        core.BeginAllocation();
        core.BeginRunning();
        long future = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
        core.SetWorkerProgress(0, PatternKind.Retention, future);
        core.SetWorkerProgress(1, PatternKind.MovingInversion);
        core.CompleteWorkerPass(0);

        var snap = core.Snapshot();
        Assert.Contains(PatternKind.Retention, snap.RunningPatterns);
        Assert.Contains(PatternKind.MovingInversion, snap.RunningPatterns);
        Assert.True(snap.RetentionSettling);
        Assert.True(snap.RetentionSettleRemainingSeconds >= 25 && snap.RetentionSettleRemainingSeconds <= 31);
        Assert.Equal(0, core.SlowestWorkerPasses); // worker1 还没跑完一轮 → 最慢为 0

        core.CompleteRun();
        var after = core.Snapshot();
        Assert.Empty(after.RunningPatterns);
        Assert.False(after.RetentionSettling);
        Assert.Equal(0, after.RetentionSettleRemainingSeconds);
    }

    [Fact]
    public async Task ConcurrentSnapshots_WhileTransitioningAndReporting_AreConsistentAndTearFree()
    {
        var core = new EngineCore(Opt(stopOnErrors: 500));
        core.ConfigureWorkerSlots(4);
        core.BeginAllocation();
        core.BeginRunning();

        using var stopReaders = new CancellationTokenSource();
        var readerErrors = new List<Exception>();
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            try
            {
                while (!stopReaders.IsCancellationRequested)
                {
                    var s = core.Snapshot();
                    Assert.True(s.Elapsed >= TimeSpan.Zero);
                    Assert.True(s.BytesDone >= 0);
                    Assert.True(s.Errors >= 0);
                    var outcome = core.Outcome;
                    if (outcome != null)
                    {
                        // EnterTerminal 按契约先写 _outcome 再写 _phase（保证 Phase==Terminal 时 Outcome! 非空），
                        // 因此读到非空 outcome 后需等 _phase 的 Volatile 写落定到 Terminal，避免两次采样夹中间误判。
                        Assert.True(SpinWait.SpinUntil(() => core.Phase == RunPhase.Terminal, TimeSpan.FromSeconds(2)));
                    }
                    var phase = core.Phase;
                    bool running = core.IsRunning;
                    if (outcome != null)
                    {
                        Assert.False(running);
                        Assert.Equal(outcome.StopTimedOut, core.StopTimedOut);
                        Assert.Equal(outcome.CoverageIncomplete, core.CoverageIncomplete);
                        Assert.Equal(outcome.RetentionIncomplete, core.RetentionCoverageIncomplete);
                        Assert.Equal(outcome.Kind == RunOutcomeKind.ErrorLimitReached, core.StoppedByErrorLimit);
                        Assert.Equal(outcome.Kind == RunOutcomeKind.WorkerFaulted, core.StoppedByWorkerFault);
                    }
                    Thread.Yield();
                }
            }
            catch (Exception ex) { lock (readerErrors) readerErrors.Add(ex); }
        })).ToArray();

        for (int i = 0; i < 300; i++)
        {
            core.AddBytesDone(4096);
            core.ReportError(Err(addr: 0x200000 + (ulong)i * 8));
            core.SetWorkerProgress(i % 4, PatternKind.Checkerboard);
        }
        core.CompleteWorkerPass(0);
        core.CompleteWorkerPass(1);
        core.CompleteWorkerPass(2);
        core.CompleteWorkerPass(3);

        core.RequestUserStop();
        var outcomeFinal = core.CompleteRun();
        stopReaders.Cancel();
        await Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Empty(readerErrors);
        Assert.Same(outcomeFinal, core.Outcome);
        Assert.Equal(outcomeFinal.Errors, core.Errors);
        Assert.Equal(outcomeFinal.Errors, core.Snapshot().Errors);
    }
}
