param(
    [int]$ControlPort = 38601,
    [int]$VideoPort = 38602
)

$adb = Get-Command adb -ErrorAction SilentlyContinue
if (-not $adb) {
    $sdkAdb = Join-Path $env:LOCALAPPDATA "Android\Sdk\platform-tools\adb.exe"
    if (Test-Path $sdkAdb) { $adb = Get-Item $sdkAdb }
}

if (-not $adb) {
    Write-Error "adb.exe not found. Install Android SDK Platform-Tools and add it to PATH."
    exit 1
}

& $adb.FullName wait-for-device
& $adb.FullName reverse "tcp:$ControlPort" "tcp:$ControlPort"
& $adb.FullName reverse "tcp:$VideoPort" "tcp:$VideoPort"

Write-Host "USB ADB reverse tunnel active on tcp:$ControlPort and tcp:$VideoPort." -ForegroundColor Green
Write-Host "Open TabExtend on your Galaxy Tab S7+ and connect to 'Windows PC (USB Cable)'."
