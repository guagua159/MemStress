#!/usr/bin/env bash
# 判断故障注入矩阵（63 格确定性 + 1 格间歇 = 64 格）这次要不要跑。
#
# 矩阵校验的是「7 种模式 × 9 种故障能否检出」——检测力的回归。
# 只有可能改变这个结论的改动才需要跑；文档、界面、外部工具、报告排版
# 不改变检测力，跳过不损失信息。
#
# 判断不出结果时一律「保守全跑」：宁可多花 2 分钟，也不能让一次真实回归
# 因为过滤逻辑的漏洞被静默放过。这是「测不到就说测不到」的延伸——
# 不确定该不该测的时候，测。
#
# 用法：
#   EVENT=push BASE=<before-sha> HEAD=<sha> bash scripts/should-run-matrix.sh
#   EVENT=pull_request BASE=origin/main HEAD=<sha> bash scripts/should-run-matrix.sh
#   EVENT=schedule bash scripts/should-run-matrix.sh
#   EVENT=workflow_dispatch FORCE=true bash scripts/should-run-matrix.sh
#
# 输出两行，供 CI 解析：
#   run=true|false
#   reason=<中文说明>
set -u

# 相关文件：改变「怎么读写校验」「怎么注入故障」「怎么记错误」「怎么解析参数」
# 「怎么构建」的改动。锚定整条路径，避免 Core/ 下无关文件被误判。
# SelfTest 只列两个：SelfTest.cs 含 Run 主循环、监控判据与退出码；SelfTest.Usage.cs 与
# 检测力无关但和参数解析是「改一边必须改另一边」的配对，一起列进来防漏。
# SelfTest.P0/Tools/YcTail/ChunkSizing/ArenaGuard 都不影响矩阵结论，不列——
# 列了只是每次改它们白跑一轮矩阵（曾经 SelfTest[^/]* 把它们全算进去）。
#
# 名单口径（2027-01-02 修正）：
# 1. 不再把 tests/MemStress.Tests 整目录列入。单测在 build-and-selftest 每次必跑，而矩阵只跑编译出的
#    exe 故障注入、从不执行测试程序集；改纯测试文件（如本地化测试 LocalizationEnglishTests.cs）跑矩阵零信息量。
# 2. 核心重写后模式/故障注入/Retention/工作循环已从 StressEngine.* 改名为 EngineCore*.cs，旧正则还只匹配
#    StressEngine* 会漏掉真正的检测核心；现在用 EngineCore[^/]* 覆盖全部内核 partial，并补入状态机、错误账本与 FaultKind。
# 3. 矩阵判据直接解析 SelfTest.cs 硬编码输出的「内存中 N」「间歇注入 实际 A / 周期跳过 S」，故 SelfTest.cs 必留；
#    Strings.*.xaml 与 Localization.cs 不影响这两行硬编码输出。scripts/verify.ps1 不被 CI 矩阵调用，不列入。
SENSITIVE='^(src/MemStress/Core/(EngineCore[^/]*|EngineStateMachine|ErrorLedger|StressEngine|Patterns|FaultKind|TestOptions|MemoryArena|MemoryError|Native|LogWriter|ErrorDistribution)\.cs|src/MemStress/SelfTest(\.cs|\.Usage\.cs)|src/MemStress/MemStress\.csproj|scripts/(matrix-test\.sh|should-run-matrix\.sh)|\.github/workflows/ci\.yml)$'

EVENT=${EVENT:-}
BASE=${BASE:-}
HEAD=${HEAD:-}
FORCE=${FORCE:-false}

emit() {
  echo "run=$1"
  echo "reason=$2"
}

case "$EVENT" in
  schedule)
    emit true "定时全量：每周跑一次，兜住路径过滤可能漏掉的改动"
    exit 0
    ;;
  workflow_dispatch)
    if [ "$FORCE" = "true" ]; then
      emit true "手动触发且勾选了强制"
    else
      emit false "手动触发未勾选 force_matrix"
    fi
    exit 0
    ;;
  push | pull_request) ;;
  *)
    emit true "未知事件类型「$EVENT」，保守全跑"
    exit 0
    ;;
esac

# 全 0 的 before 表示新建分支，没有可比较的基线
if [ -z "$BASE" ] || [ "${BASE//0/}" = "" ]; then
  emit true "没有可比较的基线提交（新建分支等），保守全跑"
  exit 0
fi

if ! git rev-parse --verify --quiet "$BASE^{commit}" > /dev/null; then
  emit true "基线提交在本地不存在，保守全跑"
  exit 0
fi

if [ -z "$HEAD" ] || ! git rev-parse --verify --quiet "$HEAD^{commit}" > /dev/null; then
  emit true "目标提交不可解析，保守全跑"
  exit 0
fi

rc=0
CHANGED=$(git diff --name-only "$BASE" "$HEAD") || rc=$?
if [ "$rc" -ne 0 ]; then
  emit true "git diff 失败（退出码 $rc），门控故障"
  exit 2
fi
if [ -z "$CHANGED" ]; then
  emit true "没有检测到文件变化，保守全跑"
  exit 0
fi

# 区分 grep 退出码：0=有命中，1=无命中，>=2=正则非法/工具异常。
# 旧写法 `|| true` 把 rc=2 也压成 0，HITS 为空后被误判成「改动不涉及检测力」而跳过矩阵。
rc=0
HITS=$(printf '%s\n' "$CHANGED" | grep -E "$SENSITIVE") || rc=$?
if [ "$rc" -gt 1 ]; then
  emit true "门控 grep 异常（退出码 $rc），保守要求全跑"
  exit 2
elif [ -n "$HITS" ]; then
  emit true "命中检测力相关文件：$(printf '%s' "$HITS" | tr '\n' ' ')"
else
  emit false "本次改动不涉及检测力（共 $(printf '%s\n' "$CHANGED" | wc -l | tr -d ' ') 个文件）"
fi
