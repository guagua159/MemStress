namespace MemStress.Core;

/// <summary>worker 主循环与全部退出回调（提取自 StressEngine.cs WorkerLoop，接显式状态机）。</summary>
internal sealed unsafe partial class EngineCore
{
    private void WorkerLoop(int workerIndex, PatternKind[] plannedPatterns)
    {
        var ct = _cts!.Token;
        var arena = _arenaOwner.Arena!;
        try
        {
            var mine = new List<MemoryBlock>();
            for (int i = workerIndex; i < arena.Blocks.Count; i += _threads.Length)
                mine.Add(arena.Blocks[i]);
            if (mine.Count > 0) Interlocked.Increment(ref _workersWithBlocks);

            var patterns = plannedPatterns;
            int pass = 0;
            bool completedAnyRetention = false;
            while (!ct.IsCancellationRequested)
            {
                pass++;
                foreach (var pat in patterns)
                {
                    if (ct.IsCancellationRequested) return;
                    Volatile.Write(ref _workerPatterns[workerIndex], (int)pat);
                    if (pat == PatternKind.Retention)
                    {
                        if (!RunRetentionBatch(mine, pass, workerIndex, pat == patterns[0],
                                ref completedAnyRetention, ct))
                        {
                            if (ct.IsCancellationRequested) return;
                            if (!completedAnyRetention)
                                Interlocked.Increment(ref _retentionIncomplete);
                            else if (pass == 1 && mine.Count > 0)
                                Interlocked.Increment(ref _workersWithFullPass);
                            int donePasses = pass == 1 && completedAnyRetention ? 1 : pass - 1;
                            Volatile.Write(ref _passesPerWorker[workerIndex], donePasses);
                            return;
                        }
                        Beat(workerIndex, pass, pat, mine[0].Index, ct);
                        continue;
                    }
                    foreach (var block in mine)
                    {
                        if (ct.IsCancellationRequested) return;
                        bool intermittent = _opt.InjectError && _opt.FaultKind == FaultKind.Intermittent;
                        bool corrupt = _opt.InjectError && workerIndex == 0 && block.Index == 0
                                       && (pass == 1 || intermittent) && pat == patterns[0];
                        RunOne(pat, block, pass, corrupt, workerIndex, ct);
                        Beat(workerIndex, pass, pat, block.Index, ct);
                    }
                }
                if (pass == 1 && mine.Count > 0) Interlocked.Increment(ref _workersWithFullPass);
                Volatile.Write(ref _passesPerWorker[workerIndex], pass);
                if (DurationReached()) return;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            StatusChanged?.Invoke(UiLanguage.L("Status.WorkerFaultMsg", workerIndex, ex.Message));
            NotifyWorkerFault();
        }
        finally
        {
            Volatile.Write(ref _workerPatterns[workerIndex], -1);
            Volatile.Write(ref _workerSettleDeadlines[workerIndex], 0L);
            if (Interlocked.Decrement(ref _workersAlive) == 0) OnAllWorkersExited();
        }
    }

    private void OnAllWorkersExited()
    {
        if (_clock.IsRunning) _clock.Stop();
        Interlocked.Exchange(ref _finalElapsedTicks, _clock.Elapsed.Ticks);
        if (Interlocked.Exchange(ref _allWorkersExited, 1) != 0) return;
        if (HeartbeatDir.Length > 0 && !StoppedByWorkerFault)
            Heartbeat.Clear(HeartbeatDir);
    }
}
