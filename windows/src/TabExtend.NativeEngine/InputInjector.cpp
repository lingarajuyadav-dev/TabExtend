#include "InputInjector.h"
#include <algorithm>
#include <cmath>
#include <vector>

using namespace TabExtend::Native;

namespace
{
    constexpr uint8_t kKindMouseMove = 1;
    constexpr uint8_t kKindMouseButton = 2;
    constexpr uint8_t kKindMouseScroll = 3;
    constexpr uint8_t kKindTouchContact = 4;
    constexpr uint8_t kKindPenSample = 5;
    constexpr uint8_t kKindKeyEvent = 6;
    constexpr uint8_t kKindUnicodeText = 7;

    constexpr uint8_t kActionHover = 0;
    constexpr uint8_t kActionDown = 1;
    constexpr uint8_t kActionMove = 2;
    constexpr uint8_t kActionUp = 3;
    constexpr uint8_t kActionCancel = 4;

    constexpr uint8_t kBtnLeft = 1 << 0;
    constexpr uint8_t kBtnRight = 1 << 1;
    constexpr uint8_t kBtnMiddle = 1 << 2;

    constexpr uint8_t kPenInRange = 1 << 0;
    constexpr uint8_t kPenInContact = 1 << 1;
    constexpr uint8_t kPenBarrel = 1 << 2;
    constexpr uint8_t kPenEraser = 1 << 3;
}

InputInjector::InputInjector()
{
    _penDevice = CreateSyntheticPointerDevice(PT_PEN, 1, POINTER_FEEDBACK_DEFAULT);
    _touchDevice = CreateSyntheticPointerDevice(PT_TOUCH, 10, POINTER_FEEDBACK_DEFAULT);
}

InputInjector::~InputInjector()
{
    if (_penDevice)
        DestroySyntheticPointerDevice(_penDevice);
    if (_touchDevice)
        DestroySyntheticPointerDevice(_touchDevice);
}

void InputInjector::MapNormalizedToPixel(
    int32_t monitorLeft,
    int32_t monitorTop,
    int32_t monitorWidth,
    int32_t monitorHeight,
    float nx,
    float ny,
    LONG& outPx,
    LONG& outPy)
{
    float cx = std::clamp(nx, 0.0f, 1.0f);
    float cy = std::clamp(ny, 0.0f, 1.0f);
    outPx = monitorLeft + static_cast<LONG>(std::lround(cx * static_cast<float>(std::max(1, monitorWidth - 1))));
    outPy = monitorTop + static_cast<LONG>(std::lround(cy * static_cast<float>(std::max(1, monitorHeight - 1))));
}

bool InputInjector::InjectBatch(
    int32_t monitorLeft,
    int32_t monitorTop,
    int32_t monitorWidth,
    int32_t monitorHeight,
    const TeInputEvent* events,
    int32_t count)
{
    if (!events || count <= 0)
        return false;

    for (int32_t i = 0; i < count; ++i)
    {
        const auto& ev = events[i];
        switch (ev.Kind)
        {
        case kKindMouseMove:
        case kKindMouseButton:
        case kKindMouseScroll:
            InjectMouse(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev);
            break;
        case kKindPenSample:
            InjectPen(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev);
            break;
        case kKindTouchContact:
            InjectTouch(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev);
            break;
        case kKindKeyEvent:
        case kKindUnicodeText:
            InjectKey(ev);
            break;
        default:
            break;
        }
    }
    return true;
}

