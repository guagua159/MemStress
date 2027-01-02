#requires -Version 5.1
<#
  CI 单测执行与防挂死看门狗（本地与云端共用同一条命令）：
  1) 给 VSTest 加 --blame-hang：测试内部卡住超过 -HangSeconds 秒时，VSTest 生成 Sequence.xml 与挂起 dump 并终止 testhost。
  2) 外层进程看门狗覆盖 --blame-hang 管不到的卡死点（NuGet 还原、MSBuild 节点、testhost 测完后不退等）：
     超时后打印 dotnet/testhost/MSBuild 进程快照与 Sequence.xml 末尾，并强杀测试进程树，让步骤带证据失败而非干等超时。
#>
param(
    [int]$TimeoutSeconds = 240,
    [int]$HangSeconds = 45
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$resultsDir = Join-Path $root 'artifacts/test-results'
New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null

$args = @(
    'test', 'tests/MemStress.Tests/MemStress.Tests.csproj',
    '--logger', 'console;verbosity=normal',
    '--logger', 'trx;LogFileName=test-results.trx',
    '--results-directory', $resultsDir,
    '--nologo',
    '--blame-hang', "--blame-hang-timeout", "${HangSeconds}s"
)

Write-Host "[watchdog] 启动单测（blame-hang=${HangSeconds}s, 外层看门狗=${TimeoutSeconds}s）"
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = 'dotnet'
$psi.Arguments = ($args -join ' ')
$psi.WorkingDirectory = $root
$psi.UseShellExecute = $false
$proc = [System.Diagnostics.Process]::Start($psi)
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$nextBeat = 30

while (-not $proc.HasExited) {
    Start-Sleep -Seconds 2
    if ($sw.Elapsed.TotalSeconds -ge $nextBeat) {
        Write-Host ("[watchdog] 单测仍在运行：{0:N0}s（testhost/子进程心跳）" -f $sw.Elapsed.TotalSeconds)
        $nextBeat += 30
    }
    if ($sw.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
        Write-Host ("::error::单测外层看门狗超时（{0}s）：打印进程快照与测试序列后强制结束" -f $TimeoutSeconds)
        Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='testhost.exe' OR Name='MSBuild.exe' OR Name='VBCSCompiler.exe'" |
            Where-Object { $_.CommandLine -match 'testhost|MemStress|MSBuild|VBCSCompiler' } |
            ForEach-Object { Write-Host ("PID={0} PPID={1} Created={2} Name={3}`n  CMD={4}" -f $_.ProcessId, $_.ParentProcessId, $_.CreationDate, $_.Name, $_.CommandLine) }
        Get-ChildItem -Path $root -Recurse -Filter 'Sequence.xml' -ErrorAction SilentlyContinue | ForEach-Object {
            Write-Host ("=== Sequence.xml: {0} ===" -f $_.FullName)
            Get-Content $_.FullName | Select-Object -Last 30
        }
        & taskkill /PID $proc.Id /T /F 2>$null
        Get-Process -Name testhost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
        exit 124
    }
}

$proc.WaitForExit()
$rc = $proc.ExitCode
Write-Host ("[watchdog] 单测进程退出：rc={0}，总耗时 {1:N1}s" -f $rc, $sw.Elapsed.TotalSeconds)
if ($rc -ne 0) {
    Get-ChildItem -Path $root -Recurse -Filter 'Sequence.xml' -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host ("=== Blame-Hang Sequence.xml: {0} ===" -f $_.FullName)
        Get-Content $_.FullName | Select-Object -Last 30
    }
    $dumps = Get-ChildItem -Path $root -Recurse -Include '*.dmp' -ErrorAction SilentlyContinue
    foreach ($d in $dumps) { Write-Host ("挂起转储文件: {0} ({1:N0} bytes)" -f $d.FullName, $d.Length) }
}
exit $rc
