using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

/// <summary>
/// y-cruncher 清理（<c>YcRunner.StopAll</c>）与归属账本（<c>YcSessionOwnership</c>）纯逻辑测试。
/// 不启动真实 y-cruncher 进程，通过注入 provider/killByPid/isRunning 验证判定与残留口径。
/// </summary>
public sealed class YcCleanupTests
{
    private static readonly DateTime T0 = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static YcProcessInfo Worker(int pid, int parentPid, DateTime? start = null) => new()
    {
        Pid = pid,
        ParentPid = parentPid,
        ImagePath = $@"C:\tools\Binaries\model ~ core{pid}.exe",
        StartTimeUtc = start ?? T0.AddSeconds(5)
    };

    [Fact]
    public void Ownership_KeepsForeignAndPreexistingProcessesUntouched()
    {
        var own = new YcSessionOwnership(1000, T0);
        var list = new[]
        {
            Worker(2001, 1000),                                  // 本轮子进程
            Worker(2002, 2001),                                  // 本轮孙进程
            Worker(3001, 9999),                                  // 用户另开的 yc（外主）
            Worker(3002, 9998, T0.AddMinutes(-30))               // 启动早于本会话
        };
        own.Observe(list);

        Assert.Equal(YcKillDecision.Kill, own.Decide(list[0]));
        Assert.Equal(YcKillDecision.Kill, own.Decide(list[1]));
        Assert.Equal(YcKillDecision.SkipForeignOwner, own.Decide(list[2]));
        Assert.Equal(YcKillDecision.SkipStartedBeforeSession, own.Decide(list[3]));
    }

    [Fact]
    public void Ownership_DetectsChildPidReuse()
    {
        var own = new YcSessionOwnership(1000, T0);
        var first = Worker(2001, 1000);
        own.Observe(new[] { first });

        // 同一 PID 以不同启动时间再出现 → 不杀。
        var reused = Worker(2001, 1000, T0.AddSeconds(60));
        Assert.Equal(YcKillDecision.SkipPidReused, own.Decide(reused));
    }

    [Fact]
    public void StopAll_KillFailureIsReportedAsResidue_NotClean()
    {
        var own = new YcSessionOwnership(1000, T0);
        var list = new[] { Worker(2001, 1000), Worker(2002, 1000) };
        var killed = new List<int>();

        var result = YcRunner.StopAll(own, null, () => list, confirmBudget: TimeSpan.Zero,
            killByPid: pid =>
            {
                if (pid == 2002) throw new System.ComponentModel.Win32Exception(5, "Access denied");
                killed.Add(pid);
            },
            isRunning: pid => pid == 2002); // 2002 仍在运行

        Assert.Equal(new[] { 2001 }, killed);
        Assert.Contains(2002, result.Residue);
        Assert.False(result.Clean);
    }

    [Fact]
    public void StopAll_FailedKillThatExitsLater_BecomesClean()
    {
        var own = new YcSessionOwnership(1000, T0);
        var list = new[] { Worker(2001, 1000) };

        var result = YcRunner.StopAll(own, null, () => list, confirmBudget: TimeSpan.FromSeconds(2),
            killByPid: _ => throw new InvalidOperationException("临时句柄冲突"),
            isRunning: _ => false); // 虽 Kill 抛异常，但进程实际已自行退出

        Assert.True(result.Clean);
        Assert.Empty(result.Residue);
    }

    [Fact]
    public void StopAll_AlreadyExitedArgumentExceptionIsNotResidue_AndForeignNeverKilled()
    {
        var own = new YcSessionOwnership(1000, T0);
        var list = new[] { Worker(2001, 1000), Worker(3001, 7777) };
        var killCalls = new List<int>();

        var result = YcRunner.StopAll(own, null, () => list, confirmBudget: TimeSpan.Zero,
            killByPid: pid =>
            {
                killCalls.Add(pid);
                throw new ArgumentException("process exited");
            },
            isRunning: _ => false);

        Assert.Equal(new[] { 2001 }, killCalls);
        Assert.Empty(result.Residue);
        Assert.Equal(new[] { 3001 }, result.Unowned);
        Assert.False(result.Clean); // 有归属不明未处理进程，不能报 Clean
    }

    [Fact]
    public void Registry_ConcurrentRunsSameToolDoNotOverwriteOrUntrackEachOther()
    {
        var reg = new ToolRunRegistry();
        var ownA = new YcSessionOwnership(100, T0);
        var ownB = new YcSessionOwnership(200, T0);

        Guid tokenA = reg.Add(null, isYc: true, ownA);
        Guid tokenB = reg.Add(null, isYc: true, ownB);
        Assert.Equal(2, reg.Count);
        Assert.NotEqual(tokenA, tokenB);

        // A 先结束注销：B 必须还在；A 改账本也不会碰到 B。
        reg.Remove(tokenA);
        Assert.Equal(1, reg.Count);
        var other = new YcSessionOwnership(300, T0);
        reg.SetOwnership(tokenB, other);

        var left = reg.DrainAll();
        Assert.Single(left);
        Assert.Same(other, left[0].Ownership);
        Assert.Equal(0, reg.Count);
    }

    [Fact]
    public void Registry_RemoveUnknownOrDuplicateIsIdempotent()
    {
        var reg = new ToolRunRegistry();
        Guid t = reg.Add(null, isYc: false);
        reg.Remove(t);
        reg.Remove(t);
        reg.SetOwnership(t, new YcSessionOwnership(1, T0)); // 已移除的令牌改账本不应抛异常
        Assert.Empty(reg.DrainAll());
    }

    [Fact]
    public void Ownership_ReusedParentPidInSnapshot_DoesNotClaimItsChildren()
    {
        var own = new YcSessionOwnership(1000, T0);
        var parent = Worker(2001, 1000);
        own.Observe(new[] { parent });
        Assert.True(own.Decide(Worker(2005, 2001)).ToString() == "Kill");

        // 下一轮快照：父 PID 2001 的启动时间变了（被新进程复用），其子进程不能判给本轮。
        var reusedParent = Worker(2001, 9999, T0.AddSeconds(50));
        var newChild = Worker(2005, 2001, T0.AddSeconds(55));
        own.Observe(new[] { reusedParent, newChild });
        Assert.Equal(YcKillDecision.SkipForeignOwner, own.Decide(newChild));
    }

    [Fact]
    public void Ownership_ReusedLauncherPidInSnapshot_DoesNotClaimItsChildren()
    {
        var own = new YcSessionOwnership(1000, T0);
        var launcher = new YcProcessInfo { Pid = 1000, ParentPid = 1, ImagePath = @"C:\tools\y-cruncher.exe", StartTimeUtc = T0 };
        own.Observe(new[] { launcher, Worker(2001, 1000) });
        Assert.Equal(YcKillDecision.Kill, own.Decide(Worker(2002, 1000)));

        // 启动器 PID 被复用（启动时间不同于首次观察）。
        var fakeLauncher = new YcProcessInfo { Pid = 1000, ParentPid = 1, ImagePath = @"C:\tools\y-cruncher.exe", StartTimeUtc = T0.AddMinutes(5) };
        var orphanChild = Worker(2003, 1000, T0.AddMinutes(6));
        own.Observe(new[] { fakeLauncher, orphanChild });
        Assert.Equal(YcKillDecision.SkipForeignOwner, own.Decide(orphanChild));
    }
}
