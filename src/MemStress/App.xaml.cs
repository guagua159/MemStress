using System.Windows;
using System.Windows.Threading;

namespace MemStress;

public partial class App : Application
{
    private bool _cliMode;

    /// <summary>
    /// 全局异常兜底（P0-2）。此前 UI 线程任一回调抛异常，进程直接消失——
    /// 测试白跑、无报告、错误日志停在半行，用户还以为测完了。
    ///
    /// 原则：兜底只做「记录 + 让用户知道」，不吞掉导致状态不一致的异常。
    /// 真正致命的（引擎已崩、日志系统已死）会连着第二次抛，那时再让它崩。
    /// </summary>
    protected override void OnStartup(StartupEventArgs e)
    {
        // WER 本地转储：崩溃时留 minidump 供事后分析。官方机制，注册表即生效，无需代码。
        // 写失败不致命（多数是权限），所以这里静默——转储是尽力而为的附加品。
        try { WindowsErrorReporting.EnableLocalDumps(); } catch { }

        DispatcherUnhandledException += (s, args) =>
        {
            // CLI 自检下绝不能把未处理异常标成已处理：OnStartup 中断后 Shutdown(code) 不会执行、
            // 窗口也没创建，进程会在无窗口状态下永远空转。让异常走默认处理使进程退出。
            args.Handled = TryRecordCrash("UI", args.Exception) && !_cliMode;
        };
        AppDomain.CurrentDomain.UnhandledException += (s, args) =>
        {
            if (args.IsTerminating)
                TryRecordCrash("Fatal", (Exception)args.ExceptionObject);
        };
        TaskScheduler.UnobservedTaskException += (s, args) =>
        {
            // 未观察的任务异常默认在 GC 时才炸进程。记下来并标记已观察：
            // 这类异常几乎都来自后台辅助任务，不该拖死整个进程。
            TryRecordCrash("Task", args.Exception);
            args.SetObserved();
        };

        base.OnStartup(e);

        // 语言包完整性检查必须在**任何**资源加载之前。
        //
        // 2026-12-03 实测：语言包里出现重复的 x:Key 时，XamlReader 不是抛异常，
        // 而是**加载期挂起**——程序启动即卡死，连 --help 都不输出、CPU 0.1 秒。
        // 而下面的 UiLanguage.Apply 正是第一次加载语言包的地方，
        // 任何自检分支都在它之后——也就是说带重复 key 的构建**连自检都跑不起来**，
        // 现象是「CI 全部挂起」而不是「某条断言失败」。
        //
        // 所以这道关卡必须排在最前面：它自己只用 XML 文本解析，不碰资源系统，
        // 因此不会被重复 key 拖死。详见 SelfTest.LangPack.cs。
        if (SelfTest.LangPackHasProblems())
        {
            SelfTest.PrintLangPackProblems();
            Shutdown(2);
            return;
        }

        // 语言包必须在任何窗口创建之前装好：XAML 里的 {DynamicResource ...} 在
        // InitializeComponent 时就要解析，晚一步就会先显示一遍空文本再刷新。
        // 命令行自检不走这条路（它在下面几个分支里直接 Shutdown），
        // 所以自检的控制台输出仍是固定中文——CI 的 grep 断言依赖它。
        Core.UiLanguage.Apply(Core.UiLanguage.ResolveStartupLanguage());

        // --help / -h / /? / --h 也必须在这里拦下：早先没有这个分支，参数被当成「开窗」忽略，
        // 于是脚本里跑 `MemStress.exe --help` 会打开一个 GUI 并挂住，等到超时才失败。
        // 只在帮助旗标是唯一的命令行参数时当帮助处理：避免 `--pattern --help`、
        // `--report --help` 把作为选项值传入的 "--help" 误判成「打印帮助并退出 0」。
        if (e.Args.Length == 1 && (e.Args[0] is "--help" or "-h" or "/?" or "--h"))
        {
            SelfTest.PrintUsage();
            Shutdown(0);
            return;
        }

        try
        {
            // _cliMode 表示「本次启动是命令行自检」，必须在**确认存在已识别的 CLI 旗标**后才置位。
            // 早先写在 try 块顶部无条件置 true：GUI 启动（e.Args 为空）时下面所有 Any() 都为 false、
            // 一个分支都不进，_cliMode 却已经是 true 了——于是 DispatcherUnhandledException 的
            // Handled = TryRecordCrash(...) && !_cliMode 恒为 false，GUI 下任何 UI 线程未处理异常
            // 直接崩进程、丢报告，P0-2 兜底被架空。
            _cliMode = e.Args.Any(a => a is "--p0test" or "--yctailtest" or "--segmenttest"
                or "--chunksizingtest" or "--arena-guard" or "--langpacktest"
                or "--selftest" or "--inject-error" or "--toolselftest" or "--wheaselftest" or "--toolscan"
                or "--faultmatrix");
            if (e.Args.Any(a => a is "--p0test"))
            {
                Shutdown(SelfTest.RunP0SelfTest());
                return;
            }

            if (e.Args.Any(a => a is "--yctailtest"))
            {
                Shutdown(SelfTest.RunYcTailTest());
                return;
            }

            if (e.Args.Any(a => a is "--segmenttest"))
            {
                Shutdown(SelfTest.RunSegmentTest());
                return;
            }

            if (e.Args.Any(a => a is "--faultmatrix"))
            {
                Shutdown(SelfTest.RunFaultMatrix(e.Args));
                return;
            }

            if (e.Args.Any(a => a is "--chunksizingtest"))
            {
                Shutdown(SelfTest.RunChunkSizingTest());
                return;
            }

            if (e.Args.Any(a => a is "--arena-guard"))
            {
                Shutdown(SelfTest.RunArenaGuardTest());
                return;
            }

            if (e.Args.Any(a => a is "--langpacktest"))
            {
                Shutdown(SelfTest.RunLangPackTest());
                return;
            }

            if (e.Args.Any(a => a is "--selftest" or "--inject-error" or "--toolselftest" or "--wheaselftest" or "--toolscan"))
            {
                int code = SelfTest.Run(e.Args);
                Shutdown(code);
                return;
            }
        }
        catch (Exception ex)
        {
            // 兜底防线：任何 CLI 分支漏出的未处理异常都转成退出码 2，绝不无窗口挂起。
            TryRecordCrash("CLI", ex);
            Console.Error.WriteLine($"[cli] 未处理异常：{ex}");
            Shutdown(2);
            return;
        }

        new MainWindow().Show();
    }

