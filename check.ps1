<#
.SYNOPSIS
    Сборка и тесты c4gen. В check.log — только ошибки сборки и упавшие тесты: его и присылать.

.EXAMPLE
    ./check.ps1                       # сборка и все тесты
    ./check.ps1 -Filter RegistryTests # тесты, в полном имени которых есть RegistryTests
    ./check.ps1 -NoTest               # только сборка
#>
param(
    [string]$Filter = "",
    [switch]$NoTest
)

# Вывод dotnet test разбирается по английским словам (Failed, Passed): на русской системе он выходит
# по-русски («Не пройден»), и упавший тест не находится. Просим английский; русские слова — запасной разбор ниже.
$env:DOTNET_CLI_UI_LANGUAGE = 'en'
$env:VSLANG = '1033'
$env:PreferredUILang = 'en-US'

$root = $PSScriptRoot
$solution = Join-Path $root 'Tools.C4Gen.slnx'
$log = Join-Path $root 'check.log'
$prefix = [regex]::Escape($root.TrimEnd('\', '/')) + '[\\/]'
$out = [System.Collections.Generic.List[string]]::new()
$out.Add("c4gen check — $(Get-Date -Format 'yyyy-MM-dd HH:mm')")

function Short([string]$line) {
    # пути от корня репозитория, без хвоста «[...\Проект.csproj]»
    ($line -replace $prefix, '') -replace '\s+\[[^\]]+proj(::TargetFramework=[^\]]+)?\]\s*$', ''
}

# ---------------------------------------------------------------- сборка
$build = & dotnet build $solution -nologo -v:q '-clp:ErrorsOnly;NoSummary' 2>&1 | ForEach-Object { "$_" }
$buildOk = $LASTEXITCODE -eq 0
$errors = @($build | Where-Object { $_ -match ': error ' } | ForEach-Object { Short $_ } | Sort-Object -Unique)

$out.Add('')
if ($buildOk) {
    $out.Add('СБОРКА: ок')
} else {
    $out.Add("СБОРКА: ошибок — $($errors.Count)")
    if ($errors.Count -gt 0) { $errors | ForEach-Object { $out.Add($_) } }
    else { $build | Select-Object -Last 30 | ForEach-Object { $out.Add((Short $_)) } }   # restore, SDK и т. п.
}

# ---------------------------------------------------------------- тесты
$testOk = $true
if ($buildOk -and -not $NoTest) {
    $testArgs = @('test', $solution, '--no-build', '--nologo', '--logger', 'console;verbosity=normal')
    if ($Filter) {
        $expr = if ($Filter -match '[=~]') { $Filter } else { "FullyQualifiedName~$Filter" }
        $testArgs += @('--filter', $expr)
    }
    $test = & dotnet @testArgs 2>&1 | ForEach-Object { "$_" }
    $testOk = $LASTEXITCODE -eq 0

    # упавший тест: сообщение целиком, из стека — до трёх кадров своего кода
    $failed = [System.Collections.Generic.List[string]]::new()
    $inFail = $false
    $frames = 0
    foreach ($line in $test) {
        if ($line -match '^\s*(?:Failed|Не пройден)\s+(\S.*?)\s+\[[^\]]*\]\s*$') {
            $inFail = $true; $frames = 0
            $failed.Add(''); $failed.Add("FAILED $($Matches[1])")
            continue
        }
        if ($line -match '^\s*(Passed|Skipped|Пройден|Пропущен)\s+\S' -or $line -match '^(Failed|Passed)!\s' -or $line -match '^\s*(Total tests|Всего тестов):') { $inFail = $false }
        if (-not $inFail) { continue }
        if ($line -match '^\s+(at|в) ') {
            if ($line -match 'Tools\.C4Gen' -and $frames -lt 3) { $failed.Add('    ' + (Short $line.Trim())); $frames++ }
            continue
        }
        if ($line.Trim()) { $failed.Add('  ' + $line.Trim()) }
    }
    $summary = @($test | Where-Object { $_ -match '^(Failed|Passed)!\s' -or $_ -match '^\s*(Total tests|Всего тестов|Не пройдено|Пройдено|Failed|Passed):' })

    $out.Add('')
    $out.Add($(if ($testOk) { 'ТЕСТЫ: ок' } else { 'ТЕСТЫ: есть упавшие' }) + $(if ($Filter) { " (фильтр: $Filter)" } else { '' }))
    $summary | ForEach-Object { $out.Add($_.Trim()) }
    if ($failed.Count -gt 0) { $failed | ForEach-Object { $out.Add($_) } }
    elseif (-not $testOk) { $test | Select-Object -Last 40 | ForEach-Object { $out.Add((Short $_)) } }   # упал сам прогон
}

$out | Out-File -FilePath $log -Encoding utf8
$out | ForEach-Object { Write-Host $_ }
Write-Host ''
Write-Host "Записано: $log"
if ($buildOk -and $testOk) { exit 0 } else { exit 1 }
