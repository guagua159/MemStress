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
    private bool _csvOk;
    private bool _jsonlOk;
    private bool _runLogOk;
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

        // 三个流各自独立打开、独立降级：任何一个打不开都不拖死另外两个真正落盘，
        // 各自只更新自己的失败标志与原因（修掉 errors.csv 失败却连带报 RunLogError 的串台）。
        try
        {
            Directory.CreateDirectory(SessionDir);
        }
        catch (Exception ex)
        {
            _csv = StreamWriter.Null; _jsonl = StreamWriter.Null; _runLog = StreamWriter.Null;
            _csvOk = false; _jsonlOk = false; _runLogOk = false;
            WriteFailed = true; LastWriteError = ex.Message;
            RunLogFailed = true; LastRunLogError = ex.Message;
            PrunedCount = AppPaths.PruneOldSessions();
            return;
        }

        try
        {
            var w = new StreamWriter(new FileStream(CsvPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(true)) { AutoFlush = true };
            try
            {
                w.Write("timestamp,thread,pass,pattern,block,offset,address,expected,actual,width_bytes\n");
                w.Flush();
            }
            catch { try { w.Dispose(); } catch { } throw; }
            _csv = w;
            _csvOk = true;
        }
        catch (Exception ex)
        {
            _csv = StreamWriter.Null;
            _csvOk = false;
            WriteFailed = true;
            LastWriteError ??= ex.Message;
        }

        try
        {
            _jsonl = new StreamWriter(new FileStream(JsonlPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            _jsonlOk = true;
        }
        catch (Exception ex)
        {
            _jsonl = StreamWriter.Null;
            _jsonlOk = false;
            WriteFailed = true;
            LastWriteError ??= ex.Message;
        }

        try
        {
            // run.log 用 FileShare.Read 方便边压测边查看；单独降级，不污染 CSV/JSONL 的写入器与归因。
            _runLog = new StreamWriter(new FileStream(RunLogPath, FileMode.Create, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };
            _runLogOk = true;
        }
        catch (Exception ex)
        {
            _runLog = StreamWriter.Null;
            _runLogOk = false;
            RunLogFailed = true;
            LastRunLogError ??= ex.Message;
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
            if (!_runLogOk) return;
            try
            {
                _runLog.WriteLine(line);
                _runLog.Flush();
            }
            catch (Exception ex) { MarkRunLogFailed(ex); }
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
            if (!writeJsonl || _disposed || !_jsonlOk) return;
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
            bool csvWritten = false;
            if (_csvOk)
            {
                try
                {
                    _csv.WriteLine(e.ToCsvLine());
                    _csv.Flush();
                    csvWritten = true;
                }
                catch (Exception ex) { MarkFailed(ex); }
            }
            // CSV 写成功才算 CSV 写盘成功；即便 CSV 失败，仍尽力把证据写进 JSONL（fail-closed 由 WriteFailed 保证）。
            if (csvWritten) Interlocked.Increment(ref _writtenErrors);
            if (_jsonlOk)
            {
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
                catch (Exception ex) { MarkFailed(ex); }
            }
        }
    }
    /// <summary>记一次结构化日志失败。同一原因只记第一条（界面提示不闪烁）。</summary>
    private void MarkFailed(Exception ex)
    {
        WriteFailed = true;
        LastWriteError ??= ex.Message;
    }

    private void MarkRunLogFailed(Exception ex)
    {
        RunLogFailed = true;
        LastRunLogError ??= ex.Message;
    }

    public void WriteNote(string kind, string message, JsonObject? extra = null)
    {
        if (_disposed) return;
        lock (_lock)
        {
            if (!_jsonlOk) return;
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
            catch (Exception ex) { MarkFailed(ex); }
        }
    }

    /// <summary>立刻把缓冲刷到磁盘（自检要在仍持有句柄时核对行数）。三个流各自独立，互不影响。</summary>
    public void Flush()
    {
        lock (_lock)
        {
            if (_csvOk) { try { _csv.Flush(); } catch (Exception ex) { MarkFailed(ex); } }
            if (_jsonlOk) { try { _jsonl.Flush(); } catch (Exception ex) { MarkFailed(ex); } }
            if (_runLogOk) { try { _runLog.Flush(); } catch (Exception ex) { MarkRunLogFailed(ex); } }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            try { if (_csvOk) _csv.Flush(); } catch { }
            try { _csv.Dispose(); } catch { }
            try { if (_jsonlOk) _jsonl.Flush(); } catch { }
            try { _jsonl.Dispose(); } catch { }
            try { if (_runLogOk) _runLog.Flush(); } catch { }
            try { _runLog.Dispose(); } catch { }
        }
    }
}

