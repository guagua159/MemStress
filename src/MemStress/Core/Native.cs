using System.Runtime.InteropServices;

namespace MemStress.Core;

/// <summary>Win32 互操作：大页分配、NUMA、内存状态、物理核数。</summary>
internal static class Native
{
    public const uint MEM_COMMIT = 0x1000;
    public const uint MEM_RESERVE = 0x2000;
    public const uint MEM_RELEASE = 0x8000;
    public const uint MEM_LARGE_PAGES = 0x20000000;
    public const uint PAGE_READWRITE = 0x04;

    public const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
    public const uint TOKEN_QUERY = 0x0008;
    public const uint SE_PRIVILEGE_ENABLED = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID { public uint LowPart; public int HighPart; }

    [StructLayout(LayoutKind.Sequential)]
    public struct LUID_AND_ATTRIBUTES { public LUID Luid; public uint Attributes; }

    [StructLayout(LayoutKind.Sequential)]
    public struct TOKEN_PRIVILEGES
    {
        public uint PrivilegeCount;
        public LUID_AND_ATTRIBUTES Privileges;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool AdjustTokenPrivileges(IntPtr TokenHandle, bool DisableAllPrivileges,
        ref TOKEN_PRIVILEGES NewState, uint BufferLength, IntPtr PreviousState, IntPtr ReturnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAllocExNuma(IntPtr hProcess, IntPtr lpAddress, UIntPtr dwSize,
        uint flAllocationType, uint flProtect, uint nndPreferred);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr VirtualAlloc(IntPtr lpAddress, UIntPtr dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool VirtualFree(IntPtr lpAddress, UIntPtr dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern UIntPtr GetLargePageMinimum();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNumaHighestNodeNumber(out uint HighestNodeNumber);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetNumaNodeProcessorMaskEx(ushort Node, out GROUP_AFFINITY GroupMask);

    [StructLayout(LayoutKind.Sequential)]
    public struct GROUP_AFFINITY
    {
        public UIntPtr Mask;
        public ushort Group;
        public ushort Reserved0;
        public ushort Reserved1;
        public ushort Reserved2;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnedLength);

    private const int RelationProcessorCore = 0;
    private const int RelationCache = 2;

    /// <summary>可用物理内存（字节）。</summary>
    public static ulong AvailablePhysicalBytes()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref ms) ? ms.ullAvailPhys : 0;
    }

    public static ulong TotalPhysicalBytes()
    {
        var ms = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        return GlobalMemoryStatusEx(ref ms) ? ms.ullTotalPhys : 0;
    }

    /// <summary>开启「锁定页面」特权，大页分配的前提。</summary>
    public static bool TryEnableLockPagesPrivilege()
    {
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out IntPtr token))
            return false;
        try
        {
            if (!LookupPrivilegeValue(null, "SeLockMemoryPrivilege", out LUID luid))
                return false;
            var tp = new TOKEN_PRIVILEGES
            {
                PrivilegeCount = 1,
                Privileges = new LUID_AND_ATTRIBUTES { Luid = luid, Attributes = SE_PRIVILEGE_ENABLED }
            };
            if (!AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero))
                return false;
            // AdjustTokenPrivileges 在权限未授予时返回 true 但 GetLastError == ERROR_NOT_ALL_ASSIGNED(1300)
            return Marshal.GetLastWin32Error() == 0;
        }
        finally { CloseHandle(token); }
    }

    public static uint LargePageMinimum => (uint)GetLargePageMinimum().ToUInt64();

    public static int NumaNodeCount()
    {
        return GetNumaHighestNodeNumber(out uint highest) ? (int)highest + 1 : 1;
    }

    /// <summary>物理核数量（非超线程数）。</summary>
    public static int PhysicalCoreCount()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0) return Math.Max(1, Environment.ProcessorCount / 2);
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                    return Math.Max(1, Environment.ProcessorCount / 2);
                int count = 0;
                int offset = 0;
                while (offset < len)
                {
                    int rel = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size <= 0) break;
                    if (rel == RelationProcessorCore) count++;
                    offset += size;
                }
                return Math.Max(1, count);
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return Math.Max(1, Environment.ProcessorCount / 2); }
    }

    /// <summary>
    /// 最后一级缓存（L3）的**每个实例**的大小，字节。读不到返回空数组。
    ///
    /// 为什么需要实例而不是总和：多 CCD 的锐龙（5950X = 2×32 MB）与不对称的 X3D
    /// （7950X3D = 96 + 32 MB）里，缓存并不共享。压测的「写完回读」若小于 L3，
    /// 回读会命中缓存而**根本没碰到 DRAM**——测的是缓存不是内存。
    /// 用总量会高估任何一次读写能遇到的缓存；只有**最小实例**才是安全下界。
    /// 依据 Chipress《How to avoid cache interference in SoC DRAM testing》：
    /// 测试区间必须大于缓存容量，否则缓存会代替 DRAM 供数。
    /// </summary>
    public static long[] LastLevelCacheInstances()
    {
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref len);
            if (len == 0) return Array.Empty<long>();
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationCache, buf, ref len)) return Array.Empty<long>();
                var sizes = new List<long>();
                int offset = 0;
                while (offset < len)
                {
                    int rel = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size <= 0) break;
                    if (rel == RelationCache)
                    {
                        // CACHE_DESCRIPTOR：Level(1B) @+8, Associativity @+9, LineSize(2B) @+10, CacheSize(4B) @+12
                        byte level = Marshal.ReadByte(buf, offset + 8);
                        int cacheSize = Marshal.ReadInt32(buf, offset + 12);
                        if (level >= 3 && cacheSize > 0) sizes.Add(cacheSize);
                    }
                    offset += size;
                }
                return sizes.ToArray();
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return Array.Empty<long>(); }
    }

    /// <summary>
    /// 最后一级缓存（L3）大小，字节。取**最小实例**，取不到时返回 0。
    ///
    /// 语义变更说明（2026-12-01）：此前返回所有 L3 实例中的**最大值**。
    /// 在 7950X3D 上那会把 96 MB 当成普遍缓存，使块下限虚高到 512 MiB，
    /// 而实际有一半核心面对的是 32 MB。改为最小值后是安全下界。
    /// </summary>
    public static long LastLevelCacheBytes()
    {
        var sizes = LastLevelCacheInstances();
        if (sizes.Length == 0) return 0;
        long min = long.MaxValue;
        foreach (var s in sizes) if (s < min) min = s;
        return min == long.MaxValue ? 0 : min;
    }

    // ---------- 拓扑：谁与谁共享 L3 ----------

    /// <summary>
    /// 一个 L3 实例（缓存域）：容量 + 它覆盖哪些逻辑处理器。
    ///
    /// **刻意不叫 CCX**：CCX 是 AMD 的术语，Intel 对应的概念叫 LLC 域/簇，
    /// 且两家的划分方式不同（Intel 还有 P/E 混合架构与多插槽 UPI 拓扑）。
    /// 这里问的是厂商中立的问题——「谁共享同一份 L3」——
    /// 数据来自 Windows 的 <c>GetLogicalProcessorInformationEx(RelationCache)</c>，
    /// 该 API 对 Intel 与 AMD 返回**完全相同的结构体**，所以不存在厂商分支。
    /// </summary>
    public sealed class CacheDomain
    {
        /// <summary>L3 容量（字节）。</summary>
        public long Size { get; init; }
        /// <summary>处理器组号。超过 64 个逻辑处理器的机器会分成多个组。</summary>
        public ushort Group { get; init; }
        /// <summary>该组内的亲和性掩码（bit i = 组内第 i 个逻辑处理器）。</summary>
        public ulong Mask { get; init; }
        /// <summary>该域内的逻辑处理器个数。</summary>
        public int LogicalProcessorCount
        {
            get
            {
                int n = 0;
                ulong m = Mask;
                while (m != 0) { n += (int)(m & 1); m >>= 1; }
                return n;
            }
        }
    }

    /// <summary>
    /// 枚举所有 L3 实例及其覆盖的逻辑处理器。读不到返回空数组。
    ///
    /// 与 <see cref="LastLevelCacheInstances"/> 同源（同一个 API、同一次解析），
    /// 区别是它保留了 <c>GroupMask</c>：那个方法只要容量，把掩码丢了。
    ///
    /// 结构布局（本机实测逐字节核对过，见 tmp/topo-probe）：
    /// <code>
    /// SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX
    ///   +0  DWORD Relationship
    ///   +4  DWORD Size
    ///   +8  CACHE_RELATIONSHIP
    ///         +8   BYTE  Level
    ///         +9   BYTE  Associativity
    ///         +10  WORD  LineSize
    ///         +12  DWORD CacheSize
    ///         +16  DWORD Type
    ///         +20  BYTE  Reserved[20]
    ///         +40  GROUP_AFFINITY GroupMask  { KAFFINITY Mask(8); WORD Group; WORD Reserved[3] }
    /// </code>
    /// GroupMask 在 +40 而不是紧跟 CacheSize——按 MSDN 的 CACHE_RELATIONSHIP
    /// 逐字段累加会算成 +32，实测那里是 Reserved 的尾部，读出来是 0。
    /// </summary>
    public static CacheDomain[] L3Domains()
    {
        try
        {
            uint len = 0;
            // 首次调用**必然失败**：传 null 缓冲区只为探测所需长度，
            // 返回 ERROR_INSUFFICIENT_BUFFER。所以这里不能检查返回值
            //（LastLevelCacheInstances 也是这么写的）。
            GetLogicalProcessorInformationEx(RelationCache, IntPtr.Zero, ref len);
            if (len == 0) return Array.Empty<CacheDomain>();
            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationCache, buf, ref len)) return Array.Empty<CacheDomain>();
                var domains = new List<CacheDomain>();
                int offset = 0;
                while (offset < len)
                {
                    int rel = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size <= 0) break;
                    if (rel == RelationCache)
                    {
                        byte level = Marshal.ReadByte(buf, offset + 8);
                        int cacheSize = Marshal.ReadInt32(buf, offset + 12);
                        if (level >= 3 && cacheSize > 0)
                        {
                            // GroupMask：Mask(8 字节) @ +40，Group(2 字节) @ +48
                            ulong mask = (ulong)Marshal.ReadInt64(buf, offset + 40);
                            ushort group = (ushort)Marshal.ReadInt16(buf, offset + 48);
                            domains.Add(new CacheDomain { Size = cacheSize, Group = group, Mask = mask });
                        }
                    }
                    offset += size;
                }
                return domains.ToArray();
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch { return Array.Empty<CacheDomain>(); }
    }

    /// <summary>
    /// 拓扑摘要，给报告用。读不到时返回「未知」，绝不编造。
    /// </summary>
    public static string TopologySummary()
    {
        var domains = L3Domains();
        if (domains.Length == 0) return "未读到 L3 拓扑（GetLogicalProcessorInformationEx 失败或 CPU 未上报 L3）";
        var parts = domains.Select(d => $"{d.Size / 1048576} MiB × {d.LogicalProcessorCount} 线程");
        return $"{domains.Length} 个 L3 实例（{string.Join("；", parts)}）";
    }

    // ---------- 阻止系统睡眠（保留时间测试用） ----------

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint SetThreadExecutionState(uint esFlags);

    private const uint ES_CONTINUOUS = 0x80000000;
    private const uint ES_SYSTEM_REQUIRED = 0x00000001;

    /// <summary>
    /// 在保留时间测试（Retention）的静置期间阻止系统进入睡眠。
    ///
    /// 为什么需要：静置 5 分钟期间 CPU 与内存完全空闲，正好是 Windows 判定
    /// 「可以睡眠」的条件。一旦进入睡眠，计时基准在唤醒后与真实经过时间不符，
    /// 静置时长就失真了——测出来的「静置 300 秒」可能实际跨了几小时。
    ///
    /// **作用域是整个进程，不是调用它的线程**：SetThreadExecutionState 设置的是进程级
    /// 电源请求（早先这里的注释写「只影响本线程」，与 Win32 语义不符）。
    /// 因此必须计数：多个 worker 同时静置时，先结束的那个调 AllowSleep 会把进程状态
    /// 无条件复位成 ES_CONTINUOUS，其余 worker 的静置就失去保护——静置时长失真，
    /// 正是这里要防的那件事。只有最后一个静置者退出才真正恢复。
    ///
    /// 不改变任何系统设置，进程退出即失效。
    ///
    /// 返回 false 表示调用失败（极少见）。这时不阻断测试，但调用方应记一笔日志——
    /// 静置期间系统可能睡过去，静置时长不可信。
    /// </summary>
    public static bool PreventSleep()
    {
        // 计数归零 → 1 的那一刻才真正下发请求，避免重复调用覆盖状态。
        if (Interlocked.Increment(ref _sleepRequests) != 1) return true;
        try { return SetThreadExecutionState(ES_CONTINUOUS | ES_SYSTEM_REQUIRED) != 0; }
        catch { Interlocked.Decrement(ref _sleepRequests); return false; }
    }

    /// <summary>
    /// 恢复系统默认睡眠策略。失败无碍——进程退出时自动恢复。
    /// 只有最后一个静置者退出（计数回到 0）才真正恢复。
    /// </summary>
    public static bool AllowSleep()
    {
        // 先减后判：减到 0 的那个线程负责恢复。减不到 0 说明还有别的 worker 在静置。
        if (Interlocked.Decrement(ref _sleepRequests) > 0) return true;
        if (Volatile.Read(ref _sleepRequests) < 0) Interlocked.Exchange(ref _sleepRequests, 0);
        try { return SetThreadExecutionState(ES_CONTINUOUS) != 0; }
        catch { return false; }
    }

    /// <summary>当前持有防睡眠请求的静置者数量（诊断用）。</summary>
    public static int SleepRequestCount => Volatile.Read(ref _sleepRequests);
    private static int _sleepRequests;
}

