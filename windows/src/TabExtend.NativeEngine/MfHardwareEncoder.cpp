#include "MfHardwareEncoder.h"
#include <mferror.h>
#include <wmcodecdsp.h>
#include <cstring>

#pragma comment(lib, "mf.lib")
#pragma comment(lib, "mfplat.lib")
#pragma comment(lib, "mfuuid.lib")

using Microsoft::WRL::ComPtr;
using namespace TabExtend::Native;

namespace
{
    struct MfInitGuard
    {
        MfInitGuard() { MFStartup(MF_VERSION); }
        ~MfInitGuard() { MFShutdown(); }
    };

    void EnsureMfStarted()
    {
        static MfInitGuard guard;
    }

    bool TryPickEncoder(
        const GUID& subtype,
        bool hardwareOnly,
        IMFActivate** outActivate,
        std::wstring& outName)
    {
        EnsureMfStarted();
        MFT_REGISTER_TYPE_INFO outType{ MFMediaType_Video, subtype };
        UINT32 flags = hardwareOnly
            ? (MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER)
            : (MFT_ENUM_FLAG_SYNCMFT | MFT_ENUM_FLAG_ASYNCMFT | MFT_ENUM_FLAG_SORTANDFILTER);

        IMFActivate** activates = nullptr;
        UINT32 count = 0;
        HRESULT hr = MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, flags, nullptr, &outType, &activates, &count);
        if (FAILED(hr) || count == 0)
            return false;

        *outActivate = activates[0];
        (*outActivate)->AddRef();

        WCHAR* friendly = nullptr;
        UINT32 len = 0;
        if (SUCCEEDED(activates[0]->GetAllocatedString(MFT_FRIENDLY_NAME_Attribute, &friendly, &len)) && friendly)
        {
            outName = friendly;
            CoTaskMemFree(friendly);
        }

        for (UINT32 i = 0; i < count; ++i)
            activates[i]->Release();
        CoTaskMemFree(activates);
        return true;
    }

    void SetVariantU32(ICodecAPI* api, const GUID& key, UINT32 value)
    {
        VARIANT v;
        VariantInit(&v);
        v.vt = VT_UI4;
        v.ulVal = value;
        api->SetValue(&key, &v);
    }

    void SetVariantBool(ICodecAPI* api, const GUID& key, bool value)
    {
        VARIANT v;
        VariantInit(&v);
        v.vt = VT_BOOL;
        v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE;
        api->SetValue(&key, &v);
    }

    void ExtractSamplePacket(IMFSample* outSample, uint64_t fallbackTimestampUs, std::vector<EncodedPacket>& outPackets)
    {
        ComPtr<IMFMediaBuffer> contig;
        if (SUCCEEDED(outSample->ConvertToContiguousBuffer(&contig)))
        {
            BYTE* ptr = nullptr;
            DWORD len = 0;
            if (SUCCEEDED(contig->Lock(&ptr, nullptr, &len)) && ptr && len > 0)
            {
                EncodedPacket pkt;
                pkt.Data.assign(ptr, ptr + len);
                LONGLONG sampleTime100ns = 0;
                pkt.TimestampUs = SUCCEEDED(outSample->GetSampleTime(&sampleTime100ns))
                    ? static_cast<uint64_t>(sampleTime100ns / 10LL)
                    : fallbackTimestampUs;
                UINT32 cleanPoint = 0;
                outSample->GetUINT32(MFSampleExtension_CleanPoint, &cleanPoint);
                pkt.IsKeyframe = cleanPoint != 0;
                outPackets.push_back(std::move(pkt));
                contig->Unlock();
            }
        }
    }
}

MfHardwareEncoder::~MfHardwareEncoder()
{
    if (_mft)
    {
        _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_END_OF_STREAM, 0);
        _mft->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
    }
}

