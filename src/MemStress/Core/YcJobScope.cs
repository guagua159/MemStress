using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MemStress.Core;

/// <summary>
/// 用 Windows Job Object（<c>KILL_ON_JOB_CLOSE</c>）约束一次 y-cruncher 运行。
///
/// 相比靠「每秒全机枚举进程 + 父链/启动时间猜归属」：
/// - 归属证据由内核维护，不看父进程是否已退出，不受 PID 复用影响；
/// - 主程序自己崩溃或被任务管理器强杀时，内核关闭最后的 Job 句柄即自动杀光整棵树；
/// - 清理只核对本 Job 的成员进程，用户自己在旁边另开的 y-cruncher 不在本 Job 里、不杀也不把 Clean 判脏。
/// 若当前环境限制入 Job（如外层 Job 拒绝嵌套/禁止 breakaway 控制），<see cref="TryAssign"/> 返回 null，
/// 调用方回退原有归属账本 <see cref="YcRunner.StopAll"/>。
/// </summary>
internal sealed class YcJobScope : IDisposable
{
    private const uint JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x2000;
    private const int JobObjectExtendedLimitInformation = 9;
    private const int JobObjectBasicProcessIdList = 3;

    private static readonly object Gate = new();
    private static readonly List<YcJobScope> Active = new();

    private readonly SafeJobHandle _handle;
    private bool _disposed;

    private YcJobScope(SafeJobHandle handle)
    {
        _handle = handle;
        lock (Gate) Active.Add(this);
    }

