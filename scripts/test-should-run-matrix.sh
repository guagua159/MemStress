#!/usr/bin/env bash
# 矩阵门控（should-run-matrix.sh）自身的路径分类回归测试。
#
# 为什么需要：门控靠文件名正则决定是否跑矩阵，两类错误都曾实际发生：
#   1. tests/ 整目录被列入敏感后，改纯本地化/UI 测试也会白跑 7 个矩阵 job；
#   2. 核心 partial 从 StressEngine.* 改名为 EngineCore* 后，旧正则漏配真正的检测核心。
# 本测试在临时 git 仓库里逐个提交「单文件改动」，直接跑真实脚本验证 run=true/false，
# 不依赖本仓库提交历史，1~3 秒即可完成。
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
pass=0
fail=0

expect_run() { # $1=期望 true/false  $2=单文件路径
  local want="$1" rel="$2"
  echo "change $pass $fail" >> "$rel"
  git add "$rel"
  git commit -qm "touch $rel"
  local head out run_line
  head=$(git rev-parse HEAD)
  out=$(EVENT=push BASE="$BASE" HEAD="$head" bash "$GATE")
  run_line=$(printf '%s\n' "$out" | grep -E '^run=' | head -1 | sed 's/^run=//')
  if [ "$run_line" = "$want" ]; then
    pass=$((pass + 1))
    echo "ok   expect=$want  $rel"
  else
    fail=$((fail + 1))
    echo "FAIL expect=$want got=$run_line  $rel"
    printf '%s\n' "$out"
  fi
  BASE="$head"
}

for p in \
  tests/MemStress.Tests/LocalizationEnglishTests.cs \
  tests/MemStress.Tests/EngineCoreSkeletonTests.cs \
  src/MemStress/MainWindow.xaml.cs \
  src/MemStress/MainWindow.xaml \
  src/MemStress/Strings.zh.xaml \
  src/MemStress/Strings.en.xaml \
  src/MemStress/Core/Localization.cs \
  src/MemStress/Core/ReportBuilder.cs \
  src/MemStress/Core/WheaMonitor.cs \
  src/MemStress/Core/SmbiosReader.cs \
  src/MemStress/SelfTest.Tools.cs \
  src/MemStress/SelfTest.LangPack.cs \
  scripts/verify.ps1 \
  README.md; do
  expect_run false "$p"
done

for p in \
  src/MemStress/Core/EngineCore.cs \
  src/MemStress/Core/EngineCore.Patterns.cs \
  src/MemStress/Core/EngineCore.FaultInject.cs \
  src/MemStress/Core/EngineCore.Retention.cs \
  src/MemStress/Core/EngineCore.ModuloX.cs \
  src/MemStress/Core/EngineCore.WalkingOnes.cs \
  src/MemStress/Core/EngineCore.Runner.cs \
  src/MemStress/Core/EngineCore.WorkerLoop.cs \
  src/MemStress/Core/EngineStateMachine.cs \
  src/MemStress/Core/ErrorLedger.cs \
  src/MemStress/Core/StressEngine.cs \
  src/MemStress/Core/Patterns.cs \
  src/MemStress/Core/TestOptions.cs \
  src/MemStress/Core/MemoryArena.cs \
  src/MemStress/Core/FaultKind.cs \
  src/MemStress/SelfTest.cs \
  src/MemStress/SelfTest.Usage.cs \
  src/MemStress/MemStress.csproj \
  scripts/matrix-test.sh \
  scripts/should-run-matrix.sh \
  .github/workflows/ci.yml; do
  expect_run true "$p"
done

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
