param(
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot

Write-Host "=== 1. Building .NET Windows Host & Protocol ===" -ForegroundColor Cyan
dotnet restore "$root\windows\TabExtend.sln"
dotnet build "$root\windows\src\TabExtend.Host.App\TabExtend.Host.App.csproj" -c $Configuration --no-restore
dotnet test "$root\windows\tests\TabExtend.Protocol.Tests\TabExtend.Protocol.Tests.csproj" -c $Configuration --no-restore

Write-Host "=== 2. Publishing Self-Contained Windows Host ===" -ForegroundColor Cyan
dotnet publish "$root\windows\src\TabExtend.Host.App\TabExtend.Host.App.csproj" `
    -c $Configuration -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -o "$root\dist\windows-host"

Write-Host "=== 3. Building Native C++ Engine & IddCx Driver (if MSBuild + WDK present) ===" -ForegroundColor Cyan
$msbuild = Get-Command msbuild.exe -ErrorAction SilentlyContinue
if ($msbuild) {
    & $msbuild.Source "$root\windows\src\TabExtend.NativeEngine\TabExtend.NativeEngine.vcxproj" /p:Configuration=$Configuration /p:Platform=x64
    Copy-Item "$root\windows\src\TabExtend.NativeEngine\x64\$Configuration\TabExtend.NativeEngine.dll" "$root\dist\windows-host\" -Force
} else {
    Write-Warning "MSBuild/C++ toolset not found in PATH; open windows\TabExtend.sln in Visual Studio 2022/2026 with Desktop C++ + WDK to compile TabExtend.NativeEngine and TabExtend.VirtualDisplay.Idd."
}

Write-Host "=== 4. Building Android APK ===" -ForegroundColor Cyan
if (Test-Path "$root\android\gradlew.bat") {
    Push-Location "$root\android"
    .\gradlew.bat assembleRelease testDebugUnitTest
    Pop-Location
} else {
    Write-Warning "Open $root\android in Android Studio (or run 'gradle assembleRelease') to build app-release.apk."
}
