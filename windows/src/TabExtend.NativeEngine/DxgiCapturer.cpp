#include "DxgiCapturer.h"
#include <vector>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")

using Microsoft::WRL::ComPtr;
using namespace TabExtend::Native;

DxgiCapturer::~DxgiCapturer()
{
    if (_duplication)
        _duplication->ReleaseFrame();
}

HRESULT DxgiCapturer::Initialize(const wchar_t* targetDeviceName, int32_t targetWidth, int32_t targetHeight)
{
    _targetDeviceName = targetDeviceName ? targetDeviceName : L"";
    _targetWidth = targetWidth;
    _targetHeight = targetHeight;

    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr))
        return hr;

    ComPtr<IDXGIAdapter1> matchedAdapter;
    ComPtr<IDXGIOutput> matchedOutput;

    for (UINT a = 0; ; ++a)
    {
        ComPtr<IDXGIAdapter1> adapter;
        if (factory->EnumAdapters1(a, &adapter) == DXGI_ERROR_NOT_FOUND)
            break;

        for (UINT o = 0; ; ++o)
        {
            ComPtr<IDXGIOutput> output;
            if (adapter->EnumOutputs(o, &output) == DXGI_ERROR_NOT_FOUND)
                break;

            DXGI_OUTPUT_DESC desc{};
            output->GetDesc(&desc);

            if (!_targetDeviceName.empty())
            {
                if (_wcsicmp(desc.DeviceName, _targetDeviceName.c_str()) == 0)
                {
                    matchedAdapter = adapter;
                    matchedOutput = output;
                    break;
                }
            }
            else if (!matchedOutput)
            {
                // Fallback: choose the first attached secondary output if no name was supplied.
                if (desc.AttachedToDesktop)
                {
                    matchedAdapter = adapter;
                    matchedOutput = output;
                }
            }
        }
        if (matchedOutput)
            break;
    }

    if (!matchedOutput)
        return DXGI_ERROR_NOT_FOUND;

    _adapter = matchedAdapter;
    hr = matchedOutput.As(&_output1);
    if (FAILED(hr))
        return hr;

    const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    hr = D3D11CreateDevice(
        _adapter.Get(),
        D3D_DRIVER_TYPE_UNKNOWN,
        nullptr,
        flags,
        levels,
        ARRAYSIZE(levels),
        D3D11_SDK_VERSION,
        &_device,
        nullptr,
        &_context);

    if (FAILED(hr))
        return hr;

    ComPtr<ID3D11Multithread> multithread;
    if (SUCCEEDED(_device.As(&multithread)))
        multithread->SetMultithreadProtected(TRUE);

    return ReacquireDuplication();
}

HRESULT DxgiCapturer::ReacquireDuplication()
{
    _duplication.Reset();
    if (!_output1 || !_device)
        return E_POINTER;

    HRESULT hr = _output1->DuplicateOutput(_device.Get(), &_duplication);
    if (SUCCEEDED(hr))
    {
        DXGI_OUTDUPL_DESC duplDesc{};
        _duplication->GetDesc(&duplDesc);
        _srcWidth = static_cast<int32_t>(duplDesc.ModeDesc.Width);
        _srcHeight = static_cast<int32_t>(duplDesc.ModeDesc.Height);
        if (_targetWidth <= 0) _targetWidth = _srcWidth;
        if (_targetHeight <= 0) _targetHeight = _srcHeight;
        hr = EnsureVideoProcessor(_srcWidth, _srcHeight);
    }
    return hr;
}

