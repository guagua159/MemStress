#requires -Version 5.1
<#
  CI 单测执行与防挂死看门狗（本地与云端共用同一条命令）：
  1) 给 VSTest 加 --blame-hang：测试内部卡住超过 -HangSeconds 秒时，VSTest 生成 Sequence.xml 与挂起 dump 并终止 testhost。
  2) 外层进程看门狗覆盖测试体外的卡死点（NuGet 还原、MSBuild 节点、testhost 测完后不退等）。
  3) dotnet test 的 stdout/stderr 经管道重定向由本脚本读入临时文件、结束后回放：
     防止任何漏杀的测试孙进程（如 ping）继承并占住 runner 的 stdout 管道写端，
     导致脚本已全部退出而 runner 永远等不到管道 EOF、步骤一直卡在 in_progress。
#>
param(
    [int]$TimeoutSeconds = 240,
    [int]$HangSeconds = 45
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$resultsDir = Join-Path $root 'artifacts/test-results'
New-Item -ItemType Directory -Force -Path $resultsDir | Out-Null
$outTmp = Join-Path ([System.IO.Path]::GetTempPath()) ("memstress-ut-out-" + [guid]::NewGuid().ToString('N') + ".log")
$errTmp = Join-Path ([System.IO.Path]::GetTempPath()) ("memstress-ut-err-" + [guid]::NewGuid().ToString('N') + ".log")

function Write-ChildLogs {
    foreach ($f in @($outTmp, $errTmp)) {
        if (Test-Path $f) {
            $bytes = [System.IO.File]::ReadAllBytes($f)
            if ($bytes.Length -gt 0) {
                $strictUtf8 = New-Object System.Text.UTF8Encoding($false, $true)
                try { $text = $strictUtf8.GetString($bytes) } catch { $text = [System.Text.Encoding]::Default.GetString($bytes) }
                Write-Output $text
            }
        }
    }
}

function Clear-OrphanTestPing {
    try {
        Get-CimInstance Win32_Process -Filter "Name='ping.exe'" -ErrorAction SilentlyContinue |
            Where-Object { $_.CommandLine -match '127\.0\.0\.1' } |
            ForEach-Object { Stop-Process -Id $_.ProcessId -Force -ErrorAction SilentlyContinue }
    } catch { }
}

$args = @(
    'test', 'tests/MemStress.Tests/MemStress.Tests.csproj',
    '--logger', 'console;verbosity=normal',
    '--logger', 'trx;LogFileName=test-results.trx',
    '--results-directory', $resultsDir,
    '--nologo',
    '--blame-hang', '--blame-hang-timeout', "${HangSeconds}s"
)

Write-Host "[watchdog] 启动单测（blame-hang=${HangSeconds}s, 外层看门狗=${TimeoutSeconds}s）"
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = 'dotnet'
$psi.Arguments = ($args -join ' ')
$psi.WorkingDirectory = $root
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true

$outFs = New-Object System.IO.FileStream($outTmp, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 8192, [System.IO.FileOptions]::Asynchronous)
$errFs = New-Object System.IO.FileStream($errTmp, [System.IO.FileMode]::Create, [System.IO.FileAccess]::Write, [System.IO.FileShare]::ReadWrite, 8192, [System.IO.FileOptions]::Asynchronous)

$proc = [System.Diagnostics.Process]::Start($psi)
$copyOut = $proc.StandardOutput.BaseStream.CopyToAsync($outFs)
$copyErr = $proc.StandardError.BaseStream.CopyToAsync($errFs)
$sw = [System.Diagnostics.Stopwatch]::StartNew()
$nextBeat = 30

try {
    while (-not $proc.HasExited) {
        Start-Sleep -Seconds 2
        if ($sw.Elapsed.TotalSeconds -ge $nextBeat) {
            Write-Host ("[watchdog] 单测仍在运行：{0:N0}s（心跳）" -f $sw.Elapsed.TotalSeconds)
            $nextBeat += 30
        }
        if ($sw.Elapsed.TotalSeconds -ge $TimeoutSeconds) {
            Write-Host ("::error::单测外层看门狗超时（{0}s）：打印进程快照后强制结束" -f $TimeoutSeconds)
            Get-CimInstance Win32_Process -Filter "Name='dotnet.exe' OR Name='testhost.exe' OR Name='MSBuild.exe' OR Name='VBCSCompiler.exe'" |
                Where-Object { $_.CommandLine -match 'testhost|MemStress|MSBuild|VBCSCompiler' } |
                ForEach-Object { Write-Host ("PID={0} PPID={1} Created={2} Name={3}`n  CMD={4}" -f $_.ProcessId, $_.ParentProcessId, $_.CreationDate, $_.Name, $_.CommandLine) }
            Get-ChildItem -Path $resultsDir -Recurse -Filter 'Sequence.xml' -ErrorAction SilentlyContinue | ForEach-Object {
                Write-Host ("=== Sequence.xml: {0} ===" -f $_.FullName)
                Get-Content $_.FullName -Tail 30
            }
            & taskkill /PID $proc.Id /T /F 2>$null
            Get-Process -Name testhost -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
            exit 124
        }
    }

    $proc.WaitForExit()
    try { $copyOut.Wait(10000) } catch { }
    try { $copyErr.Wait(10000) } catch { }
} finally {
    $outFs.Dispose()
    $errFs.Dispose()
    Write-ChildLogs
    Clear-OrphanTestPing
    Remove-Item $outTmp, $errTmp -Force -ErrorAction SilentlyContinue
}

$rc = $proc.ExitCode
Write-Host ("[watchdog] 单测进程退出：rc={0}，总耗时 {1:N1}s" -f $rc, $sw.Elapsed.TotalSeconds)
if ($rc -ne 0) {
    Get-ChildItem -Path $resultsDir -Recurse -Filter 'Sequence.xml' -ErrorAction SilentlyContinue | ForEach-Object {
        Write-Host ("=== Blame-Hang Sequence.xml: {0} ===" -f $_.FullName)
        Get-Content $_.FullName -Tail 30
    }
}
exit $rc
