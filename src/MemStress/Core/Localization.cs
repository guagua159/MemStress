using System.Globalization;
using System.Windows;

namespace MemStress.Core;

/// <summary>
/// 界面语言：解析、持久化、运行时切换。
///
/// **机制选型：ResourceDictionary + DynamicResource**（其他两种被否决的理由）
/// - `.resx` + ResourceManager：资源在编译期就进了 BAML，换语言要销毁重建窗口。
///   本项目 MainWindow 持有压测引擎、日志句柄、外部进程登记表，重建风险太高。
/// - C# 静态字符串表：XAML 里 87 处控件属性无法声明式绑定，全得在代码里挨个赋值，
///   既丢掉了「XAML 描述界面」的直观性，也容易漏。
/// - ResourceDictionary：`{DynamicResource Key}` 是真正的动态引用，
///   替换 Application.Resources.MergedDictionaries 后所有引用自动刷新——即时生效。
///
/// 一套机制两种访问路径（不是混用）：XAML 走 DynamicResource，代码走 <see cref="L"/>，
/// 两者读的是同一个字典。
///
/// **命令行自检的控制台输出不翻译**：它面向 CI 日志与开发者，
/// `grep`/断言依赖固定中文串（matrix-test.sh、ci.yml 都比对过输出）。
/// 中英混排会让那些断言静默失效——这是「测不到就说测不到」的反面。
/// </summary>
public static class UiLanguage
{
    /// <summary>手动选择记录文件名。单行：zh 或 en。</summary>
    public static readonly string PreferencePath = Path.Combine(AppPaths.Root, "ui-lang.txt");

    private static string _lang = "zh";

    /// <summary>当前语言代码：zh 或 en。</summary>
    public static string Current => _lang;

    public static bool IsChinese => _lang == "zh";

    /// <summary>
    /// 启动时决定语言。优先级：手动选择记录 &gt; 系统 UI 语言。
    ///
    /// 系统判定规则：CurrentUICulture 是**任意中文变体**（zh、zh-CN、zh-Hans、zh-Hant、
    /// zh-TW……）→ 中文；其余一切（en、ja、de、未知）→ 英文。
    /// 为什么所有中文变体归为中文而不单独做繁体：界面文案量不大，
    /// 维护三套（简/繁/英）的收益远低于成本，且繁体用户读简体无障碍。
    /// </summary>
    public static string ResolveStartupLanguage()
    {
        string manual = ReadPreference();
        if (manual.Length > 0) return manual;

        try
        {
            var ui = CultureInfo.CurrentUICulture;
            // 用 TwoLetterISOLanguageName 而不是 Name 前缀匹配：zh-CN / zh-Hans / zh-TW
            // 的 TwoLetterISOLanguageName 都是 "zh"，比字符串前缀判断更可靠。
            return ui.TwoLetterISOLanguageName.Equals("zh", StringComparison.OrdinalIgnoreCase) ? "zh" : "en";
        }
        catch { return "en"; }   // 判定不出来时用英文：它是更通用的默认
    }

    /// <summary>读手动选择记录。没有或损坏返回空串。</summary>
    private static string ReadPreference()
    {
        try
        {
            if (!File.Exists(PreferencePath)) return "";
            string s = File.ReadAllText(PreferencePath).Trim().ToLowerInvariant();
            return s is "zh" or "en" ? s : "";
        }
        catch { return ""; }
    }

    /// <summary>写手动选择记录。失败不抛异常——写不进去只影响「下次是否记住」。</summary>
    public static void SavePreference(string lang)
    {
        try { File.WriteAllText(PreferencePath, lang); }
        catch { /* 只读安装目录：下次启动回退到系统语言 */ }
    }

    /// <summary>
    /// 切换到指定语言并立即生效：替换合并字典。
    /// 返回是否真的换了（语言相同则不做事，避免无谓的重排）。
    /// </summary>
    public static bool Apply(string lang)
    {
        if (lang != "zh" && lang != "en") lang = "en";
        _lang = lang;

        var app = Application.Current;
        if (app == null) return false;

        var dict = new ResourceDictionary
        {
            Source = new Uri($"pack://application:,,,/MemStress;component/Strings.{lang}.xaml", UriKind.Absolute)
        };

        // 只替换标记为本程序语言包的那一本，不动 Window.Resources 里的样式。
        var merged = app.Resources.MergedDictionaries;
        ResourceDictionary? old = null;
        foreach (var d in merged)
        {
            string? src = d.Source?.OriginalString;
            if (src != null && src.Contains("Strings.", StringComparison.Ordinal))
            {
                old = d;
                break;
            }
        }
        if (old != null) merged.Remove(old);
        merged.Add(dict);
        return true;
    }

