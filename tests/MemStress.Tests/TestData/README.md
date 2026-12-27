# y-cruncher 真实日志样本（单元测试回放用）

供 `YcLogTail` + `YcVerdict` 离线回放测试使用（不启动外部进程、不依赖 tools/ 目录）：

- `real-pass.log`：直接复制自本仓库本机实测完整跑完日志 `tools/ycruncher/ycruncher-stress-20261126-101509.log`（含多个 `Running ...: Passed` 与结尾 `Test Finished`，未做任何字节修改）。预期：`SawPassed=true`、`Finished=true`、`SawFailure=false`，`exitCode=0, timedOut=false` 下判 `Pass`。
- `real-unfinished.log`：直接复制自本机未跑完即中止的真实日志 `tools/ycruncher/ycruncher-stress.log`。含启动菜单回显 `Stop on Error: Enabled`（含 `Error` 子串但属正常回显，不得误判为失败）、多轮 `Passed`，但在 Iteration 4 中途截断、无 `Test Finished`。预期：`SawFailure=false`、`SawPassed=true`、`Finished=false`，退出码 0 时判 `Unknown`、被强杀退出码 -1 时判 `Aborted`，绝不为 `Pass`。
- `real-failure.log`：拼接样本（非原始单次运行日志）——取 `real-pass.log` 全部内容，去掉末尾换行后追加三行故障输出（见下）。用于验证「已经见过明确失败措辞后，进程被强杀/超时也绝不能把失败洗成 Aborted/Pass」。

拼接追加的三行内容：

```
Iteration: 9
Running VST: Failed  Test Speed:  0.00 * 10^09  bits / sec
Mismatch at offset 0x1000
```