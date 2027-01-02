# verify.ps1 —— 本地一键自检（对应 CI 的 build-and-selftest + 矩阵门控）
#
# 为什么需要：MAINTENANCE §4 列了手敲命令，容易漏、容易跳过，
# 而且 --arena-guard / --stop-on-first-error 这些新自检只进了 CI 没进本地。
# 本脚本覆盖 CI build-and-selftest 的全部检查项，让「本地绿」≈「CI 绿」。
#
# 从 CI 迁移过来的三条经验：
#   1. 检出即停：矩阵用 --stop-on-first-error，本机约 30s。
#   2. 门控：只在本轮改动涉及检测力时跑矩阵。SENSITIVE 正则直接从 scripts/should-run-matrix.sh
#      提取，本地与 CI 不再各写一份导致分叉；本地看工作树 + 暂存区 + 未跟踪未忽略文件。
#   3. 跳过≠通过：跳过矩阵时显式打一行，不让人误以为跑过了。
# 不迁移的：并行拆 job——那是跨 runner 的做法，同机并行已证实让吞吐数字失真。
#
# 用法：pwsh -NoProfile -File scripts/verify.ps1 [-Full] [-NoMatrix] [-NoBuild] [-BaseSha <sha> -HeadSha <sha>]
#   -Full     无视门控，强制跑矩阵（对应 CI 的 workflow_dispatch + force_matrix）
#   -NoMatrix 跳过矩阵（只跑 14 项：12 条 CLI 自检 + dotnet test + BOM 守卫）
#   -NoBuild  跳过构建（刚 build 过时用）
# 退出码：0 全过；2 有失败；3 构建失败
param(
  [switch]$Full,
  [switch]$NoMatrix,
  [switch]$NoBuild,
  [string]$BaseSha = '',
  [string]$HeadSha = ''
)

$ErrorActionPreference = 'Continue'
$root = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $root 'MemStress.exe'
$fail = 0
$t0 = [Diagnostics.Stopwatch]::StartNew()

# MemStress.exe 是 WinExe（GUI 子系统），用 & 调用启动后不等待就返回，$LASTEXITCODE 拿到的是
# 上一个命令的。必须用 Process 启动并取真实退出码；同时异步读取 stdout/stderr 防止管道缓冲塞满死锁，
# 并加 120s 墙钟超时，超时杀进程并记失败，绝不让 verify.ps1 无限挂起。
function RunExe([string[]]$ArgList) {
  $psi = New-Object System.Diagnostics.ProcessStartInfo
  $psi.FileName = $exe
  $psi.Arguments = (($ArgList | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }) -join ' ')
  $psi.UseShellExecute = $false; $psi.CreateNoWindow = $true
  $psi.RedirectStandardOutput = $true; $psi.RedirectStandardError = $true
  $psi.StandardOutputEncoding = [Text.Encoding]::UTF8; $psi.StandardErrorEncoding = [Text.Encoding]::UTF8
  $p = [System.Diagnostics.Process]::Start($psi)
  try {
    $to = $p.StandardOutput.ReadToEndAsync()
    $te = $p.StandardError.ReadToEndAsync()
    if (-not $p.WaitForExit(120000)) {
      try { $p.Kill() } catch {}
      try { $p.WaitForExit(5000) | Out-Null } catch {}
      $txt = ''
      try { [System.Threading.Tasks.Task]::WaitAll(@($to, $te), 5000) | Out-Null; $txt = $to.Result + $te.Result } catch {}
      return [pscustomobject]@{ Code = 2; Text = ("自检超过 120s 未退出，已强制终止进程。`n" + $txt) }
    }
    $outText = $to.GetAwaiter().GetResult()
    $errText = $te.GetAwaiter().GetResult()
    return [pscustomobject]@{ Code = $p.ExitCode; Text = ($outText + $errText) }
  } finally {
    $p.Dispose()
  }
}

