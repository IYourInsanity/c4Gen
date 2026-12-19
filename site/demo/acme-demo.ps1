<#
.SYNOPSIS
    Демо c4gen на чистой копии Acme: быстрый старт, explain, сквозной пример с ручной правкой догадки.
    Вывод команд — в консоль (между строками «=== имя»), файлы — в папку -Out.

.DESCRIPTION
    Скрипт ничего не меняет в репозитории: фикстура tests/fixtures/Acme копируется во временную папку.
    Синтетическая правка сквозного примера (адрес history-reader в appsettings Payments) делается только в копии.
    Нужны .NET 10 SDK и PowerShell 7. Для PNG схем — Node.js 20+ и доступ к npm (параметр -Png).

.EXAMPLE
    pwsh ./site/demo/acme-demo.ps1                     # быстрый старт и сквозной пример
    pwsh ./site/demo/acme-demo.ps1 -Png -Out ./artifacts/demo
#>
param(
    [string]$Out = (Join-Path ([IO.Path]::GetTempPath()) 'c4gen-demo'),
    [switch]$Png,
    [string]$LikeC4 = '1.62.0'
)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$cli = Join-Path $root 'src/Tools.C4Gen.Cli'
$dll = Join-Path $cli 'bin/Release/net10.0/c4gen.dll'

function Section([string]$name) { Write-Host ''; Write-Host "=== $name" }

function C4([string[]]$arguments) {
    Write-Host "> c4gen $($arguments -join ' ')"
    & dotnet $dll @arguments
    Write-Host "(код выхода $LASTEXITCODE)"
}

if (Test-Path $Out) { Remove-Item $Out -Recurse -Force }
New-Item -ItemType Directory -Path $Out | Out-Null

Section 'build'
& dotnet build $cli -c Release -nologo -v:q
if ($LASTEXITCODE -ne 0) { throw 'Сборка CLI не прошла' }

# ---------------------------------------------------------------- быстрый старт на чистой копии
$acme = Join-Path $Out 'acme'
Copy-Item (Join-Path $root 'tests/fixtures/Acme') $acme -Recurse

Section 'quick-start: generate'
C4 @($acme)
Section 'quick-start: check'
C4 @('check', $acme)
Section 'quick-start: explain Acme.Payments.Api'
C4 @('explain', 'Acme.Payments.Api', $acme)
Section 'quick-start: explain InternalGateway'
C4 @('explain', 'InternalGateway', $acme)
Section 'quick-start: elements'
C4 @('elements', $acme)
Section 'quick-start: files'
Get-ChildItem (Join-Path $acme 'docs/c4') -Recurse -File |
    Where-Object { $_.FullName -notmatch '[\\/]\.c4gen[\\/]' } |
    ForEach-Object { [IO.Path]::GetRelativePath($acme, $_.FullName).Replace('\', '/') } | Sort-Object
Section 'quick-start: report'
Get-Content (Join-Path $acme 'docs/c4/c4gen-report.md')
Section 'quick-start: containers model'
Get-ChildItem (Join-Path $acme 'docs/c4') -Recurse -Filter 'model.c4' | ForEach-Object {
    Write-Host "--- $([IO.Path]::GetRelativePath($acme, $_.FullName).Replace('\', '/'))"
    Get-Content $_.FullName
}

# ---------------------------------------------------------------- сквозной пример: догадка и ручная правка
$walk = Join-Path $Out 'walkthrough'
Copy-Item (Join-Path $root 'tests/fixtures/Acme') $walk -Recurse
$settings = Join-Path $walk 'src/Services/Payments/Acme.Payments.Api/appsettings.json'
$json = Get-Content $settings -Raw | ConvertFrom-Json
$json.ExternalHttp.Routes | Add-Member -NotePropertyName 'History' -NotePropertyValue ([pscustomobject]@{ Address = 'http://history-reader:8080/api' })
$json | ConvertTo-Json -Depth 10 | Set-Content $settings -Encoding utf8

Section 'walkthrough: appsettings (synthetic)'
Get-Content $settings
Section 'walkthrough: generate 1'
C4 @($walk)
Section 'walkthrough: explain Payments 1'
C4 @('explain', 'Acme.Payments.Api', $walk)
Section 'walkthrough: inferred in report'
Get-Content (Join-Path $walk 'docs/c4/c4gen-report.md')

# ручная правка: адрес history-reader — это сервис History
$configPath = Join-Path $walk 'c4gen.json'
$config = Get-Content $configPath -Raw
$entry = '{ "type": "service", "id": "history", "find": [ { "by": "project", "value": "Acme.History.Api" }, { "by": "section", "path": "**", "value": "*history-reader*" } ] },'
$config = $config.Replace('"elements": [', "`"elements`": [`n    $entry")
Set-Content $configPath $config -Encoding utf8
Section 'walkthrough: c4gen.json elements'
Select-String -Path $configPath -Pattern '"history"|history-reader' | ForEach-Object { $_.Line.Trim() }
Section 'walkthrough: check-config'
C4 @('check-config', $walk)
Section 'walkthrough: generate 2'
C4 @($walk)
Section 'walkthrough: explain Payments 2'
C4 @('explain', 'Acme.Payments.Api', $walk)
Section 'walkthrough: diff'
C4 @('diff', $walk, '--from', 'prev')
Section 'walkthrough: check'
C4 @('check', $walk)

# ---------------------------------------------------------------- неизвестное поле в конфиге: сообщение и код выхода
$bad = Join-Path $Out 'acme-bad-config'
Copy-Item (Join-Path $root 'tests/fixtures/Acme') $bad -Recurse
$badConfig = Join-Path $bad 'c4gen.json'
(Get-Content $badConfig -Raw).Replace('"name": "Acme",', '"name": "Acme", "resources": [],') | Set-Content $badConfig -Encoding utf8
Section 'bad-config: generate'
C4 @($bad)
Section 'bad-config: check-config'
C4 @('check-config', $bad)

# ---------------------------------------------------------------- dotnet tool из локального пакета
Section 'tool: pack and install'
$nupkg = Join-Path $Out 'nupkg'
$tools = Join-Path $Out 'tools'
& dotnet pack $cli -c Release -o $nupkg -nologo -v:q
Write-Host "(pack: код выхода $LASTEXITCODE)"
Get-ChildItem $nupkg | ForEach-Object { $_.Name }
& dotnet tool install Tools.C4Gen --tool-path $tools --add-source $nupkg
Write-Host "(install: код выхода $LASTEXITCODE)"
$tool = Join-Path $tools 'c4gen'
$toolAcme = Join-Path $Out 'acme-tool'
Copy-Item (Join-Path $root 'tests/fixtures/Acme') $toolAcme -Recurse
& $tool analyzers $toolAcme
Write-Host "(analyzers: код выхода $LASTEXITCODE)"
& $tool $toolAcme
Write-Host "(generate: код выхода $LASTEXITCODE)"

# ---------------------------------------------------------------- PNG схем (LikeC4)
if ($Png) {
    Section 'likec4: export png'
    $pngDir = Join-Path $Out 'png'
    & npx -y "likec4@$LikeC4" export png -o $pngDir (Join-Path $acme 'docs/c4')
    Write-Host "(export: код выхода $LASTEXITCODE)"
    if (Test-Path $pngDir) {
        Get-ChildItem $pngDir -Recurse -File | ForEach-Object { "$([IO.Path]::GetRelativePath($pngDir, $_.FullName)) $($_.Length)" }
    }
}

Write-Host ''
Write-Host "Готово: $Out"
