using System.Diagnostics;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed class YcJobScopeTests
{
    private static void KillLeftovers(Process launcher, IEnumerable<int> extraPids)
    {
        try { launcher.Kill(entireProcessTree: true); } catch { }
        foreach (int pid in extraPids.Distinct())
        {
            try { using var p = Process.GetProcessById(pid); p.Kill(entireProcessTree: true); } catch { }
        }
    }

    private static bool Alive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch { return false; }
    }

    private static Process StartHidden(string fileName, string args)
    {
        var p = Process.Start(new ProcessStartInfo(fileName, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            // 必须重定向 stdout/stderr 由 testhost 持有：默认继承会把 runner 的日志管道交给测试孙进程，
            // 一旦某子进程漏杀存活，testhost 退出后孙进程仍握着管道写端导致 CI 步骤永远等不到管道 EOF。
            RedirectStandardOutput = true,
            RedirectStandardError = true
        })!;
        Assert.NotNull(p);
        return p;
    }

    [Fact]
    public void TryAssign_KillsWholeTreeIncludingPreExistingChildren_LeavesForeignDecoyAlone()
    {
        using Process decoy = StartHidden("ping.exe", "-n 30 127.0.0.1");
        using Process launcher = StartHidden("cmd.exe", "/c ping -t 127.0.0.1 > nul");
        var extraPids = new List<int>();
        try
        {
            // 等启动器先把子进程拉起来（故意在 TryAssign 之前就存在，检验入组补扫）。
            var sw = Stopwatch.StartNew();
            var children = new List<int>();
            while (sw.Elapsed.TotalSeconds < 5 && children.Count == 0)
            {
                children = YcRunner.GetChildPids(launcher.Id);
                if (children.Count == 0) Thread.Sleep(50);
            }
            Assert.NotEmpty(children);
            extraPids.AddRange(children);
            int childPid = children[0];

            var logs = new List<string>();
            using var job = YcJobScope.TryAssign(launcher, s => { lock (logs) logs.Add(s); });
            Assert.True(job != null, "Job Object 应当能创建并接管本机普通子进程：" + string.Join(" | ", logs));

            var members = job!.GetMemberPids();
            Assert.Contains(launcher.Id, members);
            Assert.Contains(childPid, members);   // 入组前已存在的子进程也被补扫进来
            Assert.DoesNotContain(decoy.Id, members);

            var result = job.TerminateAndConfirm(TimeSpan.FromSeconds(5));

            Assert.True(result.Clean, $"Clean 应为 true：Residue={string.Join(",", result.Residue)} Unowned={string.Join(",", result.Unowned)}");
            Assert.Empty(result.Unowned);         // 外部无关进程不影响本次 Clean
            Assert.Contains(childPid, result.Killed);
            Assert.False(Alive(childPid), "Job 成员子进程应已退出");
            Assert.True(Alive(decoy.Id), "不属于本 Job 的外部进程绝不能被误杀");
        }
        finally
        {
            KillLeftovers(launcher, extraPids);
            foreach (int pid in extraPids)
            {
                try { if (Alive(pid)) using (var p = Process.GetProcessById(pid)) p.Kill(); } catch { }
            }
            try { if (!decoy.HasExited) decoy.Kill(); } catch { }
        }
    }

    [Fact]
    public void DisposingJobHandle_WithoutExplicitKill_TriggersKillOnJobCloseLikeCrash()
    {
        using Process launcher = StartHidden("cmd.exe", "/c ping -t 127.0.0.1 > nul");
        var childPids = new List<int>();
        try
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < 5 && childPids.Count == 0)
            {
                childPids = YcRunner.GetChildPids(launcher.Id);
                if (childPids.Count == 0) Thread.Sleep(50);
            }
            Assert.NotEmpty(childPids);
            int childPid = childPids[0];

            var job = YcJobScope.TryAssign(launcher, _ => { });
            Assert.NotNull(job);
            // 模拟主程序崩溃：不调用任何 Terminate/Kill，只释放 Job 句柄（进程退出时 OS 也会关最后句柄）。
            job!.Dispose();

            var closeSw = Stopwatch.StartNew();
            while (closeSw.Elapsed.TotalSeconds < 4 && Alive(childPid)) Thread.Sleep(50);
            Assert.False(Alive(childPid), "关闭最后 Job 句柄后子进程仍存活——KILL_ON_JOB_CLOSE 未生效");
        }
        finally
        {
            KillLeftovers(launcher, childPids);
        }
    }

    [Fact]
    public void TryAssign_ExitedProcess_ReturnsNullAndSignalsFallback()
    {
        using Process dead = StartHidden("cmd.exe", "/c exit 0");
        dead.WaitForExit(5000);
        Assert.True(dead.HasExited);

        var logs = new List<string>();
        var job = YcJobScope.TryAssign(dead, s => logs.Add(s));
        Assert.Null(job);
        Assert.Contains(logs, l => l.Contains("回退归属账本"));
    }
}
