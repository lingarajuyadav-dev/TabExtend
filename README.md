# TabExtend

Turn a **Samsung Galaxy Tab S7+** (2800 × 1752, 16:10, S Pen) into a high-performance, low-latency **extended monitor** for Windows 10/11 over **Wi-Fi** and **USB**.

## Key Features
- **True Extended Display (`IddCx` UMDF v2):** Creates a virtual monitor in Windows Display Settings so you can select **Extend these displays** and drag windows onto the tablet.
- **Hardware-Accelerated Video:** DXGI Desktop Duplication + GPU NV12 conversion + Media Foundation hardware H.264/HEVC encoding (NVENC / Intel QSV / AMD AMF) + Android `MediaCodec` low-latency Surface decoding.
- **Touch & Samsung S Pen:** Windows Ink pen pressure, tilt, hover, barrel button, eraser, 10-point multi-touch, Touch Mouse mode, and on-screen keyboard.
- **Connectivity & Security:** Local-only TLS 1.3 control channel, 6-digit pairing + HMAC reconnect auth, AES-128-GCM encrypted UDP video, zero-internet USB mode (`adb reverse` / AOA), Adaptive Bitrate (ABR), and auto-reconnect.

## Prebuilt Artifacts (`dist/`)
- `dist/windows-host/` — Windows Host WPF application (`TabExtend.Host.App.exe`) + native capture/encode/input DLL (`TabExtend.NativeEngine.dll`).
- `dist/driver/` — Windows Indirect Display Driver (`TabExtend.VirtualDisplay.Idd.dll` + `TabExtendIdd.inf`).
- `dist/android/` — Android APKs (`app-debug.apk`, `app-release-unsigned.apk`).

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) and [docs/BUILD_AND_INSTALL.md](docs/BUILD_AND_INSTALL.md) for architecture, driver signing, and setup instructions.