void InputInjector::InjectMouse(
    int32_t monitorLeft,
    int32_t monitorTop,
    int32_t monitorWidth,
    int32_t monitorHeight,
    const TeInputEvent& ev)
{
    LONG px = 0, py = 0;
    MapNormalizedToPixel(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev.NormalizedX, ev.NormalizedY, px, py);

    const int vx = GetSystemMetrics(SM_XVIRTUALSCREEN);
    const int vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
    const int vw = std::max(1, GetSystemMetrics(SM_CXVIRTUALSCREEN));
    const int vh = std::max(1, GetSystemMetrics(SM_CYVIRTUALSCREEN));

    LONG absX = static_cast<LONG>(((static_cast<double>(px - vx) + 0.5) * 65535.0) / vw);
    LONG absY = static_cast<LONG>(((static_cast<double>(py - vy) + 0.5) * 65535.0) / vh);

    std::vector<INPUT> inputs;
    INPUT move{};
    move.type = INPUT_MOUSE;
    move.mi.dx = absX;
    move.mi.dy = absY;
    move.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
    inputs.push_back(move);

    if (ev.Kind == kKindMouseButton)
    {
        auto emitTransition = [&](uint8_t mask, DWORD downFlag, DWORD upFlag)
        {
            bool was = (_lastMouseButtons & mask) != 0;
            bool now = (ev.Buttons & mask) != 0;
            if (was != now)
            {
                INPUT btn{};
                btn.type = INPUT_MOUSE;
                btn.mi.dx = absX;
                btn.mi.dy = absY;
                btn.mi.dwFlags = (now ? downFlag : upFlag) | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
                inputs.push_back(btn);
            }
        };
        emitTransition(kBtnLeft, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
        emitTransition(kBtnRight, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP);
        emitTransition(kBtnMiddle, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP);
        _lastMouseButtons = ev.Buttons;
    }
    else if (ev.Kind == kKindMouseScroll)
    {
        if (ev.DeltaYScaled != 0)
        {
            INPUT wheel{};
            wheel.type = INPUT_MOUSE;
            wheel.mi.dwFlags = MOUSEEVENTF_WHEEL;
            wheel.mi.mouseData = static_cast<DWORD>(ev.DeltaYScaled);
            inputs.push_back(wheel);
        }
        if (ev.DeltaXScaled != 0)
        {
            INPUT hwheel{};
            hwheel.type = INPUT_MOUSE;
            hwheel.mi.dwFlags = MOUSEEVENTF_HWHEEL;
            hwheel.mi.mouseData = static_cast<DWORD>(ev.DeltaXScaled);
            inputs.push_back(hwheel);
        }
    }

    SendInput(static_cast<UINT>(inputs.size()), inputs.data(), sizeof(INPUT));
}

void InputInjector::InjectPen(
    int32_t monitorLeft,
    int32_t monitorTop,
    int32_t monitorWidth,
    int32_t monitorHeight,
    const TeInputEvent& ev)
{
    if (!_penDevice)
    {
        // Fallback to mouse if OS blocks synthetic pointer device.
        InjectMouse(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev);
        return;
    }

    LONG px = 0, py = 0;
    MapNormalizedToPixel(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev.NormalizedX, ev.NormalizedY, px, py);

    POINTER_TYPE_INFO pti{};
    pti.type = PT_PEN;
    pti.penInfo.pointerInfo.pointerType = PT_PEN;
    pti.penInfo.pointerInfo.pointerId = 1;
    pti.penInfo.pointerInfo.ptPixelLocation.x = px;
    pti.penInfo.pointerInfo.ptPixelLocation.y = py;

    POINTER_FLAGS flags = POINTER_FLAG_NONE;
    if (ev.PenFlags & kPenInRange) flags |= POINTER_FLAG_INRANGE;
    if (ev.PenFlags & kPenInContact) flags |= POINTER_FLAG_INCONTACT;

    switch (ev.Action)
    {
    case kActionDown:
        flags |= POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
        break;
    case kActionMove:
    case kActionHover:
        flags |= POINTER_FLAG_UPDATE;
        break;
    case kActionUp:
        flags |= POINTER_FLAG_UP;
        break;
    case kActionCancel:
        flags |= POINTER_FLAG_CANCELED;
        break;
    }
    pti.penInfo.pointerInfo.pointerFlags = flags;

    pti.penInfo.penMask = PEN_MASK_PRESSURE | PEN_MASK_TILT_X | PEN_MASK_TILT_Y;
    pti.penInfo.pressure = static_cast<UINT32>(std::clamp(ev.Pressure, 0.0f, 1.0f) * 1024.0f);
    pti.penInfo.tiltX = std::clamp(static_cast<INT32>(std::lround(ev.TiltX)), -90, 90);
    pti.penInfo.tiltY = std::clamp(static_cast<INT32>(std::lround(ev.TiltY)), -90, 90);

    if (ev.PenFlags & kPenBarrel) pti.penInfo.penFlags |= PEN_FLAG_BARREL;
    if (ev.PenFlags & kPenEraser) pti.penInfo.penFlags |= PEN_FLAG_ERASER;

    InjectSyntheticPointerInput(_penDevice, &pti, 1);
}

void InputInjector::InjectTouch(
    int32_t monitorLeft,
    int32_t monitorTop,
    int32_t monitorWidth,
    int32_t monitorHeight,
    const TeInputEvent& ev)
{
    if (!_touchDevice)
    {
        InjectMouse(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev);
        return;
    }

    LONG px = 0, py = 0;
    MapNormalizedToPixel(monitorLeft, monitorTop, monitorWidth, monitorHeight, ev.NormalizedX, ev.NormalizedY, px, py);

    POINTER_TOUCH_INFO contact{};
    contact.pointerInfo.pointerType = PT_TOUCH;
    contact.pointerInfo.pointerId = ev.PointerId % 10;
    contact.pointerInfo.ptPixelLocation.x = px;
    contact.pointerInfo.ptPixelLocation.y = py;
    contact.touchFlags = TOUCH_FLAG_NONE;
    contact.touchMask = TOUCH_MASK_CONTACTAREA | TOUCH_MASK_PRESSURE;
    contact.rcContact = RECT{ px - 4, py - 4, px + 4, py + 4 };
    contact.pressure = static_cast<UINT32>(std::clamp(ev.Pressure, 0.0f, 1.0f) * 1024.0f);

    if (ev.Action == kActionDown)
    {
        contact.pointerInfo.pointerFlags = POINTER_FLAG_DOWN | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
        _activeTouches[ev.PointerId] = contact;
    }
    else if (ev.Action == kActionMove)
    {
        contact.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
        _activeTouches[ev.PointerId] = contact;
    }
    else if (ev.Action == kActionUp)
    {
        contact.pointerInfo.pointerFlags = POINTER_FLAG_UP;
        _activeTouches[ev.PointerId] = contact;
    }
    else if (ev.Action == kActionCancel)
    {
        contact.pointerInfo.pointerFlags = POINTER_FLAG_CANCELED;
        _activeTouches[ev.PointerId] = contact;
    }

    std::vector<POINTER_TYPE_INFO> batch;
    batch.reserve(_activeTouches.size());
    for (auto& [id, tc] : _activeTouches)
    {
        POINTER_TYPE_INFO info{};
        info.type = PT_TOUCH;
        info.touchInfo = tc;
        // Contacts not matching the current event stay in UPDATE state.
        if (id != ev.PointerId && (tc.pointerInfo.pointerFlags & (POINTER_FLAG_UP | POINTER_FLAG_CANCELED)) == 0)
        {
            info.touchInfo.pointerInfo.pointerFlags = POINTER_FLAG_UPDATE | POINTER_FLAG_INRANGE | POINTER_FLAG_INCONTACT;
        }
        batch.push_back(info);
    }

    if (!batch.empty())
    {
        InjectSyntheticPointerInput(_touchDevice, batch.data(), static_cast<UINT32>(batch.size()));
    }

    if (ev.Action == kActionUp || ev.Action == kActionCancel)
    {
        _activeTouches.erase(ev.PointerId);
    }
}

void InputInjector::InjectKey(const TeInputEvent& ev)
{
    if (ev.Kind == kKindUnicodeText)
    {
        uint32_t cp = 0;
        std::memcpy(&cp, &ev.NormalizedX, sizeof(uint32_t));
        wchar_t utf16[2]{};
        int count = 0;
        if (cp <= 0xFFFF)
        {
            utf16[0] = static_cast<wchar_t>(cp);
            count = 1;
        }
        else if (cp <= 0x10FFFF)
        {
            uint32_t v = cp - 0x10000;
            utf16[0] = static_cast<wchar_t>(0xD800 + (v >> 10));
            utf16[1] = static_cast<wchar_t>(0xDC00 + (v & 0x3FF));
            count = 2;
        }

        std::vector<INPUT> inputs;
        for (int i = 0; i < count; ++i)
        {
            INPUT down{};
            down.type = INPUT_KEYBOARD;
            down.ki.wScan = utf16[i];
            down.ki.dwFlags = KEYEVENTF_UNICODE;
            inputs.push_back(down);

            INPUT up = down;
            up.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            inputs.push_back(up);
        }
        if (!inputs.empty())
            SendInput(static_cast<UINT>(inputs.size()), inputs.data(), sizeof(INPUT));
        return;
    }

    uint16_t vk = static_cast<uint16_t>(ev.DeltaXScaled);
    bool isDown = (static_cast<uint16_t>(ev.DeltaYScaled) & 0xFF) != 0;

    INPUT key{};
    key.type = INPUT_KEYBOARD;
    key.ki.wVk = vk;
    key.ki.wScan = static_cast<WORD>(MapVirtualKeyW(vk, MAPVK_VK_TO_VSC));
    key.ki.dwFlags = isDown ? 0 : KEYEVENTF_KEYUP;
    SendInput(1, &key, sizeof(INPUT));
}