    public static YcJobScope? TryAssign(Process proc, Action<string> onLine)
    {
        IntPtr h = CreateJobObjectW(IntPtr.Zero, null);
        if (h == IntPtr.Zero)
        {
            onLine($"[y-cruncher] Job Object 创建失败（Win32 {Marshal.GetLastWin32Error()}），回退归属账本清理");
            return null;
        }
        var safe = new SafeJobHandle(h);
        var info = new JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        {
            BasicLimitInformation = new JOBOBJECT_BASIC_LIMIT_INFORMATION
            {
                LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
            }
        };
        uint cb = (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>();
        if (!SetInformationJobObject(safe, JobObjectExtendedLimitInformation, ref info, cb))
        {
            int err = Marshal.GetLastWin32Error();
            safe.Dispose();
            onLine($"[y-cruncher] Job Object 配置失败（Win32 {err}），回退归属账本清理");
            return null;
        }

        if (!AssignProcessToJobObject(safe, proc.Handle))
        {
            int err = Marshal.GetLastWin32Error();
            // 本 Job 尚未装入任何进程，关闭空 Job 句柄不会杀任何进程。
            safe.Dispose();
            onLine($"[y-cruncher] 无法加入 Job Object（Win32 {err}，可能被外层 Job 限制），回退归属账本清理");
            return null;
        }

        // Windows 只保证「入组之后」新生成的子进程自动进同一个 Job；Assign 本身不会把已有的子进程带进来。
        // 先把启动器入组（此后新孙进程内核自动纳管），再扫两轮入组前已存在的子孙补入 Job。
        SweepExistingDescendants(safe, proc.Id);

        var scope = new YcJobScope(safe);
        onLine("[y-cruncher] 已纳入内核 Job Object 管控（KILL_ON_JOB_CLOSE：本进程异常退出也由系统回收整棵进程树）");
        return scope;
    }

    private static void SweepExistingDescendants(SafeJobHandle job, int rootPid)
    {
        // visited 只管单轮树遍历去重；assigned 持久记录已成功入组的成员，分配失败的子孙下一轮仍须重试。
        var assigned = new HashSet<int>();
        for (int pass = 0; pass < 3; pass++)
        {
            List<YcProcessInfo> snap;
            try { snap = YcRunner.Enumerate(); } catch { return; }
            var byParent = new Dictionary<int, List<int>>();
            foreach (var p in snap)
            {
                if (!byParent.TryGetValue(p.ParentPid, out var list)) byParent[p.ParentPid] = list = new List<int>();
                list.Add(p.Pid);
            }
            var queue = new Queue<int>();
            var visited = new HashSet<int> { rootPid };
            queue.Enqueue(rootPid);
            bool attemptedUnassigned = false;
            while (queue.Count > 0)
            {
                int cur = queue.Dequeue();
                if (!byParent.TryGetValue(cur, out var children)) continue;
                foreach (int childPid in children)
                {
                    if (!visited.Add(childPid)) continue;
                    queue.Enqueue(childPid);
                    if (assigned.Contains(childPid)) continue;
                    attemptedUnassigned = true;
                    IntPtr h = OpenProcess(PROCESS_SET_QUOTA | PROCESS_TERMINATE, false, childPid);
                    if (h != IntPtr.Zero)
                    {
                        try { if (AssignProcessToJobObject(job, h)) assigned.Add(childPid); } catch { }
                        finally { CloseHandle(h); }
                    }
                }
            }
            if (!attemptedUnassigned) break;
        }
    }

    private const uint PROCESS_SET_QUOTA = 0x0100;
    private const uint PROCESS_TERMINATE = 0x0001;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    /// <summary>关窗强杀入口：同步终止所有活跃 Job 内的全部进程（不等待确认，立即返回）。</summary>
    public static void TerminateAllActive()
    {
        YcJobScope[] snap;
        lock (Gate) snap = Active.ToArray();
        foreach (var j in snap) j.TerminateJobOnly();
    }

    public void TerminateJobOnly()
    {
        lock (Gate)
        {
            if (_disposed) return;
            try { TerminateJobObject(_handle, 1); } catch { }
        }
    }

    public IReadOnlyList<int> GetMemberPids()
    {
        lock (Gate)
        {
            if (_disposed) return Array.Empty<int>();
            int capacity = 64;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                int bytes = 8 + capacity * IntPtr.Size;
                IntPtr buf = Marshal.AllocHGlobal(bytes);
                try
                {
                    if (!QueryInformationJobObject(_handle, JobObjectBasicProcessIdList, buf, (uint)bytes, out _))
                        return Array.Empty<int>();
                    uint assigned = (uint)Marshal.ReadInt32(buf, 0);
                    uint inList = (uint)Marshal.ReadInt32(buf, 4);
                    if (inList < assigned) { capacity = (int)assigned + 32; continue; }
                    var list = new List<int>((int)inList);
                    for (int i = 0; i < (int)inList; i++)
                    {
                        int o = 8 + i * IntPtr.Size;
                        list.Add(IntPtr.Size == 8 ? unchecked((int)Marshal.ReadInt64(buf, o)) : Marshal.ReadInt32(buf, o));
                    }
                    return list;
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            return Array.Empty<int>();
        }
    }

    /// <summary>终止本 Job 全部进程并等它们真正退出；Killed 为初始成员 PID，Unowned 恒为空（不碰外人）。</summary>
    public YcCleanupResult TerminateAndConfirm(TimeSpan budget, Func<int, bool>? isRunning = null)
    {
        isRunning ??= IsProcessAlive;
        var initial = GetMemberPids().Distinct().ToList();
        TerminateJobOnly();

        var result = new YcCleanupResult();
        foreach (var pid in initial) result.Killed.Add(pid);

        var sw = Stopwatch.StartNew();
        List<int> alive = new();
        while (true)
        {
            alive = GetMemberPids().Where(isRunning).Distinct().ToList();
            if (alive.Count == 0) break;
            if (sw.Elapsed >= budget)
            {
                foreach (var pid in alive) result.Residue.Add(pid);
                break;
            }
            Thread.Sleep(60);
        }
        return result;
    }

    private static bool IsProcessAlive(int pid)
    {
        try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
        catch (ArgumentException) { return false; }
        catch { return true; }
    }

    public void Dispose()
    {
        lock (Gate)
        {
            if (_disposed) return;
            _disposed = true;
            Active.Remove(this);
        }
        // 若仍有成员漏杀，关闭最后的句柄会触发 KILL_ON_JOB_CLOSE 兜底回收。
        _handle.Dispose();
    }

    private sealed class SafeJobHandle : SafeHandleZeroOrMinusOneIsInvalid
    {
        public SafeJobHandle(IntPtr handle) : base(true) => SetHandle(handle);
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_BASIC_LIMIT_INFORMATION
    {
        public long PerProcessUserTimeLimit;
        public long PerJobUserTimeLimit;
        public uint LimitFlags;
        public UIntPtr MinimumWorkingSetSize;
        public UIntPtr MaximumWorkingSetSize;
        public uint ActiveProcessLimit;
        public UIntPtr Affinity;
        public uint PriorityClass;
        public uint SchedulingClass;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IO_COUNTERS
    {
        public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount;
        public ulong ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOBOBJECT_EXTENDED_LIMIT_INFORMATION
    {
        public JOBOBJECT_BASIC_LIMIT_INFORMATION BasicLimitInformation;
        public IO_COUNTERS IoInfo;
        public UIntPtr ProcessMemoryLimit;
        public UIntPtr JobMemoryLimit;
        public UIntPtr PeakProcessMemoryUsed;
        public UIntPtr PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateJobObjectW(IntPtr lpJobAttributes, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetInformationJobObject(SafeJobHandle hJob, int infoClass,
        ref JOBOBJECT_EXTENDED_LIMIT_INFORMATION lpJobObjectInfo, uint cbJobObjectInfoLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool QueryInformationJobObject(SafeJobHandle hJob, int infoClass,
        IntPtr lpJobObjectInfo, uint cbJobObjectInfoLength, out uint lpReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AssignProcessToJobObject(SafeJobHandle hJob, IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateJobObject(SafeJobHandle hJob, uint uExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);
}
