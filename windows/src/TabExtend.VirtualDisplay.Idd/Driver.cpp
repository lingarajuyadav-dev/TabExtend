#include "Driver.h"
#include "EdidBuilder.h"
#include <avrt.h>
#include <vector>

#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "avrt.lib")

using namespace TabExtend::Idd;

namespace
{
    struct ModeEntry
    {
        UINT32 Width;
        UINT32 Height;
        UINT32 RefreshHz;
    };

    // Supported 16:10 landscape & portrait modes + user-requested custom mode.
    constexpr ModeEntry kStandardModes[] = {
        { 1280, 800, 30 },  { 1280, 800, 45 },  { 1280, 800, 60 },
        { 1920, 1200, 30 }, { 1920, 1200, 45 }, { 1920, 1200, 60 },
        { 2560, 1600, 30 }, { 2560, 1600, 45 }, { 2560, 1600, 60 },
        { 2800, 1752, 30 }, { 2800, 1752, 45 }, { 2800, 1752, 60 },
        // Portrait equivalents for Galaxy Tab S7+
        { 800, 1280, 60 },  { 1200, 1920, 60 }, { 1600, 2560, 60 }, { 1752, 2800, 60 }
    };

    void FillDisplayConfigMode(DISPLAYCONFIG_VIDEO_SIGNAL_INFO& info, UINT32 width, UINT32 height, UINT32 hz)
    {
        RtlZeroMemory(&info, sizeof(info));
        const UINT32 hBlank = 160;
        const UINT32 vBlank = 48;
        const UINT32 hTotal = width + hBlank;
        const UINT32 vTotal = height + vBlank;
        const UINT64 pixelRate = static_cast<UINT64>(hTotal) * vTotal * hz;

        info.pixelRate = pixelRate;
        info.hSyncFreq.Numerator = static_cast<UINT32>(pixelRate / hTotal);
        info.hSyncFreq.Denominator = 1;
        info.vSyncFreq.Numerator = hz;
        info.vSyncFreq.Denominator = 1;
        info.activeSize.cx = width;
        info.activeSize.cy = height;
        info.totalSize.cx = hTotal;
        info.totalSize.cy = vTotal;
        info.videoStandard = 255; // D3DKMDT_VSS_OTHER
        info.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    }

    IDDCX_MONITOR_MODE CreateMonitorMode(UINT32 width, UINT32 height, UINT32 hz)
    {
        IDDCX_MONITOR_MODE mode{};
        mode.Size = sizeof(mode);
        mode.Origin = IDDCX_MONITOR_MODE_ORIGIN_DRIVER;
        FillDisplayConfigMode(mode.MonitorVideoSignalInfo, width, height, hz);
        mode.MonitorVideoSignalInfo.AdditionalSignalInfo.vSyncFreqDivider = 0;
        return mode;
    }

    IDDCX_TARGET_MODE CreateTargetMode(UINT32 width, UINT32 height, UINT32 hz)
    {
        IDDCX_TARGET_MODE mode{};
        mode.Size = sizeof(mode);
        FillDisplayConfigMode(mode.TargetVideoSignalInfo.targetVideoSignalInfo, width, height, hz);
        mode.TargetVideoSignalInfo.targetVideoSignalInfo.AdditionalSignalInfo.vSyncFreqDivider = 1;
        mode.RequiredBandwidth = mode.TargetVideoSignalInfo.targetVideoSignalInfo.pixelRate;
        return mode;
    }

