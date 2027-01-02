# 英文启动偏好快速自测：临时向测试输出目录写入 ui-lang.txt=en，模拟英文手动偏好启动进程跑测试，
# 结束后无论成败都恢复原 ui-lang.txt（若原本没有则删除）。
# 只筛 LocalizationEnglishTests：该类每个用例都显式设置并还原语言，对启动语言环境无污染假设；
# 而 WheaPullTests / TopologyTests 等老测试默认断言启动为中文，不在英文启动筛选里跑。
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8

$root = Split-Path $PSScriptRoot -Parent
$binRoot = Join-Path $root 'tests/MemStress.Tests/bin/Debug'
$dll = Get-ChildItem -LiteralPath $binRoot -Filter 'MemStress.Tests.dll' -Recurse | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $dll) { throw "找不到测试程序集（请先运行 dotnet test 完成一次构建）：$binRoot" }

$pref = Join-Path $dll.DirectoryName 'ui-lang.txt'
$hadPref = Test-Path -LiteralPath $pref
$bak = if ($hadPref) { [IO.File]::ReadAllBytes($pref) } else { $null }

try {
    [IO.File]::WriteAllText($pref, 'en', [Text.UTF8Encoding]::new($false))
    Write-Output "[en-start] 临时写入 $pref = en，按英文启动跑 LocalizationEnglishTests..."
    & dotnet test (Join-Path $root 'tests/MemStress.Tests/MemStress.Tests.csproj') --no-build --nologo -v q `
        --filter 'FullyQualifiedName~LocalizationEnglishTests' 2>&1 | ForEach-Object { Write-Output $_ }
    $code = $LASTEXITCODE
    if ($code -ne 0) { throw "[en-start] 英文启动偏好下测试失败（exit=$code）" }
    Write-Output '[en-start] PASS 英文启动偏好（ui-lang.txt=en）下测试全部通过'
} finally {
    if ($hadPref) { [IO.File]::WriteAllBytes($pref, $bak) }
    elseif (Test-Path -LiteralPath $pref) { Remove-Item -LiteralPath $pref -Force -ErrorAction SilentlyContinue }
}
