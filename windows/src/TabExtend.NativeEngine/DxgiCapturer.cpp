#include "DxgiCapturer.h"
#include <algorithm>
#include <cstring>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")

using Microsoft::WRL::ComPtr;
using namespace TabExtend::Native;

namespace
{
    struct MonitorMatchState
    {
        std::wstring TargetName;
        RECT FoundRect{};
        bool Found = false;
    };

    BOOL CALLBACK FindMonitorRectProc(HMONITOR hMon, HDC, LPRECT, LPARAM lParam)
    {
        auto* state = reinterpret_cast<MonitorMatchState*>(lParam);
        MONITORINFOEXW mi{};
        mi.cbSize = sizeof(mi);
        if (GetMonitorInfoW(hMon, &mi))
        {
            if (!state->TargetName.empty())
            {
                if (_wcsicmp(mi.szDevice, state->TargetName.c_str()) == 0)
                {
                    state->FoundRect = mi.rcMonitor;
                    state->Found = true;
                    return FALSE;
                }
            }
            else if (!state->Found)
            {
                state->FoundRect = mi.rcMonitor;
                state->Found = true;
            }
        }
        return TRUE;
    }

    ComPtr<IDXGIAdapter1> FindBestHardwareAdapter(IDXGIFactory1* factory)
    {
        ComPtr<IDXGIAdapter1> fallback;
        for (UINT a = 0; ; ++a)
        {
            ComPtr<IDXGIAdapter1> ad;
            if (factory->EnumAdapters1(a, &ad) == DXGI_ERROR_NOT_FOUND)
                break;
            DXGI_ADAPTER_DESC1 desc{};
            ad->GetDesc1(&desc);
            if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) || desc.VendorId == 0x1414)
            {
                if (!fallback) fallback = ad;
                continue;
            }
            return ad; // First discrete/integrated hardware GPU (Intel/AMD/NVIDIA)
        }
        return fallback;
    }
}

DxgiCapturer::~DxgiCapturer()
{
    if (_duplication)
        _duplication->ReleaseFrame();
    if (_gdiBitmap) DeleteObject(_gdiBitmap);
    if (_gdiMemDc) DeleteDC(_gdiMemDc);
    if (_gdiScreenDc) ReleaseDC(nullptr, _gdiScreenDc);
}

HRESULT DxgiCapturer::Initialize(const wchar_t* targetDeviceName, int32_t targetWidth, int32_t targetHeight)
{
    _targetDeviceName = targetDeviceName ? targetDeviceName : L"";
    _targetWidth = targetWidth;
    _targetHeight = targetHeight;
    _useGdiFallback = false;

    MonitorMatchState monState;
    monState.TargetName = _targetDeviceName;
    EnumDisplayMonitors(nullptr, nullptr, FindMonitorRectProc, reinterpret_cast<LPARAM>(&monState));
    if (monState.Found)
    {
        _monitorRect = monState.FoundRect;
    }
    else
    {
        _monitorRect = RECT{ 0, 0, GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN) };
    }

    ComPtr<IDXGIFactory1> factory;
    HRESULT hr = CreateDXGIFactory1(IID_PPV_ARGS(&factory));
    if (FAILED(hr))
        return hr;

    ComPtr<IDXGIAdapter1> matchedAdapter;
    ComPtr<IDXGIOutput> matchedOutput;
    DXGI_ADAPTER_DESC1 matchedAdapterDesc{};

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
                    _monitorRect = desc.DesktopCoordinates;
                    break;
                }
            }
            else if (!matchedOutput && desc.AttachedToDesktop)
            {
                matchedAdapter = adapter;
                matchedOutput = output;
                _monitorRect = desc.DesktopCoordinates;
            }
        }
        if (matchedOutput)
            break;
    }

    if (matchedAdapter)
        matchedAdapter->GetDesc1(&matchedAdapterDesc);

    const bool outputIsBasicRender = !matchedAdapter ||
        (matchedAdapterDesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0 ||
        matchedAdapterDesc.VendorId == 0x1414;

    if (matchedOutput && !outputIsBasicRender)
    {
        _adapter = matchedAdapter;
        matchedOutput.As(&_output1);
    }
    else
    {
        // Hybrid-GPU or Microsoft Basic Render output: bind D3D11 to the real hardware GPU
        // so VideoProcessor + HW encoder (AMF/NVENC/QSV) work, and use GDI capture if DXGI dup fails.
        _adapter = FindBestHardwareAdapter(factory.Get());
        if (matchedOutput)
            matchedOutput.As(&_output1);
    }

    const D3D_FEATURE_LEVEL levels[] = { D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0 };
    UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;
    hr = D3D11CreateDevice(
        _adapter.Get(),
        _adapter ? D3D_DRIVER_TYPE_UNKNOWN : D3D_DRIVER_TYPE_HARDWARE,
        nullptr,
        flags,
        levels,
        ARRAYSIZE(levels),
        D3D11_SDK_VERSION,
        &_device,
        nullptr,
        &_context);

    if (FAILED(hr))
    {
        hr = D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_WARP, nullptr, flags,
            levels, ARRAYSIZE(levels), D3D11_SDK_VERSION, &_device, nullptr, &_context);
        if (FAILED(hr)) return hr;
    }

    ComPtr<ID3D11Multithread> multithread;
    if (SUCCEEDED(_device.As(&multithread)))
        multithread->SetMultithreadProtected(TRUE);

    if (!outputIsBasicRender && _output1 && SUCCEEDED(ReacquireDuplication()))
    {
        return S_OK;
    }

    // Fallback to GDI screen capture -> D3D11 VideoProcessor (NV12)
    return InitGdiFallback();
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

