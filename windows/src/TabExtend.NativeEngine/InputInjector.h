#pragma once

#define NOMINMAX
#include <windows.h>
#include "NativeEngineApi.h"
#include <unordered_map>

namespace TabExtend::Native
{
    class InputInjector
    {
    public:
        InputInjector();
        ~InputInjector();

        bool InjectBatch(
            int32_t monitorLeft,
            int32_t monitorTop,
            int32_t monitorWidth,
            int32_t monitorHeight,
            const TeInputEvent* events,
            int32_t count);

    private:
        void MapNormalizedToPixel(
            int32_t monitorLeft,
            int32_t monitorTop,
            int32_t monitorWidth,
            int32_t monitorHeight,
            float nx,
            float ny,
            LONG& outPx,
            LONG& outPy);

        void InjectMouse(
            int32_t monitorLeft,
            int32_t monitorTop,
            int32_t monitorWidth,
            int32_t monitorHeight,
            const TeInputEvent& ev);

        void InjectPen(
            int32_t monitorLeft,
            int32_t monitorTop,
            int32_t monitorWidth,
            int32_t monitorHeight,
            const TeInputEvent& ev);

        void InjectTouch(
            int32_t monitorLeft,
            int32_t monitorTop,
            int32_t monitorWidth,
            int32_t monitorHeight,
            const TeInputEvent& ev);

        void InjectKey(const TeInputEvent& ev);

        HSYNTHETICPOINTERDEVICE _penDevice = nullptr;
        HSYNTHETICPOINTERDEVICE _touchDevice = nullptr;
        uint8_t _lastMouseButtons = 0;
        std::unordered_map<uint32_t, POINTER_TOUCH_INFO> _activeTouches;
    };
}
