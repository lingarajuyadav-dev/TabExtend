#pragma once
#include <cstdint>

#ifdef TABEXTEND_NATIVE_EXPORTS
#define TE_API __declspec(dllexport)
#else
#define TE_API __declspec(dllimport)
#endif

extern "C"
{
    enum class TeCodec : int32_t
    {
        H264 = 1,
        Hevc = 2
    };

    struct TeSessionConfig
    {
        wchar_t TargetMonitorDeviceName[32]; // e.g., L"\\.\DISPLAY2" (empty = auto-detect non-primary)
        int32_t Width;
        int32_t Height;
        int32_t TargetFps;
        int32_t BitrateBps;
        TeCodec Codec;
        uint8_t PreferHardware;
    };

    struct TeEncodedFrame
    {
        const uint8_t* Data;
        int32_t Size;
        uint64_t TimestampUs;
        uint8_t IsKeyframe;
        uint8_t IsCodecConfig;
    };

    struct TeEncoderCapabilities
    {
        uint8_t HasHardwareH264;
        uint8_t HasHardwareHevc;
        wchar_t H264EncoderName[128];
        wchar_t HevcEncoderName[128];
    };

    // Keep binary-identical to TabExtend.Protocol.NormalizedInputEvent (32 bytes)
    #pragma pack(push, 1)
    struct TeInputEvent
    {
        uint8_t Kind;
        uint8_t Action;
        uint8_t Buttons;
        uint8_t PenFlags;
        uint32_t PointerId;
        float NormalizedX;
        float NormalizedY;
        float Pressure;
        float TiltX;
        float TiltY;
        int16_t DeltaXScaled; // or VirtualKey (uint16)
        int16_t DeltaYScaled; // or [IsKeyDown:u8, reserved:u8]
    };
    #pragma pack(pop)
    static_assert(sizeof(TeInputEvent) == 32, "TeInputEvent must be 32 bytes");

    typedef void(__stdcall* TeEncodedFrameCallback)(void* userContext, const TeEncodedFrame* frame);

    TE_API int32_t __stdcall TabExtend_QueryEncoderCapabilities(TeEncoderCapabilities* outCaps);
    TE_API void*   __stdcall TabExtend_CreateCaptureEncodeSession(const TeSessionConfig* config);
    TE_API void    __stdcall TabExtend_DestroyCaptureEncodeSession(void* session);
    TE_API int32_t __stdcall TabExtend_StepCaptureAndEncode(void* session, uint32_t timeoutMs, TeEncodedFrameCallback callback, void* userContext);
    TE_API void    __stdcall TabExtend_RequestIdr(void* session);
    TE_API int32_t __stdcall TabExtend_UpdateBitrate(void* session, int32_t newBitrateBps);
    TE_API int32_t __stdcall TabExtend_GetEncoderName(void* session, wchar_t* buffer, int32_t bufferChars);

    TE_API void*   __stdcall TabExtend_CreateInputInjector();
    TE_API void    __stdcall TabExtend_DestroyInputInjector(void* injector);
    TE_API int32_t __stdcall TabExtend_InjectInputEvents(
        void* injector,
        int32_t monitorLeft,
        int32_t monitorTop,
        int32_t monitorWidth,
        int32_t monitorHeight,
        const TeInputEvent* events,
        int32_t count);
}
