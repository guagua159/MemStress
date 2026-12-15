# verify.ps1 —— 本地一键自检（对应 CI 的 build-and-selftest + 矩阵门控）
#
# 为什么需要：MAINTENANCE §4 列了 9 条手敲命令，容易漏、容易跳过，
# 而且 --arena-guard / --stop-on-first-error 这些新自检只进了 CI 没进本地。
# 本脚本与 .github/workflows/ci.yml 做同一组检查，让「本地绿」≈「CI 绿」。
#
# 从 CI 迁移过来的三条经验：
#   1. 检出即停：矩阵用 --stop-on-first-error，本机 31s（修前 143s，没人愿意本地跑）。
#   2. 门控：只在本轮改动涉及检测力时跑矩阵。与 CI 的区别——CI 看 BASE..HEAD
#      提交范围，本地看工作树 + 暂存区（还没提交的东西），二者用同一个 SENSITIVE 正则。
#   3. 跳过≠通过：跳过矩阵时显式打一行，不让人误以为跑过了。
# 不迁移的：并行拆 job——那是跨 runner 的做法，同机并行已证实让吞吐数字失真。
#
# 用法：powershell -File scripts/verify.ps1 [-Full] [-NoMatrix] [-NoBuild]
#   -Full     无视门控，强制跑矩阵（对应 CI 的 workflow_dispatch + force_matrix）
#   -NoMatrix 跳过矩阵（只跑 13 项自检，~18s）
#   -NoBuild  跳过构建（刚 build 过时用）
# 退出码：0 全过；2 有失败；3 构建失败
param(
  [switch]$Full,
  [switch]$NoMatrix,
  [switch]$NoBuild
)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'MemStress.exe'
$fail = 0
$t0 = [Diagnostics.Stopwatch]::StartNew()

# MemStress.exe 是 WinExe（GUI 子系统），用 & 调用启动后不等待就返回，$LASTEXITCODE 拿到的是
# 上一个命令的——全部显示 0.01s 且 exit=0，全是假的。必须 Start-Process -Wait -PassThru 取真实退出码。
function RunExe([string[]]$ArgList) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $exe; $psi.Arguments = ($ArgList -join ' ')
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8; $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $p = [System.Diagnostics.Process]::Start($psi)
  $t = $p.StandardOutput.ReadToEnd(); $e = $p.StandardError.ReadToEnd(); $p.WaitForExit()
  return [pscustomobject]@{ Code = $p.ExitCode; Text = ($t + $e) }
}

function Step([string]$Name, [scriptblock]$Body) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $r = & $Body
  # $Body 返回 int（bash 脚本的 $LASTEXITCODE）或 RunExe 的对象
  $code = if ($r -is [int]) { $r } else { $r.Code }
  $out = if ($r -is [int]) { '' } else { $r.Text }
  $sw.Stop()
  $ok = ($code -eq 0)
  $tag = if ($ok) { 'ok  ' } else { 'FAIL' }
  Write-Output ('{0} {1,-32} {2,6:N2}s' -f $tag, $Name, $sw.Elapsed.TotalSeconds)
  if (-not $ok) {
    Write-Output ($out -split '\r?\n' | Select-Object -Last 6 | ForEach-Object { '       ' + $_ })
    $script:fail++
  }
}

Write-Output 'MemStress 本地自检'

# ---------- 1. 构建 ----------
if (-not $NoBuild) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $b = dotnet build (Join-Path $root 'src/MemStress/MemStress.csproj') -v q --nologo 2>&1 | Out-String
  $sw.Stop()
  $code = $LASTEXITCODE
  $warn = if ($b -match '(\d+) 个警告') { $Matches[1] } else { '?' }
  $tag = if ($code -eq 0) { 'ok  ' } else { 'FAIL' }
  Write-Output ('{0} {1,-32} {2,6:N2}s  警告={3}' -f $tag, 'dotnet build', $sw.Elapsed.TotalSeconds, $warn)
  if ($code -ne 0) { Write-Output $b; exit 3 }
}