void MfHardwareEncoder::QueryCapabilities(
    bool& outHwH264,
    std::wstring& outH264Name,
    bool& outHwHevc,
    std::wstring& outHevcName)
{
    ComPtr<IMFActivate> act;
    outHwH264 = TryPickEncoder(MFVideoFormat_H264, true, &act, outH264Name);
    act.Reset();
    outHwHevc = TryPickEncoder(MFVideoFormat_HEVC, true, &act, outHevcName);
}

HRESULT MfHardwareEncoder::Initialize(
    ID3D11Device* d3dDevice,
    int32_t width,
    int32_t height,
    int32_t fps,
    int32_t bitrateBps,
    bool useHevc,
    bool preferHardware)
{
    EnsureMfStarted();

    _d3dDevice = d3dDevice;
    if (_d3dDevice)
        _d3dDevice->GetImmediateContext(&_d3dContext);
    _width = width;
    _height = height;
    _isAsyncMft = false;
    _useD3dSamples = false;
    _pendingNeedInput = 0;
    _sentSequenceHeader = false;
    _sequenceHeader.clear();

    const GUID subtype = useHevc ? MFVideoFormat_HEVC : MFVideoFormat_H264;
    ComPtr<IMFActivate> activate;
    if (!preferHardware || !TryPickEncoder(subtype, true, &activate, _encoderName))
    {
        if (!TryPickEncoder(subtype, false, &activate, _encoderName))
            return MF_E_TOPO_CODEC_NOT_FOUND;
    }

    HRESULT hr = activate->ActivateObject(IID_PPV_ARGS(&_mft));
    if (FAILED(hr))
        return hr;

    ComPtr<IMFAttributes> attrs;
    UINT32 d3d11Aware = 0;
    if (SUCCEEDED(_mft->GetAttributes(&attrs)))
    {
        UINT32 asyncFlag = 0;
        if (SUCCEEDED(attrs->GetUINT32(MF_TRANSFORM_ASYNC, &asyncFlag)) && asyncFlag != 0)
        {
            _isAsyncMft = true;
            attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE);
            _mft.As(&_eventGen);
        }
        attrs->GetUINT32(MF_SA_D3D11_AWARE, &d3d11Aware);
    }

    if (d3dDevice && d3d11Aware != 0)
    {
        if (SUCCEEDED(MFCreateDXGIDeviceManager(&_resetToken, &_dxgiManager)) &&
            SUCCEEDED(_dxgiManager->ResetDevice(d3dDevice, _resetToken)))
        {
            if (SUCCEEDED(_mft->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(_dxgiManager.Get()))))
            {
                _useD3dSamples = true;
            }
        }
    }

    if (!_useD3dSamples && _d3dDevice)
    {
        D3D11_TEXTURE2D_DESC stDesc{};
        stDesc.Width = _width;
        stDesc.Height = _height;
        stDesc.MipLevels = 1;
        stDesc.ArraySize = 1;
        stDesc.Format = DXGI_FORMAT_NV12;
        stDesc.SampleDesc.Count = 1;
        stDesc.Usage = D3D11_USAGE_STAGING;
        stDesc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        _d3dDevice->CreateTexture2D(&stDesc, nullptr, &_stagingNv12);
    }

    hr = _mft->GetStreamIDs(1, &_inputStreamId, 1, &_outputStreamId);
    if (hr == E_NOTIMPL)
    {
        _inputStreamId = 0;
        _outputStreamId = 0;
        hr = S_OK;
    }
    if (FAILED(hr))
        return hr;

    if (SUCCEEDED(_mft.As(&_codecApi)))
    {
        SetVariantBool(_codecApi.Get(), CODECAPI_AVLowLatencyMode, true);
        SetVariantU32(_codecApi.Get(), CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_LowDelayVBR);
        SetVariantU32(_codecApi.Get(), CODECAPI_AVEncCommonMeanBitRate, static_cast<UINT32>(bitrateBps));
        SetVariantU32(_codecApi.Get(), CODECAPI_AVEncMPVDefaultBPictureCount, 0);
        SetVariantU32(_codecApi.Get(), CODECAPI_AVEncMPVGOPSize, static_cast<UINT32>(fps * 2));
    }

    hr = ConfigureTypes(width, height, fps, bitrateBps, useHevc);
    if (FAILED(hr))
        return hr;

    hr = _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0);
    if (FAILED(hr)) return hr;
    hr = _mft->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0);
    return hr;
}