function Step([string]$Name, [scriptblock]$Body) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  $r = & $Body
  # $Body 返回 int（外部命令/脚本的退出码）或 RunExe 的对象
  $code = if ($r -is [int]) { $r } else { $r.Code }
  $out = if ($r -is [int]) { '' } else { $r.Text }
  $sw.Stop()
  $ok = ($code -eq 0)
  $tag = if ($ok) { 'ok  ' } else { 'FAIL' }
  Write-Output ('{0} {1,-32} {2,6:N2}s' -f $tag, $Name, $sw.Elapsed.TotalSeconds)
  if (-not $ok) {
    Write-Output ($out -split '\r?\n' | Select-Object -Last 8 | ForEach-Object { '       ' + $_ })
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

# ---------- 2. 14 项自检/测试/BOM（12 条 CLI，含 CI 的 8 条 + 本地额外 4 条；另加 dotnet test 与 BOM 守卫） ----------
$common = @('--selftest','--seconds','5','--percent','0.04','--chunk','64','--skip-sysinfo')
Step '自检 5s'                   { RunExe $common }
Step '报错链路 --inject-error'   { RunExe ($common + '--inject-error') }
Step '检出即停 --stop-on-first'  { RunExe ($common + '--inject-error','--stop-on-first-error') }
Step '外部工具编排'              { RunExe '--toolselftest' }
Step 'WHEA 解析'                 { RunExe '--wheaselftest' }
Step '工具发现'                  { RunExe '--toolscan' }
Step 'y-cruncher 日志解析'      { RunExe '--yctailtest' }
Step 'CSV 转义 + 日志降级'      { RunExe '--p0test' }
Step '语言包一致性'              { RunExe '--langpacktest' }
Step '逐段注入 --segmenttest'    { RunExe '--segmenttest' }
Step '块大小算法'                { RunExe '--chunksizingtest' }
Step '块大小契约 --arena-guard'  { RunExe '--arena-guard' }
Step 'xUnit 单元测试'            {
  $o = & dotnet test (Join-Path $root 'tests/MemStress.Tests/MemStress.Tests.csproj') --nologo -v q 2>&1 | Out-String
  [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
}
Step '英文启动偏好单测冒烟'      {
  $o = & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'check-en-start.ps1') 2>&1 | Out-String
  [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
}
Step 'BOM 守卫 check-bom'        {
  $o = & pwsh -NoProfile -File (Join-Path $PSScriptRoot 'check-bom.ps1') 2>&1 | Out-String
  [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
}

# ---------- 3. 矩阵门控（看工作树 + 暂存区 + 未跟踪未忽略文件） ----------
$runMatrix = $true
$reason = ''
if ($NoMatrix) {
  $runMatrix = $false; $reason = '-NoMatrix'
} elseif (-not $Full) {
  # SENSITIVE 正则从 scripts/should-run-matrix.sh 实时提取，保证本地与 CI 永不各自维护分叉；
  # 提取失败时回退内置副本并打印显式警告。
  $sensitive = ''
  $gateSh = Join-Path $root 'scripts/should-run-matrix.sh'
  if (Test-Path -LiteralPath $gateSh) {
    $m = [regex]::Match([IO.File]::ReadAllText($gateSh), "SENSITIVE='([^']+)'")
    if ($m.Success) { $sensitive = $m.Groups[1].Value }
  }
  if ([string]::IsNullOrWhiteSpace($sensitive)) {
    Write-Output 'WARN 未能从 scripts/should-run-matrix.sh 提取 SENSITIVE，回退内置正则'
    $sensitive = '^(src/MemStress/Core/(EngineCore[^/]*|EngineStateMachine|ErrorLedger|StressEngine|Patterns|FaultKind|TestOptions|MemoryArena|MemoryError|Native|LogWriter|ErrorDistribution)\.cs|src/MemStress/SelfTest(\.cs|\.Usage\.cs)|src/MemStress/MemStress\.csproj|scripts/(matrix-test\.sh|should-run-matrix\.sh)|\.github/workflows/ci\.yml)$'
  }
  Push-Location $root
  try {
    if ($BaseSha -and $HeadSha) {
      # pre-push 传入的真实推送区间：与云端 CI 的 BASE..HEAD 口径完全一致（不再退化成看工作树/HEAD~1）。
      # diff 失败时保持 $changed 为空，下面走「无法判断范围，保守全跑」的 fail-closed 分支。
      $diffOut = @(git -c core.quotePath=false diff --name-only $BaseSha $HeadSha 2>$null)
      if ($LASTEXITCODE -eq 0) {
        $changed = @($diffOut | Where-Object { $_ })
      } else {
        $changed = @()
      }
    } else {
    $porcelain = @(git -c core.quotePath=false status --porcelain | ForEach-Object {
      $line = $_.ToString()
      if ($line.Length -gt 3) {
        $p = $line.Substring(3)
        if ($p.Contains(' -> ')) { $p = ($p -split ' -> ')[-1] }
        $p.Trim('"')
      }
    })
    $untracked = @(git -c core.quotePath=false ls-files --others --exclude-standard)
    $changed = @($porcelain + $untracked | Where-Object { $_ -and -not $_.StartsWith('tmp/') -and -not $_.StartsWith('logs/') } | Sort-Object -Unique)
    # 工作树干净时看最近一次提交，刚 commit 完还没 push 的场景也能覆盖
    if (-not $changed) { $changed = @(git -c core.quotePath=false diff --name-only HEAD~1 HEAD 2>$null) }
    }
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
    try { Step '故障注入矩阵（64 格：63 确定性 + 1 间歇）' { & $bash scripts/matrix-test.sh | Out-Host; $LASTEXITCODE } }
    finally { Pop-Location }
  } else {
    Write-Output 'FAIL 故障注入矩阵              找不到 Git Bash，无法跑 scripts/matrix-test.sh'
    $fail++
  }
} else {
  Write-Output ('     矩阵门控：跳过 —— ' + $reason)
  Write-Output '     跳过不等于通过：检测力在本改动上未经校验。要校验用 -Full。'
}

# ---------- 4. 发行包 5 文件中英文隔离冒烟（与云端新版 CI 最后一步一致；放在矩阵后避免覆盖被测 exe） ----------
Step '发行包 5 文件 zip 中英文冒烟' {
  $o = & pwsh -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot 'release-smoke.ps1') 2>&1 | Out-String
  [pscustomobject]@{ Code = $LASTEXITCODE; Text = $o }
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