# TabExtend Build, Signing, and Installation Guide

## 1. Prerequisites

### Windows Host Build Machine
1. **Windows 10 (1903+) or Windows 11 (x64)**
2. **.NET 10 SDK** (`dotnet --version`)
3. **Visual Studio 2022 / 2026** with:
   - *Desktop development with C++* (MSVC v143+ x64 toolset + Windows 10/11 SDK)
   - *.NET desktop development* (WPF)
4. **Windows Driver Kit (WDK) 10/11** matching your Windows SDK version (required **only** to compile `TabExtend.VirtualDisplay.Idd`, the UMDF v2 Indirect Display Driver).
5. *(Optional for packaging)* **WiX Toolset v4/v5** or **Inno Setup 6** to bundle `dist/windows-host` + driver package into a `.msi` / `.exe` installer.

### Android Client Build Machine
1. **Android Studio Ladybug / Meerkat+** (or Android SDK 35 + JDK 17+)
2. **Android SDK Platform-Tools (`adb`)** for USB ADB debugging transport (also used by the Windows Host USB manager).

---

## 2. Driver Signing, Administrator Privileges & Installation

Windows requires Indirect Display Drivers (`IddCx`) to be installed with **Administrator privileges** and signed:

- **Development / Personal Laptop (Test Signing):**
  1. Open an elevated Command Prompt / PowerShell and enable test signing:
     ```powershell
     bcdedit /set testsigning on
     ```
  2. Reboot Windows.
  3. Build `TabExtend.VirtualDisplay.Idd.vcxproj` in `Release | x64` in Visual Studio (WDK automatically creates and signs a test certificate `.cer`/`.cat`).
  4. Install the driver and open local firewall ports (`38600/udp`, `38601/tcp`, `38602/udp`) as Administrator:
     ```powershell
     .\scripts\install-driver.ps1
     ```
  5. Verify in **Device Manager -> Display adapters** that **TabExtend Virtual Display Adapter (Galaxy Tab S7+)** appears.

- **Public Distribution (No Test Signing Required):**
  Sign `TabExtend.VirtualDisplay.Idd.dll` and `TabExtendIdd.cat` with an **EV Code Signing Certificate** and submit the driver CAB through the **Microsoft Partner Center Hardware Dashboard** for **Attestation Signing** (Windows 10/11).

---

## 3. Building the Windows Host & Native Engine

### A. Managed C# Solution (.NET 10)
```powershell
dotnet restore windows\TabExtend.sln
dotnet test windows\tests\TabExtend.Protocol.Tests\TabExtend.Protocol.Tests.csproj
dotnet publish windows\src\TabExtend.Host.App\TabExtend.Host.App.csproj -c Release -r win-x64 --self-contained true -o dist\windows-host
```

### B. Native C++ Capture/Encoder/Input DLL (`TabExtend.NativeEngine.dll`)
Open `windows\TabExtend.sln` in Visual Studio (x64 Release) and build `TabExtend.NativeEngine`, then copy:
```
windows\src\TabExtend.NativeEngine\x64\Release\TabExtend.NativeEngine.dll
```
into `dist\windows-host\` alongside `TabExtend.Host.App.exe`.

---

## 4. Building the Android APK

1. Open `android\` in **Android Studio**, let Gradle sync, and connect your **Samsung Galaxy Tab S7+** (or build an APK).
2. Or from CLI (with JDK 17 and `ANDROID_HOME` configured):
   ```powershell
   cd android
   gradle assembleRelease
   ```
   Output APK: `android\app\build\outputs\apk\release\app-release-unsigned.apk` (sign with your keystore via Android Studio *Build -> Generate Signed Bundle / APK* or `apksigner`).

---

## 5. First-Time Usage (Extended Display Verification)

1. Launch `TabExtend.Host.App.exe` on Windows.
2. Click **Attach Virtual Monitor** (or let it attach automatically when the tablet connects).
3. Open **Windows Settings -> System -> Display**:
   - Confirm the Galaxy Tab S7+ virtual display appears as Display 2.
   - Select **Extend these displays** (never Mirror/Duplicate).
   - Arrange the tablet monitor left/right/above your laptop screen.
4. On your **Samsung Galaxy Tab S7+**:
   - **Wi-Fi Mode:** Ensure both devices are on the same local Wi-Fi (5 GHz / Wi-Fi 6 recommended). Tap your Windows PC in TabExtend and approve the 6-digit pairing code on Windows.
   - **USB Mode (Zero Internet):** Connect a USB-C cable, ensure USB Debugging is enabled (or click **Bind USB Tunnel** in the Windows app / run `scripts\usb-connect.ps1`), and tap **Windows PC (USB Cable)** on the tablet.
5. Drag any Windows application window across the screen edge onto the tablet and test touch & S Pen input!
