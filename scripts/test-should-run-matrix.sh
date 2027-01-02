#!/usr/bin/env bash
# 矩阵门控（should-run-matrix.sh）自身的路径分类回归测试。
#
# 为什么需要：门控靠文件名正则决定是否跑矩阵，两类错误都曾实际发生：
#   1. tests/ 整目录被列入敏感后，改纯本地化/UI 测试也会白跑 7 个矩阵 job；
#   2. 核心 partial 从 StressEngine.* 改名为 EngineCore* 后，旧正则漏配真正的检测核心。
# 本测试在临时 git 仓库里构造「单文件改动」的提交，直接跑真实脚本验证 run=true/false，
# 不依赖本仓库提交历史。用 8 个并行 worker + git plumbing 生成提交对象（每个 worker 独立索引），
# 避免在 Windows 上串行跑 37 次完整工作树 git commit（旧写法实测 CI 花 18s，现约 2~4s）。
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
GATE="$SCRIPT_DIR/should-run-matrix.sh"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT

cd "$TMP"
git init -q
git config user.email "gate-test@example.invalid"
git config user.name "gate-test"
git config core.autocrlf false

# 测试用到的路径清单（初始基线提交先全部建好）
paths=(
  tests/MemStress.Tests/LocalizationEnglishTests.cs
  tests/MemStress.Tests/EngineCoreSkeletonTests.cs
  src/MemStress/MainWindow.xaml.cs
  src/MemStress/MainWindow.xaml
  src/MemStress/Strings.zh.xaml
  src/MemStress/Strings.en.xaml
  src/MemStress/Core/Localization.cs
  src/MemStress/Core/ReportBuilder.cs
  src/MemStress/Core/WheaMonitor.cs
  src/MemStress/Core/SmbiosReader.cs
  src/MemStress/Core/EngineCore.cs
  src/MemStress/Core/EngineCore.Patterns.cs
  src/MemStress/Core/EngineCore.FaultInject.cs
  src/MemStress/Core/EngineCore.Retention.cs
  src/MemStress/Core/EngineCore.ModuloX.cs
  src/MemStress/Core/EngineCore.WalkingOnes.cs
  src/MemStress/Core/EngineCore.Runner.cs
  src/MemStress/Core/EngineCore.WorkerLoop.cs
  src/MemStress/Core/EngineStateMachine.cs
  src/MemStress/Core/ErrorLedger.cs
  src/MemStress/Core/StressEngine.cs
  src/MemStress/Core/Patterns.cs
  src/MemStress/Core/TestOptions.cs
  src/MemStress/Core/MemoryArena.cs
  src/MemStress/Core/FaultKind.cs
  src/MemStress/SelfTest.cs
  src/MemStress/SelfTest.Usage.cs
  src/MemStress/SelfTest.Tools.cs
  src/MemStress/SelfTest.LangPack.cs
  src/MemStress/MemStress.csproj
  scripts/matrix-test.sh
  scripts/should-run-matrix.sh
  scripts/verify.ps1
  .github/workflows/ci.yml
  README.md
)
for p in "${paths[@]}"; do
  mkdir -p "$(dirname "$p")"
  echo "initial" > "$p"
done
git add .
git commit -qm "base"
BASE=$(git rev-parse HEAD)

