using System;

namespace MemStress;

/// <summary>
/// 命令行帮助文本（唯一事实源）。内容与 App.xaml.cs 的开关路由、SelfTest.Tools.cs 的参数解析逐项对齐；
/// 单测直接断言 <see cref="UsageText"/>，不再靠 grep 输出猜帮助里漏没漏参数。
/// </summary>
public static partial class SelfTest
{
    public const string UsageText = """
        MemStress 命令行与自检说明（无参数启动图形界面；退出码统一为 0=成功、2=失败/参数错误/自检未通过）

        帮助（仅作为唯一命令行参数传入时生效）：
          --help | -h | /? | --h   打印本帮助并以 0 退出（若与其它参数同传则不当作帮助旗标）

        独立自检开关（不跑常规时长压测，直接执行对应自检并返回 0/2；--toolscan 除外，恒返回 0）：
          --toolselftest        外部工具进程编排自检（拉起 cmd.exe、捕获输出、归档与落盘链路）
          --wheaselftest        WHEA 事件解析与判定链路自检（用合成事件验证，不依赖真机有无 WHEA）
          --toolscan            打印各外部工具是否找到及搜索目录（结果报告，恒返回 0）
          --yctailtest          y-cruncher 日志解析与失败判定自检
          --p0test              CSV 转义、日志写失败降级与 SessionOutcome 工厂判定自检
          --segmenttest         逐段故障注入覆盖自检（验证每段校验区间都能抓到注入）
          --faultmatrix         精确故障注入矩阵：全段×全故障样本掩码与位置核对 + 清洁基线零误报 + 间歇精确序列（可配 --result-json）
          --chunksizingtest     块大小推荐算法自检
          --arena-guard         内存块大小契约自检（非 1 MiB 或非 32 倍数拒绝、最小合法值放行）
          --langpacktest        中英文语言包键集合一致性自检

        压测自检入口（以下三种旗标任一单独出现即进入命令行自检，不打开 GUI）：
          --selftest            运行一次按时长结束的压测自检（默认跑 Quick 档 3 个常规模式）
          --inject-error        开启确定性故障注入；单独传它也会进入自检路径（同 --selftest 叠加注入）
          --selftest 参数：
          --seconds N           压测时长秒数，默认 8（按时长跑）
          --percent P           内存占用比例（可用物理内存的比例），默认 0.2；合法区间 (0, 1]，越界报错退出 2
          --fixed-mib MiB       固定分配内存 MiB（>0 时优先于 --percent，让自动化测试在不同内存机器上布局完全一致）
          --chunk N             分配块大小 MiB，自检默认 64（GUI 默认 256）；块契约要求 ≥1 且为 32 的倍数
          --threads N           压测线程数，默认 0（0 表示按物理核数）；负数报错退出 2
          --profile NAME        档位：Quick | Thorough | Custom（不区分大小写，默认 Quick）。
                                不在列表内的其它档位名一律报错退出 2（只支持上述三档）
          --pattern NAME        只跑一个指定模式（覆盖档位选择；报告参数行会同时列出实际模式）
          --patterns A,B,...    自定义模式列表（逗号分隔，模式名取自 AllPatterns，不区分大小写；
                                用于 --profile Custom；Custom 档未给任何模式时直接报错退出 2）
          --retention-seconds N Retention 静置秒数，默认 10，允许 1~60（自检会自动夹到允许区间并延长预算保证首轮完成）
          --inject-fault NAME   指定注入故障类型（仅 --inject-error 下生效，默认 ByteFlip，不区分大小写）：
                                ByteFlip / StuckAt / BitFlip / BusLane / AddressAlias /
                                Coupling / RowStripe / Burst / Intermittent
          --inject-segment N    指定故障注入落在第几段校验，默认 1（>0）；越界打印警告并夹取，警告同时写入 run.log
          --stop-on-errors N    累计错误数达到 N 时自动停止；0=不自动停止（默认）；负数按 0 处理
          --stop-on-first-error 检出第一条错误后立即提前结束自检（矩阵默认模式使用）
          --skip-sysinfo        跳过机器信息 WMI/PowerShell 采集（CI/矩阵加速用）
          --report PATH         报告输出路径（默认本次会话目录下的 report.md）
          --result-json PATH    自检结束时把机器可读结果（exitCode/errors/intermittentApplied/Skipped 等）原子写入该 JSON 文件；不传则不写

        退出码约定：
          0  自检通过、帮助已打印，或 --toolscan 正常完成扫描
          2  参数错误（未知模式/故障/档位、--percent 越界、--threads<0 等）、自检判 FAIL、日志/报告写失败或启动异常
        """;

    public static void PrintUsage() => Console.WriteLine(UsageText);
}