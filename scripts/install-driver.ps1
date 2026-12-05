#Requires -RunAsAdministrator
param(
    [string]$DriverPackageDir = "$PSScriptRoot\..\dist\driver"
)

$ErrorActionPreference = "Stop"

Write-Host "=== TabExtend Virtual Display Driver (IddCx) Installer ===" -ForegroundColor Cyan

if (-not (Test-Path "$DriverPackageDir\TabExtendIdd.inf")) {
    throw "Driver package not found at: $DriverPackageDir."
}

# 1. Trust the test-signing certificate if present
$cerPath = Join-Path $DriverPackageDir "TabExtendTestCert.cer"
if (Test-Path $cerPath) {
    Write-Host "Importing driver test certificate to LocalMachine Root & TrustedPublisher..."
    Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\Root | Out-Null
    Import-Certificate -FilePath $cerPath -CertStoreLocation Cert:\LocalMachine\TrustedPublisher | Out-Null
}

# 2. Ensure Windows Test Signing is enabled for self-signed driver development builds
$needsReboot = $false
$bcd = bcdedit /enum "{current}" | Out-String
if ($bcd -notmatch "testsigning\s+Yes") {
    Write-Host "Enabling Windows Test Signing (bcdedit /set testsigning on)..." -ForegroundColor Yellow
    bcdedit /set testsigning on
    $needsReboot = $true
}

# 3. Install driver package & create Root\TabExtendVirtualDisplay device node
Write-Host "Adding driver package to Windows Driver Store..."
pnputil /add-driver "$DriverPackageDir\TabExtendIdd.inf" /install

$devcon = Join-Path $DriverPackageDir "devcon.exe"
if (-not (Test-Path $devcon)) {
    $cmd = Get-Command devcon.exe -ErrorAction SilentlyContinue
    if ($cmd) { $devcon = $cmd.Source }
}

if (Test-Path $devcon) {
    $existing = & $devcon find "Root\TabExtendVirtualDisplay" 2>&1 | Out-String
    if ($existing -match "No matching devices found") {
        Write-Host "Creating Root\TabExtendVirtualDisplay device node..."
        & $devcon install "$DriverPackageDir\TabExtendIdd.inf" "Root\TabExtendVirtualDisplay"
    } else {
        Write-Host "Updating existing Root\TabExtendVirtualDisplay device node..."
        & $devcon update "$DriverPackageDir\TabExtendIdd.inf" "Root\TabExtendVirtualDisplay"
    }
} else {
    Write-Warning "devcon.exe not found. Install it or use Device Manager -> Add legacy hardware for Root\TabExtendVirtualDisplay."
}

# 4. Open local Windows Firewall ports (idempotent recreate)
Write-Host "Configuring local Windows Firewall rules for TabExtend..."
netsh advfirewall firewall delete rule name="TabExtend Discovery UDP" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="TabExtend Control TLS" 2>$null | Out-Null
netsh advfirewall firewall delete rule name="TabExtend Video UDP" 2>$null | Out-Null
netsh advfirewall firewall add rule name="TabExtend Discovery UDP" dir=in action=allow protocol=UDP localport=38600 | Out-Null
netsh advfirewall firewall add rule name="TabExtend Control TLS" dir=in action=allow protocol=TCP localport=38601 | Out-Null
netsh advfirewall firewall add rule name="TabExtend Video UDP" dir=in action=allow protocol=UDP localport=38602 | Out-Null

if ($needsReboot) {
    Write-Warning "Test signing was just enabled. Please REBOOT Windows once for the virtual display driver to load."
} else {
    Write-Host "Driver & Firewall installation complete." -ForegroundColor Green
}