# 每个元素形如 "期望结果|相对路径"
cases=(
  "false|tests/MemStress.Tests/LocalizationEnglishTests.cs"
  "false|tests/MemStress.Tests/EngineCoreSkeletonTests.cs"
  "false|src/MemStress/MainWindow.xaml.cs"
  "false|src/MemStress/MainWindow.xaml"
  "false|src/MemStress/Strings.zh.xaml"
  "false|src/MemStress/Strings.en.xaml"
  "false|src/MemStress/Core/Localization.cs"
  "false|src/MemStress/Core/ReportBuilder.cs"
  "false|src/MemStress/Core/WheaMonitor.cs"
  "false|src/MemStress/Core/SmbiosReader.cs"
  "false|src/MemStress/SelfTest.Tools.cs"
  "false|src/MemStress/SelfTest.LangPack.cs"
  "false|scripts/verify.ps1"
  "false|README.md"
  "true|src/MemStress/Core/EngineCore.cs"
  "true|src/MemStress/Core/EngineCore.Patterns.cs"
  "true|src/MemStress/Core/EngineCore.FaultInject.cs"
  "true|src/MemStress/Core/EngineCore.Retention.cs"
  "true|src/MemStress/Core/EngineCore.ModuloX.cs"
  "true|src/MemStress/Core/EngineCore.WalkingOnes.cs"
  "true|src/MemStress/Core/EngineCore.Runner.cs"
  "true|src/MemStress/Core/EngineCore.WorkerLoop.cs"
  "true|src/MemStress/Core/EngineStateMachine.cs"
  "true|src/MemStress/Core/ErrorLedger.cs"
  "true|src/MemStress/Core/StressEngine.cs"
  "true|src/MemStress/Core/Patterns.cs"
  "true|src/MemStress/Core/TestOptions.cs"
  "true|src/MemStress/Core/MemoryArena.cs"
  "true|src/MemStress/Core/FaultKind.cs"
  "true|src/MemStress/SelfTest.cs"
  "true|src/MemStress/SelfTest.Usage.cs"
  "true|src/MemStress/MemStress.csproj"
  "true|scripts/matrix-test.sh"
  "true|scripts/should-run-matrix.sh"
  "true|.github/workflows/ci.yml"
)

# 8 个 worker 并行：每个 worker 对分配的用例各造一个相对 BASE 只差单文件的提交对象并跑门控
WORKERS=8
pids=()
for ((w = 0; w < WORKERS; w++)); do
  (
    export GIT_INDEX_FILE="$TMP/index-$w"
    git read-tree "$BASE"
    idx=0
    for entry in "${cases[@]}"; do
      if (( idx % WORKERS == w )); then
        want="${entry%%|*}"
        rel="${entry#*|}"
        blob=$(printf 'change case %d\n' "$idx" | git hash-object -w --stdin)
        git update-index --add --cacheinfo "100644,$blob,$rel"
        tree=$(git write-tree)
        head=$(printf 'case %d\n' "$idx" | git commit-tree "$tree" -p "$BASE")
        # 每次循环恢复索引到 BASE，保证下一个用例相对 BASE 只差它自己的单文件
        git read-tree "$BASE"

        out=$(EVENT=push BASE="$BASE" HEAD="$head" bash "$GATE")
        run_line=$(printf '%s\n' "$out" | grep -E '^run=' | head -1 | sed 's/^run=//')
        if [ "$run_line" = "$want" ]; then
          printf 'ok|ok   expect=%-5s %s\n' "$want" "$rel"
        else
          printf 'fail|FAIL expect=%s got=%s  %s\n' "$want" "$run_line" "$rel"
        fi
      fi
      idx=$((idx + 1))
    done
  ) > "$TMP/result-$w.txt" &
  pids+=($!)
done
for pid in "${pids[@]}"; do
  wait "$pid"
done

cat "$TMP"/result-*.txt > "$TMP/all.txt"
# 按原始用例顺序输出 ok/fail 行，便于阅读定位
ordered_file="$TMP/ordered.txt"
: > "$ordered_file"
for entry in "${cases[@]}"; do
  rel="${entry#*|}"
  grep " ${rel}\$" "$TMP/all.txt" >> "$ordered_file"
done
cut -d'|' -f2- "$ordered_file"

pass=$(grep -c '^ok|' "$ordered_file" || true)
fail=$(grep -c '^fail|' "$ordered_file" || true)

# fail-closed 兜底：无基线或未知事件必须 run=true，绝不静默跳过
out_empty_base=$(EVENT=push BASE="" HEAD="$BASE" bash "$GATE")
if printf '%s\n' "$out_empty_base" | grep -q '^run=true$'; then
  pass=$((pass + 1)); echo "ok   fail-closed 空 BASE => run=true"
else
  fail=$((fail + 1)); echo "FAIL fail-closed 空 BASE 未返回 run=true：$out_empty_base"
fi
out_unknown=$(EVENT=bogus_event bash "$GATE")
if printf '%s\n' "$out_unknown" | grep -q '^run=true$'; then
  pass=$((pass + 1)); echo "ok   fail-closed 未知事件 => run=true"
else
  fail=$((fail + 1)); echo "FAIL fail-closed 未知事件未返回 run=true：$out_unknown"
fi

echo "[gate-test] PASS $pass，FAIL $fail"
[ "$fail" -eq 0 ]
