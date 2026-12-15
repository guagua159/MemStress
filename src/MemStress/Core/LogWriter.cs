using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MemStress.Core;

/// <summary>
/// 结构化报错日志：CSV（人看/Excel）+ JSONL（机器解析）。
/// 每行写完立即 Flush —— 压测会把机器压到蓝屏，缓冲区里的错误日志等于没记。
/// 会话开头先写机器信息与参数，事后才知道这份日志是什么配置下跑出来的。
/// </summary>
public sealed class LogWriter : IDisposable
{
    private readonly string _dir;
    private readonly TextWriter _csv;
    private readonly TextWriter _jsonl;
    private readonly TextWriter _runLog;
    private readonly object _lock = new();
    private bool _disposed;

    /// <summary>发生过写失败（磁盘满、目录被删、句柄被占）。读它不需要加锁——单写者、bool。</summary>
    public bool WriteFailed { get; private set; }

    /// <summary>
    /// 真正写进 errors.csv 的条数。引擎的 ReportedErrors 是「交给写盘链路的次数」，
    /// 两者在写失败时不等——报告若只印前者，用户按它去数 CSV 行数会对不上。
    /// </summary>
    public long WrittenErrors => Interlocked.Read(ref _writtenErrors);
    private long _writtenErrors;

    /// <summary>最近一次写失败的原因。给界面/报告用，别再抛一次异常。</summary>
    public string? LastWriteError { get; private set; }

    public string SessionDir { get; }
    public string CsvPath { get; }
    public string JsonlPath { get; }
    public string MetaPath { get; }

    /// <summary>
    /// 会话级纯文本过程日志（原界面「运行日志」面板的内容）。
    /// 结构化错误走 CSV/JSONL，这里只记「什么时候做了什么」——启动、分配、停止、
    /// 交叉验证、参数回退。它是事后解释「这次为什么是这个结果」的唯一凭据，
    /// 所以必须落盘，不能只活在界面控件里。
    /// </summary>
    public string RunLogPath { get; }

    /// <summary>run.log 写入失败过。界面据此在报告里提示「需查看运行日志」。</summary>
    public bool RunLogFailed { get; private set; }

    /// <summary>run.log 首次写入失败的原因。</summary>
    public string? LastRunLogError { get; private set; }

    public LogWriter(string? rootDir = null, string? tag = null)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        string name = string.IsNullOrWhiteSpace(tag) ? stamp : $"{stamp}-{tag}";
        _dir = rootDir ?? AppPaths.LogsRoot;
        SessionDir = Path.Combine(_dir, name);
        CsvPath = Path.Combine(SessionDir, "errors.csv");
        JsonlPath = Path.Combine(SessionDir, "errors.jsonl");
        MetaPath = Path.Combine(SessionDir, "session.json");
        RunLogPath = Path.Combine(SessionDir, "run.log");

