#!/usr/bin/env bash
# 外部进程契约矩阵（10 格）：只验证「真实 MemStress.exe 子进程接线」这一进程内矩阵覆盖不到的层面——
#   1) 全部 9 个 --inject-fault 参数名都能被 CLI 正确解析并落到真实故障注入（覆盖全部 8 个非 Retention --pattern 名称，含 RandomAddr）；
#   2) 检出后进程退出码为 0、--result-json 的 exitCode/passed/errors 与进程退出码一致（文件行数一致性由 SelfTest 内部强制校验）；
#   3) 1 格无注入清洁基线：真实进程下 errors 必须为 0（零误报硬判据）。
#
# 为什么不再是旧的 63 格 + 1 间歇长窗：
#   - 进程内的全段×全故障精确判据、清洁基线和间歇精确序列已由 --faultmatrix 负责（每次 CI / 本地 pre-push 必跑，内部约 0.1s）；
#     旧 63 格外部矩阵只测第 1 段且只判 errors>0，属于花 30~45s 重复测一个更窄子集。
#   - 旧的间歇格靠真睡 6 秒 + skipPct∈[15%,50%] 窗口，既受机器快慢影响又漏周期规律变异；间歇严格序列改由 --faultmatrix 负责。
#
# 固定分配大小：默认 --fixed-mib 256（可用 MATRIX_FIXED_MIB 覆盖），跨不同物理内存机器块数与布局完全一致。
# 调试单故障可用 MATRIX_FAULT_FILTER=<FaultName> 只跑该故障格。判据全部读 --result-json 机器可读字段，不 grep 控制台文案。
set -u

EXE=${MATRIX_EXE:-./MemStress.exe}
FIXED_MIB=${MATRIX_FIXED_MIB:-256}
FAULT_FILTER=${MATRIX_FAULT_FILTER:-}

# 前 8 格正好覆盖全部 8 个非 Retention 压测模式名（含 RandomAddr）且 9 个故障名全覆盖；Intermittent 不用 --stop-on-first-error，以便观察到跳过周期。
MAPPINGS="ByteFlip:MovingInversion StuckAt:AddressAsData BitFlip:RandomFill BusLane:BlockCopy AddressAlias:Checkerboard Coupling:ModuloX RowStripe:WalkingOnes Burst:RandomAddr Intermittent:MovingInversion"

RES_JSON=$(mktemp "${TMPDIR:-/tmp}/ms-contract-matrix-XXXXXX.json")
trap 'rm -f "$RES_JSON"' EXIT

PY_PARSE="import json,sys;d=json.load(open(sys.argv[1],encoding='utf-8'));print(d['exitCode'],1 if d['passed'] else 0,d['errors'],d.get('intermittentApplied',0),d.get('intermittentSkipped',0))"

t0=$(date +%s)
total=0
pass=0

# ---------- 1. 清洁基线格：不注入必须零误报 ----------
total=$((total + 1))
ts=$(date +%s)
rm -f "$RES_JSON"
out=$("$EXE" --selftest --seconds 2 --fixed-mib "$FIXED_MIB" --chunk 64 --pattern MovingInversion --skip-sysinfo --result-json "$RES_JSON" 2>&1)
rc=$?
cell=$(( $(date +%s) - ts ))
vals=$(python -c "$PY_PARSE" "$RES_JSON" 2>/dev/null)
jrc=1; jpass=0; n=99; applied=0; skipped=0
read -r jrc jpass n applied skipped <<< "${vals:-1 0 99 0 0}"
if [ "$rc" -eq 0 ] && [ "$jrc" -eq 0 ] && [ "$jpass" -eq 1 ] && [ "$n" -eq 0 ]; then
  pass=$((pass + 1))
  echo "ok   baseline         MovingInversion  ${cell}s  errors=0（清洁零误报）"
else
  echo "FAIL baseline         MovingInversion  exit=$rc jsonExit=$jrc passed=$jpass errors=$n"
  echo "$out" | tail -5
fi

# ---------- 2. 9 个故障参数接线格 ----------
for entry in $MAPPINGS; do
  fault=${entry%%:*}
  pattern=${entry#*:}
  if [ -n "$FAULT_FILTER" ] && [ "$fault" != "$FAULT_FILTER" ]; then continue; fi
  total=$((total + 1))
  ts=$(date +%s)
  rm -f "$RES_JSON"
  if [ "$fault" = "Intermittent" ]; then
    # 间歇接线冒烟：只验证外部进程内确实同时出现了「落地」与「跳过」两类周期（严格比例规律由 --faultmatrix 精确序列判定）
    out=$("$EXE" --selftest --seconds "${MATRIX_INTERMITTENT_SECONDS:-4}" --fixed-mib "$FIXED_MIB" --chunk 64 --pattern "$pattern" --inject-error --inject-fault "$fault" --skip-sysinfo --result-json "$RES_JSON" 2>&1)
  else
    out=$("$EXE" --selftest --seconds 5 --fixed-mib "$FIXED_MIB" --chunk 64 --pattern "$pattern" --inject-error --inject-fault "$fault" --skip-sysinfo --stop-on-first-error --result-json "$RES_JSON" 2>&1)
  fi
  rc=$?
  cell=$(( $(date +%s) - ts ))
  vals=$(python -c "$PY_PARSE" "$RES_JSON" 2>/dev/null)
  jrc=1; jpass=0; n=0; applied=0; skipped=0
  read -r jrc jpass n applied skipped <<< "${vals:-1 0 0 0 0}"

  ok=0
  if [ "$fault" = "Intermittent" ]; then
    if [ "$rc" -eq 0 ] && [ "$jrc" -eq 0 ] && [ "$jpass" -eq 1 ] && [ "$n" -gt 0 ] && [ "$applied" -gt 0 ] && [ "$skipped" -gt 0 ]; then ok=1; fi
  else
    if [ "$rc" -eq 0 ] && [ "$jrc" -eq 0 ] && [ "$jpass" -eq 1 ] && [ "$n" -gt 0 ]; then ok=1; fi
  fi

  if [ "$ok" -eq 1 ]; then
    pass=$((pass + 1))
    if [ "$fault" = "Intermittent" ]; then
      echo "ok   $fault  $pattern  ${cell}s  errors=$n applied=$applied skipped=$skipped（接线冒烟）"
    else
      echo "ok   $fault  $pattern  ${cell}s  errors=$n（检出即停退出码一致）"
    fi
  else
    echo "FAIL $fault/$pattern exit=$rc jsonExit=$jrc passed=$jpass errors=$n applied=$applied skipped=$skipped"
    echo "$out" | tail -5
  fi
done

elapsed=$(( $(date +%s) - t0 ))
if [ "$pass" -eq "$total" ]; then
  echo "[matrix] PASS $pass/$total（外部进程契约矩阵，固定 ${FIXED_MIB} MiB） ${elapsed}s"
  exit 0
fi
echo "[matrix] FAIL：通过 $pass/$total（失败 $(( total - pass )) 格）"
exit 1
