#!/usr/bin/env bash
# 故障注入矩阵共 64 格 = 63 格确定性（7 模式 × 9 故障，断言每格都能检出）+ 1 格 Intermittent 间歇格。
# 第 64 格：Intermittent 的另一半——时有时无（既验证有实际注入，也验证有周期跳过，拒绝持续故障或假间歇）。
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
#     用 MATRIX_PATTERN 环境变量只跑一个模式；CI 与本地默认单任务串行跑全部 64 格（复用已构建 exe）。
set -u

EXE=./MemStress.exe
ALL_PATTERNS="MovingInversion AddressAsData RandomFill BlockCopy WalkingOnes Checkerboard ModuloX"
FAULTS="ByteFlip StuckAt BitFlip BusLane AddressAlias Coupling RowStripe Burst Intermittent"
SECONDS_ARG=${MATRIX_SECONDS:-2}
PCT=${MATRIX_PERCENT:-0.02}
# 只跑一个模式（ci.yml 的 strategy.matrix 传进来）；为空则跑全部 7 个。
PATTERN_FILTER=${MATRIX_PATTERN:-}

# 第 64 格间歇判据阈值（可用环境变量覆盖，供调参与负向自测）。
# 实测 6s（--percent 0.02 MovingInversion）：applied≈114、skipped≈57、skipPct=33.33%。
# 阈值窗口 [15%, 50%] 同时抓住「几乎不跳过（变成持续故障）」与「几乎全跳过（等于没测）」两种退化。
INTERMITTENT_MIN_APPLIED=${MATRIX_INTERMITTENT_MIN_APPLIED:-10}
INTERMITTENT_MIN_SKIPPED=${MATRIX_INTERMITTENT_MIN_SKIPPED:-5}
INTERMITTENT_MIN_SKIP_PCT=${MATRIX_INTERMITTENT_MIN_SKIP_PCT:-15}
INTERMITTENT_MAX_SKIP_PCT=${MATRIX_INTERMITTENT_MAX_SKIP_PCT:-50}

if [ -n "$PATTERN_FILTER" ]; then
  PATTERNS="$PATTERN_FILTER"
  echo "[matrix] 只跑模式：$PATTERN_FILTER"
else
  PATTERNS="$ALL_PATTERNS"
fi

fail=0
total=0
int_total=0
t0=$(date +%s)
# 机器可读判据：--result-json 逐格写 JSON，不再 grep 中文输出文案；每格跑前删旧文件防串格。
RES_JSON=$(mktemp "${TMPDIR:-/tmp}/ms-matrix-result-XXXXXX.json")
trap 'rm -f "$RES_JSON"' EXIT

for p in $PATTERNS; do
  for f in $FAULTS; do
    total=$((total + 1))
    ts=$(date +%s)
    ts=$(date +%s)
    rm -f "$RES_JSON"
    out=$("$EXE" --selftest --seconds "$SECONDS_ARG" --percent "$PCT" --chunk 64 --pattern "$p" --inject-error --inject-fault "$f" --skip-sysinfo --stop-on-first-error --result-json "$RES_JSON" 2>&1)
    rc=$?
    cell=$(( $(date +%s) - ts ))
    # 从 JSON 读真实计数：进程退出码与 JSON exitCode 必须一致且都为 0，errors > 0。
    # 解析失败/文件缺失时各字段回退默认值，全部走 FAIL 分支（fail-closed）。
vals=$(python -c "import json,sys;d=json.load(open(sys.argv[1],encoding='utf-8'));print(d['exitCode'],d['errors'],d['intermittentApplied'],d['intermittentSkipped'])" "$RES_JSON" 2>/dev/null)
    jrc=1; n=0; applied=0; skipped=0
    read -r jrc n applied skipped <<< "${vals:-1 0 0 0}"
    jrc=${jrc:-1}; n=${n:-0}; applied=${applied:-0}; skipped=${skipped:-0}
    if [ "$rc" -ne 0 ] || [ "$jrc" -ne 0 ] || [ "$rc" -ne "$jrc" ] || [ "$n" -eq 0 ]; then
      echo "FAIL $p/$f exit=$rc jsonExit=$jrc errors=$n"
      echo "$out" | tail -5
      fail=$((fail + 1))
    else
      printf 'ok   %-16s %-12s %4ss  errors=%s\n' "$p" "$f" "$cell" "$n"
    fi
  done
