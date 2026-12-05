#ifndef TABEXTEND_NATIVE_EXPORTS
#define TABEXTEND_NATIVE_EXPORTS
#endif
#include "NativeEngineApi.h"
#include "DxgiCapturer.h"
#include "MfHardwareEncoder.h"
#include "InputInjector.h"
#include <memory>
#include <cwchar>

using namespace TabExtend::Native;

namespace
{
    struct CaptureEncodeSession
    {
        DxgiCapturer Capturer;
        MfHardwareEncoder Encoder;
        std::vector<EncodedPacket> PacketScratch;
    };
}

extern "C"
{
    TE_API int32_t __stdcall TabExtend_QueryEncoderCapabilities(TeEncoderCapabilities* outCaps)
    {
        if (!outCaps) return E_POINTER;
        RtlZeroMemory(outCaps, sizeof(*outCaps));

        bool hw264 = false, hwHevc = false;
        std::wstring name264, nameHevc;
        MfHardwareEncoder::QueryCapabilities(hw264, name264, hwHevc, nameHevc);

        outCaps->HasHardwareH264 = hw264 ? 1 : 0;
        outCaps->HasHardwareHevc = hwHevc ? 1 : 0;
        wcsncpy_s(outCaps->H264EncoderName, name264.c_str(), _TRUNCATE);
        wcsncpy_s(outCaps->HevcEncoderName, nameHevc.c_str(), _TRUNCATE);
        return S_OK;
    }

    TE_API void* __stdcall TabExtend_CreateCaptureEncodeSession(const TeSessionConfig* config)
    {
        if (!config) return nullptr;
        auto session = std::make_unique<CaptureEncodeSession>();

        HRESULT hr = session->Capturer.Initialize(
            config->TargetMonitorDeviceName,
            config->Width,
            config->Height);
        if (FAILED(hr))
            return nullptr;

        hr = session->Encoder.Initialize(
            session->Capturer.GetDevice(),
            session->Capturer.GetOutputWidth(),
            session->Capturer.GetOutputHeight(),
            config->TargetFps > 0 ? config->TargetFps : 60,
            config->BitrateBps > 0 ? config->BitrateBps : 12'000'000,
            config->Codec == TeCodec::Hevc,
            config->PreferHardware != 0);
        if (FAILED(hr) && config->PreferHardware != 0)
        {
            // Fall back to software Media Foundation encoder if GPU MFT rejects session config.
            hr = session->Encoder.Initialize(
                session->Capturer.GetDevice(),
                session->Capturer.GetOutputWidth(),
                session->Capturer.GetOutputHeight(),
                config->TargetFps > 0 ? config->TargetFps : 60,
                config->BitrateBps > 0 ? config->BitrateBps : 12'000'000,
                config->Codec == TeCodec::Hevc,
                false);
        }
        if (FAILED(hr))
            return nullptr;

        return session.release();
    }

    TE_API void __stdcall TabExtend_DestroyCaptureEncodeSession(void* sessionPtr)
    {
        delete static_cast<CaptureEncodeSession*>(sessionPtr);
    }

    TE_API int32_t __stdcall TabExtend_StepCaptureAndEncode(
        void* sessionPtr,
        uint32_t timeoutMs,
        TeEncodedFrameCallback callback,
        void* userContext)
    {
        auto* session = static_cast<CaptureEncodeSession*>(sessionPtr);
        if (!session || !callback)
            return E_POINTER;

        Microsoft::WRL::ComPtr<ID3D11Texture2D> nv12;
        uint64_t tsUs = 0;
        bool timedOut = false;
        HRESULT hr = session->Capturer.AcquireNv12Frame(timeoutMs, &nv12, tsUs, timedOut);
        if (FAILED(hr))
            return hr;
        if (timedOut || !nv12)
            return 1; // No new desktop frame within timeout

        hr = session->Encoder.EncodeTexture(nv12.Get(), tsUs, session->PacketScratch);
        if (FAILED(hr))
            return hr;

        for (const auto& pkt : session->PacketScratch)
        {
            TeEncodedFrame frame{};
            frame.Data = pkt.Data.data();
            frame.Size = static_cast<int32_t>(pkt.Data.size());
            frame.TimestampUs = pkt.TimestampUs;
            frame.IsKeyframe = pkt.IsKeyframe ? 1 : 0;
            frame.IsCodecConfig = pkt.IsCodecConfig ? 1 : 0;
            callback(userContext, &frame);
        }
        return S_OK;
    }

    TE_API void __stdcall TabExtend_RequestIdr(void* sessionPtr)
    {
        if (auto* session = static_cast<CaptureEncodeSession*>(sessionPtr))
            session->Encoder.RequestKeyFrame();
    }

    TE_API int32_t __stdcall TabExtend_UpdateBitrate(void* sessionPtr, int32_t newBitrateBps)
    {
        auto* session = static_cast<CaptureEncodeSession*>(sessionPtr);
        if (!session) return E_POINTER;
        return session->Encoder.SetBitrate(newBitrateBps);
    }

    TE_API int32_t __stdcall TabExtend_GetEncoderName(void* sessionPtr, wchar_t* buffer, int32_t bufferChars)
    {
        auto* session = static_cast<CaptureEncodeSession*>(sessionPtr);
        if (!session || !buffer || bufferChars <= 0) return E_POINTER;
        wcsncpy_s(buffer, static_cast<size_t>(bufferChars), session->Encoder.GetEncoderName().c_str(), _TRUNCATE);
        return S_OK;
    }

    TE_API void* __stdcall TabExtend_CreateInputInjector()
    {
        return new InputInjector();
    }

    TE_API void __stdcall TabExtend_DestroyInputInjector(void* injectorPtr)
    {
        delete static_cast<InputInjector*>(injectorPtr);
    }

    TE_API int32_t __stdcall TabExtend_InjectInputEvents(
        void* injectorPtr,
        int32_t monitorLeft,
        int32_t monitorTop,
        int32_t monitorWidth,
        int32_t monitorHeight,
        const TeInputEvent* events,
        int32_t count)
    {
        auto* injector = static_cast<InputInjector*>(injectorPtr);
        if (!injector) return 0;
        return injector->InjectBatch(monitorLeft, monitorTop, monitorWidth, monitorHeight, events, count) ? 1 : 0;
    }
}