HRESULT MfHardwareEncoder::ConfigureTypes(int32_t width, int32_t height, int32_t fps, int32_t bitrateBps, bool useHevc)
{
    ComPtr<IMFMediaType> outType;
    HRESULT hr = MFCreateMediaType(&outType);
    if (FAILED(hr)) return hr;

    outType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
    outType->SetGUID(MF_MT_SUBTYPE, useHevc ? MFVideoFormat_HEVC : MFVideoFormat_H264);
    outType->SetUINT32(MF_MT_AVG_BITRATE, static_cast<UINT32>(bitrateBps));
    MFSetAttributeSize(outType.Get(), MF_MT_FRAME_SIZE, width, height);
    MFSetAttributeRatio(outType.Get(), MF_MT_FRAME_RATE, fps, 1);
    outType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);
    outType->SetUINT32(MF_MT_MPEG2_PROFILE, useHevc ? eAVEncH265VProfile_Main_420_8 : eAVEncH264VProfile_Main);

    hr = _mft->SetOutputType(_outputStreamId, outType.Get(), 0);
    if (FAILED(hr))
    {
        // Retry without explicit profile in case hardware MFT picks its own default profile.
        outType->DeleteItem(MF_MT_MPEG2_PROFILE);
        hr = _mft->SetOutputType(_outputStreamId, outType.Get(), 0);
        if (FAILED(hr)) return hr;
    }

    ComPtr<IMFMediaType> inType;
    for (DWORD i = 0; ; ++i)
    {
        ComPtr<IMFMediaType> candidate;
        if (_mft->GetInputAvailableType(_inputStreamId, i, &candidate) == MF_E_NO_MORE_TYPES)
            break;

        GUID sub{};
        if (SUCCEEDED(candidate->GetGUID(MF_MT_SUBTYPE, &sub)) && sub == MFVideoFormat_NV12)
        {
            inType = candidate;
            break;
        }
    }

    if (!inType)
    {
        MFCreateMediaType(&inType);
        inType->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video);
        inType->SetGUID(MF_MT_SUBTYPE, MFVideoFormat_NV12);
    }

    MFSetAttributeSize(inType.Get(), MF_MT_FRAME_SIZE, width, height);
    MFSetAttributeRatio(inType.Get(), MF_MT_FRAME_RATE, fps, 1);
    inType->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive);

    hr = _mft->SetInputType(_inputStreamId, inType.Get(), 0);
    if (FAILED(hr)) return hr;

    ComPtr<IMFMediaType> actualOut;
    if (SUCCEEDED(_mft->GetOutputCurrentType(_outputStreamId, &actualOut)))
    {
        UINT32 seqLen = 0;
        if (SUCCEEDED(actualOut->GetBlobSize(MF_MT_MPEG_SEQUENCE_HEADER, &seqLen)) && seqLen > 0)
        {
            _sequenceHeader.resize(seqLen);
            actualOut->GetBlob(MF_MT_MPEG_SEQUENCE_HEADER, _sequenceHeader.data(), seqLen, nullptr);
        }
    }
    return S_OK;
}

void MfHardwareEncoder::RequestKeyFrame()
{
    _forceIdr.store(true, std::memory_order_release);
}

HRESULT MfHardwareEncoder::SetBitrate(int32_t bitrateBps)
{
    if (!_codecApi) return E_NOINTERFACE;
    VARIANT v;
    VariantInit(&v);
    v.vt = VT_UI4;
    v.ulVal = static_cast<UINT32>(bitrateBps);
    return _codecApi->SetValue(&CODECAPI_AVEncCommonMeanBitRate, &v);
}

