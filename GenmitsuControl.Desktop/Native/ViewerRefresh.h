#pragma once
#include <windows.h>
#include <algorithm>
#include <vector>

// Use the active mode on the monitor containing this HWND, including fractional
// refresh rates. Cloned outputs share a source, so respect the slower output.
extern "C" __declspec(dllexport) double __cdecl Mb11_RefreshRate(HWND window) noexcept {
    MONITORINFOEXW monitor{};
    monitor.cbSize = sizeof(monitor);
    if (!GetMonitorInfoW(MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST), &monitor)) return 60;
    try {
        for (const UINT32 flags : { UINT32(QDC_ONLY_ACTIVE_PATHS | 0x10 | 0x40), UINT32(QDC_ONLY_ACTIVE_PATHS) }) {
            // The first query includes virtual mode / dynamic refresh on Windows 11.
            UINT32 paths = 0, modes = 0;
            if (GetDisplayConfigBufferSizes(flags, &paths, &modes) != ERROR_SUCCESS || !paths || !modes) continue;
            std::vector<DISPLAYCONFIG_PATH_INFO> active(paths);
            std::vector<DISPLAYCONFIG_MODE_INFO> info(modes);
            if (QueryDisplayConfig(flags, &paths, active.data(), &modes, info.data(), nullptr) != ERROR_SUCCESS) continue;
            double lowest = 0;
            for (UINT32 i = 0; i < paths; ++i) {
                const auto &path = active[i];
                DISPLAYCONFIG_SOURCE_DEVICE_NAME source{};
                source.header = {DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(source),
                                 path.sourceInfo.adapterId, path.sourceInfo.id};
                if (DisplayConfigGetDeviceInfo(&source.header) != ERROR_SUCCESS ||
                    _wcsicmp(source.viewGdiDeviceName, monitor.szDevice) != 0) continue;
                const auto &rate = path.targetInfo.refreshRate;
                double hz = rate.Denominator ? double(rate.Numerator) / rate.Denominator : 0;
                if (hz >= 1 && hz <= 2000) lowest = lowest == 0 ? hz : std::min(lowest, hz);
            }
            if (lowest > 0) return lowest;
        }
    } catch (...) { /* Fall back to the device's integer desktop mode. */ }
    DEVMODEW mode{};
    mode.dmSize = sizeof(mode);
    return EnumDisplaySettingsW(monitor.szDevice, ENUM_CURRENT_SETTINGS, &mode) &&
        mode.dmDisplayFrequency > 1 && mode.dmDisplayFrequency <= 2000 ? double(mode.dmDisplayFrequency) : 60;
}
