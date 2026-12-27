using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace MemStress;

/// <summary>
/// 语言包的自检：检查重复 key（2026-12-03）。
///
/// **守什么**：同一个 <c>x:Key</c> 在一个 ResourceDictionary 里出现两次。
///
/// **为什么要有**：2026-12-03 实测踩过——用脚本批量替换文案时，新字符串插在旧字符串
/// 前面，而旧的那条因内容不同没被匹配上，结果 <c>Profile.Thorough</c> 出现两次。
/// 后果不是报错，而是**加载期挂起**：程序启动即卡死，连 <c>--help</c> 都不输出、
/// CPU 0.1 秒、内存 48 MB，CI 与自检全部挂起，没有任何报错指向真正原因。
///
/// 那种故障排查成本很高（要二分到语言文件、逐键统计才能找到），
/// 而发现它只要几十行代码。所以把它变成一条会失败的断言。
///
/// **为什么读源文件而不是加载资源**：带重复 key 的语言包**加载时会挂起**，
/// 不是抛异常——实测注入重复键后自检进程被外部杀掉（exit=-1），没有任何输出。
/// 也就是说「加载它、看它报不报错」这条检测路径根本走不通，
/// 必须在加载**之前**用文本分析拦下来。
///
/// 源文件位置：开发与 CI 下是 <c>src/MemStress/Strings.{lang}.xaml</c>。
/// 发布后的发行目录里没有它们——那种情况下本项自检明确报「无法检查」并**跳过**，
/// 不假装通过（红线二：测不到就说测不到）。
/// </summary>
public static partial class SelfTest
{
    /// <summary>
    /// 语言包是否有问题。**只用 XML 文本解析，不加载资源系统**——
    /// 因为带重复 key 的语言包一加载就挂起（实测：程序启动即卡死，无任何输出），
    /// 用加载来检测它等于用故障本身去触发故障。
    ///
    /// 返回 true 表示有问题（重复 key，或中英键集合不一致）。
    /// </summary>
    internal static bool LangPackHasProblems()
    {
        var zh = ReadSourceKeys("zh");
        var en = ReadSourceKeys("en");

        if (zh != null && FindDuplicates(zh).Count > 0) return true;
        if (en != null && FindDuplicates(en).Count > 0) return true;

        // 键集合不一致不致命（少一个键只是那个元素显示 !key!）：
        // 不在启动守门拦死所有 CLI 与 GUI（--help 也打不开），由 --langpacktest 在 CI/仓库自检中判 FAIL。
        return false;
    }

    /// <summary>打印问题明细。给启动期的守门用（此时不能加载语言包，只能打纯文本）。</summary>
    internal static void PrintLangPackProblems()
    {
        Console.Error.WriteLine("[lang-pack] 致命：语言包有问题。");
        Console.Error.WriteLine("[lang-pack] 重复的 x:Key 会让语言包加载时挂起，程序无法启动。");

        foreach (var lang in new[] { "zh", "en" })
        {
            var keys = ReadSourceKeys(lang);
            if (keys == null) continue;
            foreach (var kv in FindDuplicates(keys))
                Console.Error.WriteLine($"[lang-pack]   {lang}: {kv.Key} 出现 {kv.Value} 次");
        }

        var mismatch = KeySetMismatch(ReadSourceKeys("zh"), ReadSourceKeys("en"));
        if (mismatch != null)
        {
            Console.Error.WriteLine("[lang-pack]   中英文键集合不一致：");
            foreach (var k in mismatch.Value.onlyZh.Take(10))
                Console.Error.WriteLine($"[lang-pack]     仅中文: {k}");
            foreach (var k in mismatch.Value.onlyEn.Take(10))
                Console.Error.WriteLine($"[lang-pack]     仅英文: {k}");
        }
    }

    /// <summary>中英键集合的差异。返回 null 表示一致（或无法比较）。</summary>
    private static (List<string> onlyZh, List<string> onlyEn)? KeySetMismatch(
        List<string>? zh, List<string>? en)
    {
        if (zh == null || en == null) return null;
        var zhSet = new HashSet<string>(zh, StringComparer.Ordinal);
        var enSet = new HashSet<string>(en, StringComparer.Ordinal);
        var onlyZh = zhSet.Except(enSet).OrderBy(x => x).ToList();
        var onlyEn = enSet.Except(zhSet).OrderBy(x => x).ToList();
        if (onlyZh.Count == 0 && onlyEn.Count == 0) return null;
        return (onlyZh, onlyEn);
    }

