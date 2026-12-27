# check-bom.ps1 —— 守住「哪些文件必须带 UTF-8 BOM」这条约定。
#
# 根因：Windows PowerShell 5.1（powershell.exe）读无 BOM 的 UTF-8 脚本时按系统代码页
#（中文机器是 GBK）解码，中文注释里某些多字节序列会被当成引号/括号，整个脚本解析失败。
# PowerShell 7（pwsh）默认 UTF-8 不受影响；但本机与用户机器上双版本并存，且文件管理器
# 右键「使用 PowerShell 运行」走的是 5.1。CI 的 shell: pwsh 是 7，所以 CI 永远抓不到这个错。
#
# 同类坑：app.manifest 的中文注释（MAINTENANCE §5），SxS 读到非 BOM UTF-8 会报
#「并行配置不正确」。.gitattributes 的 working-tree-encoding=UTF-8 对 UTF-8 是 no-op，
# git 不会替我们加 BOM——BOM 是文件内容的一部分，只能靠工具守。
#
# 只检查「Windows 上会被按代码页读」的扩展名：.ps1 .manifest .bat .cmd。
# .cs/.md/.yml/.sh/.json 的消费者全默认 UTF-8，给它们加 BOM 反而有害（bash 首行会报错）。
#
# 非 -Staged 模式检查范围：git 已跟踪文件 + 未跟踪但未忽略文件（新增脚本忘了 git add 也能被本地/CI 抓到；
# 注意 CI 检出不含未跟踪文件，未提交的新增脚本要在本地靠这一段兜底）。
#
# 用法：
#   pwsh -File scripts/check-bom.ps1            只检查，有违规 exit 2（CI 用）
#   pwsh -File scripts/check-bom.ps1 -Fix       发现即修：给工作区文件加 BOM；仅当无未暂存改动时才顺带 git add
#   pwsh -File scripts/check-bom.ps1 -Staged    只查暂存区文件（pre-commit 用，快）
param([switch]$Fix, [switch]$Staged)

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
  $pattern = '\.(ps1|manifest|bat|cmd)$'
  if ($Staged) {
    $files = @(git -c core.quotePath=false diff --cached --name-only --diff-filter=ACMR | Where-Object { $_ -match $pattern })
  } else {
    $tracked = @(git -c core.quotePath=false ls-files | Where-Object { $_ -match $pattern })
    $others = @(git -c core.quotePath=false ls-files --others --exclude-standard | Where-Object { $_ -match $pattern })
    $files = @($tracked + $others | Sort-Object -Unique)
  }
  $bad = @()
  foreach ($f in $files) {
    if ([string]::IsNullOrWhiteSpace($f)) { continue }
    if (-not (Test-Path -LiteralPath $f)) { continue }
    $b = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $f).Path)
    if ($b.Length -eq 0) { continue }
    $hasBom = ($b.Length -ge 3 -and $b[0] -eq 0xEF -and $b[1] -eq 0xBB -and $b[2] -eq 0xBF)
    if ($hasBom) { continue }
    $nonAscii = $false
    foreach ($x in $b) { if ($x -ge 0x80) { $nonAscii = $true; break } }
    if ($nonAscii) { $bad += $f }
  }
  if ($bad.Count -eq 0) { Write-Output '[bom] OK'; exit 0 }

  if ($Fix) {
    foreach ($f in $bad) {
      $b = [IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $f).Path)
      $out = New-Object byte[] ($b.Length + 3)
      $out[0] = 0xEF; $out[1] = 0xBB; $out[2] = 0xBF
      [Array]::Copy($b, 0, $out, 3, $b.Length)
      [IO.File]::WriteAllBytes((Resolve-Path -LiteralPath $f).Path, $out)
      # 只在「工作区相对暂存区没有其它未暂存改动」时才 git add，避免把局部暂存文件里的其它未提交改动一起扫进暂存区。
      git diff --quiet -- $f
      $cleanVsIndex = ($LASTEXITCODE -eq 0)
      if ($Staged -and $cleanVsIndex) {
        git add -- $f | Out-Null
        Write-Output ('[bom] 已加 BOM 并重新暂存：' + $f)
      } elseif ($Staged -and -not $cleanVsIndex) {
        Write-Output ('[bom] 已给工作区加 BOM（该文件存在未暂存改动，未自动 git add，请人工审查后自行 git add）：' + $f)
      } else {
        Write-Output ('[bom] 已给工作区加 BOM（未自动 git add）：' + $f)
      }
    }
    Write-Output ('[bom] FIX 修了 {0} 个文件' -f $bad.Count)
    exit 0
  }

  foreach ($f in $bad) { Write-Output ('[bom] FAIL 含非 ASCII 但无 UTF-8 BOM：' + $f) }
  Write-Output '[bom] 修法：pwsh -File scripts/check-bom.ps1 -Fix'
  exit 2
} finally { Pop-Location }