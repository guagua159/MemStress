using System.Diagnostics;
using MemStress.Core;
using Xunit;

namespace MemStress.Tests;

public sealed class YcJobScopeTests
{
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
            CreateNoWindow = true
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
            foreach (int pid in extraPids)
            {
                try { if (Alive(pid)) using (var p = Process.GetProcessById(pid)) p.Kill(); } catch { }
            }
            try { if (!launcher.HasExited) launcher.Kill(entireProcessTree: true); } catch { }
            try { if (!decoy.HasExited) decoy.Kill(); } catch { }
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