HRESULT DxgiCapturer::InitGdiFallback()
{
    _useGdiFallback = true;
    _srcWidth = std::max<int32_t>(1, _monitorRect.right - _monitorRect.left);
    _srcHeight = std::max<int32_t>(1, _monitorRect.bottom - _monitorRect.top);
    if (_targetWidth <= 0) _targetWidth = _srcWidth;
    if (_targetHeight <= 0) _targetHeight = _srcHeight;

    HRESULT hr = EnsureVideoProcessor(_srcWidth, _srcHeight);
    if (FAILED(hr)) return hr;

    _gdiScreenDc = GetDC(nullptr);
    _gdiMemDc = CreateCompatibleDC(_gdiScreenDc);
    if (!_gdiScreenDc || !_gdiMemDc)
        return E_FAIL;

    BITMAPINFO bmi{};
    bmi.bmiHeader.biSize = sizeof(BITMAPINFOHEADER);
    bmi.bmiHeader.biWidth = _srcWidth;
    bmi.bmiHeader.biHeight = -_srcHeight; // Top-down DIB
    bmi.bmiHeader.biPlanes = 1;
    bmi.bmiHeader.biBitCount = 32;
    bmi.bmiHeader.biCompression = BI_RGB;

    _gdiBitmap = CreateDIBSection(_gdiMemDc, &bmi, DIB_RGB_COLORS, &_gdiBits, nullptr, 0);
    if (!_gdiBitmap || !_gdiBits)
        return E_OUTOFMEMORY;

    SelectObject(_gdiMemDc, _gdiBitmap);

    D3D11_TEXTURE2D_DESC texDesc{};
    texDesc.Width = _srcWidth;
    texDesc.Height = _srcHeight;
    texDesc.MipLevels = 1;
    texDesc.ArraySize = 1;
    texDesc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    texDesc.SampleDesc.Count = 1;
    texDesc.Usage = D3D11_USAGE_DEFAULT;
    texDesc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;

    return _device->CreateTexture2D(&texDesc, nullptr, &_gdiBgraTexture);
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

HRESULT DxgiCapturer::CaptureGdiFrame(ID3D11Texture2D** outNv12Texture, uint64_t& outTimestampUs)
{
    if (!_gdiScreenDc || !_gdiMemDc || !_gdiBgraTexture)
        return E_POINTER;

    BitBlt(_gdiMemDc, 0, 0, _srcWidth, _srcHeight,
        _gdiScreenDc, _monitorRect.left, _monitorRect.top, SRCCOPY | CAPTUREBLT);

    // Draw mouse cursor if inside the captured monitor bounds
    CURSORINFO ci{ sizeof(ci) };
    if (GetCursorInfo(&ci) && (ci.flags & CURSOR_SHOWING))
    {
        if (ci.ptScreenPos.x >= _monitorRect.left && ci.ptScreenPos.x < _monitorRect.right &&
            ci.ptScreenPos.y >= _monitorRect.top && ci.ptScreenPos.y < _monitorRect.bottom)
        {
            ICONINFO ii{};
            if (GetIconInfo(ci.hCursor, &ii))
            {
                DrawIconEx(_gdiMemDc,
                    ci.ptScreenPos.x - _monitorRect.left - static_cast<int>(ii.xHotspot),
                    ci.ptScreenPos.y - _monitorRect.top - static_cast<int>(ii.yHotspot),
                    ci.hCursor, 0, 0, 0, nullptr, DI_NORMAL);
                if (ii.hbmMask) DeleteObject(ii.hbmMask);
                if (ii.hbmColor) DeleteObject(ii.hbmColor);
            }
        }
    }

    _context->UpdateSubresource(_gdiBgraTexture.Get(), 0, nullptr, _gdiBits, _srcWidth * 4, 0);

    HRESULT hr = E_FAIL;
    if (!_useCpuNv12Fallback)
    {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inDesc{};
        inDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorInputView> inView;
        hr = _videoDevice->CreateVideoProcessorInputView(_gdiBgraTexture.Get(), _vpEnum.Get(), &inDesc, &inView);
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
        if (FAILED(hr))
        {
            _useCpuNv12Fallback = true;
        }
    }

    if (_useCpuNv12Fallback)
    {
        // Universal BGRA -> NV12 bilinear/nearest downsample fallback when GPU VideoProcessor rejects input view.
        const size_t ySize = static_cast<size_t>(_targetWidth) * _targetHeight;
        const size_t uvSize = ySize / 2;
        _nv12Scratch.resize(ySize + uvSize);

        const uint8_t* srcBgra = static_cast<const uint8_t*>(_gdiBits);
        uint8_t* dstY = _nv12Scratch.data();
        uint8_t* dstUv = dstY + ySize;

        for (int32_t y = 0; y < _targetHeight; ++y)
        {
            const int32_t sy = (y * _srcHeight) / _targetHeight;
            const uint8_t* srcRow = srcBgra + static_cast<size_t>(sy) * _srcWidth * 4;
            uint8_t* yRow = dstY + static_cast<size_t>(y) * _targetWidth;
            const bool writeUv = (y & 1) == 0;
            uint8_t* uvRow = writeUv ? (dstUv + static_cast<size_t>(y >> 1) * _targetWidth) : nullptr;

            for (int32_t x = 0; x < _targetWidth; ++x)
            {
                const int32_t sx = (x * _srcWidth) / _targetWidth;
                const uint8_t* px = srcRow + static_cast<size_t>(sx) * 4;
                const int32_t b = px[0], g = px[1], r = px[2];
                const int32_t luma = ((66 * r + 129 * g + 25 * b + 128) >> 8) + 16;
                yRow[x] = static_cast<uint8_t>(std::clamp(luma, 16, 235));

                if (writeUv && (x & 1) == 0)
                {
                    const int32_t u = ((-38 * r - 74 * g + 112 * b + 128) >> 8) + 128;
                    const int32_t v = ((112 * r - 94 * g - 18 * b + 128) >> 8) + 128;
                    uvRow[x] = static_cast<uint8_t>(std::clamp(u, 16, 240));
                    uvRow[x + 1] = static_cast<uint8_t>(std::clamp(v, 16, 240));
                }
            }
        }

        _context->UpdateSubresource(_nv12Surface.Get(), 0, nullptr, _nv12Scratch.data(), _targetWidth, 0);
        hr = S_OK;
    }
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

HRESULT DxgiCapturer::AcquireNv12Frame(
    uint32_t timeoutMs,
    ID3D11Texture2D** outNv12Texture,
    uint64_t& outTimestampUs,
    bool& outTimedOut)
{
    outTimedOut = false;
    *outNv12Texture = nullptr;

    if (_useGdiFallback)
    {
        return CaptureGdiFrame(outNv12Texture, outTimestampUs);
    }

    if (!_duplication)
    {
        HRESULT hr = ReacquireDuplication();
        if (FAILED(hr))
            return InitGdiFallback() == S_OK ? CaptureGdiFrame(outNv12Texture, outTimestampUs) : hr;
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
        if (FAILED(ReacquireDuplication()))
            return InitGdiFallback() == S_OK ? CaptureGdiFrame(outNv12Texture, outTimestampUs) : E_FAIL;
        return S_OK;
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