HRESULT MfHardwareEncoder::CreateSampleFromTexture(ID3D11Texture2D* nv12Texture, uint64_t timestampUs, IMFSample** outSample)
{
    ComPtr<IMFMediaBuffer> buffer;
    HRESULT hr = S_OK;

    if (_useD3dSamples)
    {
        hr = MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv12Texture, 0, FALSE, &buffer);
        if (FAILED(hr)) return hr;
    }
    else
    {
        if (!_d3dContext || !_stagingNv12)
            return E_POINTER;

        _d3dContext->CopyResource(_stagingNv12.Get(), nv12Texture);

        D3D11_MAPPED_SUBRESOURCE mapped{};
        hr = _d3dContext->Map(_stagingNv12.Get(), 0, D3D11_MAP_READ, 0, &mapped);
        if (FAILED(hr)) return hr;

        const DWORD yBytes = static_cast<DWORD>(_width * _height);
        const DWORD uvBytes = static_cast<DWORD>(_width * (_height / 2));
        const DWORD totalBytes = yBytes + uvBytes;

        hr = MFCreateMemoryBuffer(totalBytes, &buffer);
        if (SUCCEEDED(hr))
        {
            BYTE* dst = nullptr;
            if (SUCCEEDED(buffer->Lock(&dst, nullptr, nullptr)) && dst)
            {
                const BYTE* src = static_cast<const BYTE*>(mapped.pData);
                for (int row = 0; row < _height; ++row)
                {
                    std::memcpy(dst + row * _width, src + row * mapped.RowPitch, _width);
                }
                const BYTE* srcUv = src + _height * mapped.RowPitch;
                BYTE* dstUv = dst + yBytes;
                for (int row = 0; row < _height / 2; ++row)
                {
                    std::memcpy(dstUv + row * _width, srcUv + row * mapped.RowPitch, _width);
                }
                buffer->Unlock();
                buffer->SetCurrentLength(totalBytes);
            }
        }
        _d3dContext->Unmap(_stagingNv12.Get(), 0);
        if (FAILED(hr)) return hr;
    }

    ComPtr<IMFSample> sample;
    hr = MFCreateSample(&sample);
    if (FAILED(hr)) return hr;

    sample->AddBuffer(buffer.Get());
    sample->SetSampleTime(static_cast<LONGLONG>(timestampUs) * 10LL);
    sample->SetSampleDuration(166666LL);
    *outSample = sample.Detach();
    return S_OK;
}

HRESULT MfHardwareEncoder::EncodeTexture(
    ID3D11Texture2D* nv12Texture,
    uint64_t timestampUs,
    std::vector<EncodedPacket>& outPackets)
{
    outPackets.clear();
    if (!_mft || !nv12Texture)
        return E_POINTER;

    if (!_sentSequenceHeader && !_sequenceHeader.empty())
    {
        EncodedPacket cfg;
        cfg.Data = _sequenceHeader;
        cfg.TimestampUs = timestampUs;
        cfg.IsCodecConfig = true;
        cfg.IsKeyframe = false;
        outPackets.push_back(std::move(cfg));
        _sentSequenceHeader = true;
    }

    if (_forceIdr.exchange(false, std::memory_order_acq_rel) && _codecApi)
    {
        SetVariantBool(_codecApi.Get(), CODECAPI_AVEncVideoForceKeyFrame, true);
    }

    ComPtr<IMFSample> sample;
    HRESULT hr = CreateSampleFromTexture(nv12Texture, timestampUs, &sample);
    if (FAILED(hr)) return hr;

    if (_isAsyncMft && _eventGen)
    {
        if (_pendingNeedInput <= 0)
            DrainAsyncEvents(timestampUs, outPackets, true);

        if (_pendingNeedInput > 0)
        {
            hr = _mft->ProcessInput(_inputStreamId, sample.Get(), 0);
            if (SUCCEEDED(hr))
                _pendingNeedInput--;
        }
        DrainAsyncEvents(timestampUs, outPackets, false);
        return hr;
    }

    hr = _mft->ProcessInput(_inputStreamId, sample.Get(), 0);
    if (hr == MF_E_NOTACCEPTING)
    {
        DrainSyncOutput(timestampUs, outPackets);
        hr = _mft->ProcessInput(_inputStreamId, sample.Get(), 0);
    }
    if (FAILED(hr))
        return hr;

    DrainSyncOutput(timestampUs, outPackets);
    return S_OK;
}