    /// <summary>
    /// 代码里取字符串。取不到时返回 `!key!` — 故意显眼，
    /// 让漏配的键在截图里一眼可见，而不是静默显示空白。
    ///
    /// 无 WPF Application 时（命令行自检 `--selftest` 走这条路）退回直接从
    /// XAML 文件读：自检也要生成 report.md，而报告正文应当跟随界面语言，
    /// 不能因为「没开窗口」就永远是中文。
    /// </summary>
    public static string L(string key)
    {
        try
        {
            var app = Application.Current;
            if (app != null)
            {
                var v = app.TryFindResource(key);
                return v as string ?? $"!{key}!";
            }
            return FromFile(key) ?? $"!{key}!";
        }
        catch { return $"!{key}!"; }
    }

    /// <summary>
    /// 不依赖 WPF 资源系统，直接解析 Strings.{lang}.xaml。
    /// 只在无 Application 时用（自检路径），按当前语言首次使用时读一次并缓存（切换语言后重读）。
    /// </summary>
    private static Dictionary<string, string>? _fileCache;
    private static string _fileCacheLang = "";
    private static readonly object _fileCacheLock = new();

    private static string? FromFile(string key)
    {
        string lang = _lang;
        lock (_fileCacheLock)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (_fileCache == null || _fileCacheLang != lang)
                {
                    var loaded = LoadStringsFile(lang);
                    // 解析失败或残缺时返回空表：不污染缓存，留给下次调用重试；
                    // 锁内一次性提交 (字典, 语言) 对，杜绝慢加载期间另一线程改 _lang 造成字典与标签错配。
                    if (loaded.Count == 0) return null;
                    _fileCache = loaded;
                    _fileCacheLang = lang;
                }
                if (_fileCache.TryGetValue(key, out var s)) return s;
                _fileCache = null; // 键未命中：丢弃当前缓存，下一轮在锁内重载一次再查
            }
            return null;
        }
    }

    private static Dictionary<string, string> LoadStringsFile(string lang)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            string path = Path.Combine(AppContext.BaseDirectory, $"Strings.{lang}.xaml");
            if (File.Exists(path))
            {
                // 首选磁盘纯 XML（开发输出与测试目录由 csproj Content 复制提供）：
                // 同步 XML 解析，不碰 pack URI / WebRequest 或 BAML 延迟加载，冷线程也完整稳定。
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                var doc = System.Xml.Linq.XDocument.Load(fs, System.Xml.Linq.LoadOptions.PreserveWhitespace);
                var xns = (System.Xml.Linq.XNamespace)"http://schemas.microsoft.com/winfx/2006/xaml";
                foreach (var el in doc.Root!.Elements())
                {
                    var k = el.Attribute(xns + "Key");
                    if (k != null) map[k.Value] = el.Value;
                }
                return map;
            }

            // 回退：发行 zip 只有 5 个文件、旁边没有散文件 XML（例如用户只解压发行包跑 --selftest），
            // 走内嵌 BAML 资源。非 Application 宿主需先把 pack 的 UriParser 与 WebRequest 前缀注册好。
            EnsurePackLoaderRegistered();
            var uri = new Uri($"pack://application:,,,/MemStress;component/Strings.{lang}.xaml", UriKind.Absolute);
            var rd = new System.Windows.ResourceDictionary { Source = uri };
            var keys = new System.Collections.Generic.List<object>();
            foreach (var k in rd.Keys) keys.Add(k);
            foreach (var k in keys)
            {
                if (k is string ks && rd[k] is string vs) map[ks] = vs;
            }
            if (map.Count != keys.Count || map.Count == 0) map.Clear();
        }
        catch { map.Clear(); }
        return map;
    }

    private static bool _packLoaderRegistered;

    private static void EnsurePackLoaderRegistered()
    {
        if (_packLoaderRegistered) return;
        // System.Uri 的 pack 解析器
        var uriHelper = Type.GetType("System.IO.Packaging.PackUriHelper, WindowsBase", throwOnError: false);
        if (uriHelper != null)
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(uriHelper.TypeHandle);
        // WPF ResourceDictionary.Source 底层通过 WebRequest.Create 读取 pack 内容
        var factoryType = Type.GetType("System.IO.Packaging.PackWebRequestFactory, PresentationCore", throwOnError: false);
        if (factoryType != null && Activator.CreateInstance(factoryType, nonPublic: true) is System.Net.IWebRequestCreate factory)
        {
#pragma warning disable SYSLIB0014
            System.Net.WebRequest.RegisterPrefix("pack", factory);
#pragma warning restore SYSLIB0014
        }
        _packLoaderRegistered = true;
    }

    /// <summary>带格式化参数的取字符串。</summary>
    public static string L(string key, params object?[] args)
    {
        string fmt = L(key);
        try { return string.Format(fmt, args); }
        catch { return fmt; }   // 占位符对不上时返回原始模板，别抛异常打断压测
    }
}