done

# 第 64 格：Intermittent 的另一半——「间歇」的定义是时有时无，上面只验了「有」。
# 为什么不按 CSV 行缺行判：SelfTest/引擎对同一 (块, 模式) 最多逐条记录 200 条，超过即截断。
# 实测 6s 内 Intermittent 真实报错数千条，CSV 却只有 200 行且集中在头几轮，后续轮次全被 200 条上限吞掉，
# 于是旧判据「找缺行 pass」把「持续不断的故障」误判成「间歇正常」，必然假通过！
# 新判据：直接读 --result-json 写出的真实引擎计数 intermittentApplied / intermittentSkipped（不受 CSV 截断影响，也不依赖控制台文案）。
# 同时要求：① exit=0 且确有检出；② A >= MIN_APPLIED；③ S >= MIN_SKIPPED；
# ④ 跳过占比 skipPct = S/(A+S) 落在 [MIN_SKIP_PCT, MAX_SKIP_PCT]（默认 [15%, 50%]）窗口内。
# 不加 --stop-on-first-error，否则第 1 条就停。
if [ -z "$PATTERN_FILTER" ] || [ "$PATTERN_FILTER" = "MovingInversion" ]; then
  total=$((total + 1))
  int_total=1
  ts=$(date +%s)
  rm -f "$RES_JSON"
  out=$("$EXE" --selftest --seconds "${MATRIX_INTERMITTENT_SECONDS:-6}" --percent "$PCT" --chunk 64 --pattern MovingInversion --inject-error --inject-fault Intermittent --skip-sysinfo --result-json "$RES_JSON" 2>&1)
  rc=$?
  cell=$(( $(date +%s) - ts ))
vals=$(python -c "import json,sys;d=json.load(open(sys.argv[1],encoding='utf-8'));print(d['exitCode'],d['errors'],d['intermittentApplied'],d['intermittentSkipped'])" "$RES_JSON" 2>/dev/null)
  jrc=1; n=0; applied=0; skipped=0
  read -r jrc n applied skipped <<< "${vals:-1 0 0 0}"
  jrc=${jrc:-1}; n=${n:-0}; applied=${applied:-0}; skipped=${skipped:-0}
  denom=$((applied + skipped))
  skip_pct=0
  if [ "$denom" -gt 0 ]; then skip_pct=$((skipped * 100 / denom)); fi
  if [ "$rc" -ne 0 ] || [ "$jrc" -ne 0 ] || [ "$rc" -ne "$jrc" ] || [ "$n" -eq 0 ] || [ "$applied" -lt "$INTERMITTENT_MIN_APPLIED" ] || [ "$skipped" -lt "$INTERMITTENT_MIN_SKIPPED" ] || [ "$skip_pct" -lt "$INTERMITTENT_MIN_SKIP_PCT" ] || [ "$skip_pct" -gt "$INTERMITTENT_MAX_SKIP_PCT" ]; then
    echo "FAIL Intermittent/gap exit=$rc jsonExit=$jrc errors=$n applied=$applied skipped=$skipped skipPct=${skip_pct}%（要求 applied>=$INTERMITTENT_MIN_APPLIED、skipped>=$INTERMITTENT_MIN_SKIPPED、skipPct 在 ${INTERMITTENT_MIN_SKIP_PCT}~${INTERMITTENT_MAX_SKIP_PCT}%）"
    echo "$out" | tail -8
    fail=$((fail + 1))
  else
    printf 'ok   %-16s %-12s %4ss  errors=%s applied=%s skipped=%s skipPct=%s%%\n' "Intermittent" "gap" "$cell" "$n" "$applied" "$skipped" "$skip_pct"
  fi
fi

elapsed=$(( $(date +%s) - t0 ))
det_total=$((total - int_total))
echo "[matrix] 分类：确定性格 $det_total，间歇格 $int_total（合计 $total；间歇判据 applied/skipped/skipPct）"
if [ "$fail" -eq 0 ]; then
  echo "[matrix] PASS $total/$total  ${elapsed}s"
  exit 0
fi
echo "[matrix] FAIL $fail/$total 格未检出  ${elapsed}s"
exit 2
