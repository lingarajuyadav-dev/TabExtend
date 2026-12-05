#pragma once

#define NOMINMAX
#include <windows.h>
#include <d3d11_4.h>
#include <dxgi1_5.h>
#include <wrl/client.h>
#include <string>
#include <vector>

namespace TabExtend::Native
{
    class DxgiCapturer
    {
    public:
        DxgiCapturer() = default;
        ~DxgiCapturer();

        HRESULT Initialize(const wchar_t* targetDeviceName, int32_t targetWidth, int32_t targetHeight);
        HRESULT AcquireNv12Frame(uint32_t timeoutMs, ID3D11Texture2D** outNv12Texture, uint64_t& outTimestampUs, bool& outTimedOut);

        ID3D11Device* GetDevice() const { return _device.Get(); }
        ID3D11DeviceContext* GetContext() const { return _context.Get(); }
        int32_t GetOutputWidth() const { return _targetWidth; }
        int32_t GetOutputHeight() const { return _targetHeight; }
        bool IsUsingGdiFallback() const { return _useGdiFallback; }

    private:
        HRESULT ReacquireDuplication();
        HRESULT EnsureVideoProcessor(int32_t srcWidth, int32_t srcHeight);
        HRESULT InitGdiFallback();
        HRESULT CaptureGdiFrame(ID3D11Texture2D** outNv12Texture, uint64_t& outTimestampUs);

        std::wstring _targetDeviceName;
        int32_t _targetWidth = 0;
        int32_t _targetHeight = 0;
        int32_t _srcWidth = 0;
        int32_t _srcHeight = 0;
        RECT _monitorRect{ 0, 0, 1920, 1200 };
        bool _useGdiFallback = false;

        Microsoft::WRL::ComPtr<IDXGIAdapter1> _adapter;
        Microsoft::WRL::ComPtr<IDXGIOutput1> _output1;
        Microsoft::WRL::ComPtr<ID3D11Device> _device;
        Microsoft::WRL::ComPtr<ID3D11DeviceContext> _context;
        Microsoft::WRL::ComPtr<IDXGIOutputDuplication> _duplication;

        Microsoft::WRL::ComPtr<ID3D11VideoDevice> _videoDevice;
        Microsoft::WRL::ComPtr<ID3D11VideoContext> _videoContext;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorEnumerator> _vpEnum;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessor> _vp;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> _nv12Surface;
        Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> _vpOutView;

        // GDI fallback resources (used when DXGI DuplicateOutput is unsupported on Basic Render / hybrid GPU)
        HDC _gdiScreenDc = nullptr;
        HDC _gdiMemDc = nullptr;
        HBITMAP _gdiBitmap = nullptr;
        void* _gdiBits = nullptr;
        std::vector<uint8_t> _nv12Scratch;
        bool _useCpuNv12Fallback = false;
        Microsoft::WRL::ComPtr<ID3D11Texture2D> _gdiBgraTexture;
    };
}
