using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MemStress.Core;

/// <summary>
/// 一次 y-cruncher 运行里观察到的单个进程。
///
/// 故意不直接持有 <see cref="Process"/>：归属判定要能对「模拟清单」做纯逻辑验证，
/// 真实枚举只是其中一个来源。
/// </summary>
public sealed class YcProcessInfo
{
    public int Pid { get; init; }
    /// <summary>父进程 PID。取不到时为 0。</summary>
    public int ParentPid { get; init; }
    public string ImagePath { get; init; } = "";
    public DateTime StartTimeUtc { get; init; }
}

/// <summary>归属判定结果。每一类都对应「为什么不动它」。</summary>
public enum YcKillDecision
{
    /// <summary>可证明属于本轮会话，可以清理。</summary>
    Kill,
    /// <summary>不是 y-cruncher 负载进程。</summary>
    SkipNotWorker,
    /// <summary>启动时间早于本轮会话：是别人的进程（也覆盖 PID 复用后残留的旧进程）。</summary>
    SkipStartedBeforeSession,
    /// <summary>父进程不是本轮启动器，也不是本轮已登记的进程：用户另开的实例，归属不明。</summary>
    SkipForeignOwner,
    /// <summary>这个 PID 登记过，但现在的进程启动时间与登记时不同：PID 被复用了。</summary>
    SkipPidReused
}

/// <summary>
/// 本轮 y-cruncher 会话的进程归属账本。
///
/// **为什么必须有它**：早先的清理规则是「启动前快照求差集 + 路径含 Binaries + 名字含 ~」。
/// 三条都不证明归属：用户在本次运行期间自己另开一个 y-cruncher，差集里没有它，
/// 于是它会被当作本次启动的负载杀掉；PID 复用后残留的旧进程同理。
/// 归属只能靠**父进程链**证明：只有父进程是本轮启动器（或本轮已登记的进程）、
/// 且启动时间不早于本轮会话的进程，才属于本轮。
///
/// 归属不明的进程一律**不杀**，由调用方报告为残留——宁可留一个孤儿进程，
/// 也不结束用户自己的任务。
/// </summary>
public sealed class YcSessionOwnership
{
    private readonly Dictionary<int, DateTime> _owned = new();
    /// <summary>最近一次 Observe 快照里各 PID 的启动时间，用于核对父链 PID 是否被复用。</summary>
    private Dictionary<int, DateTime> _lastSnapshotStart = new();
    /// <summary>本轮启动器首次观察到的启动时间；用于识别 LauncherPid 被复用。</summary>
    private DateTime? _launcherStartTimeUtc;
    /// <summary>
    /// 账本锁。<see cref="Observe"/> 由轮询线程每秒调用一次（ExternalTool.Yc.cs:71），
    /// 而 <see cref="YcRunner.StopAll"/> 在另一个线程上 calling 同一本账（用户点停止 /
    /// 关窗清理）。Dictionary 不是线程安全的：并发写会抛「集合已修改」或损坏桶链。
    /// 而 StopAll 里那次 Observe 不在任何 try 内，异常会跳过后面杀进程的循环，
    /// 留下继续吃内存的 y-cruncher 负载进程（本机约 21 GB），或直接穿出
    /// RunYcPresetAsync 的 catch 块。
    /// </summary>
    private readonly object _gate = new();

    /// <summary>本轮启动器进程 PID。</summary>
    public int LauncherPid { get; }

    /// <summary>本轮会话开始时刻（UTC）。早于它的进程一定不属于本轮。</summary>
    public DateTime SessionStartUtc { get; }

    public YcSessionOwnership(int launcherPid, DateTime sessionStartUtc)
    {
        LauncherPid = launcherPid;
        SessionStartUtc = sessionStartUtc;
    }

