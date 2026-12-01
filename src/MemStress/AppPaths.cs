namespace MemStress;

/// <summary>
/// 路径约定。exe 直接位于安装根下，所以「程序所在目录」就是全部数据的锚点：
/// <list type="bullet">
/// <item><see cref="Root"/> 安装根，logs 放这里。</item>
/// <item><see cref="ToolsRoot"/> 第三方工具投放点 <c>tools\</c>。</item>
/// </list>
/// 整个文件夹因此是自洽的可分发单元——复制到任何机器上都能直接用，不会指向原作者路径。
/// </summary>
public static class AppPaths
{
    /// <summary>
    /// 安装根 = exe 所在目录。
    /// 不再向上搜索 csproj/docs：exe 已经直接落在根下，向上找反而会在某些布局下跳到父目录。
    /// </summary>
    public static string Root => AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    public static string LogsRoot
    {
        get
        {
            var p = Path.Combine(Root, "logs");
            try { Directory.CreateDirectory(p); } catch { /* 只读安装目录：仍返回路径供显示 */ }
            return p;
        }
    }

    /// <summary>第三方工具的固定投放点：<c>&lt;安装根&gt;\tools\</c>。</summary>
    public static string ToolsRoot => Path.Combine(Root, "tools");

    /// <summary>WER 崩溃转储目录。它不是会话目录，清理时必须跳过。</summary>
    public const string DumpsDirName = "dumps";

    /// <summary>
    /// 各类会话目录的保留数量。分批设限，不用一个全局数字——
    /// 跑一次 CI 矩阵就产生 63 个 selftest，若混在一起算，用户的 GUI 测试报告
    /// 会被自检噪声挤掉，而那些恰恰是他唯一想回看的。
    /// </summary>
    private static readonly (string Tag, int Keep)[] Retention =
    {
        ("gui", 50),           // 用户自己的测试，最重要
        ("ytool", 20),         // y-cruncher 单次运行
        ("toolselftest", 10),
        ("wheaselftest", 10),
        ("selftest", 20),      // 矩阵一次 63 个，只留最近 20 个够核对
    };

    /// <summary>
    /// 按时间久远程度删除超额的会话目录。返回删除的目录数。
    ///
    /// 调用时机在**新建会话目录之后**：先让本次的目录存在，再淘汰旧的，
    /// 避免「刚建的目录把自己算进待删列表」。
    ///
    /// 只删本程序按 <c>&lt;时间戳&gt;-&lt;tag&gt;</c> 命名的目录。名称不匹配的一律不动，
    /// 这样用户自己放进去的东西、以及 <c>dumps</c> 里的崩溃转储都不会被误删。
    ///
    /// 删除失败不抛异常：目录可能正被资源管理器打开，或里面还有别的进程写着的文件。
    /// 淘汰是尽力而为的维护工作，不该让压测启动失败。
    /// </summary>
    public static int PruneOldSessions()
    {
        string root = LogsRoot;
        if (!Directory.Exists(root)) return 0;

        // 先按 tag 归类。dumps 与其他不匹配的目录天然被排除在外。
        var byTag = new Dictionary<string, List<DirectoryInfo>>(StringComparer.OrdinalIgnoreCase);
        DirectoryInfo[] dirs;
        try { dirs = new DirectoryInfo(root).GetDirectories(); }
        catch { return 0; }

        foreach (var d in dirs)
        {
            string? tag = TagOf(d.Name);
            if (tag == null) continue;
            if (!byTag.TryGetValue(tag, out var list)) byTag[tag] = list = new List<DirectoryInfo>();
            list.Add(d);
        }

        int removed = 0;
        foreach (var (tag, keep) in Retention)
        {
            if (!byTag.TryGetValue(tag, out var list) || list.Count <= keep) continue;
            // 按目录名排序而不是 CreationTime：名字里的时间戳是创建时刻，不会被
            // 「复制整个 logs 目录」这类操作改掉，而 CreationTime 会。
            list.Sort((a, b) => string.CompareOrdinal(b.Name, a.Name));
            foreach (var victim in list.Skip(keep))
            {
                try
                {
                    Directory.Delete(victim.FullName, recursive: true);
                    removed++;
                }
                catch { /* 被占用或权限不足：跳过，下次再试 */ }
            }
        }
        return removed;
    }

    /// <summary>
    /// 从目录名里取 tag。<c>20261201-094359-gui</c> → <c>gui</c>。
    /// 格式不符（含 dumps、用户自建目录）返回 null，表示「不归本程序管理」。
    ///
    /// 除了形状还要校验时间各部分的范围：<c>20261201-999999-gui</c> 形状完全合法、
    /// 也会被排到最新位置，从而挤掉一个真实的保留位。名字里的时间戳是给排序用的，
    /// 它不合法就意味着这个目录不是本程序按计划建的。
    /// </summary>
    private static string? TagOf(string name)
    {
        // 时间戳固定 8 位日期 + '-' + 6 位时间 + '-'，之后才是 tag。
        const int prefixLen = 8 + 1 + 6 + 1;   // 16
        if (name.Length <= prefixLen) return null;
        if (name[8] != '-' || name[15] != '-') return null;

        for (int i = 0; i < 15; i++)
        {
            if (i == 8) continue;
            if (!char.IsAsciiDigit(name[i])) return null;
        }

        // 范围校验：段内值超界即视为非本程序建。
        int y = Num(name, 0, 4), mo = Num(name, 4, 2), d = Num(name, 6, 2);
        int h = Num(name, 9, 2), mi = Num(name, 11, 2), s = Num(name, 13, 2);
        if (y < 2000 || y > 2100) return null;
        if (mo < 1 || mo > 12) return null;
        if (d < 1 || d > 31) return null;
        if (h > 23 || mi > 59 || s > 59) return null;

        return name.Substring(prefixLen);
    }

    /// <summary>读定长十进制片段。调用前已确认这段全是数字。</summary>
    private static int Num(string s, int start, int len)
    {
        int v = 0;
        for (int i = start; i < start + len; i++) v = v * 10 + (s[i] - '0');
        return v;
    }

    /// <summary>某个工具的存放目录（<c>tools\&lt;id&gt;\</c>）。创建失败不抛异常——只读目录下也要能启动。</summary>
    public static string ToolDir(string toolId)
    {
        var p = Path.Combine(ToolsRoot, toolId);
        try { Directory.CreateDirectory(p); } catch { /* 只读目录：仍然返回路径，让界面能显示 */ }
        return p;
    }
}
