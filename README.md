# MemStress — Windows 内存压力测试工具

**中文** | [English](README.en.md)

Windows 上的内存压力测试工具：图形界面、结构化报错日志、零 NuGet 依赖、MIT 许可。

[![release](https://img.shields.io/github/v/release/guagua159/MemStress)](https://github.com/guagua159/MemStress/releases/latest)

## 特点

- **8 种故障模型**逐字节校验，每条错误记录块号、偏移、绝对地址、期望值与实际值。
- **跑在 Windows 里**，不用重启进 UEFI 测试环境。
- **报告分「通过 / 失败 / 未测」三态**——读不到的事件日志写「未监控」，没完成的交叉验证写「无法判定」，不写成「通过」。
- **WHEA 监控**把硬件层已纠正的错误也纳入判定。
- 可与 **y-cruncher 交叉验证**，补足纯内存校验覆盖不到的部分。
- 界面中英双语，报告可直接贴到论坛或工单。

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

1. 选档位（默认「快速筛查」），调整内存占用（默认 85% 可用内存）
2. 点「开始测试」

测试期间界面实时显示时长、吞吐、累计读写量、轮次与错误数。
「轮数」与「时长」二选一，填了哪一栏另一栏自动置灰。

**建议以管理员身份运行**，这样才能用上大页（2 MB），覆盖率更高。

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

- **出现任一内存错误** → 不通过。
- **内存零错误但出现 WHEA 事件** → 仍判不通过。
- **测试被中止** → 不给结论，只给证据。
- **全部通过** → 表示「本次配置下未发现错误」，不等于内存绝对可靠。

## 已知局限

- 大页不可用时回退 4 KB 页，覆盖率下降，界面与报告都会标注。
- 只能测用户态可分配的物理内存，内核占用与保留区测不到。
- DDR5 的 on-die ECC 会在内存颗粒内部纠正单比特错误且不向系统报告，部分弱化的单元可能被隐藏——DDR5 上「零错误」的证据强度弱于 DDR4。
- 定位不到具体是哪根内存条：地址到插槽的映射不暴露给用户态，只能靠换条复测二分定位。
- 温度相关的不稳定需要配合 GPU 负载或长时间运行才能复现。
- 不改系统设置、不装驱动、不需要重启。

## Wiki

[中文](https://github.com/guagua159/MemStress/wiki/Home) | [English](https://github.com/guagua159/MemStress/wiki/Home-en)

- [使用说明](https://github.com/guagua159/MemStress/wiki/使用说明) — 完整的使用说明：运行前要求、操作步骤、各功能的用法
- [调时序](https://github.com/guagua159/MemStress/wiki/调时序) — 内存超频时的四步流程与报错判读
- [测试模式](https://github.com/guagua159/MemStress/wiki/测试模式) — 8 种故障模型各压什么
- [常见疑问](https://github.com/guagua159/MemStress/wiki/常见疑问) — 内存占用显示、CPU 占用、报告三态、日志清理
- [命令行](https://github.com/guagua159/MemStress/wiki/命令行) — 全部自检项与参数、CI 集成
- [大页](https://github.com/guagua159/MemStress/wiki/大页) — 大页是什么、怎么开、开了有什么用

## 许可与免责

[MIT](LICENSE)。第三方工具（如 y-cruncher）由用户自行获取，不随本仓库分发。

压测会让内存与 CPU 长时间满载，可能导致系统不稳定或数据丢失。请自行评估风险。
