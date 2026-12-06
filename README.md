# MemStress — Windows 内存压力测试工具

**中文** | [English](README.en.md)

Windows 上的内存压力测试工具：图形界面、结构化报错日志、MIT 许可。

[![release](https://img.shields.io/github/v/release/guagua159/MemStress)](https://github.com/guagua159/MemStress/releases/latest)

## 起因

做这个工具是因为两件具体的事：

- **TM5（TestMem5）与 MemTestPro 已经很久没有更新了。** 它们是超频圈用得最多的
  内存测试工具，但项目基本处于停更状态——遇到新平台、新内存、新问题，没法指望它们。
- **MemTest86 一类的工具用起来太繁琐。** 要准备 UEFI 启动盘、重启进测试环境、
  在那个界面里操作、结果再想办法导出成能贴到论坛的文本。

所以这个项目想做的事就是：**把内存压测这件事，用更现代的方式重新做一遍**，做一个TM5 或 MemTestPro 的**可选替代品**。

## 它做什么

持续读写一段内存、逐字节校验，把出错的位置与内容记录下来，
让你据此判断一套内存参数是否稳定。

时序余量不足往往不会立刻报错，而是在持续负载下才现形，
或者干脆以「跑测试没事、进游戏就崩」的形式出现。

## 特点

- **8 种故障模型**逐字节校验，每条错误记录块号、偏移、绝对地址、期望值与实际值。
- **跑在 Windows 里**，不用重启进 UEFI 测试环境。
- **报告分「通过 / 失败 / 未测」三态**——读不到的事件日志写「未监控」，没完成的交叉验证写「无法判定」，不写成「通过」。
- **WHEA 监控**把硬件层已纠正的错误也纳入判定。
- 可与 **y-cruncher 交叉验证**，补足纯内存校验覆盖不到的部分。
- 界面中英双语，报告可直接贴到论坛或工单。

## 典型用法

- 刚调完 XMP / EXPO 或内存时序，想确认这套参数稳不稳；
- 跑 TM5 之前先粗筛一遍，或者反过来——用它筛完再用别的工具复核；
- 需要一份带错误地址与错误内容的报告，用来在论坛或工单里说明问题；
- 想交叉验证：纯内存校验之外，再跑一遍 y-cruncher 看看。

## 安装

下载最新的 [`MemStress-*-win-x64.zip`](https://github.com/guagua159/MemStress/releases/latest)，解压到任意目录，双击 `MemStress.exe`。

**运行前必须安装 .NET 10 桌面运行时**（.NET Desktop Runtime 10.0）。
未安装时双击会提示 `You must install .NET to run this application.`

下载：[微软官方页面](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) 里找到「Run desktop apps」一节，下载「.NET Desktop Runtime」的 x64 安装包。

两点注意：

1. 只装「.NET Runtime」不够——那是给控制台程序用的。本程序是图形界面程序，需要 Desktop Runtime。
2. 版本必须是 10.x。

确认是否已安装：

```bash
dotnet --list-runtimes
```

输出里应有 `Microsoft.WindowsDesktop.App 10.x.x` 这一行。

从源码构建需要 .NET SDK 10.x（SDK 已包含运行时，不必单独装）：

```bash
dotnet build src/MemStress/MemStress.csproj
```

构建产物落在仓库根目录。

## 使用

1. 选档位（默认「快速筛查」），设置运行时长（分钟整数）
2. 点「开始测试」

内存占用固定为**物理总量的 75%**——该比例在本机实测
不会触发系统换页，能兼顾覆盖率与检测效率。界面不再显示轮次指标：测试按时长运行，
跑满设定时间即自然结束。

测试期间界面实时显示时长、吞吐、累计读写量与错误数。

**不需要管理员权限**，普通用户双击即可运行。

详细操作、各档位覆盖哪些模式、内存超时时怎么用：[Wiki](https://github.com/guagua159/MemStress/wiki)。

## 输出

每次测试在程序目录的 `logs\` 下生成一个会话目录：

| 文件 | 内容 |
|---|---|
| `report.md` | 报告：结论、参数、错误明细、WHEA |
| `errors.csv` | 错误明细，可直接用 Excel 打开 |
| `errors.jsonl` | 同上，JSON Lines 格式 |
| `session.json` | 机器信息、参数、版本 |
| `run.log` | 运行过程记录 |

界面「报告」页签可直接查看。

## 判读结果

1. **出现任何一条内存错误** → 不通过。错误集中在同一块、同一偏移时，优先怀疑该地址对应的颗粒或时序参数。
2. **内存零错误，但出现 WHEA-Logger 事件** → 仍判不通过。
   - `17`：已纠正的硬件错误，常见于 PCIe Root Port。
   - `47`：已纠正的内存/机器检查（Component: Memory）。
   - `18` / `46`：不可纠正版本，更严重。

   纠正不是免费的：本底速率正常、速率爬升，说明余量在流失。
3. **测试被中止** → 不给结论，只给证据。
4. **全部通过** → 表示「本次配置下未发现错误」，不等于内存绝对可靠，需要交叉验证。

## 已知局限

- 所有模式都覆盖整块内存，不做采样截断（早期版本的「走 1」只测每块前 32 MiB，现已改为链式遍历整块）。
- 只能测到用户态可分配的物理内存；内核占用、保留区测不到。
- DDR5 的 on-die ECC 会在内存颗粒内部纠正单比特错误且不向系统报告，部分弱化的单元可能被隐藏——DDR5 上「零错误」的证据强度弱于 DDR4。
- 定位不到具体是哪根内存条：地址到插槽的映射不暴露给用户态，只能靠换条复测二分定位。
- 温度相关的不稳定需要配合 GPU 负载或长时间运行才能复现。
- 不改系统设置、不装驱动、不需要重启。

## 参考资料

- [MemTest86 官方算法说明](https://www.memtest86.com/tech_memtest-algoritm.html)——本工具的模式与参数依据。
- [RunMemtestStartup](https://github.com/rictirse/RunMemtestStartup)——启动器与 SMBIOS 采集思路。
- [y-cruncher](https://www.numberworld.org/y-cruncher/)（Mysticial）——作为非缓存型负载的交叉验证工具。
- 社区公开的 `extreme@anta777` / `absolutnew` 内存参数配置。

## Wiki

[中文](https://github.com/guagua159/MemStress/wiki/Home) | [English](https://github.com/guagua159/MemStress/wiki/Home-en)

- [使用说明](https://github.com/guagua159/MemStress/wiki/使用说明) — 完整的使用说明：运行前要求、操作步骤、各功能的用法
- [调时序](https://github.com/guagua159/MemStress/wiki/调时序) — 内存超频时的四步流程与报错判读
- [测试模式](https://github.com/guagua159/MemStress/wiki/测试模式) — 8 种故障模型各压什么
- [常见疑问](https://github.com/guagua159/MemStress/wiki/常见疑问) — 内存占用显示、CPU 占用、报告三态、日志清理
- [命令行](https://github.com/guagua159/MemStress/wiki/命令行) — 全部自检项与参数、CI 集成

## 参与维护

这个工具目前由一个人维护，欢迎一起参与：

- **报问题**：开 [Issue](https://github.com/guagua159/MemStress/issues)，
  附上 `logs\` 里对应会话目录的 `report.md` 与 `errors.csv`，能省很多来回。
- **提改进**：任何觉得别扭的地方都欢迎说。界面交互、报告格式、新增测试模式都算。
- **直接改**：仓库是 MIT 许可，[Fork](https://github.com/guagua159/MemStress/fork) 之后
  提 PR 即可。环境准备、代码结构、改完必须跑的验证清单，都写在
  [Wiki：参与开发](https://github.com/guagua159/MemStress/wiki/参与开发)。
- **翻译**：界面已支持中英双语，其它语言的界面文案也欢迎补充。

## 许可与免责

[MIT](LICENSE)。第三方工具（如 y-cruncher）由用户自行获取，不随本仓库分发。
若将来需要引入第三方二进制文件（如内核驱动），会先征得维护者同意再决定分发方式。

压测会让内存与 CPU 长时间满载，可能导致系统不稳定或数据丢失。请自行评估风险。
