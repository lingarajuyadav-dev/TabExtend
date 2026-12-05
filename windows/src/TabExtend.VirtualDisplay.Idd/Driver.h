#pragma once

#define NOMINMAX
#include <windows.h>
#include <wdf.h>
#include <IddCx.h>
#include <d3d11_4.h>
#include <dxgi1_5.h>

namespace TabExtend::Idd
{
    // {7D7A2A15-8C6E-4C48-B1E9-85A6D01B9901}
    inline constexpr GUID GUID_DEVINTERFACE_TABEXTEND_IDD = {
        0x7d7a2a15, 0x8c6e, 0x4c48, { 0xb1, 0xe9, 0x85, 0xa6, 0xd0, 0x1b, 0x99, 0x01 }
    };

    constexpr ULONG IOCTL_TABEXTEND_PLUG_MONITOR   = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x801, METHOD_BUFFERED, FILE_ANY_ACCESS);
    constexpr ULONG IOCTL_TABEXTEND_UNPLUG_MONITOR = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x802, METHOD_BUFFERED, FILE_ANY_ACCESS);
    constexpr ULONG IOCTL_TABEXTEND_SET_MODE       = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x803, METHOD_BUFFERED, FILE_ANY_ACCESS);

    struct DisplayModeRequest
    {
        UINT32 Width;
        UINT32 Height;
        UINT32 RefreshHz;
    };

    struct SwapChainProcessor
    {
        IDDCX_SWAPCHAIN SwapChain{ nullptr };
        HANDLE AvailableBufferEvent{ nullptr };
        HANDLE TerminateEvent{ nullptr };
        HANDLE Thread{ nullptr };
        ID3D11Device* D3DDevice{ nullptr };
        ID3D11DeviceContext* D3DContext{ nullptr };

        ~SwapChainProcessor();
        void Start(IDDCX_SWAPCHAIN swapChain, HANDLE availableBufferEvent, LUID adapterLuid);
        void Stop();
    };

    // POD structs for WDF object context (WDF zero-initializes contexts without calling C++ constructors).
    struct IndirectDeviceContext
    {
        WDFDEVICE WdfDevice;
        IDDCX_ADAPTER Adapter;
        IDDCX_MONITOR Monitor;
        LUID AdapterLuid;
        DisplayModeRequest ActiveMode;
        bool MonitorPluggedIn;
        SRWLOCK Lock;

        void Init(WDFDEVICE device);
        NTSTATUS EnsureMonitorPlugged(const DisplayModeRequest& mode);
        NTSTATUS UnplugMonitor();
        NTSTATUS UpdateMonitorModes(const DisplayModeRequest& mode);
    };

    struct IndirectMonitorContext
    {
        IndirectDeviceContext* DeviceContext;
        SwapChainProcessor* Processor;
    };
}

using TabExtendIndirectDeviceContext = TabExtend::Idd::IndirectDeviceContext;
using TabExtendIndirectMonitorContext = TabExtend::Idd::IndirectMonitorContext;

WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(TabExtendIndirectDeviceContext, GetIndirectDeviceContext);
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(TabExtendIndirectMonitorContext, GetIndirectMonitorContext);