void MfHardwareEncoder::DrainAsyncEvents(uint64_t fallbackTimestampUs, std::vector<EncodedPacket>& outPackets, bool waitForNeedInput)
{
    for (int spin = 0; spin < 16; ++spin)
    {
        ComPtr<IMFMediaEvent> ev;
        HRESULT hr = _eventGen->GetEvent(waitForNeedInput && _pendingNeedInput == 0 ? 0 : MF_EVENT_FLAG_NO_WAIT, &ev);
        if (hr == MF_E_NO_EVENTS_AVAILABLE)
            break;
        if (FAILED(hr) || !ev)
            break;

        MediaEventType met = MEUnknown;
        ev->GetType(&met);
        if (met == METransformNeedInput)
        {
            _pendingNeedInput++;
            if (waitForNeedInput) break;
        }
        else if (met == METransformHaveOutput)
        {
            MFT_OUTPUT_DATA_BUFFER outBuf{};
            outBuf.dwStreamID = _outputStreamId;
            DWORD status = 0;
            HRESULT phr = _mft->ProcessOutput(0, 1, &outBuf, &status);
            if (SUCCEEDED(phr) && outBuf.pSample)
            {
                ExtractSamplePacket(outBuf.pSample, fallbackTimestampUs, outPackets);
                outBuf.pSample->Release();
            }
            if (outBuf.pEvents) outBuf.pEvents->Release();
        }
    }
}

void MfHardwareEncoder::DrainSyncOutput(uint64_t fallbackTimestampUs, std::vector<EncodedPacket>& outPackets)
{
    MFT_OUTPUT_STREAM_INFO streamInfo{};
    if (FAILED(_mft->GetOutputStreamInfo(_outputStreamId, &streamInfo)))
        return;

    const bool mftAllocates = (streamInfo.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES) != 0;

    for (;;)
    {
        MFT_OUTPUT_DATA_BUFFER outBuf{};
        outBuf.dwStreamID = _outputStreamId;
        ComPtr<IMFSample> ownedSample;
        if (!mftAllocates)
        {
            if (FAILED(MFCreateSample(&ownedSample)))
                break;
            ComPtr<IMFMediaBuffer> buf;
            DWORD sz = streamInfo.cbSize > 0 ? streamInfo.cbSize : (1024 * 1024);
            if (FAILED(MFCreateMemoryBuffer(sz, &buf)))
                break;
            ownedSample->AddBuffer(buf.Get());
            outBuf.pSample = ownedSample.Get();
        }

        DWORD status = 0;
        HRESULT hr = _mft->ProcessOutput(0, 1, &outBuf, &status);
        if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT)
        {
            if (outBuf.pEvents) outBuf.pEvents->Release();
            break;
        }
        if (hr == MF_E_TRANSFORM_STREAM_CHANGE)
        {
            ComPtr<IMFMediaType> newType;
            if (SUCCEEDED(_mft->GetOutputAvailableType(_outputStreamId, 0, &newType)))
                _mft->SetOutputType(_outputStreamId, newType.Get(), 0);
            if (outBuf.pEvents) outBuf.pEvents->Release();
            continue;
        }
        if (FAILED(hr))
        {
            if (outBuf.pEvents) outBuf.pEvents->Release();
            break;
        }

        if (outBuf.pSample)
        {
            ExtractSamplePacket(outBuf.pSample, fallbackTimestampUs, outPackets);
            if (mftAllocates)
                outBuf.pSample->Release();
        }
        if (outBuf.pEvents) outBuf.pEvents->Release();
    }
}
