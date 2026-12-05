#pragma once

#define NOMINMAX
#include <windows.h>
#include <strmif.h>
#include <d3d11_4.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mftransform.h>
#include <codecapi.h>
#include <wrl/client.h>
#include <atomic>
#include <cstdint>
#include <string>
#include <vector>

namespace TabExtend::Native
{
    struct EncodedPacket
    {
        std::vector<uint8_t> Data;
        uint64_t TimestampUs = 0;
        bool IsKeyframe = false;
        bool IsCodecConfig = false;
    };

    class MfHardwareEncoder
    {
    public:
        MfHardwareEncoder() = default;
        ~MfHardwareEncoder();

        static void QueryCapabilities(
            bool& outHwH264,
            std::wstring& outH264Name,
            bool& outHwHevc,
            std::wstring& outHevcName);

        HRESULT Initialize(
            ID3D11Device* d3dDevice,
            int32_t width,
            int32_t height,
            int32_t fps,
            int32_t bitrateBps,
            bool useHevc,
            bool preferHardware);

        HRESULT EncodeTexture(
            ID3D11Texture2D* nv12Texture,
            uint64_t timestampUs,
            std::vector<EncodedPacket>& outPackets);

        void RequestKeyFrame();
        HRESULT SetBitrate(int32_t bitrateBps);
        const std::wstring& GetEncoderName() const { return _encoderName; }

    private:
        HRESULT ConfigureTypes(int32_t width, int32_t height, int32_t fps, int32_t bitrateBps, bool useHevc);
        void DrainOutput(uint64_t fallbackTimestampUs, std::vector<EncodedPacket>& outPackets);

        Microsoft::WRL::ComPtr<IMFDXGIDeviceManager> _dxgiManager;
        Microsoft::WRL::ComPtr<IMFTransform> _mft;
        Microsoft::WRL::ComPtr<ICodecAPI> _codecApi;
        UINT _resetToken = 0;
        DWORD _inputStreamId = 0;
        DWORD _outputStreamId = 0;
        bool _isAsyncMft = false;
        std::wstring _encoderName;
        std::vector<uint8_t> _sequenceHeader;
        std::atomic<bool> _forceIdr{ true };
        bool _sentSequenceHeader = false;
    };
}
