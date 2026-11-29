# Headless Android emulator for NBTExplorer smoke tests.
#
# Все артефакты AVD — ВНУТРИ workspace: системный Android SDK
# (%LOCALAPPDATA%\Android\Sdk) содержит `emulator`, `platform-tools`,
# `system-images`, `cmdline-tools`, но недоступен агентам на запись.
# Поэтому ANDROID_AVD_HOME/ANDROID_SDK_HOME/HOME указываются в workspace.
#
# Использование:
#   .\scripts\emulator.ps1 -Create      # создать AVD `nbte` (нужен образ google_apis_playstore)
#   .\scripts\emulator.ps1              # запустить AVD `nbte` в фоне + записать лог в .tmp\emulator.log
#   .\scripts\emulator.ps1 -Probe       # статус devices/boot_completed/abi
#   .\scripts\emulator.ps1 -Stage       # залить фикстуры в /sdcard/Download/NBTExplorerTest
#   .\scripts\emulator.ps1 -Kill        # остановить эмулятор
#   .\scripts\emulator.ps1 -Repair      # убить процессы qemu и снести overlay/лока AVD
#                                      # (лечит зависший навсегда `emulator-5554 offline`)
#
# Местный образ платформы: `sdkmanager`/`avdmanager` пишут вне workspace, поэтому
# системные образы берутся из системного SDK; `platforms/android-34` из
# `.tools\android-sdk` используется только для сборки.
#
# PITFALL: `adb exec-out screencap -p` через PowerShell даёт битый PNG
# (текстовый конвейер портит бинарь). Снимки экрана делать так:
#   adb -s emulator-5554 shell screencap -p /sdcard/x.png
#   adb -s emulator-5554 pull /sdcard/x.png .tmp\x.png
#
# PITFALL: запуск эмулятора НЕ из этого скрипта без поднятого adb-сервера даёт
# в логе `ERROR | Unable to connect to adb daemon on port: 5037`.

[CmdletBinding()]
param(
  [switch]$Create,
  [switch]$Probe,
  [switch]$Stage,
  [switch]$Kill,
  [switch]$Wipe,
  [switch]$Repair
)

$ErrorActionPreference = 'Stop'
$ws = Split-Path -Parent $PSScriptRoot

$sys = Join-Path $env:LOCALAPPDATA 'Android\Sdk'
if (-not (Test-Path -LiteralPath $sys)) {
  throw "Системный Android SDK не найден: $sys (нужны emulator + system-images)"
}

$env:JAVA_HOME = 'C:\Program Files\Java\jdk-17'
$env:PATH = "$env:JAVA_HOME\bin;$env:PATH"
$env:ANDROID_HOME = $sys
$env:ANDROID_SDK_ROOT = $sys
$env:ANDROID_AVD_HOME = Join-Path $ws '.tools\avd'
$env:ANDROID_SDK_HOME = Join-Path $ws '.tmp\home\.android'
$env:HOME = Join-Path $ws '.tmp\home'
$env:USERPROFILE = $env:HOME
$env:LOCALAPPDATA = Join-Path $env:HOME 'AppData\Local'
$env:APPDATA = Join-Path $env:HOME 'AppData\Roaming'
$env:TMP = Join-Path $ws '.tmp'
$env:TEMP = $env:TMP

$adb = Join-Path $sys 'platform-tools\adb.exe'
$emu = Join-Path $sys 'emulator\emulator.exe'
$avdmanager = Join-Path $sys 'cmdline-tools\latest\bin\avdmanager.bat'
$avdName = 'nbte'
$deviceSerial = 'emulator-5554'

New-Item -ItemType Directory -Force -Path (Join-Path $ws '.tmp'), (Join-Path $ws '.tools\avd') | Out-Null

if ($Create) {
  $img = 'system-images;android-36;google_apis_playstore;x86_64'
  "no" | & $avdmanager create avd -n $avdName -k $img -d pixel_5 --force
  "avdmanager exit=$LASTEXITCODE"
  exit $LASTEXITCODE
}

if ($Kill) {
  & $adb -s $deviceSerial emu kill 2>&1
  "kill exit=$LASTEXITCODE"
  exit 0
}

