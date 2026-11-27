<#
.SYNOPSIS
    Сборка и прогон автотестов модели NBTExplorer (Tests\NBTModel.Tests) — без NuGet, собственный
    мини-раннер. Финальные факты — report.md §4/§5; команды — AGENTS.md «Команды сборки».

.EXAMPLE
    .\Tests\run.ps1                              # собрать и прогнать всё
    .\Tests\run.ps1 -Filter Region               # только RegionFileTests
    .\Tests\run.ps1 -List                        # список тестов
    .\Tests\run.ps1 -WorkDir .tmp\tests-work -Fixtures Tests\Fixtures
    .\Tests\run.ps1 -SkipBuild                   # не пересобирать
    .\Tests\run.ps1 -Configuration Debug
#>
[CmdletBinding()]
param(
    [string]$Filter,
    [string]$WorkDir,
    [string]$Fixtures,
    [string]$Configuration = "Release",
    [switch]$List,
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$repo = Split-Path -Parent $PSScriptRoot
Set-Location $repo

. (Join-Path $repo "scripts\env.ps1")

$proj = Join-Path $repo "Tests\NBTModel.Tests\NBTModel.Tests.csproj"
$exe = Join-Path $repo ("Tests\NBTModel.Tests\bin\{0}\net8.0\NBTModelTests.exe" -f $Configuration)

if (-not $SkipBuild) {
    Write-Host "BUILD: dotnet build $proj -c $Configuration -m:1 -nr:false"
    & dotnet build $proj -c $Configuration -m:1 -nr:false
    if ($LASTEXITCODE -ne 0) {
        Write-Host "BUILD FAILED (exit $LASTEXITCODE)"
        exit $LASTEXITCODE
    }
}

if (-not (Test-Path $exe)) {
    Write-Host "артефакт не найден: $exe"
    exit 2
}

$argsList = @()
if ($List) { $argsList += "--list" }
if ($Filter) { $argsList += "--filter=$Filter" }
if ($WorkDir) { $argsList += "--workdir=$WorkDir" }
if ($Fixtures) { $argsList += "--fixtures=$Fixtures" }

Write-Host "RUN: $exe $($argsList -join ' ')"
& $exe @argsList
$code = $LASTEXITCODE

Write-Host ""
Write-Host ("EXIT CODE: {0}" -f $code)
exit $code