        // 先用局部变量按序打开，catch 里对已打开的那几个先 Dispose 再置 Null。
        // 早先直接往 readonly 字段里赋值，中途失败（run.log 被别的进程以写方式打开、
        // errors.csv 被 Excel 独占）时，已经打开的 csv/jsonl 既没关闭也没 Dispose，
        // 句柄泄漏到进程结束；而且它们从此不再被写入，WriteFailed 却仍被置位——
        // 报告会写「结构化日志写入失败」，而 CSV/JSONL 其实是好的（只是没人写了）。
        TextWriter? csv = null, jsonl = null, runLog = null;
        try
        {
            Directory.CreateDirectory(SessionDir);
            csv = new StreamWriter(new FileStream(CsvPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(true)) { AutoFlush = true };
            jsonl = new StreamWriter(new FileStream(JsonlPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            // run.log 用 FileShare.Read：用户可以在测试进行中用记事本/VS Code 打开跟读，
            // 不共享会因句柄被占导致打不开。AutoFlush 与另两个文件一致——
            // 压测会把机器压到蓝屏，缓冲区里的过程记录等于没记。
            runLog = new StreamWriter(new FileStream(RunLogPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            // BOM 让 Excel 正确识别 UTF-8 中文
            csv.Write("timestamp,thread,pass,pattern,block,offset,address,expected,actual,width_bytes\n");
            csv.Flush();
            _csv = csv;
            _jsonl = jsonl;
            _runLog = runLog;
        }
        catch (Exception ex)
        {
            // 目录被删/盘写满/被占用：不能让「点开始」直接崩（P0-3）。
            // 降级为「无日志继续跑」，WriteFailed 让界面去显示提示。
            // 先把已经打开的句柄还掉，再全部置 Null：不能让半初始化的 FileStream 悬着。
            foreach (var w in new[] { csv, jsonl, runLog })
            {
                try { w?.Dispose(); } catch { /* 句柄已失效 */ }
            }
            _csv = StreamWriter.Null;
            _jsonl = StreamWriter.Null;
            _runLog = StreamWriter.Null;
            WriteFailed = true;
            LastWriteError = ex.Message;
            // 整个会话目录都建不出来时 run.log 当然也没写成功。不置这个标志的话，
            // 报告会写「需查看运行日志：<路径>」，而那个文件根本不存在——
            // 等于让用户去找一个不存在的东西。
            RunLogFailed = true;
            LastRunLogError = ex.Message;
        }

        // 淘汰超额的历史会话。挂在这里而不是各个入口：GUI 与四类自检都经由此构造函数，
        // 逐个入口调用迟早漏掉一个（自检是新增最多的一类，正是它们堆出了 2670 个目录）。
        // 放在文件句柄打开之后：此时本次会话目录已存在且不被算进待删列表。
        // 清理失败不影响本次会话，它只返回删除数量。
        PrunedCount = AppPaths.PruneOldSessions();
        if (PrunedCount > 0)
        {
            try
            {
                _runLog.WriteLine($"{DateTime.Now:HH:mm:ss} [清理] 已删除 {PrunedCount} 个超期会话目录");
                _runLog.Flush();
            }
            catch { /* 清理记录失败无碍主流程 */ }
        }
    }

    /// <summary>本次构造时删除的超期会话目录数。0 表示未触发清理或全部失败。</summary>
    public int PrunedCount { get; private set; }

    /// <summary>
    /// 追加一行过程日志。格式与界面原先显示的一致（调用方传 "HH:mm:ss 内容" 或裸内容，
    /// 这里不补时间戳——补了会让已经带时间的内容出现两个时间）。
    /// </summary>
    public void WriteRunLog(string line)
    {
        if (_disposed) return;
        lock (_lock)
        {
            try
            {
                _runLog.WriteLine(line);
                _runLog.Flush();
            }
            catch (Exception ex)
            {
                RunLogFailed = true;
                LastRunLogError ??= ex.Message;
            }
        }
    }

    /// <param name="writeJsonl">是否同时向 errors.jsonl 追加 header 行。
    /// 会话头两阶段写时，快版只写 session.json，等完整信息就绪再写一次 JSONL——
    /// 否则同一个会话会在 JSONL 里留下两条 header，破坏按行解析的下游。</param>
    public void WriteSessionHeader(JsonObject meta, bool writeJsonl = true)
    {
        lock (_lock)
        {
            // 会话头两阶段写：session.json 是直接覆写文件，日志已 Dispose 也能补写完整机器信息；
            // errors.jsonl 的 header 行依赖仍打开的句子句柄，日志已释放时跳过，不制造假失败。
            try
            {
                var text = meta.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
                File.WriteAllText(MetaPath, text, new UTF8Encoding(false));
            }
            catch (Exception ex) { MarkFailed(ex); }
            if (!writeJsonl || _disposed) return;
            try
            {
                _jsonl.WriteLine(meta.ToJsonString());
                _jsonl.Flush();
            }
            catch (Exception ex) { MarkFailed(ex); }
        }
    }

    public void WriteError(MemoryError e)
    {
        if (_disposed) return;
        lock (_lock)
        {
            try
            {
                _csv.WriteLine(e.ToCsvLine());
                _csv.Flush();
            }
            catch (Exception ex)
            {
                MarkFailed(ex);
                return;
            }
            // CSV 写成功才算「写盘成功」：它是报告里「完整记录见 errors.csv」的指向。
            Interlocked.Increment(ref _writtenErrors);
            var obj = new JsonObject
            {
                ["ts"] = e.Timestamp.ToString("O"),
                ["thread"] = e.ThreadId,
                ["pass"] = e.Pass,
                ["pattern"] = e.Pattern,
                ["block"] = e.BlockIndex,
                ["offset"] = e.OffsetInBlock,
                ["address"] = $"0x{e.AbsoluteAddress:X16}",
                ["expected"] = $"0x{e.Expected:X16}",
                ["actual"] = $"0x{e.Actual:X16}",
                ["widthBytes"] = e.WidthBytes
            };
            try
            {
                _jsonl.WriteLine(obj.ToJsonString());
                _jsonl.Flush();
            }
            catch (Exception ex)
            {
                MarkFailed(ex);
            }
        }
    }

    /// <summary>记一次失败。同一原因只记第一条（界面提示不闪烁）。</summary>
    private void MarkFailed(Exception ex)
    {
        WriteFailed = true;
        LastWriteError ??= ex.Message;
    }

    public void WriteNote(string kind, string message, JsonObject? extra = null)
    {
        if (_disposed) return;
        lock (_lock)
        {
            var obj = new JsonObject
            {
                ["ts"] = DateTime.Now.ToString("O"),
                ["kind"] = kind,
                ["message"] = message
            };
            if (extra != null) obj["data"] = extra;
            try
            {
                _jsonl.WriteLine(obj.ToJsonString());
                _jsonl.Flush();
            }
            catch (Exception ex)
            {
                MarkFailed(ex);
            }
        }
    }

    /// <summary>立刻把缓冲刷到磁盘（自检要在仍持有句柄时核对行数）。</summary>
    public void Flush()
    {
        lock (_lock) { _csv.Flush(); _jsonl.Flush(); _runLog.Flush(); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            _csv.Flush(); _csv.Dispose();
            _jsonl.Flush(); _jsonl.Dispose();
            try { _runLog.Flush(); _runLog.Dispose(); } catch { /* 已无内容可写 */ }
        }
    }
}
