#!/usr/bin/env bash
# 63 格故障注入矩阵：7 模式 × 9 故障，断言每格都能检出错误。
# 加第 64 格：Intermittent 第 3 轮不注入（间歇的另一半）。
#
# 为什么需要：这是检测力的回归。引擎、去重逻辑、注入路径任一改动都可能让某个
# 组合从「能检出」变成「静默不报」，而普通自检只跑默认模式，覆盖不到。
#
# 加速手段（三层，按时间顺序叠加）：
#
#   1.（2026-11-26）--skip-sysinfo：跳过 4 次 PowerShell/WMI 查询（约 2.1 秒/格）。
#      矩阵只关心能否检出，不关心机器型号。
#   2.（2026-11-26）--seconds 2 --percent 0.02：注入的错误在第 1 秒内就出现，
#      2 秒有冗余但不能降到 1——ModuloX 在 1 秒下曾出现 0 检出。
#   3.（2026-12-02）--stop-on-first-error：**按「检出」终止，而不是按「时间」**。
#      快模式（10~27 GiB/s）1 秒内出结果，不用再陪 ModuloX 等满 2 秒；
#      ModuloX 也不用等——它的错误在第一片校验的前几十毫秒就报出。
#      本机实测单格 2.27s → 0.36~0.63s，63 格 143s → 约 30s。
#      --seconds 2 保留为上限（万一某格真检不出，仍按超时判 FAIL）。
#
# 关于「并行」的两个结论，别混：
#   - **同机多进程并行：不要**。实测 4 个 ModuloX 同机并行，_bytesDone 全部为 0
#     （记账按切片，带宽被抢后第一片跑不完），SelfTest 旧判据会把它判成「没有读写量」FAIL。
#     该判据已在 SelfTest.cs 修正（注入模式不再用 BytesDone 判），但吞吐数字仍会失真，
#     矩阵的结论必须可信，同机并行省不了多少（启动+分配是固定开销）还添乱。
#   - **跨 runner 并行（GitHub strategy.matrix）：可以**。不同机器不抢内存。
#     用 MATRIX_PATTERN 环境变量只跑一个模式，ci.yml 把 7 个模式拆成 7 个 job。
set -u

EXE=./MemStress.exe
ALL_PATTERNS="MovingInversion AddressAsData RandomFill BlockCopy WalkingOnes Checkerboard ModuloX"
FAULTS="ByteFlip StuckAt BitFlip BusLane AddressAlias Coupling RowStripe Burst Intermittent"
SECONDS_ARG=${MATRIX_SECONDS:-2}
PCT=${MATRIX_PERCENT:-0.02}
# 只跑一个模式（ci.yml 的 strategy.matrix 传进来）；为空则跑全部 7 个。
PATTERN_FILTER=${MATRIX_PATTERN:-}

if [ -n "$PATTERN_FILTER" ]; then
  PATTERNS="$PATTERN_FILTER"
  echo "[matrix] 只跑模式：$PATTERN_FILTER"
else
  PATTERNS="$ALL_PATTERNS"
fi

fail=0
total=0
t0=$(date +%s)

for p in $PATTERNS; do
  for f in $FAULTS; do
    total=$((total + 1))
    ts=$(date +%s)
    out=$("$EXE" --selftest --seconds "$SECONDS_ARG" --percent "$PCT" --chunk 64 \
            --pattern "$p" --inject-error --inject-fault "$f" --skip-sysinfo \
            --stop-on-first-error 2>&1)
    rc=$?
    cell=$(( $(date +%s) - ts ))
    # 自检输出形如「内存中 64 条错误」；取不到即为 0
    n=$(echo "$out" | grep -oE "内存中 [0-9]+" | grep -oE "[0-9]+" | head -1)
    n=${n:-0}
    if [ "$rc" -ne 0 ] || [ "$n" -eq 0 ]; then
      echo "FAIL $p/$f exit=$rc errors=$n"
      echo "$out" | tail -5
      fail=$((fail + 1))
    else
      printf 'ok   %-16s %-12s %4ss  errors=%s\n' "$p" "$f" "$cell" "$n"
    fi
  done
done

# 第 64 格：Intermittent 的另一半——「间歇」的定义是时有时无，上面只验了「有」。
# _faultSerial 从 0 起，每次 ApplyFault ++；DoIntermittent 在 serial % 3 == 0 时跳过注入。
# 压测已改为纯时长模式（无 --passes），所以跑一段足够长的时间（默认 6s，实测 2% 内存
# 下 6s 能跑满 5 个 pass），验证错误 CSV 里「有的 pass 有错、有的 pass 完全没错」——
# 这正是间歇故障「时有时无」的证据。不加 --stop-on-first-error，否则第 1 条就停。
# 判据：至少有一个 pass 有错误，且至少有一个 pass 错误数为 0。
if [ -z "$PATTERN_FILTER" ] || [ "$PATTERN_FILTER" = "MovingInversion" ]; then
  total=$((total + 1))
  ts=$(date +%s)
  out=$("$EXE" --selftest --seconds "${MATRIX_INTERMITTENT_SECONDS:-6}" --percent "$PCT" --chunk 64 \
          --pattern MovingInversion --inject-error --inject-fault Intermittent --skip-sysinfo 2>&1)
  rc=$?
  cell=$(( $(date +%s) - ts ))
  n=$(echo "$out" | grep -oE "内存中 [0-9]+" | grep -oE "[0-9]+" | head -1)
  n=${n:-0}
  csvdir=$(echo "$out" | grep -oE '日志: .*' | sed 's/日志: //')
  with_err=0; without_err=0
  if [ -n "$csvdir" ] && [ -f "$csvdir/errors.csv" ]; then
    # 统计「出现过的 pass」里有多少有错误、有多少完全没有错误行。
    with_err=$(awk -F, 'NR>1 {print $3}' "$csvdir/errors.csv" | sort -u | wc -l | tr -d ' ')
    # 从第 1 轮到最大轮次，找完全缺行的 pass。
    maxpass=$(awk -F, 'NR>1 {if ($3>m) m=$3} END {print m+0}' "$csvdir/errors.csv")
    for ((k=1; k<=maxpass; k++)); do
      if ! awk -F, -v k="$k" 'NR>1 && $3==k {found=1} END {exit !found}' "$csvdir/errors.csv"; then
        without_err=$((without_err + 1))
      fi
    done
  fi
  if [ "$rc" -ne 0 ] || [ "$n" -eq 0 ] || [ "$with_err" -eq 0 ] || [ "$without_err" -eq 0 ]; then
    echo "FAIL Intermittent/gap exit=$rc errors=$n passesWithErr=$with_err passesWithoutErr=$without_err（期望两者都>0）"
    echo "$out" | tail -5
    fail=$((fail + 1))
  else
    printf 'ok   %-16s %-12s %4ss  errors=%s passesWithErr=%s passesWithoutErr=%s\n' "Intermittent" "gap" "$cell" "$n" "$with_err" "$without_err"
  fi
fi

elapsed=$(( $(date +%s) - t0 ))
if [ "$fail" -eq 0 ]; then
  echo "[matrix] PASS $total/$total  ${elapsed}s"
  exit 0
fi
echo "[matrix] FAIL $fail/$total 格未检出  ${elapsed}s"
exit 2