    DWORD WINAPI SwapChainThreadProc(LPVOID param)
    {
        auto* proc = static_cast<SwapChainProcessor*>(param);
        DWORD taskIndex = 0;
        HANDLE avrt = AvSetMmThreadCharacteristicsW(L"Distribution", &taskIndex);

        // Acquire & release frames cleanly so DWM renders to the virtual display swapchain
        // and DXGI Desktop Duplication captures the composed desktop image.
        const HANDLE waitHandles[2] = { proc->TerminateEvent, proc->AvailableBufferEvent };

        for (;;)
        {
            IDARG_OUT_RELEASEANDACQUIREBUFFER bufferOut{};
            HRESULT hr = IddCxSwapChainReleaseAndAcquireBuffer(proc->SwapChain, &bufferOut);
            if (hr == E_PENDING)
            {
                DWORD wait = WaitForMultipleObjects(2, waitHandles, FALSE, 100);
                if (wait == WAIT_OBJECT_0)
                    break;
                continue;
            }
            if (FAILED(hr))
            {
                if (WaitForSingleObject(proc->TerminateEvent, 16) == WAIT_OBJECT_0)
                    break;
                continue;
            }

            if (bufferOut.MetaData.pSurface)
            {
                bufferOut.MetaData.pSurface->Release();
            }

            IddCxSwapChainFinishedProcessingFrame(proc->SwapChain);

            if (WaitForSingleObject(proc->TerminateEvent, 0) == WAIT_OBJECT_0)
                break;
        }

        if (avrt)
            AvRevertMmThreadCharacteristics(avrt);
        return 0;
    }
}

SwapChainProcessor::~SwapChainProcessor()
{
    Stop();
}

void SwapChainProcessor::Start(IDDCX_SWAPCHAIN swapChain, HANDLE availableBufferEvent, LUID adapterLuid)
{
    Stop();
    SwapChain = swapChain;
    AvailableBufferEvent = availableBufferEvent;
    TerminateEvent = CreateEventW(nullptr, TRUE, FALSE, nullptr);

    // Bind D3D11 device on the exact virtual adapter LUID required by IddCxSwapChainSetDevice.
    IDXGIFactory5* factory = nullptr;
    if (SUCCEEDED(CreateDXGIFactory1(IID_PPV_ARGS(&factory))))
    {
        IDXGIAdapter1* adapter = nullptr;
        for (UINT i = 0; factory->EnumAdapters1(i, &adapter) != DXGI_ERROR_NOT_FOUND; ++i)
        {
            DXGI_ADAPTER_DESC1 desc{};
            adapter->GetDesc1(&desc);
            if (desc.AdapterLuid.LowPart == adapterLuid.LowPart &&
                desc.AdapterLuid.HighPart == adapterLuid.HighPart)
            {
                D3D_FEATURE_LEVEL fl{};
                D3D11CreateDevice(
                    adapter,
                    D3D_DRIVER_TYPE_UNKNOWN,
                    nullptr,
                    D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                    nullptr,
                    0,
                    D3D11_SDK_VERSION,
                    &D3DDevice,
                    &fl,
                    &D3DContext);
                adapter->Release();
                break;
            }
            adapter->Release();
        }
        factory->Release();
    }

    if (!D3DDevice)
    {
        D3D_FEATURE_LEVEL fl{};
        D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &D3DDevice, &fl, &D3DContext);
    }

    if (D3DDevice)
    {
        IDXGIDevice* dxgiDevice = nullptr;
        if (SUCCEEDED(D3DDevice->QueryInterface(IID_PPV_ARGS(&dxgiDevice))))
        {
            IDARG_IN_SWAPCHAINSETDEVICE setDev{};
            setDev.pDevice = dxgiDevice;
            IddCxSwapChainSetDevice(SwapChain, &setDev);
            dxgiDevice->Release();
        }
    }

    Thread = CreateThread(nullptr, 0, SwapChainThreadProc, this, 0, nullptr);
}

void SwapChainProcessor::Stop()
{
    if (TerminateEvent)
        SetEvent(TerminateEvent);
    if (Thread)
    {
        WaitForSingleObject(Thread, 3000);
        CloseHandle(Thread);
        Thread = nullptr;
    }
    if (TerminateEvent)
    {
        CloseHandle(TerminateEvent);
        TerminateEvent = nullptr;
    }
    if (D3DContext) { D3DContext->Release(); D3DContext = nullptr; }
    if (D3DDevice) { D3DDevice->Release(); D3DDevice = nullptr; }
    SwapChain = nullptr;
    AvailableBufferEvent = nullptr;
}

