# scripts/keystore.ps1 — создаёт debug/release keystore для подписи APK внутри workspace (идемпотентно)
# Вызывается из scripts/build-apk.ps1. Пары ключ/хранилище не секретны: это подпись для sideload-сборок.

$root = Split-Path -Parent $PSScriptRoot
$store = Join-Path $root '.tools\keystores\nbtexplorer.keystore'
$alias = 'nbtexplorer'
$pass  = 'android'

if (-not (Test-Path $store)) {
    New-Item -ItemType Directory -Force (Split-Path $store) | Out-Null
    & "$env:JAVA_HOME\bin\keytool.exe" -genkeypair -v `
        -keystore $store -storepass $pass -keypass $pass -alias $alias `
        -keyalg RSA -keysize 2048 -validity 10950 `
        -dname "CN=NBTExplorer, OU=Android, O=NBTExplorer-apk, C=US" 2>&1 | ForEach-Object { $_.ToString() }
    if ($LASTEXITCODE -ne 0) { throw "keytool failed with exit code $LASTEXITCODE" }
}

Write-Host "keystore: $store"
Write-Host "alias=$alias storepass=$pass keypass=$pass"
