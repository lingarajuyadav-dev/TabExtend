#Requires -RunAsAdministrator
param(
    [string]$DriverPackageDir = "$PSScriptRoot\..\dist\driver"
)

$ErrorActionPreference = "Stop"

Write-Host "=== TabExtend Virtual Display Driver (IddCx) Installer ===" -ForegroundColor Cyan

if (-not (Test-Path "$DriverPackageDir\TabExtendIdd.inf")) {
    throw "Driver package not found at: $DriverPackageDir. Build TabExtend.VirtualDisplay.Idd in Release|x64 using Visual Studio + WDK first."
}

# Check if Test Signing is enabled (required unless signed with an EV / Microsoft Attestation certificate).
$bcd = bcdedit /enum "{current}" | Out-String
if ($bcd -notmatch "testsigning\s+Yes") {
    Write-Warning "Windows Test Signing is currently OFF."
    Write-Host "For local development self-signed driver builds, run:" -ForegroundColor Yellow
    Write-Host "  bcdedit /set testsigning on" -ForegroundColor Yellow
    Write-Host "and reboot Windows before installing an unsigned/test-signed INF." -ForegroundColor Yellow
}

Write-Host "Adding driver package to Windows Driver Store..."
pnputil /add-driver "$DriverPackageDir\TabExtendIdd.inf" /install

# Create root-enumerated virtual display device node if devcon/pnputil is available
$devcon = Get-Command devcon.exe -ErrorAction SilentlyContinue
if ($devcon) {
    Write-Host "Creating Root\TabExtendVirtualDisplay device node via devcon..."
    & $devcon.Source install "$DriverPackageDir\TabExtendIdd.inf" "Root\TabExtendVirtualDisplay"
} else {
    Write-Warning "devcon.exe not found in PATH. Use Windows WDK's devcon.exe (e.g. 'devcon install TabExtendIdd.inf Root\TabExtendVirtualDisplay') or nefconw.exe to create the root device node."
}

Write-Host "Opening local Windows Firewall rules for TabExtend..."
netsh advfirewall firewall add rule name="TabExtend Discovery UDP" dir=in action=allow protocol=UDP localport=38600 | Out-Null
netsh advfirewall firewall add rule name="TabExtend Control TLS" dir=in action=allow protocol=TCP localport=38601 | Out-Null
netsh advfirewall firewall add rule name="TabExtend Video UDP" dir=in action=allow protocol=UDP localport=38602 | Out-Null

Write-Host "Done." -ForegroundColor Green