    internal static int RunLangPackTest(string? sourceDirOverride = null)
    {
        int fail = 0;
        int foundCount = 0;

        foreach (var lang in new[] { "zh", "en" })
        {
            Console.WriteLine($"[lang-pack] 检查 {lang} 语言包");
            var keys = ReadSourceKeys(lang, sourceDirOverride);
            if (keys == null)
            {
                Console.WriteLine($"[lang-pack]   FAIL 找不到或无法解析源文件 Strings.{lang}.xaml");
                fail++;
                continue;
            }
            foundCount++;

            var dups = FindDuplicates(keys);
            if (dups.Count == 0)
            {
                Console.WriteLine($"[lang-pack]   OK   {keys.Count} 个键，无重复");
            }
            else
            {
                Console.WriteLine($"[lang-pack]   FAIL {dups.Count} 个键重复：");
                foreach (var kv in dups)
                    Console.WriteLine($"[lang-pack]     {kv.Key} 出现 {kv.Value} 次");
                Console.WriteLine("[lang-pack]        重复 key 会让语言包加载时挂起，程序无法启动");
                fail++;
            }
        }

        // 中英键集合必须一致——少一个键就意味着某个界面元素会显示 !key!。
        // 必须两个文件都真实读到才比较：原先只读到 zh 找不到 en 时 KeySetMismatch(zh, null)
        // 返回 null，竟然打印「OK 两边键集合完全一致」并 PASS。
        if (foundCount == 2)
        {
            Console.WriteLine("[lang-pack] 检查中英文键集合是否一致");
            var mismatch = KeySetMismatch(ReadSourceKeys("zh", sourceDirOverride), ReadSourceKeys("en", sourceDirOverride));
            if (mismatch == null)
            {
                Console.WriteLine("[lang-pack]   OK   两边键集合完全一致");
            }
            else
            {
                Console.WriteLine($"[lang-pack]   FAIL 中文独有 {mismatch.Value.onlyZh.Count} 个，英文独有 {mismatch.Value.onlyEn.Count} 个");
                foreach (var k in mismatch.Value.onlyZh.Take(10)) Console.WriteLine($"[lang-pack]     仅中文: {k}");
                foreach (var k in mismatch.Value.onlyEn.Take(10)) Console.WriteLine($"[lang-pack]     仅英文: {k}");
                fail++;
            }
        }

        if (foundCount < 2)
        {
            Console.WriteLine($"[lang-pack] FAIL 未凑齐两个语言包源文件（仅找到 {foundCount}/2），本次未完整检查（不代表通过）");
            return 2;
        }

        Console.WriteLine(fail == 0 ? "[lang-pack] PASS" : $"[lang-pack] FAIL（{fail} 项）");
        return fail == 0 ? 0 : 2;
    }

    /// <summary>
    /// 读出语言包源文件里的全部 key（含重复项——重复的会各返回一次，
    /// 这样统计出现次数才有意义）。
    ///
    /// 用 XML 解析而不是正则：正则要正确处理属性里的引号与实体，
    /// 而这些文件里的值含 &#10; &#32; 这类实体，自己写正则容易漏转义
    /// （此前就用正则踩过，把「 (manual value)」的前导空格丢了）。
    /// 返回 null 表示源文件不在（发布目录）。
    /// </summary>
    private static List<string>? ReadSourceKeys(string lang, string? sourceDirOverride = null)
    {
        foreach (var path in SourceCandidates(lang, sourceDirOverride))
        {
            try
            {
                if (!File.Exists(path)) continue;
                var doc = XDocument.Load(path);
                var keys = new List<string>();
                foreach (var el in doc.Descendants())
                {
                    // 属性带 x: 前缀，在 XName 里是 "{http://.../xaml}Key"，
                    // 直接 Attribute("Key") 取不到——必须按 LocalName 匹配。
                    var attr = el.Attributes().FirstOrDefault(a => a.Name.LocalName == "Key");
                    if (attr != null) keys.Add(attr.Value);
                }
                return keys;
            }
            catch { /* 换下一个候选路径 */ }
        }
        return null;
    }

    /// <summary>语言包源文件的可能位置。</summary>
    private static IEnumerable<string> SourceCandidates(string lang, string? sourceDirOverride = null)
    {
        if (sourceDirOverride != null)
        {
            yield return Path.Combine(sourceDirOverride, $"Strings.{lang}.xaml");
            yield break;
        }
        // 开发与 CI：仓库根下运行，源码在 src/MemStress/。
        yield return Path.Combine(AppContext.BaseDirectory, "src", "MemStress", $"Strings.{lang}.xaml");
        // 从 bin 目录跑（IDE 里直接运行自检的情形）。
        yield return Path.Combine(AppContext.BaseDirectory, $"Strings.{lang}.xaml");
    }

    /// <summary>找出重复出现的 key。</summary>
    private static List<KeyValuePair<string, int>> FindDuplicates(List<string> keys)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var k in keys)
            counts[k] = counts.TryGetValue(k, out int c) ? c + 1 : 1;
        return counts.Where(kv => kv.Value > 1)
            .Select(kv => new KeyValuePair<string, int>(kv.Key, kv.Value))
            .ToList();
    }
}
