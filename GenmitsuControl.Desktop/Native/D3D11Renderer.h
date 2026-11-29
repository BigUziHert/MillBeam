#pragma once
#include <windows.h>

// The host owns the child HWND. Use one serialized render thread for each context.
extern "C" {
__declspec(dllexport) HRESULT __cdecl Mb11_Create(HWND viewport, void **context);
// A source segment holds world-space start xyz, end xyz, and a nonzero rapid flag.
__declspec(dllexport) HRESULT __cdecl Mb11_Upload(void *context, const double *segments, int count);
// Optional cut-only LOD contains packed world-space start xyz, end xyz tuples.
__declspec(dllexport) HRESULT __cdecl Mb11_AddCutLevel(void *context, const double *endpoints, int count,
                                                       double worldTolerance);
__declspec(dllexport) HRESULT __cdecl Mb11_Resize(void *context, int physicalWidth, int physicalHeight);
// Top-row-first premultiplied RGBA8. Vertices contain NDC xy (+y up), uv (top-left),
// and premultiplied rgba tint. The native frame draws them immediately before Present.
__declspec(dllexport) HRESULT __cdecl Mb11_SetCubeAtlas(void *context, const unsigned char *rgba, int width, int height);
__declspec(dllexport) HRESULT __cdecl Mb11_SetCube(void *context, const float *vertices, int count);
// The wait handle is borrowed and remains valid until destruction.
__declspec(dllexport) HANDLE __cdecl Mb11_FrameLatency(void *context);
// Center xyz, right xyz, up xyz, pixels/DIP world scale, panX, panY,
// logical width/height, showRapids, showGrid, inches, depth color, world min/max Z.
__declspec(dllexport) HRESULT __cdecl Mb11_Draw(void *context, const double *camera, int reserved);
__declspec(dllexport) HRESULT __cdecl Mb11_Present(void *context);
__declspec(dllexport) int __cdecl Mb11_SelectedCuts(void *context);
__declspec(dllexport) const char *__cdecl Mb11_LastError();
__declspec(dllexport) void __cdecl Mb11_Destroy(void *context);
}