# ---------- 2. 13 项自检（对应 CI 的 8 步 + 新增 5 项） ----------
$common = @('--selftest','--seconds','5','--percent','0.04','--chunk','64','--skip-sysinfo')
Step '自检 5s'                   { RunExe $common }
Step '报错链路 --inject-error'   { RunExe ($common + '--inject-error') }
Step '检出即停 --stop-on-first'  { RunExe ($common + '--inject-error','--stop-on-first-error') }
Step '外部工具编排'              { RunExe '--toolselftest' }
Step 'WHEA 解析'                 { RunExe '--wheaselftest' }
Step '工具发现'                  { RunExe '--toolscan' }
Step 'y-cruncher 日志解析'      { RunExe '--yctailtest' }
Step 'CSV 转义 + 日志降级'      { RunExe '--p0test' }
Step '逐段注入 --segmenttest'    { RunExe '--segmenttest' }
Step '块大小算法'                { RunExe '--chunksizingtest' }
Step '块大小契约 --arena-guard'  { RunExe '--arena-guard' }

# ---------- 3. 矩阵门控（看工作树 + 暂存区，不是提交范围） ----------
$runMatrix = $true
$reason = ''
if ($NoMatrix) {
  $runMatrix = $false; $reason = '-NoMatrix'
} elseif (-not $Full) {
  # 与 scripts/should-run-matrix.sh 的 SENSITIVE 保持一致。改一处必须改另一处。
  # 本地多看一层：git status --porcelain 连未跟踪的新文件也列出来（CI 的 diff 不含未跟踪）。
  $sensitive = '^(src/MemStress/Core/(StressEngine[^/]*|Patterns|TestOptions|MemoryArena|Native|LogWriter|MemoryError)\.cs|src/MemStress/SelfTest(\.cs|\.Usage\.cs)|src/MemStress/MemStress\.csproj|scripts/matrix-test\.sh|\.github/workflows/ci\.yml)$'
  Push-Location $root
  try {
    $changed = (git status --porcelain) | ForEach-Object { ($_ -replace '^..\s+','').Trim('"') }
    # 工作树干净时看最近一次提交，刚 commit 完还没 push 的场景也能覆盖
    if (-not $changed) { $changed = (git diff --name-only HEAD~1 HEAD) }
  } finally { Pop-Location }
  $hits = @($changed | Where-Object { $_ -match $sensitive })
  if ($hits.Count -gt 0) {
    $reason = '命中检测力相关文件：' + ($hits -join ' ')
  } elseif ($changed) {
    $runMatrix = $false; $reason = '改动不涉及检测力（' + $changed.Count + ' 个文件）'
  } else {
    $reason = '无法判断改动范围（无提交历史且工作树干净），保守全跑'
  }
} else { $reason = '-Full 强制' }

if ($runMatrix) {
  Write-Output ('     矩阵门控：跑  —— ' + $reason)
  $bash = @('C:\Program Files\Git\bin\bash.exe', 'C:\Program Files (x86)\Git\bin\bash.exe') | Where-Object { Test-Path $_ } | Select-Object -First 1
  if ($bash) {
    Push-Location $root
    try { Step '63 格故障注入矩阵' { & $bash scripts/matrix-test.sh | Out-Host; $LASTEXITCODE } }
    finally { Pop-Location }
  } else {
    Write-Output 'FAIL 63 格故障注入矩阵        找不到 Git Bash，无法跑 scripts/matrix-test.sh'
    $fail++
  }
} else {
  Write-Output ('     矩阵门控：跳过 —— ' + $reason)
  Write-Output '     跳过不等于通过：检测力在本改动上未经校验。要校验用 -Full。'
}

# ---------- 汇总 ----------
$t0.Stop()
Write-Output ''
if ($fail -eq 0) {
  Write-Output ('[verify] PASS  {0:N1}s' -f $t0.Elapsed.TotalSeconds)
  exit 0
}
Write-Output ('[verify] FAIL  {0} 项失败  {1:N1}s' -f $fail, $t0.Elapsed.TotalSeconds)
exit 2