void IndirectDeviceContext::Init(WDFDEVICE device)
{
    WdfDevice = device;
    Adapter = nullptr;
    Monitor = nullptr;
    AdapterLuid = {};
    ActiveMode = { 1920, 1200, 60 };
    MonitorPluggedIn = false;
    InitializeSRWLock(&Lock);
}

NTSTATUS IndirectDeviceContext::EnsureMonitorPlugged(const DisplayModeRequest& mode)
{
    AcquireSRWLockExclusive(&Lock);
    ActiveMode = mode;

    if (MonitorPluggedIn && Monitor != nullptr)
    {
        NTSTATUS upd = UpdateMonitorModes(mode);
        ReleaseSRWLockExclusive(&Lock);
        return upd;
    }

    IDDCX_MONITOR_INFO monInfo{};
    monInfo.Size = sizeof(monInfo);
    monInfo.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI;
    monInfo.ConnectorIndex = 0;
    monInfo.MonitorDescription.Size = sizeof(monInfo.MonitorDescription);
    monInfo.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    monInfo.MonitorDescription.DataSize = 0;
    monInfo.MonitorDescription.pData = nullptr;
    CoCreateGuid(&monInfo.MonitorContainerId);

    WDF_OBJECT_ATTRIBUTES attr;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, TabExtendIndirectMonitorContext);
    attr.EvtCleanupCallback = [](WDFOBJECT obj)
    {
        auto* ctx = GetIndirectMonitorContext(obj);
        if (ctx && ctx->Processor)
        {
            delete ctx->Processor;
            ctx->Processor = nullptr;
        }
    };

    IDARG_IN_MONITORCREATE monCreate{};
    monCreate.ObjectAttributes = &attr;
    monCreate.pMonitorInfo = &monInfo;

    IDARG_OUT_MONITORCREATE monOut{};
    NTSTATUS status = IddCxMonitorCreate(Adapter, &monCreate, &monOut);
    if (!NT_SUCCESS(status))
    {
        ReleaseSRWLockExclusive(&Lock);
        return status;
    }

    Monitor = monOut.MonitorObject;
    auto* monCtx = GetIndirectMonitorContext(Monitor);
    monCtx->DeviceContext = this;
    monCtx->Processor = new SwapChainProcessor();

    IDARG_OUT_MONITORARRIVAL arrivalOut{};
    status = IddCxMonitorArrival(Monitor, &arrivalOut);
    if (NT_SUCCESS(status))
    {
        MonitorPluggedIn = true;
    }
    ReleaseSRWLockExclusive(&Lock);
    return status;
}

NTSTATUS IndirectDeviceContext::UnplugMonitor()
{
    AcquireSRWLockExclusive(&Lock);
    if (!MonitorPluggedIn || Monitor == nullptr)
    {
        ReleaseSRWLockExclusive(&Lock);
        return STATUS_SUCCESS;
    }

    NTSTATUS status = IddCxMonitorDeparture(Monitor);
    Monitor = nullptr;
    MonitorPluggedIn = false;
    ReleaseSRWLockExclusive(&Lock);
    return status;
}

NTSTATUS IndirectDeviceContext::UpdateMonitorModes(const DisplayModeRequest& mode)
{
    ActiveMode = mode;
    if (!MonitorPluggedIn || Monitor == nullptr)
        return STATUS_SUCCESS;

    std::vector<IDDCX_TARGET_MODE> targets;
    targets.push_back(CreateTargetMode(mode.Width, mode.Height, mode.RefreshHz));
    for (const auto& m : kStandardModes)
    {
        if (m.Width != mode.Width || m.Height != mode.Height || m.RefreshHz != mode.RefreshHz)
            targets.push_back(CreateTargetMode(m.Width, m.Height, m.RefreshHz));
    }

    IDARG_IN_UPDATEMODES updateIn{};
    updateIn.Reason = IDDCX_UPDATE_REASON_CONFIGURATION_CONSTRAINTS;
    updateIn.TargetModeCount = static_cast<UINT>(targets.size());
    updateIn.pTargetModes = targets.data();
    return IddCxMonitorUpdateModes(Monitor, &updateIn);
}

