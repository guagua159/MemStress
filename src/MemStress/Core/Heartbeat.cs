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

            // **原子替换，不能直接 File.WriteAllText 覆盖目标**：
            // WriteAllText 是 FileMode.Create——先截断再写。蓝屏正好落在截断与写入之间时，
            // heartbeat.txt 变成 0 字节，FindUnfinished 的 TryParse 失败走 beat = default，
            // 报告里「上次异常结束」内容全空——恰好是最需要取证的那一次失效。
            // 写成临时文件再 Move 覆盖：目标要么是旧的完整内容，要么是新的完整内容，
            // 不存在「存在但为空」的中间态。
            string path = PathIn(sessionDir);
            string tmp = path + ".tmp";
            // WriteThrough：把数据直接交给存储栈，Flush 返回即已落盘。心跳的全部价值
            // 就是「蓝屏前最后一条」，走缓存的话恰好在最需要它的那一刻丢在内存里。
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None,
                       4096, FileOptions.WriteThrough))
            using (var w = new StreamWriter(fs, new System.Text.UTF8Encoding(false)))
                w.Write(line);
            File.Move(tmp, path, overwrite: true);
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
            // Write() 走「临时文件 + Move」，正常结束时临时文件不该留着；
            // 蓝屏/强杀可能刚好停在两者之间，留一个 .tmp 下次启动会被误读成什么？
            // 不会——FindUnfinished 只认 heartbeat.txt（见 FileName 常量），.tmp 不会被扫到。
            // 这里顺手清掉只是不让它堆积。
            string tmp = p + ".tmp";
            if (File.Exists(tmp)) File.Delete(tmp);
        }
        catch { /* 删不掉：下次启动会显示一条「上次异常结束」，属于可接受的误报 */ }
    }

    /// <summary>
    /// 找最近的、非正常结束的会话。返回 null 表示上次运行正常结束（或从未跑过）。
    ///
    /// **只扫描带 heartbeat.txt 的目录**，不按「最近 N 个目录」再筛。
    /// 早期实现是「取名字倒序的前 20 个目录，再在里面找心跳」，实测踩过：
    /// 跑一轮自检会产生十几个 `-selftest` 目录，它们按名字排在更早的 `-gui` 目录前面，
    /// 于是一个真实存在的 GUI 崩溃心跳被挤出了扫描窗口，界面上什么提示都没有。
    /// 心跳文件本身很稀疏（只有异常结束的会话才有），枚举它比枚举目录便宜且不会漏。
    /// </summary>
    public static (string SessionDir, Beat Last)? FindUnfinished(string logsRoot)
    {
        try
        {
            if (!Directory.Exists(logsRoot)) return null;

            string? bestDir = null;
            Beat best = default;
            DateTime bestTime = DateTime.MinValue;

            // 只枚举一层子目录（logs\<会话>\heartbeat.txt），不递归：
            // dumps\ 里的转储目录不含心跳，无需进入。
            foreach (var d in new DirectoryInfo(logsRoot).GetDirectories())
            {
                string p = PathIn(d.FullName);
                if (!File.Exists(p)) continue;

                Beat beat;
                if (!TryParse(File.ReadAllText(p), out beat))
                {
                    // 文件存在但读不懂：仍算一次异常结束，内容留空。
                    beat = default;
                }
                // 取心跳文件自身的写入时间最大的那个：目录名虽含时间戳，
                // 但文件时间是「最后被写过」的时刻，更贴近事实，也不受目录重命名影响。
                DateTime t;
                try { t = File.GetLastWriteTimeUtc(p); } catch { t = DateTime.MinValue; }
                if (bestDir == null || t > bestTime)
                {
                    bestDir = d.FullName;
                    best = beat;
                    bestTime = t;
                }
            }
            return bestDir == null ? null : (bestDir, best);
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
            // 心跳是自己用 "O"（roundtrip）写出去的，解析也必须用不变文化：
            // 传 null 会取当前区域，换台机器/换个系统区域就可能解析失败，
            // 而解析失败会把「上次异常结束」静默降级成一条内容全空的记录。
            if (!DateTime.TryParse(parts[0], System.Globalization.CultureInfo.InvariantCulture,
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
