# 发行包隔离冒烟：模拟用户下载 zip 解压后的真实形态（严格 5 个文件，旁边无任何松散语言包或外部工具）。
# 在 zh 与 en 两种启动偏好下分别运行 --selftest，断言：
#   1. 进程在超时内退出且退出码为 0，stdout 含 [selftest] PASS；
#   2. report.md 生成、非空且不含 !Rpt.xxx! / !Status.xxx! 这类语言键占位符；
#   3. 中文报告包含「结论」，英文报告不含任何汉字（覆盖英文启动与英文报告链路）。
# 全部文件都在系统临时目录操作，脚本结束自清理，不改动仓库里的任何偏好文件。
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path $PSScriptRoot -Parent
Write-Output '[release-smoke] 构建 Release 二进制...'
& dotnet build (Join-Path $root 'src/MemStress/MemStress.csproj') -c Release --nologo -v q
if ($LASTEXITCODE -ne 0) { throw "Release 构建失败（exit=$LASTEXITCODE）" }

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$files = @('MemStress.exe', 'MemStress.dll', 'MemStress.pdb', 'MemStress.deps.json', 'MemStress.runtimeconfig.json')
$work = Join-Path ([IO.Path]::GetTempPath()) ('ms-release-smoke-' + [guid]::NewGuid().ToString('N'))
$sw = [Diagnostics.Stopwatch]::StartNew()

function Invoke-SelfTestSmoke {
    param([string]$Lang, [string]$ExtractDir)

    # 显式写入启动语言偏好，保证在中文或英文 runner 上都能确定性测到对应语言分支
    [IO.File]::WriteAllText((Join-Path $ExtractDir 'ui-lang.txt'), $Lang, [Text.UTF8Encoding]::new($false))

    $psi = [Diagnostics.ProcessStartInfo]::new()
    $psi.FileName = Join-Path $ExtractDir 'MemStress.exe'
    $jsonPath = Join-Path $ExtractDir 'selftest-result.json'
    $psi.Arguments = '--selftest --seconds 2 --percent 0.04 --chunk 64 --skip-sysinfo --result-json "' + $jsonPath + '"'
    $psi.WorkingDirectory = $ExtractDir
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.StandardOutputEncoding = [Text.Encoding]::UTF8
    $psi.StandardErrorEncoding = [Text.Encoding]::UTF8

    $p = [Diagnostics.Process]::new()
    $p.StartInfo = $psi
    $code = -1
    try {
        [void]$p.Start()
        $outTask = $p.StandardOutput.ReadToEndAsync()
        $errTask = $p.StandardError.ReadToEndAsync()
        if (-not $p.WaitForExit(60000)) {
            try { $p.Kill($true) } catch { }
            throw "[$Lang] --selftest 60 秒超时未退出（进程已强杀）"
        }
        $code = $p.ExitCode
        $stdout = $outTask.GetAwaiter().GetResult()
        $stderr = $errTask.GetAwaiter().GetResult()
    } finally {
        $p.Dispose()
    }

    if (-not (Test-Path -LiteralPath $jsonPath)) { throw "[$Lang] 未生成 --result-json 结果文件" }
    $rj = Get-Content -LiteralPath $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
    if ($rj.exitCode -ne 0 -or $rj.passed -ne $true -or [int64]$rj.errors -ne 0 -or $rj.workerFaulted -eq $true) {
        throw "[$Lang] JSON 自检结果不达标：exit=$($rj.exitCode) passed=$($rj.passed) errors=$($rj.errors) workerFaulted=$($rj.workerFaulted)"
    }

    if ($code -ne 0 -or -not $stdout.Contains('[selftest] PASS')) {
        Write-Output $stdout
        Write-Output $stderr
        throw "[$Lang] --selftest 未通过（exit=$code）"
    }

    $logRoot = Join-Path $ExtractDir 'logs'
    $dirs = @(Get-ChildItem -LiteralPath $logRoot -Directory | Where-Object { $_.Name -like '20*-selftest' } | Sort-Object Name -Descending)
    if ($dirs.Count -eq 0) { throw "[$Lang] 未找到 selftest 日志目录" }
    $reportPath = Join-Path $dirs[0].FullName 'report.md'
    if (-not (Test-Path -LiteralPath $reportPath)) { throw "[$Lang] report.md 不存在：$reportPath" }
    $report = [IO.File]::ReadAllText($reportPath, [Text.Encoding]::UTF8)

    if ($report.Length -lt 500) { throw "[$Lang] report.md 异常过短（$($report.Length) 字符）" }
    if ($report -match '![A-Za-z]+\.[A-Za-z.]+!') { throw "[$Lang] report.md 含未解析的语言键占位符：$($Matches[0])" }

    if ($Lang -eq 'en') {
        if ($report -match '[一-鿿]') {
            $badLine = ($report -split "`r?`n" | Where-Object { $_ -match '[一-鿿]' } | Select-Object -First 1)
            throw "英文模式下 report.md 仍含汉字：$badLine"
        }
    } else {
        if (-not $report.Contains('结论')) { throw "中文 report.md 未包含「结论」字段" }
    }

    Write-Output ("[release-smoke] {0} 自检通过：exit=0、无占位键、报告 {1} 字符" -f $Lang, $report.Length)
}

try {
    $stage = Join-Path $work 'stage'
    [void](New-Item -ItemType Directory -Path $stage -Force)
    foreach ($f in $files) {
        Copy-Item -LiteralPath (Join-Path $root $f) -Destination (Join-Path $stage $f)
    }

    $zipPath = Join-Path $work 'MemStress-smoke.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($stage, $zipPath, [IO.Compression.CompressionLevel]::Optimal, $false)

    # 校验 zip 根目录严格 5 个文件、无顶层目录、无多余松散文件
    $zip = [IO.Compression.ZipFile]::OpenRead($zipPath)
    try {
        $names = @($zip.Entries | ForEach-Object { $_.FullName } | Sort-Object)
    } finally { $zip.Dispose() }
    if ($names.Count -ne 5 -or ($names -join ',') -ne (($files | Sort-Object) -join ',')) {
        throw "发行 zip 内容不符预期：$($names -join ', ')"
    }

    foreach ($lang in @('zh', 'en')) {
        $extract = Join-Path $work "run-$lang"
        Expand-Archive -LiteralPath $zipPath -DestinationPath $extract
        Invoke-SelfTestSmoke -Lang $lang -ExtractDir $extract
    }

    $sw.Stop()
    Write-Output ("[release-smoke] PASS 5 文件发行 zip 中英文隔离冒烟通过，耗时 {0:N1}s" -f $sw.Elapsed.TotalSeconds)
} finally {
    if (Test-Path -LiteralPath $work) {
        Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue
    }
}