    /// <summary>
    /// 尽力把崩溃写进当前日志会话；返回 true 表示可以继续跑（UI 场景），
    /// false 表示连记录都失败，让默认处理接管（弹窗/退出）。
    /// </summary>
    private static bool TryRecordCrash(string kind, Exception ex)
    {
        try
        {
            string dir = AppPaths.LogsRoot;
            string file = Path.Combine(dir, $"crash-{DateTime.Now:yyyyMMdd-HHmmss}-{kind}.log");
            var sb = new System.Text.StringBuilder();
            sb.AppendLine($"time: {DateTime.Now:O}");
            sb.AppendLine($"kind: {kind}");
            sb.AppendLine($"clr:  {Environment.Version}");
            sb.AppendLine(ex.ToString());
            // 内层异常全展开——GlobalExceptionHandler 最没用的形态就是只记最外层包装
            var inner = ex.InnerException;
            while (inner != null) { sb.AppendLine($"--- inner ---"); sb.AppendLine(inner.ToString()); inner = inner.InnerException; }
            File.WriteAllText(file, sb.ToString());
            return kind == "UI";  // 只有 UI 线程的异常允许「记下后继续」
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 配置 Windows Error Reporting 的本地转储（官方机制见
/// learn.microsoft.com/windows/win32/wer/collecting-user-mode-dumps）。
/// 崩溃时在 logs\dumps\ 下留 minidump + 数据，供厂商/开发者事后分析。
/// </summary>
internal static class WindowsErrorReporting
{
    public static void EnableLocalDumps()
    {
        string dumpDir = Path.Combine(AppPaths.LogsRoot, "dumps");
        Directory.CreateDirectory(dumpDir);

        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
            @"Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\MemStress.exe");
        key.SetValue("DumpFolder", dumpDir, Microsoft.Win32.RegistryValueKind.String);
        key.SetValue("DumpCount", 5, Microsoft.Win32.RegistryValueKind.DWord);
        key.SetValue("DumpType", 2, Microsoft.Win32.RegistryValueKind.DWord); // 2 = full dump
    }
}
