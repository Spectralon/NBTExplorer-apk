# scripts/env.ps1 — настройка окружения сборки NBTExplorer (dot-source: `. .\scripts\env.ps1`)
# Даёт полностью воспроизводимую сборку внутри workspace: локальный .NET SDK, приватный Android SDK,
# кэши NuGet внутри workspace, однопоточный MSBuild (многоузловые ноды MSBuild в DSH-песочнице молча умирают).

$root = Split-Path -Parent $PSScriptRoot

# --- локальный .NET SDK 8.0.428 (workspace-local, workload android установлен сюда) ---
$env:DOTNET_ROOT               = Join-Path $root '.tools\dotnet8'
$env:DOTNET_CLI_HOME           = Join-Path $root '.tmp\cli-home'
$env:NUGET_PACKAGES            = Join-Path $root '.tmp\nuget'
$env:NUGET_HTTP_CACHE_PATH     = Join-Path $root '.tmp\nuget-http'
$env:TMP                       = Join-Path $root '.tmp'
$env:TEMP                      = Join-Path $root '.tmp'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO             = '1'
$env:DOTNET_CLI_UI_LANGUAGE    = 'en'
$env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'

# --- MSBuild: запрет на переиспользование узлов и на node-сервер ---
$env:MSBUILDDISABLENODEREUSE         = '1'
$env:DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER = '1'

# --- приватный Android SDK + JDK 17 ---
$env:ANDROID_HOME     = Join-Path $root '.tools\android-sdk'
$env:ANDROID_SDK_ROOT = $env:ANDROID_HOME
$env:JAVA_HOME        = 'C:\Program Files\Java\jdk-17'

$env:PATH = @(
    (Join-Path $env:JAVA_HOME 'bin'),
    (Join-Path $env:ANDROID_HOME 'build-tools\34.0.0'),
    (Join-Path $env:ANDROID_HOME 'platform-tools'),
    $env:DOTNET_ROOT,
    $env:PATH
) -join ';'

# Ключевые свойства MSBuild, которые иначе приходится передавать каждой командой
$env:DSH_ANDROID_SDK  = $env:ANDROID_HOME
$env:DSH_JAVA_SDK     = $env:JAVA_HOME

Write-Host "DOTNET_ROOT    = $env:DOTNET_ROOT"
Write-Host "ANDROID_HOME   = $env:ANDROID_HOME"
Write-Host "JAVA_HOME      = $env:JAVA_HOME"
Write-Host "NUGET_PACKAGES = $env:NUGET_PACKAGES"
