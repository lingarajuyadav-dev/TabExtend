# TabExtend Technical Architecture

## 1. Overview

**TabExtend** turns a **Samsung Galaxy Tab S7+** (2800 × 1752, 16:10, 12.4" Super AMOLED, S Pen) into a true secondary **extended** monitor for Windows 10/11 (x64) over both **Wi-Fi** and **USB**.

Unlike screen-mirroring tools, TabExtend installs a genuine **Windows Indirect Display Driver (IDD)** (`IddCx` UMDF v2) that registers a virtual monitor with the Windows Display Manager (`DWM` / `Desktop Window Manager`). Windows treats the tablet as a physical display: users can choose **Extend these displays**, drag windows across the monitor boundary, and set native 16:10 resolutions and refresh rates.

---

## 2. System Architecture

```
+-----------------------------------------------------------------------------------+
|                                WINDOWS 10 / 11 HOST (x64)                         |
|                                                                                   |
|  +----------------------------------+     IOCTL / Named Pipe     +-------------+  |
|  | TabExtend.VirtualDisplay.Idd     |<-------------------------->| TabExtend   |  |
|  | (UMDF v2 IddCx Virtual Monitor)  |                            | .Host.Core  |  |
|  +----------------+-----------------+                            |             |  |
|                   | Renders to virtual adapter swapchain         | - Discovery |  |
|                   v                                              | - TLS Auth  |  |
|  +----------------------------------+                            | - Pairing   |  |
|  | TabExtend.NativeEngine.dll (C++) |<--- Frame + Bitrate Ctrl --| - ABR       |  |
|  | - DXGI Desktop Duplication / WGC |                            | - USB (ADB/ |  |
|  | - Media Foundation HW H.264/HEVC |--- Encoded NAL Units ----->|   AOA)      |  |
|  |   (NVENC / Intel QSV / AMD AMF)  |                            | - Input Map |  |
|  | - InjectSyntheticPointerInput    |<-- Pen/Touch/Mouse/Key ----|             |  |
|  |   (PT_PEN, PT_TOUCH) + SendInput |                            +------+------+  |
|  +----------------------------------+                                   ^         |
|                                                                         |         |
|  +----------------------------------+                                   |         |
|  | TabExtend.Host.App (C# WPF/Tray) |<----------------------------------+         |
|  +----------------------------------+                                             |
+-----------------------------------------------------------------------------------+
                                        |
         Wi-Fi: TLS 1.3 (Control:38601) + AES-128-GCM UDP (Video:38602)
         USB:   ADB Forward/Reverse TCP (127.0.0.1:38601) OR USB AOA 2.0 Bulk
                                        |
                                        v
+-----------------------------------------------------------------------------------+
|                        ANDROID CLIENT (Samsung Galaxy Tab S7+)                    |
|                                                                                   |
|  +-----------------------------+     +-----------------------------------------+  |
|  | TabExtendTransport          |---->| MediaCodecVideoDecoder                  |  |
|  | - NsdManager + UDP Probe    |     | - H.264 / HEVC Hardware Surface         |  |
|  | - TLS 1.3 Control + Pairing |     | - KEY_LOW_LATENCY = 1                   |  |
|  | - AES-128-GCM Reassembler   |     | - Zero-queue immediate Surface release  |  |
|  | - USB (ADB / UsbAccessory)  |     +-----------------------------------------+  |
|  | - Auto-Reconnect Watchdog   |                                                  |
|  +--------------+--------------+     +-----------------------------------------+  |
|                 ^                    | InputCaptureView (Compose + View)       |  |
|                 +--------------------| - S Pen (Hover, Pressure, Tilt, Barrel) |  |
|                                      | - Single-touch mouse & Multi-touch      |  |
|                                      | - On-screen keyboard & modifier bar     |  |
|                                      +-----------------------------------------+  |
+-----------------------------------------------------------------------------------+
```

---

## 3. Binary Protocol Specification (`TabExtend Protocol v1`)

### 3.1 Discovery (UDP Port `38600` + mDNS `_tabextend._tcp.`)
- Android broadcasts a `12`-byte probe packet (`TXDP` magic + protocol version `1` + client nonce) to `255.255.255.255:38600` and queries mDNS `_tabextend._tcp.local.`.
- Windows responds directly (unicast) with a JSON-UTF8 or compact binary announcement packet containing:
  - `HostId` (stable UUID), `HostName`, `ControlPort` (`38601`), `TlsFingerprintSha256`, `Capabilities` (H264, HEVC, VirtualDisplayReady), `OsVersion`.

### 3.2 Control Channel (TCP + TLS 1.3 on Port `38601`)
All control frames use a fixed 8-byte header (`Little-Endian`):
```
Offset  Size  Field
0       2     Magic ('T', 'X' = 0x5854 LE)
2       1     MessageType (enum ControlMessageType)
3       1     Flags (bit 0 = RequiresAck, bit 1 = Compressed)
4       4     PayloadLength (uint32, max 1 MiB)
8       N     Payload bytes
```

Message Types:
- `0x01 CLIENT_HELLO` / `0x02 SERVER_HELLO`: Device name, ID, supported codecs, native screen dimensions.
- `0x03 PAIR_REQUEST` / `0x04 PAIR_CODE_PROMPT` / `0x05 PAIR_RESPONSE`:
  - First-time connection generates a 6-digit verification code displayed on both Tablet and Windows Host.
  - Once approved by the Windows user, the host issues a 32-byte `AuthToken` bound to the device's `DeviceId` and TLS certificate fingerprint, persisted locally (`%ProgramData%\TabExtend\trusted_devices.json` on Windows, `EncryptedSharedPreferences` / Keystore on Android).
  - Subsequent connections authenticate automatically via `0x07 AUTH_TOKEN` challenge-response (`HMAC-SHA256(AuthToken, ServerNonce)`).
- `0x10 STREAM_START` / `0x11 STREAM_STOP` / `0x12 STREAM_CONFIG`:
  - Negotiates width, height, target FPS (`30 | 45 | 60`), codec (`H264 | HEVC`), initial bitrate (bps), adaptive bitrate enablement, transport mode (`WiFi_Udp | Usb_Tcp | Usb_Aoa`), and delivers the **AES-128-GCM** 16-byte `SessionKey` + 4-byte `SessionSalt` for video datagrams.
- `0x13 REQUEST_IDR`: Immediate keyframe request on decoder reset or packet loss.
- `0x14 STATS_REPORT`: Client decode latency, packet loss rate, jitter, and received FPS for the Windows ABR controller.
- `0x20 INPUT_EVENT_BATCH`: High-priority (`TCP_NODELAY`) batched binary input events (`Mouse`, `Touch`, `Pen`, `Keyboard`).
- `0x30 PING` / `0x31 PONG`: RTT measurement & 1-second heartbeat for fast disconnect/reconnect detection.

### 3.3 Video Channel (UDP Port `38602` on Wi-Fi, or Framed Stream on USB)
Each UDP datagram carries at most ~1360 bytes (safe under 1500 MTU to avoid IP fragmentation):
```
Offset  Size  Field
0       2     Magic ('T', 'V')
2       1     Flags (bit0=Keyframe, bit1=CodecConfig, bit2=EndOfFrame, bit3=Encrypted)
3       1     Codec (1=H264, 2=HEVC)
4       4     FrameId (uint32)
8       2     PacketIndex (uint16)
10      2     PacketCount (uint16)
12      8     TimestampUs (uint64)
20      2     PayloadLength (uint16)
22      2     Reserved
24      P     EncryptedPayload (or Plaintext over encrypted/local USB)
24+P    16    AES-128-GCM Auth Tag (when Flags.Encrypted = 1)
```
Nonce (12 bytes) = `SessionSalt (4B) || FrameId (4B LE) || PacketIndex (2B LE) || 0x0000`.
No dynamic IV transmission overhead, zero replay within session, hardware-accelerated on both x64 (AES-NI) and Snapdragon 865+ (ARMv8 Crypto).

---

## 4. Coordinate Mapping & Input Architecture

Tablets report normalized coordinates `(nx, ny) ∈ [0.0, 1.0]` inside the active video viewport (accounting for letterboxing/orientation).
The Windows Host queries the exact `RECT` of the virtual monitor (`Left, Top, Right, Bottom` in virtual screen coordinates, plus `VirtualDesktopBounds` via `GetSystemMetrics(SM_XVIRTUALSCREEN..SM_CYVIRTUALSCREEN)`):
- **Pointer / Touch / Pen (`InjectSyntheticPointerInput`)**: Maps `(nx, ny)` directly to pixel coordinates `(Left + nx * Width, Top + ny * Height)` in the virtual desktop!
- **Mouse (`SendInput` fallback)**: Maps `(Left + nx * Width, Top + ny * Height)` to `[0, 65535]` relative to `SM_XVIRTUALSCREEN, SM_YVIRTUALSCREEN, SM_CXVIRTUALSCREEN, SM_CYVIRTUALSCREEN` with `MOUSEEVENTF_VIRTUALDESK | MOUSEEVENTF_ABSOLUTE`.
- **S Pen**: Maps `AXIS_PRESSURE` (`0.0–1.0` -> `0–1024`), `AXIS_TILT` + `AXIS_ORIENTATION` -> `tiltX / tiltY` (`-90..90`), hover state (`POINTER_FLAG_INRANGE` without `POINTER_FLAG_INCONTACT`), barrel button (`PEN_FLAG_BARREL`), and eraser (`PEN_FLAG_ERASER`).

---

## 5. Folder Structure

- `docs/` — Architecture, protocol specification, driver signing, and build/install guide.
- `windows/src/TabExtend.Protocol/` — Shared .NET 10 binary protocol, discovery, crypto, and unit-testable state machines.
- `windows/src/TabExtend.Host.Core/` — Host runtime: discovery responder, TLS 1.3 + pairing manager, ADB/AOA USB transport, ABR controller, input mapper, virtual display controller, and native engine P/Invoke.
- `windows/src/TabExtend.Host.App/` — Lightweight WPF desktop & system-tray UI.
- `windows/src/TabExtend.NativeEngine/` — C++20 native DLL: DXGI Desktop Duplication + WGC capture, Media Foundation hardware encoder (NVENC/QSV/AMF), `InjectSyntheticPointerInput` & `SendInput`.
- `windows/src/TabExtend.VirtualDisplay.Idd/` — UMDF v2 `IddCx` virtual display driver + `.inf` + dynamic mode/hotplug IOCTL interface.
- `android/` — Kotlin + Jetpack Compose Android app (`MediaCodec`, `NsdManager`, TLS/AES-GCM, S Pen/Touch, ADB & USB AOA 2.0).
- `scripts/` — Build, driver installation, and USB helper scripts.