    /// <summary>
    /// 判断一个映像路径是不是 y-cruncher 的负载子进程。特征是 Binaries 目录下的
    /// 「型号 ~ 代号.exe」或名字含 y-cruncher。
    ///
    /// **这只是必要条件，不足以证明归属**：用户自己开的实例同样满足。
    /// 真正的归属判据是 <see cref="Decide"/> 里的父进程链。
    /// </summary>
    public static bool IsWorkerImage(string? imagePath)
    {
        if (string.IsNullOrEmpty(imagePath)) return false;
        if (!imagePath.Contains(@"\Binaries\", StringComparison.OrdinalIgnoreCase)) return false;
        string name = Path.GetFileNameWithoutExtension(imagePath);
        return name.Contains(" ~ ", StringComparison.Ordinal)
               || name.Contains("y-cruncher", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 对一个观察到的进程做归属判定。纯逻辑：只看入参，不碰系统。
    /// </summary>
    public YcKillDecision Decide(YcProcessInfo p)
    {
        // 读 _owned 必须持锁：Observe 可能正在另一线程里写同一本字典。
        lock (_gate)
        {
            if (!IsWorkerImage(p.ImagePath)) return YcKillDecision.SkipNotWorker;
            if (p.StartTimeUtc < SessionStartUtc) return YcKillDecision.SkipStartedBeforeSession;
            // PID 复用：登记过的 PID 现在指向另一个启动时刻的进程 → 不是我们那个。
            if (_owned.TryGetValue(p.Pid, out DateTime known) && known != p.StartTimeUtc)
                return YcKillDecision.SkipPidReused;
            if (p.ParentPid == LauncherPid)
            {
                // 父链也核对启动时间：若启动器 PID 已退出并被无关进程复用，不能把它的子进程认作本轮。
                if (_lastSnapshotStart.TryGetValue(p.ParentPid, out DateTime lStart))
                {
                    _launcherStartTimeUtc ??= lStart;
                    if (lStart != _launcherStartTimeUtc.Value)
                        return YcKillDecision.SkipForeignOwner;
                }
                return YcKillDecision.Kill;
            }
            if (_owned.TryGetValue(p.ParentPid, out DateTime parentOwnedStart))
            {
                // 父 PID 仍在快照里，但启动时间与登记时不一致 → 父 PID 被复用，不认领其子进程。
                if (_lastSnapshotStart.TryGetValue(p.ParentPid, out DateTime curParentStart)
                    && curParentStart != parentOwnedStart)
                    return YcKillDecision.SkipForeignOwner;
                return YcKillDecision.Kill;
            }
            return YcKillDecision.SkipForeignOwner;
        }
    }

    /// <summary>
    /// 记录一批观察结果里可证明归属的进程。必须在**启动器还活着**的时候持续调用：
    /// 父进程提前退出后，没被记录过的子进程就再也无法证明归属，只能报告为残留。
    /// </summary>
    public void Observe(IEnumerable<YcProcessInfo> processes)
    {
        // Decide 内部也持同一把锁（Monitor 可重入），所以这里整段锁住的只是
        // 「判定 + 登记」这一对操作，不会被轮询线程插进来改到一半。
        lock (_gate)
        {
            var list = processes.ToList();
            var snap = new Dictionary<int, DateTime>(list.Count);
            foreach (var p in list) snap[p.Pid] = p.StartTimeUtc;
            _lastSnapshotStart = snap;
            foreach (var p in list)
                if (Decide(p) == YcKillDecision.Kill && !_owned.ContainsKey(p.Pid))
                    _owned[p.Pid] = p.StartTimeUtc;
        }
    }
}

/// <summary>一次清理的结果。三个列表分开，才能如实写出「杀了谁、没杀掉谁、故意没碰谁」。</summary>
public sealed class YcCleanupResult
{
    /// <summary>已发出终止请求的 PID。</summary>
    public List<int> Killed { get; } = new();
    /// <summary>属于本轮、但到截止时间仍没退出的 PID。</summary>
    public List<int> Residue { get; set; } = new();
    /// <summary>归属不明、故意不碰的 PID。</summary>
    public List<int> Unowned { get; } = new();
    /// <summary>是否干净：本轮进程全部退出，且没有归属不明的进程。</summary>
    public bool Clean => Residue.Count == 0 && Unowned.Count == 0;
}

/// <summary>
/// y-cruncher 运行期控制：时间戳日志、进程树清理、日志增量解析。
/// 单独立类是因为 y-cruncher 有三个别的工具没有的麻烦：
/// 1) exe 只是启动器，负载在 Binaries\&lt;型号&gt; ~ &lt;代号&gt;.exe 子进程里，杀父进程不带走子进程；
/// 2) 日志只能靠 logfile: 启动选项拿到，同名文件会追加，必须每次换名；
/// 3) 状态要从日志增量解析，不能读目录里别的历史日志。
/// </summary>
public static class YcRunner
{
    /// <summary>本次运行的日志文件路径，tools\ycruncher\ycruncher-stress-yyyyMMdd-HHmmss.log。</summary>
    public static string NewLogPath(string toolDir)
    {
        Directory.CreateDirectory(toolDir);
        for (int i = 0; i < 100; i++)
        {
            string name = $"ycruncher-stress-{DateTime.Now:yyyyMMdd-HHmmss}" + (i == 0 ? "" : $"-{i}") + ".log";
            string path = Path.Combine(toolDir, name);
            if (!File.Exists(path)) return path;
        }
        return Path.Combine(toolDir, $"ycruncher-stress-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.log");
    }

    /// <summary>
    /// 枚举当前所有进程及其父进程 PID。父进程链是归属判定的唯一证据，
    /// 而 <see cref="Process"/> 不提供父 PID，只能走 Toolhelp 快照。
    /// </summary>
    public static List<YcProcessInfo> Enumerate()
    {
        var parents = ParentPidMap();
        var list = new List<YcProcessInfo>();
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string path;
                try { path = p.MainModule?.FileName ?? ""; } catch { continue; }
                DateTime start;
                try { start = p.StartTime.ToUniversalTime(); } catch { continue; }
                parents.TryGetValue(p.Id, out int ppid);
                list.Add(new YcProcessInfo
                {
                    Pid = p.Id,
                    ParentPid = ppid,
                    ImagePath = path,
                    StartTimeUtc = start
                });
            }
            catch { }
            finally { p.Dispose(); }
        }
        return list;
    }

    /// <summary>
    /// 停掉本轮会话产生的 y-cruncher 进程。**只清理能证明属于本轮的**：
    /// 父进程是本轮启动器（或本轮已登记的进程）且启动时间不早于本轮会话。
    /// 归属不明的进程一律不碰，列入 <see cref="YcCleanupResult.Unowned"/>。
    /// </summary>
    /// <param name="ownership">本轮归属账本。</param>
    /// <param name="parent">本轮启动器进程；已退出时可为 null。</param>
    /// <param name="provider">进程清单来源。默认走真实枚举；传入模拟清单即可做纯逻辑验证。</param>
    /// <param name="confirmBudget">
    /// 等进程真正消失的预算，默认 20 秒。<see cref="Process.Kill(bool)"/> 早就发出去了，
    /// 这一段只是在等「确认」——所以在 UI 线程（关窗清理）上要传更短的值：
    /// 等 20 秒不会多杀一个进程，只会让窗口卡住 20 秒。
    /// </param>
    /// <param name="killByPid">按 PID 终止进程的可注入委托，默认用真实 <see cref="Process.Kill(bool)"/>。</param>
    /// <param name="isRunning">按 PID 查询是否仍在运行，默认走真实 <see cref="Process.GetProcessById(int)"/>（查不到时保守视为仍在运行）。</param>
    public static YcCleanupResult StopAll(YcSessionOwnership ownership, Process? parent,
        Func<IEnumerable<YcProcessInfo>>? provider = null, TimeSpan? confirmBudget = null,
        Action<int>? killByPid = null, Func<int, bool>? isRunning = null)
    {
        killByPid ??= static pid =>
        {
            using var p = Process.GetProcessById(pid);
            p.Kill(entireProcessTree: true);
        };
        // 查不到状态时保守按「未退出」处理（返回 true），宁可误报残留也不把状态不明说成干净。
        isRunning ??= static pid =>
        {
            try { using var p = Process.GetProcessById(pid); return !p.HasExited; }
            catch (ArgumentException) { return false; }
            catch { return true; }
        };

        var result = new YcCleanupResult();
        var processes = (provider ?? Enumerate)().ToList();

        // 先记账再判定，子进程的子进程才能沿父链被证明归属。
        // 这里只调用一次：同一份快照连续 Observe 两遍不会把「隔代子进程」登记进来
        // （第二遍读到的还是同一批 ParentPid），只是把无锁竞争的窗口白白翻倍。
        ownership.Observe(processes);

        foreach (var p in processes)
        {
            var decision = ownership.Decide(p);
            if (decision == YcKillDecision.Kill)
            {
                try
                {
                    killByPid(p.Pid);
                    result.Killed.Add(p.Pid);
                }
                catch (ArgumentException) { /* 已退出 */ }
                catch
                {
                    // Kill 失败（拒绝访问/安全软件拦截等）：若不入残留清单，确认循环不会查它，
                    // Clean 会在进程仍活着时返回 true，报告写成「已全部退出」。
                    if (!result.Residue.Contains(p.Pid)) result.Residue.Add(p.Pid);
                }
            }
            else if (decision is YcKillDecision.SkipForeignOwner or YcKillDecision.SkipPidReused)
            {
                // 归属不明：**不杀**，如实报告。用户自己的任务比「清理干净」重要。
                result.Unowned.Add(p.Pid);
            }
        }

        // 再杀父启动器（它自己的子进程树已随上面的 Kill 一并处理）。
        try
        {
            if (parent is { HasExited: false })
            {
                parent.Kill(entireProcessTree: true);
                result.Killed.Add(parent.Id);
            }
        }
        catch { if (!result.Residue.Contains(parent!.Id)) result.Residue.Add(parent.Id); }

        // 等本轮进程真正消失（含 Kill 失败待复查的 PID）。只按已知 PID 查，不再全量枚举。
        var tracked = result.Killed.Concat(result.Residue).Distinct().ToList();
        var deadline = DateTime.UtcNow + (confirmBudget ?? TimeSpan.FromSeconds(20));
        while (true)
        {
            var left = new List<int>();
            foreach (int pid in tracked)
            {
                bool alive;
                try { alive = isRunning(pid); } catch { alive = true; }
                if (alive) left.Add(pid);
            }
            result.Residue = left;
            if (left.Count == 0 || DateTime.UtcNow >= deadline) break;
            Thread.Sleep(300);
        }

        return result;
    }

    // ---------- 父进程 PID 枚举（Toolhelp32） ----------

    private const uint TH32CS_SNAPPROCESS = 0x00000002;
    private static readonly IntPtr InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", EntryPoint = "Process32FirstW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32First(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", EntryPoint = "Process32NextW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32Next(IntPtr hSnapshot, ref PROCESSENTRY32 lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>PID → 父 PID。快照失败时返回空表（判定会退化为「全部归属不明」，即不杀）。</summary>
    /// <summary>当前仍存活的指定父 PID 的直接子进程 PID 列表（测试验证整棵进程树清理用）。</summary>
    internal static List<int> GetChildPids(int parentPid)
    {
        var map = ParentPidMap();
        return map.Where(kv => kv.Value == parentPid).Select(kv => kv.Key).ToList();
    }

    private static Dictionary<int, int> ParentPidMap()
    {
        var map = new Dictionary<int, int>();
        IntPtr snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snap == InvalidHandleValue || snap == IntPtr.Zero) return map;
        try
        {
            var entry = new PROCESSENTRY32 { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32>() };
            if (!Process32First(snap, ref entry)) return map;
            do { map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID; }
            while (Process32Next(snap, ref entry));
        }
        catch { }
        finally { try { CloseHandle(snap); } catch { } }
        return map;
    }
}