// --- IddCx Callbacks ---
extern "C"
{
    EVT_WDF_DRIVER_DEVICE_ADD TabExtendDeviceAdd;
    EVT_IDD_CX_DEVICE_IO_CONTROL TabExtendIoDeviceControl;

    NTSTATUS TabExtendAdapterInitFinished(IDDCX_ADAPTER, const IDARG_IN_ADAPTER_INIT_FINISHED*)
    {
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendAdapterCommitModes(IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*)
    {
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendParseMonitorDescription(
        const IDARG_IN_PARSEMONITORDESCRIPTION* pInArgs,
        IDARG_OUT_PARSEMONITORDESCRIPTION* pOutArgs)
    {
        pOutArgs->MonitorModeBufferOutputCount = static_cast<UINT>(std::size(kStandardModes) + 1);
        if (pInArgs->MonitorModeBufferInputCount < pOutArgs->MonitorModeBufferOutputCount)
            return pInArgs->MonitorModeBufferInputCount == 0 ? STATUS_SUCCESS : STATUS_BUFFER_TOO_SMALL;

        pInArgs->pMonitorModes[0] = CreateMonitorMode(2800, 1752, 60);
        for (size_t i = 0; i < std::size(kStandardModes); ++i)
        {
            pInArgs->pMonitorModes[i + 1] = CreateMonitorMode(
                kStandardModes[i].Width, kStandardModes[i].Height, kStandardModes[i].RefreshHz);
        }
        pOutArgs->PreferredMonitorModeIdx = 0;
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendMonitorGetDefaultModes(
        IDDCX_MONITOR MonitorObject,
        const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* pInArgs,
        IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* pOutArgs)
    {
        auto* monCtx = GetIndirectMonitorContext(MonitorObject);
        const auto active = monCtx->DeviceContext->ActiveMode;

        std::vector<IDDCX_MONITOR_MODE> modes;
        modes.push_back(CreateMonitorMode(active.Width, active.Height, active.RefreshHz));
        for (const auto& m : kStandardModes)
        {
            if (m.Width != active.Width || m.Height != active.Height || m.RefreshHz != active.RefreshHz)
                modes.push_back(CreateMonitorMode(m.Width, m.Height, m.RefreshHz));
        }

        pOutArgs->DefaultMonitorModeBufferOutputCount = static_cast<UINT>(modes.size());
        if (pInArgs->DefaultMonitorModeBufferInputCount < pOutArgs->DefaultMonitorModeBufferOutputCount)
            return pInArgs->DefaultMonitorModeBufferInputCount == 0 ? STATUS_SUCCESS : STATUS_BUFFER_TOO_SMALL;

        for (size_t i = 0; i < modes.size(); ++i)
            pInArgs->pDefaultMonitorModes[i] = modes[i];
        pOutArgs->PreferredMonitorModeIdx = 0;
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendMonitorGetPhysicalSize(
        IDDCX_MONITOR,
        IDARG_OUT_MONITORGETPHYSICALSIZE* pOutArgs)
    {
        pOutArgs->PhysicalWidth = 267;
        pOutArgs->PhysicalHeight = 167;
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendMonitorQueryTargetModes(
        IDDCX_MONITOR MonitorObject,
        const IDARG_IN_QUERYTARGETMODES* pInArgs,
        IDARG_OUT_QUERYTARGETMODES* pOutArgs)
    {
        auto* monCtx = GetIndirectMonitorContext(MonitorObject);
        const auto active = monCtx->DeviceContext->ActiveMode;

        std::vector<IDDCX_TARGET_MODE> targets;
        targets.push_back(CreateTargetMode(active.Width, active.Height, active.RefreshHz));
        for (const auto& m : kStandardModes)
        {
            if (m.Width != active.Width || m.Height != active.Height || m.RefreshHz != active.RefreshHz)
                targets.push_back(CreateTargetMode(m.Width, m.Height, m.RefreshHz));
        }

        pOutArgs->TargetModeBufferOutputCount = static_cast<UINT>(targets.size());
        if (pInArgs->TargetModeBufferInputCount < pOutArgs->TargetModeBufferOutputCount)
            return pInArgs->TargetModeBufferInputCount == 0 ? STATUS_SUCCESS : STATUS_BUFFER_TOO_SMALL;

        for (size_t i = 0; i < targets.size(); ++i)
            pInArgs->pTargetModes[i] = targets[i];
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendMonitorAssignSwapChain(
        IDDCX_MONITOR MonitorObject,
        const IDARG_IN_SETSWAPCHAIN* pInArgs)
    {
        auto* monCtx = GetIndirectMonitorContext(MonitorObject);
        monCtx->Processor->Start(
            pInArgs->hSwapChain,
            pInArgs->hNextSurfaceAvailable,
            pInArgs->RenderAdapterLuid);
        return STATUS_SUCCESS;
    }

    NTSTATUS TabExtendMonitorUnassignSwapChain(IDDCX_MONITOR MonitorObject)
    {
        auto* monCtx = GetIndirectMonitorContext(MonitorObject);
        monCtx->Processor->Stop();
        return STATUS_SUCCESS;
    }

    VOID TabExtendIoDeviceControl(
        WDFDEVICE Device,
        WDFREQUEST Request,
        size_t OutputBufferLength,
        size_t InputBufferLength,
        ULONG IoControlCode)
    {
        UNREFERENCED_PARAMETER(OutputBufferLength);
        auto* devCtx = GetIndirectDeviceContext(Device);
        NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;

        if (IoControlCode == IOCTL_TABEXTEND_PLUG_MONITOR || IoControlCode == IOCTL_TABEXTEND_SET_MODE)
        {
            DisplayModeRequest* reqMode = nullptr;
            if (InputBufferLength >= sizeof(DisplayModeRequest) &&
                NT_SUCCESS(WdfRequestRetrieveInputBuffer(Request, sizeof(DisplayModeRequest), reinterpret_cast<PVOID*>(&reqMode), nullptr)))
            {
                status = (IoControlCode == IOCTL_TABEXTEND_PLUG_MONITOR)
                    ? devCtx->EnsureMonitorPlugged(*reqMode)
                    : devCtx->UpdateMonitorModes(*reqMode);
            }
            else
            {
                status = STATUS_INVALID_PARAMETER;
            }
        }
        else if (IoControlCode == IOCTL_TABEXTEND_UNPLUG_MONITOR)
        {
            status = devCtx->UnplugMonitor();
        }

        WdfRequestComplete(Request, status);
    }

    NTSTATUS TabExtendDeviceAdd(WDFDRIVER, PWDFDEVICE_INIT DeviceInit)
    {
        WDF_PNPPOWER_EVENT_CALLBACKS pnpCallbacks;
        WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&pnpCallbacks);
        pnpCallbacks.EvtDeviceD0Entry = [](WDFDEVICE Device, WDF_POWER_DEVICE_STATE) -> NTSTATUS
        {
            auto* devCtx = GetIndirectDeviceContext(Device);
            IDDCX_ENDPOINT_VERSION hwVer{};
            hwVer.Size = sizeof(hwVer);
            hwVer.MajorVer = 1;
            hwVer.MinorVer = 0;
            hwVer.Build = 2;

            IDDCX_ENDPOINT_VERSION fwVer{};
            fwVer.Size = sizeof(fwVer);
            fwVer.MajorVer = 1;
            fwVer.MinorVer = 0;
            fwVer.Build = 2;

            IDDCX_ADAPTER_CAPS caps{};
            caps.Size = sizeof(caps);
            caps.MaxMonitorsSupported = 1;
            caps.MaxDisplayPipelineRate = 3000000000ULL;
            caps.EndPointDiagnostics.Size = sizeof(caps.EndPointDiagnostics);
            caps.EndPointDiagnostics.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
            caps.EndPointDiagnostics.TransmissionType = IDDCX_TRANSMISSION_TYPE_WIRELESS_WIFI_OTHER;
            caps.EndPointDiagnostics.pEndPointFriendlyName = L"TabExtend Virtual Display";
            caps.EndPointDiagnostics.pEndPointManufacturerName = L"TabExtend";
            caps.EndPointDiagnostics.pEndPointModelName = L"Galaxy Tab S7+ Virtual Monitor";
            caps.EndPointDiagnostics.pHardwareVersion = &hwVer;
            caps.EndPointDiagnostics.pFirmwareVersion = &fwVer;

            IDARG_IN_ADAPTER_INIT adapterInit{};
            adapterInit.WdfDevice = Device;
            adapterInit.pCaps = &caps;

            IDARG_OUT_ADAPTER_INIT adapterOut{};
            NTSTATUS status = IddCxAdapterInitAsync(&adapterInit, &adapterOut);
            if (NT_SUCCESS(status))
                devCtx->Adapter = adapterOut.AdapterObject;
            return status;
        };
        WdfDeviceInitSetPnpPowerEventCallbacks(DeviceInit, &pnpCallbacks);

        IDD_CX_CLIENT_CONFIG iddConfig;
        IDD_CX_CLIENT_CONFIG_INIT(&iddConfig);
        iddConfig.EvtIddCxDeviceIoControl = TabExtendIoDeviceControl;
        iddConfig.EvtIddCxAdapterInitFinished = TabExtendAdapterInitFinished;
        iddConfig.EvtIddCxAdapterCommitModes = TabExtendAdapterCommitModes;
        iddConfig.EvtIddCxParseMonitorDescription = TabExtendParseMonitorDescription;
        iddConfig.EvtIddCxMonitorGetDefaultDescriptionModes = TabExtendMonitorGetDefaultModes;
        iddConfig.EvtIddCxMonitorQueryTargetModes = TabExtendMonitorQueryTargetModes;
        iddConfig.EvtIddCxMonitorAssignSwapChain = TabExtendMonitorAssignSwapChain;
        iddConfig.EvtIddCxMonitorUnassignSwapChain = TabExtendMonitorUnassignSwapChain;
        iddConfig.EvtIddCxMonitorGetPhysicalSize = TabExtendMonitorGetPhysicalSize;

        NTSTATUS status = IddCxDeviceInitConfig(DeviceInit, &iddConfig);
        if (!NT_SUCCESS(status))
            return status;

        WDF_OBJECT_ATTRIBUTES attr;
        WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attr, TabExtendIndirectDeviceContext);
        WDFDEVICE device = nullptr;
        status = WdfDeviceCreate(&DeviceInit, &attr, &device);
        if (!NT_SUCCESS(status))
            return status;

        auto* devCtx = GetIndirectDeviceContext(device);
        devCtx->Init(device);

        status = IddCxDeviceInitialize(device);
        if (!NT_SUCCESS(status))
            return status;

        // Expose custom IOCTL interface for TabExtend Host App control (handled via EvtIddCxDeviceIoControl).
        return WdfDeviceCreateDeviceInterface(device, &GUID_DEVINTERFACE_TABEXTEND_IDD, nullptr);
    }

    NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath)
    {
        WDF_DRIVER_CONFIG config;
        WDF_DRIVER_CONFIG_INIT(&config, TabExtendDeviceAdd);
        return WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
    }
}