if ($Repair) {
  # «Мёртвый» гость (умер вместе с деревом процесса job'а) оставляет в
  # .tools\avd\nbte.avd overlay-снапшоты и лока; следующий запуск тогда
  # зависает навсегда в `emulator-5554 offline`. Снести их и поднять adb-сервер.
  $procs = Get-Process | Where-Object { $_.Name -like 'qemu-system*' -or $_.Name -eq 'emulator' }
  foreach ($q in $procs) { "kill pid=$($q.Id) name=$($q.Name)"; Stop-Process -Id $q.Id -Force }
  if ($procs) { Start-Sleep -Seconds 3 }
  $avdDir = Join-Path $ws ".tools\avd\$avdName.avd"
  if (Test-Path -LiteralPath $avdDir) {
    foreach ($f in Get-ChildItem -LiteralPath $avdDir -Force) {
      if ($f.Name -like '*.qcow2' -or $f.Name -like '*.lock' -or $f.Name -eq 'read-snapshot.txt') {
        "remove $($f.Name)"
        if ($f.PSIsContainer) { Remove-Item -LiteralPath $f.FullName -Recurse -Force }
        else { Remove-Item -LiteralPath $f.FullName -Force }
      }
    }
  }
  & $adb start-server 2>&1
  & $adb devices
  exit 0
}

if ($Probe) {
  & $adb devices
  foreach ($p in 'sys.boot_completed', 'init.svc.zygote', 'ro.build.version.sdk', 'ro.product.cpu.abi') {
    "$p = " + (& $adb -s $deviceSerial shell getprop $p 2>&1 | Out-String).Trim()
  }
  & $adb -s $deviceSerial shell df /data 2>&1 | Select-Object -First 2
  exit 0
}

if ($Stage) {
  $root = Join-Path $ws 'Tests\Fixtures\Substrate.Tests'
  & $adb -s $deviceSerial shell 'mkdir -p /sdcard/Download/NBTExplorerTest/region'
  # level.dat в корне каталога, r.0.0.mca — строго в region/ (иначе легаси-маска
  # RegionFileDataNode не срабатывает по пути гостя).
  & $adb -s $deviceSerial push (Join-Path $root '1_8_3-survival\level.dat') /sdcard/Download/NBTExplorerTest/level.dat
  & $adb -s $deviceSerial push (Join-Path $root '1_7_10-survival\region\r.0.0.mca') /sdcard/Download/NBTExplorerTest/region/r.0.0.mca
  & $adb -s $deviceSerial shell 'rm -f /sdcard/Download/NBTExplorerTest/r.0.0.mca'
  & $adb -s $deviceSerial shell 'ls -l /sdcard/Download/NBTExplorerTest'
  exit 0
}

# Запуск фоновым процессом (не блокируя оболочку; держать как background-job)
& $adb start-server 2>&1 | Out-Null   # эмулятор иначе пишет "Unable to connect to adb daemon"
$psi = [System.Diagnostics.ProcessStartInfo]::new()
$psi.FileName = $emu
${wipe} = if ($Wipe) { "-wipe-data" } else { "" }
$psi.Arguments = "-avd $avdName -no-window -no-audio -no-boot-anim -gpu swiftshader_indirect -no-snapshot ${wipe} -memory 3072 -cores 2 -accel on"
$psi.WorkingDirectory = $ws
$psi.UseShellExecute = $false
$psi.RedirectStandardOutput = $true
$psi.RedirectStandardError = $true
foreach ($k in 'ANDROID_AVD_HOME', 'ANDROID_SDK_HOME', 'HOME', 'USERPROFILE', 'LOCALAPPDATA', 'APPDATA', 'TMP', 'TEMP', 'ANDROID_HOME', 'ANDROID_SDK_ROOT', 'JAVA_HOME') {
  $psi.EnvironmentVariables[$k] = [Environment]::GetEnvironmentVariable($k)
}
$p = [System.Diagnostics.Process]::Start($psi)
$log = Join-Path $ws '.tmp\emulator.log'
"started pid=$($p.Id) log=$log"
