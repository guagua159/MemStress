namespace MemStress.Core;

/// <summary>
/// 崩溃现场取证：心跳文件。
///
/// **解决什么**：典型现象是「跑着跑着蓝屏了，重启后什么都没有」。
/// errors.csv / run.log 都是「错误发生后才写」，而蓝屏时没有错误发生——
/// 那些文件里只有到蓝屏前一刻的正常记录，看不出最后在跑哪一块。
///
/// **设计取舍**：
/// - **覆写固定大小文件**，不是追加日志。追加会在蓝屏时丢掉最后几行缓冲，
///   而且文件会无界增长。覆写只保留「最后一次位置」这一个事实。
/// - **写频率 = 每块切换一次**，不按秒。块切换是自然进度点（一块 128 MiB 在
///   15 GiB/s 下约 8 秒），按秒写会在慢机器上产生无用写入、在快机器上一秒写多次。
/// - **正常结束时删除文件**。文件存在本身就代表「上次没正常结束」，
///   不需要额外的状态标记，也不会出现「标记忘了清」的残留。
/// - **绝不在 Report() 里调用**。那里在错误风暴下每秒被调用上千次，
///   加文件写入会直接毁掉吞吐（红线：热路径不加锁、不加日志）。
///
/// **不做的事**：不推断崩溃原因。心跳只记录位置，不说「因为内存不稳所以蓝屏」。
/// 蓝屏原因在 dumps\ 里由 WER 记录，不是本工具的职责。
/// 文案也必须用「异常结束」而不是「崩溃」——异常结束可能是断电、强杀、系统崩溃。
/// </summary>
public static class Heartbeat
{
    public const string FileName = "heartbeat.txt";

    /// <summary>心跳里的状态。Retention 静置期间会长时间停在 settling，
    /// 用户看到「最后位置：Retention / 第 37 块」才知道那 5 分钟不是卡死。</summary>
    public enum State { Running, Settling, Verifying, Done }

    /// <summary>一次心跳的内容。</summary>
    public readonly record struct Beat(
        DateTime Time,
        int Pass,
        string Pattern,
        int BlockIndex,
        long OffsetInBlock,
        State State);

    public static string PathIn(string sessionDir) => Path.Combine(sessionDir, FileName);

    /// <summary>
    /// 写一次心跳（覆写）。失败只吞掉——心跳是尽力而为的附加品，
    /// 磁盘满或被占用时不该影响压测主流程。
    /// </summary>
    public static void Write(string sessionDir, in Beat beat)
    {
        try
        {
            // 单行、字段用 | 分隔。不写成 JSON：这是给人眼看的最后遗言，
            // 而且越简单的格式在文件被截断时越可能还剩下可读内容。
            string line = $"{beat.Time:O}|{beat.Pass}|{beat.Pattern}|{beat.BlockIndex}|{beat.OffsetInBlock}|{StateText(beat.State)}";
            File.WriteAllText(PathIn(sessionDir), line);
        }
        catch { /* 心跳写不进去不影响压测 */ }
    }

    /// <summary>正常结束时清除。删不掉也无所谓——下次启动检测到它会误报一次，但不会误导。</summary>
    public static void Clear(string sessionDir)
    {
        try
        {
            string p = PathIn(sessionDir);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { /* 删不掉：下次启动会显示一条「上次异常结束」，属于可接受的误报 */ }
    }

    /// <summary>
    /// 找最近的、非正常结束的会话。返回 null 表示上次运行正常结束（或从未跑过）。
    ///
    /// 只看最近若干个会话目录：更早的残留多半是历史遗留（例如这个功能上线前就存在的），
    /// 全部报出来会变成噪音。
    /// </summary>
    public static (string SessionDir, Beat Last)? FindUnfinished(string logsRoot, int scan = 20)
    {
        try
        {
            if (!Directory.Exists(logsRoot)) return null;
            // 目录名带时间戳，倒序即最新优先。
            var dirs = new DirectoryInfo(logsRoot)
                .GetDirectories()
                .Where(d => !d.Name.Equals(AppPaths.DumpsDirName, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(d => d.Name, StringComparer.Ordinal)
                .Take(scan);

            foreach (var d in dirs)
            {
                string p = PathIn(d.FullName);
                if (!File.Exists(p)) continue;
                if (TryParse(File.ReadAllText(p), out var beat))
                    return (d.FullName, beat);
                // 文件存在但读不懂：仍报告这次会话异常结束，但内容留空。
                return (d.FullName, default);
            }
            return null;
        }
        catch { return null; }
    }

    private static string StateText(State s) => s switch
    {
        State.Running => "running",
        State.Settling => "settling",
        State.Verifying => "verifying",
        State.Done => "done",
        _ => "running"
    };

    private static bool TryParse(string text, out Beat beat)
    {
        beat = default;
        try
        {
            var parts = text.Trim().Split('|');
            if (parts.Length < 6) return false;
            if (!DateTime.TryParse(parts[0], null,
                    System.Globalization.DateTimeStyles.RoundtripKind, out var t)) return false;
            if (!int.TryParse(parts[1], out int pass)) return false;
            if (!int.TryParse(parts[3], out int block)) return false;
            if (!long.TryParse(parts[4], out long offset)) return false;
            var state = parts[5] switch
            {
                "settling" => State.Settling,
                "verifying" => State.Verifying,
                "done" => State.Done,
                _ => State.Running
            };
            beat = new Beat(t, pass, parts[2], block, offset, state);
            return true;
        }
        catch { return false; }
    }
}