HRESULT DxgiCapturer::EnsureVideoProcessor(int32_t srcWidth, int32_t srcHeight)
{
    HRESULT hr = _device.As(&_videoDevice);
    if (FAILED(hr)) return hr;
    hr = _context.As(&_videoContext);
    if (FAILED(hr)) return hr;

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC contentDesc{};
    contentDesc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    contentDesc.InputWidth = srcWidth;
    contentDesc.InputHeight = srcHeight;
    contentDesc.OutputWidth = _targetWidth;
    contentDesc.OutputHeight = _targetHeight;
    contentDesc.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;

    _vpEnum.Reset();
    _vp.Reset();
    hr = _videoDevice->CreateVideoProcessorEnumerator(&contentDesc, &_vpEnum);
    if (FAILED(hr)) return hr;
    hr = _videoDevice->CreateVideoProcessor(_vpEnum.Get(), 0, &_vp);
    if (FAILED(hr)) return hr;

    D3D11_TEXTURE2D_DESC nv12Desc{};
    nv12Desc.Width = _targetWidth;
    nv12Desc.Height = _targetHeight;
    nv12Desc.MipLevels = 1;
    nv12Desc.ArraySize = 1;
    nv12Desc.Format = DXGI_FORMAT_NV12;
    nv12Desc.SampleDesc.Count = 1;
    nv12Desc.Usage = D3D11_USAGE_DEFAULT;
    nv12Desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

    _nv12Surface.Reset();
    hr = _device->CreateTexture2D(&nv12Desc, nullptr, &_nv12Surface);
    if (FAILED(hr)) return hr;

    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outDesc{};
    outDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    _vpOutView.Reset();
    return _videoDevice->CreateVideoProcessorOutputView(_nv12Surface.Get(), _vpEnum.Get(), &outDesc, &_vpOutView);
}

HRESULT DxgiCapturer::AcquireNv12Frame(
    uint32_t timeoutMs,
    ID3D11Texture2D** outNv12Texture,
    uint64_t& outTimestampUs,
    bool& outTimedOut)
{
    outTimedOut = false;
    *outNv12Texture = nullptr;

    if (!_duplication)
    {
        HRESULT hr = ReacquireDuplication();
        if (FAILED(hr)) return hr;
    }

    DXGI_OUTDUPL_FRAME_INFO frameInfo{};
    ComPtr<IDXGIResource> resource;
    HRESULT hr = _duplication->AcquireNextFrame(timeoutMs, &frameInfo, &resource);
    if (hr == DXGI_ERROR_WAIT_TIMEOUT)
    {
        outTimedOut = true;
        return S_OK;
    }
    if (hr == DXGI_ERROR_ACCESS_LOST)
    {
        _duplication.Reset();
        return ReacquireDuplication();
    }
    if (FAILED(hr))
        return hr;

    ComPtr<ID3D11Texture2D> desktopTex;
    hr = resource.As(&desktopTex);
    if (SUCCEEDED(hr))
    {
        D3D11_TEXTURE2D_DESC desc{};
        desktopTex->GetDesc(&desc);
        if (static_cast<int32_t>(desc.Width) != _srcWidth || static_cast<int32_t>(desc.Height) != _srcHeight)
        {
            _srcWidth = static_cast<int32_t>(desc.Width);
            _srcHeight = static_cast<int32_t>(desc.Height);
            EnsureVideoProcessor(_srcWidth, _srcHeight);
        }

        // Convert BGRA -> NV12 (and scale if virtual display differs from target stream size) directly on GPU.
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inDesc{};
        inDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorInputView> inView;
        hr = _videoDevice->CreateVideoProcessorInputView(desktopTex.Get(), _vpEnum.Get(), &inDesc, &inView);
        if (SUCCEEDED(hr))
        {
            D3D11_VIDEO_PROCESSOR_STREAM stream{};
            stream.Enable = TRUE;
            stream.pInputSurface = inView.Get();

            RECT srcRect{ 0, 0, _srcWidth, _srcHeight };
            RECT dstRect{ 0, 0, _targetWidth, _targetHeight };
            _videoContext->VideoProcessorSetStreamSourceRect(_vp.Get(), 0, TRUE, &srcRect);
            _videoContext->VideoProcessorSetStreamDestRect(_vp.Get(), 0, TRUE, &dstRect);
            _videoContext->VideoProcessorSetOutputTargetRect(_vp.Get(), TRUE, &dstRect);

            hr = _videoContext->VideoProcessorBlt(_vp.Get(), _vpOutView.Get(), 0, 1, &stream);
        }
    }

    _duplication->ReleaseFrame();

    if (SUCCEEDED(hr))
    {
        LARGE_INTEGER qpcFreq{}, qpcNow{};
        QueryPerformanceFrequency(&qpcFreq);
        QueryPerformanceCounter(&qpcNow);
        outTimestampUs = static_cast<uint64_t>((qpcNow.QuadPart * 1000000ULL) / qpcFreq.QuadPart);
        _nv12Surface.CopyTo(outNv12Texture);
    }
    return hr;
}
