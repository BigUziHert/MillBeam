#define NOMINMAX
#include "D3D11Renderer.h"
#include <d3d11.h>
#include <dxgi1_4.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <limits>
#include <memory>
#include <vector>
#pragma comment(lib, "d3d11.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "user32.lib")

namespace {
using Microsoft::WRL::ComPtr;
#include "D3D11Shaders.inl"

thread_local char errorMessage[2048]{};
struct Failure { HRESULT hr; };
void Check(HRESULT hr, const char* stage) {
    if (FAILED(hr)) {
        std::snprintf(errorMessage, sizeof(errorMessage), "%s (0x%08lX)", stage, static_cast<unsigned long>(hr));
        throw Failure{hr};
    }
}
template<class F> HRESULT Guard(F f) noexcept {
    try { f(); return S_OK; }
    catch (Failure e) { return e.hr; }
    catch (const std::bad_alloc&) { std::snprintf(errorMessage, sizeof(errorMessage), "Native allocation failed"); return E_OUTOFMEMORY; }
    catch (...) { std::snprintf(errorMessage, sizeof(errorMessage), "Unexpected native exception"); return E_FAIL; }
}
using Vec = std::array<double, 3>;
using Float4 = std::array<float, 4>;
struct Bounds {
    Vec lo{DBL_MAX, DBL_MAX, DBL_MAX}, hi{-DBL_MAX, -DBL_MAX, -DBL_MAX};
    void Add(const double* p) {
        for (size_t i = 0; i < 3; ++i) {
            lo[i] = std::min(lo[i], p[i]);
            hi[i] = std::max(hi[i], p[i]);
        }
    }
    Vec Center() const { return {(lo[0]+hi[0])*.5, (lo[1]+hi[1])*.5, (lo[2]+hi[2])*.5}; }
};
constexpr size_t GroupSize = 16384, BlockSize = 512;
struct Group {
    ComPtr<ID3D11Buffer> buffer;
    Bounds bounds;
    Vec origin;
    std::vector<Bounds> blocks;
    UINT count = 0;
};
struct Layer {
    std::vector<Group> groups;
    int count = 0;
    double tolerance = 0;
};
struct Scene {
    Layer cuts, rapids;
    std::vector<Layer> levels;
    // Only multi-segment rapids need camera-dependent reduction and continuous dash phase.
    std::vector<Vec> rapidPoints;
    std::vector<std::pair<size_t,size_t>> rapidRuns;
    double floor = 0;
};
struct StrokeConstants { Float4 right{}, up{}, viewport{}; };
struct CompositeConstants { Float4 units{}, grid[2]{}, slots[2]{}; UINT stamp[4]{}; };
struct Renderer {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> dc;
    ComPtr<IDXGISwapChain2> swap;
    ComPtr<ID3D11RenderTargetView> target, maskTarget;
    ComPtr<ID3D11ShaderResourceView> maskView;
    ComPtr<ID3D11VertexShader> strokeVS, compositeVS;
    ComPtr<ID3D11PixelShader> strokePS, compositePS;
    ComPtr<ID3D11InputLayout> layout;
    ComPtr<ID3D11BlendState> maxCoverage;
    ComPtr<ID3D11RasterizerState> rasterizer;
    ComPtr<ID3D11Buffer> strokeConstants, compositeConstants;
    ComPtr<ID3D11Buffer> connectedBuffer;
    UINT connectedCapacity = 0;
    HANDLE latency = nullptr;
    int width = 0, height = 0, selectedCuts = 0;
    UINT renderSequence = 0;
    Scene scene;
    ~Renderer() {
        if (dc) { dc->ClearState(); dc->Flush(); }
        if (latency) CloseHandle(latency);
    }
};
ComPtr<ID3DBlob> Compile(const char* entry, const char* profile) {
    ComPtr<ID3DBlob> code, diagnostic;
    HRESULT hr = D3DCompile(Shaders, sizeof(Shaders)-1, "D3D11Shaders", nullptr, nullptr, entry, profile,
        D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &diagnostic);
    if (FAILED(hr) && diagnostic) {
        std::snprintf(errorMessage, sizeof(errorMessage), "%s: %s", entry, static_cast<const char*>(diagnostic->GetBufferPointer()));
        throw Failure{hr};
    }
    Check(hr, entry);
    return code;
}
ComPtr<ID3D11Buffer> Constants(Renderer& r, UINT size) {
    D3D11_BUFFER_DESC desc{};
    desc.ByteWidth = size; desc.Usage = D3D11_USAGE_DYNAMIC;
    desc.BindFlags = D3D11_BIND_CONSTANT_BUFFER; desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    ComPtr<ID3D11Buffer> buffer;
    Check(r.device->CreateBuffer(&desc, nullptr, &buffer), "Create constant buffer");
    return buffer;
}
void Targets(Renderer& r, int width, int height) {
    ComPtr<ID3D11Texture2D> back;
    Check(r.swap->GetBuffer(0, IID_PPV_ARGS(&back)), "Get swap chain buffer");
    ComPtr<ID3D11RenderTargetView> target, maskTarget;
    ComPtr<ID3D11ShaderResourceView> view;
    Check(r.device->CreateRenderTargetView(back.Get(), nullptr, &target), "Create swap chain target");
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width; desc.Height = height; desc.MipLevels = 1; desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_R8G8_UNORM; desc.SampleDesc.Count = 1;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> mask;
    Check(r.device->CreateTexture2D(&desc, nullptr, &mask), "Create stroke coverage texture");
    Check(r.device->CreateRenderTargetView(mask.Get(), nullptr, &maskTarget), "Create coverage target");
    Check(r.device->CreateShaderResourceView(mask.Get(), nullptr, &view), "Create coverage view");
    r.target = std::move(target); r.maskTarget = std::move(maskTarget); r.maskView = std::move(view);
    r.width = width; r.height = height;
}
void Initialize(Renderer& r, HWND hwnd) {
    ComPtr<IDXGIFactory2> factory;
    Check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "Create DXGI factory");
    const HMONITOR monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
    ComPtr<IDXGIAdapter1> adapter;
    for (UINT i = 0; !adapter; ++i) {
        ComPtr<IDXGIAdapter1> candidate;
        HRESULT hr = factory->EnumAdapters1(i, &candidate);
        if (hr == DXGI_ERROR_NOT_FOUND) break;
        Check(hr, "Enumerate adapter");
        DXGI_ADAPTER_DESC1 adapterDesc{};
        Check(candidate->GetDesc1(&adapterDesc), "Get adapter description");
        if (adapterDesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) continue;
        for (UINT j = 0; ; ++j) {
            ComPtr<IDXGIOutput> output;
            hr = candidate->EnumOutputs(j, &output);
            if (hr == DXGI_ERROR_NOT_FOUND) break;
            Check(hr, "Enumerate output");
            DXGI_OUTPUT_DESC desc{};
            Check(output->GetDesc(&desc), "Get output description");
            if (desc.Monitor == monitor) { adapter = candidate; break; }
        }
    }
    Check(adapter ? S_OK : DXGI_ERROR_NOT_FOUND, "No hardware adapter attached to viewport monitor");
    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0};
    Check(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
        levels, ARRAYSIZE(levels), D3D11_SDK_VERSION, &r.device, nullptr, &r.dc), "Create hardware D3D11 device");
    RECT rect{};
    Check(GetClientRect(hwnd, &rect) ? S_OK : HRESULT_FROM_WIN32(GetLastError()), "Get viewport dimensions");
    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = std::max<LONG>(1, rect.right-rect.left); desc.Height = std::max<LONG>(1, rect.bottom-rect.top);
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM; desc.SampleDesc.Count = 1; desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.BufferCount = 2; desc.Scaling = DXGI_SCALING_STRETCH; desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE; desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    ComPtr<IDXGISwapChain1> swap;
    Check(factory->CreateSwapChainForHwnd(r.device.Get(), hwnd, &desc, nullptr, nullptr, &swap), "Create flip-discard child swap chain");
    Check(swap.As(&r.swap), "Query IDXGISwapChain2");
    Check(r.swap->SetMaximumFrameLatency(1), "Set maximum frame latency");
    r.latency = r.swap->GetFrameLatencyWaitableObject();
    Check(r.latency ? S_OK : E_FAIL, "Acquire frame latency wait handle");
    auto code = Compile("strokeVS","vs_4_0");
    Check(r.device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.strokeVS), "Create stroke vertex shader");
    D3D11_INPUT_ELEMENT_DESC elements[] = {
        {"START",0,DXGI_FORMAT_R32G32B32_FLOAT,0,0,D3D11_INPUT_PER_INSTANCE_DATA,1},
        {"FINISH",0,DXGI_FORMAT_R32G32B32_FLOAT,0,12,D3D11_INPUT_PER_INSTANCE_DATA,1}};
    Check(r.device->CreateInputLayout(elements, ARRAYSIZE(elements), code->GetBufferPointer(), code->GetBufferSize(), &r.layout), "Create stroke input layout");
    code = Compile("strokePS","ps_4_0");
    Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.strokePS), "Create stroke pixel shader");
    code = Compile("compositeVS","vs_4_0");
    Check(r.device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.compositeVS), "Create composite vertex shader");
    code = Compile("compositePS","ps_4_0");
    Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.compositePS), "Create composite pixel shader");
    D3D11_BLEND_DESC blend{};
    auto& rt = blend.RenderTarget[0];
    rt.BlendEnable = TRUE; rt.SrcBlend = rt.DestBlend = rt.SrcBlendAlpha = rt.DestBlendAlpha = D3D11_BLEND_ONE;
    rt.BlendOp = rt.BlendOpAlpha = D3D11_BLEND_OP_MAX; rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    Check(r.device->CreateBlendState(&blend, &r.maxCoverage), "Create maximum coverage blend state");
    D3D11_RASTERIZER_DESC rasterizer{};
    rasterizer.FillMode = D3D11_FILL_SOLID; rasterizer.CullMode = D3D11_CULL_NONE; rasterizer.DepthClipEnable = TRUE;
    Check(r.device->CreateRasterizerState(&rasterizer, &r.rasterizer), "Create stroke rasterizer");
    r.strokeConstants = Constants(r, sizeof(StrokeConstants));
    r.compositeConstants = Constants(r, sizeof(CompositeConstants));
    Targets(r, desc.Width, desc.Height);
}
struct LayerBuilder {
    Renderer& r;
    Layer& layer;
    std::vector<std::array<double, 6>> pending;
    explicit LayerBuilder(Renderer& renderer, Layer& output) : r(renderer), layer(output) { pending.reserve(GroupSize); }
    void Add(const double* p) {
        pending.emplace_back();
        std::copy_n(p, 6, pending.back().begin());
        if (pending.size() == GroupSize) Flush();
    }
    void Flush() {
        if (pending.empty()) return;
        Group group;
        group.count = static_cast<UINT>(pending.size());
        for (auto& s : pending) { group.bounds.Add(s.data()); group.bounds.Add(s.data()+3); }
        group.origin = group.bounds.Center();
        group.blocks.resize((pending.size()+BlockSize-1)/BlockSize);
        std::vector<std::array<float,6>> vertices(pending.size());
        for (size_t i = 0; i < pending.size(); ++i) {
            const auto& s = pending[i];
            auto& b = group.blocks[i/BlockSize];
            b.Add(s.data()); b.Add(s.data()+3);
            for (int k = 0; k < 6; ++k) vertices[i][k] = static_cast<float>(s[k]-group.origin[k%3]);
        }
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = static_cast<UINT>(vertices.size()*sizeof(vertices[0]));
        desc.Usage = D3D11_USAGE_IMMUTABLE; desc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
        D3D11_SUBRESOURCE_DATA data{};
        data.pSysMem = vertices.data();
        Check(r.device->CreateBuffer(&desc, &data, &group.buffer), "Upload immutable stroke instances");
        layer.count += static_cast<int>(group.count);
        layer.groups.emplace_back(std::move(group));
        pending.clear();
    }
};
double DotDelta(const Vec& p, const double* center, const double* axis) {
    return (p[0]-center[0])*axis[0] + (p[1]-center[1])*axis[1] + (p[2]-center[2])*axis[2];
}
struct Camera {
    const double* c;
    double sx, sy;
    double X(const Vec& p) const { return (c[12]*.5 + c[10] + DotDelta(p,c,c+3)*c[9])*sx; }
    double Y(const Vec& p) const { return (c[13]*.5 + c[11] - DotDelta(p,c,c+6)*c[9])*sy; }
    int Visibility(const Bounds& b, int w, int h) const {
        const Vec center = b.Center();
        const double x = X(center), y = Y(center);
        double rx = 0, ry = 0;
        for (size_t k = 0; k < 3; ++k) {
            const double extent = (b.hi[k]-b.lo[k])*.5;
            rx += std::abs(c[3+k])*extent; ry += std::abs(c[6+k])*extent;
        }
        rx *= c[9]*sx; ry *= c[9]*sy;
        const double m = 3 + std::min(sx,sy);
        if (x+rx < -m || x-rx > w+m || y+ry < -m || y-ry > h+m) return -1;
        return x-rx >= -m && x+rx <= w+m && y-ry >= -m && y+ry <= h+m ? 1 : 0;
    }
};
template<class T> void WriteConstants(Renderer& r, ID3D11Buffer* buffer, const T& data) {
    D3D11_MAPPED_SUBRESOURCE map{};
    Check(r.dc->Map(buffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &map), "Write frame constants");
    std::memcpy(map.pData, &data, sizeof(data));
    r.dc->Unmap(buffer, 0);
}
void DrawLayer(Renderer& r, const Layer& layer, bool rapid, const Camera& camera) {
    const double* c = camera.c;
    StrokeConstants constants;
    for (int i = 0; i < 3; ++i) {
        constants.right[i] = static_cast<float>(c[3+i]*c[9]*camera.sx);
        constants.up[i] = static_cast<float>(-c[6+i]*c[9]*camera.sy);
    }
    constants.viewport = {float(r.width),float(r.height),float(std::min(camera.sx,camera.sy)), rapid ? 1.f : 0.f};
    UINT stride = 6*sizeof(float), offset = 0;
    for (const auto& group : layer.groups) {
        const int visibility = camera.Visibility(group.bounds, r.width, r.height);
        if (visibility < 0) continue;
        constants.right[3] = static_cast<float>(camera.X(group.origin));
        constants.up[3] = static_cast<float>(camera.Y(group.origin));
        WriteConstants(r, r.strokeConstants.Get(), constants);
        auto* buffer = group.buffer.Get();
        r.dc->IASetVertexBuffers(0, 1, &buffer, &stride, &offset);
        if (visibility > 0) { r.dc->DrawInstanced(4, group.count, 0, 0); continue; }
        UINT begin = 0, count = 0;
        for (size_t i = 0; i < group.blocks.size(); ++i) {
            if (camera.Visibility(group.blocks[i], r.width, r.height) >= 0) {
                const auto first = static_cast<UINT>(i*BlockSize);
                if (!count) begin = first;
                count += std::min(static_cast<UINT>(BlockSize), group.count-first);
            } else if (count) { r.dc->DrawInstanced(4,count,0,begin); count = 0; }
        }
        if (count) r.dc->DrawInstanced(4,count,0,begin);
    }
}
using Point = std::array<double,2>;
constexpr size_t ReducerCapacity = 512;
// Same 512-point, two-stage projected reducer as the production RapidLayer.
// Accumulated dash length includes the portions wholly outside the viewport.
template<class Emit> void ReduceRapid(const Vec* points, size_t count, const Camera& camera, Emit emit) {
    std::array<Point,ReducerCapacity> pending;
    const double tolerance = .325*std::min(camera.sx,camera.sy), limit = tolerance*tolerance;
    size_t used = 0;
    auto squared = [](double x,double y) { return x*x + y*y; };
    auto flush = [&] {
        if (used <= 1) return;
        std::array<bool,ReducerCapacity> keep{};
        std::array<std::pair<size_t,size_t>,ReducerCapacity> stack;
        size_t depth = 0;
        stack[depth++] = {0,used-1}; keep[used-1] = true;
        while (depth) {
            auto [lo,hi] = stack[--depth];
            double largest = limit;
            const double dx = pending[hi][0]-pending[lo][0], dy = pending[hi][1]-pending[lo][1];
            const double lengthSq = squared(dx,dy);
            size_t furthest = lo;
            for (size_t j=lo+1; j<hi; ++j) {
                const double x = pending[j][0]-pending[lo][0], y = pending[j][1]-pending[lo][1];
                const double t = lengthSq > 0 ? std::clamp((x*dx+y*dy)/lengthSq,0.,1.) : 0.;
                const double distance = squared(x-dx*t,y-dy*t);
                if (distance > largest) { largest=distance; furthest=j; }
            }
            if (furthest!=lo) {
                keep[furthest] = true;
                stack[depth++] = {lo,furthest}; stack[depth++] = {furthest,hi};
            }
        }
        for (size_t j=1; j<used; ++j) if (keep[j]) emit(pending[j]);
        pending[0] = pending[used-1]; used = 1;
    };
    Point last{camera.X(points[0]),camera.Y(points[0])};
    pending[used++] = last; emit(last);
    for (size_t i=1; i<count; ++i) {
        last = {camera.X(points[i]),camera.Y(points[i])};
        if (squared(last[0]-pending[used-1][0],last[1]-pending[used-1][1]) <= limit) continue;
        pending[used++] = last;
        if (used == ReducerCapacity) flush();
    }
    if (pending[used-1] != last) pending[used++] = last;
    flush();
}
void DrawConnectedRapids(Renderer& r, const Camera& camera) {
    if (r.scene.rapidRuns.empty()) return;
    auto& dc = r.dc;
    const double dpi = std::min(camera.sx,camera.sy);
    StrokeConstants constants{{1,0,0,0},{0,1,0,0},{float(r.width),float(r.height),float(dpi),2}};
    WriteConstants(r,r.strokeConstants.Get(),constants);
    const UINT capacity = static_cast<UINT>(std::min(r.scene.rapidPoints.size(),GroupSize));
    if (r.connectedCapacity < capacity) {
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = capacity*6*sizeof(float); desc.Usage = D3D11_USAGE_DYNAMIC;
        desc.BindFlags = D3D11_BIND_VERTEX_BUFFER; desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        ComPtr<ID3D11Buffer> buffer;
        Check(r.device->CreateBuffer(&desc,nullptr,&buffer),"Create connected rapid buffer");
        r.connectedBuffer = std::move(buffer); r.connectedCapacity = capacity;
    }
    using Instance = std::array<float,6>;
    UINT used = 0, stride = sizeof(Instance), offset = 0;
    Instance* output = nullptr;
    auto flush = [&] {
        if (!used) return;
        dc->Unmap(r.connectedBuffer.Get(),0); output = nullptr;
        dc->IASetVertexBuffers(0,1,r.connectedBuffer.GetAddressOf(),&stride,&offset);
        dc->DrawInstanced(4,used,0,0); used = 0;
    };
    for (const auto& [first,count] : r.scene.rapidRuns) {
        Point previous{};
        bool started = false;
        double phase = 0;
        ReduceRapid(r.scene.rapidPoints.data()+first,count,camera,[&](Point next) {
            if (started) {
                if (!output) {
                    D3D11_MAPPED_SUBRESOURCE map{};
                    Check(dc->Map(r.connectedBuffer.Get(),0,D3D11_MAP_WRITE_DISCARD,0,&map),"Map connected rapid buffer");
                    output = static_cast<Instance*>(map.pData);
                }
                output[used++] = {float(previous[0]),float(previous[1]),float(std::fmod(phase,7*dpi)),
                                  float(next[0]),float(next[1]),0};
                phase += std::hypot(next[0]-previous[0],next[1]-previous[1]);
                if (used == r.connectedCapacity) flush();
            }
            previous = next; started = true;
        });
    }
    flush();
}
void ProjectGrid(CompositeConstants& data, const Camera& camera, double floor) {
    const double* c = camera.c;
    const double dx = c[4]*c[8]-c[5]*c[7], dy = c[5]*c[6]-c[3]*c[8], dz = c[3]*c[7]-c[4]*c[6];
    int u = 0, v = 1;
    if (std::abs(dz) < .15) { v = 2; if (std::abs(dx) > std::abs(dy)) u = 1; floor = 0; }
    const Vec origin{0,0,floor};
    const double x = camera.X(origin)/camera.sx, y = camera.Y(origin)/camera.sy;
    const double determinant = std::abs(c[3+u]*c[6+v]-c[3+v]*c[6+u])*c[9]*c[9];
    if (!std::isfinite(determinant) || determinant < 1e-24) return;
    const double desired = std::max(40., std::hypot(c[12],c[13])/85);
    const int axes[] = {u,v};
    for (int i = 0; i < 2; ++i) {
        const double ax = c[3+axes[i]]*c[9], ay = -c[6+axes[i]]*c[9];
        const double length = std::hypot(ax,ay), nx = -ay/length, ny = ax/length;
        const double axis = x*nx + y*ny, separation = determinant/length;
        const double ideal = desired/separation, decade = std::pow(10., std::floor(std::log10(ideal)));
        const double fraction = ideal/decade;
        const int fine = fraction<2 ? 1 : fraction<5 ? 2 : 5, coarse = fraction<2 ? 2 : fraction<5 ? 5 : 10;
        const int slots = fraction<2 ? 2 : 10;
        const double step = decade*separation;
        const double blend = std::clamp(std::nearbyint(16*std::log(fraction/fine)/std::log(double(coarse)/fine)), 0., 16.)/16;
        data.grid[i] = {float(nx),float(ny),float(std::remainder(axis,slots*step)),float(step)};
        data.slots[i] = {float(fine),float(coarse),float(blend),float(axis)};
    }
    data.units[3] = 1;
}
void Draw(Renderer& r, const double* c, int stamp) {
    Check(c && c[9] > 0 && c[12] > 0 && c[13] > 0 && r.target ? S_OK : E_INVALIDARG, "Invalid camera or viewport");
    const Camera camera{c, r.width/c[12], r.height/c[13]};
    const Layer* cuts = &r.scene.cuts;
    for (const auto& level : r.scene.levels)
        if (level.tolerance*c[9] <= .025) { cuts = &level; break; }
    r.selectedCuts = cuts->count;
    D3D11_VIEWPORT vp{0,0,float(r.width),float(r.height),0,1};
    r.dc->RSSetViewports(1, &vp); r.dc->RSSetState(r.rasterizer.Get());
    const float zero[4]{};
    r.dc->OMSetRenderTargets(1,r.maskTarget.GetAddressOf(),nullptr);
    r.dc->ClearRenderTargetView(r.maskTarget.Get(),zero);
    r.dc->OMSetBlendState(r.maxCoverage.Get(),nullptr,UINT_MAX);
    r.dc->IASetInputLayout(r.layout.Get()); r.dc->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    r.dc->VSSetShader(r.strokeVS.Get(),nullptr,0); r.dc->PSSetShader(r.strokePS.Get(),nullptr,0);
    r.dc->VSSetConstantBuffers(0,1,r.strokeConstants.GetAddressOf()); r.dc->PSSetConstantBuffers(0,1,r.strokeConstants.GetAddressOf());
    DrawLayer(r,*cuts,false,camera);
    if (c[14] != 0) {
        DrawLayer(r,r.scene.rapids,true,camera);
        DrawConnectedRapids(r,camera);
    }
    CompositeConstants data;
    data.units = {float(1/camera.sx),float(1/camera.sy),float(std::min(camera.sx,camera.sy)),0};
    if (c[15] != 0) ProjectGrid(data,camera,r.scene.floor);
    const UINT seq = ++r.renderSequence, view = static_cast<UINT>(stamp);
    data.stamp[0] = stamp >= 0; data.stamp[1] = view; data.stamp[2] = seq; data.stamp[3] = (view^seq^0xA55A)&0xffff;
    WriteConstants(r,r.compositeConstants.Get(),data);
    r.dc->OMSetRenderTargets(1,r.target.GetAddressOf(),nullptr); r.dc->OMSetBlendState(nullptr,nullptr,UINT_MAX);
    r.dc->IASetInputLayout(nullptr); r.dc->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    r.dc->VSSetShader(r.compositeVS.Get(),nullptr,0); r.dc->PSSetShader(r.compositePS.Get(),nullptr,0);
    r.dc->PSSetConstantBuffers(1,1,r.compositeConstants.GetAddressOf()); r.dc->PSSetShaderResources(0,1,r.maskView.GetAddressOf());
    r.dc->Draw(3,0);
    ID3D11ShaderResourceView* empty = nullptr;
    r.dc->PSSetShaderResources(0,1,&empty);
}
Renderer& Get(void* p) { Check(p ? S_OK : E_POINTER, "Missing renderer"); return *static_cast<Renderer*>(p); }
}

HRESULT __cdecl Mb11_Create(HWND hwnd, void** context) {
    if (context) *context = nullptr;
    return Guard([&]{
        Check(context && IsWindow(hwnd) ? S_OK : E_INVALIDARG, "Invalid viewport window or context output");
        auto r = std::make_unique<Renderer>();
        Initialize(*r, hwnd);
        *context = r.release();
    });
}
HRESULT __cdecl Mb11_Upload(void* context, const double* segments, int count) {
    return Guard([&]{
        auto& r = Get(context);
        Check(count >= 0 && (!count || segments) ? S_OK : E_INVALIDARG, "Invalid source segments");
        Scene staged;
        LayerBuilder cuts(r,staged.cuts), rapids(r,staged.rapids);
        for (int i = 0; i < count; ++i) {
            const double* s = segments + size_t(i)*7;
            if (s[6] == 0) cuts.Add(s);
            else {
                const bool previous = i>0 && s[-1]!=0 && std::equal(s,s+3,s-4);
                const bool next = i+1<count && s[13]!=0 && std::equal(s+3,s+6,s+7);
                if (!previous && !next) rapids.Add(s);
                else {
                    if (!previous) {
                        staged.rapidRuns.emplace_back(staged.rapidPoints.size(),1);
                        staged.rapidPoints.push_back({s[0],s[1],s[2]});
                    }
                    ++staged.rapidRuns.back().second;
                    staged.rapidPoints.push_back({s[3],s[4],s[5]});
                }
            }
            staged.floor = std::min({staged.floor,s[2],s[5]});
        }
        cuts.Flush(); rapids.Flush();
        r.scene = std::move(staged); r.selectedCuts = 0;
    });
}
HRESULT __cdecl Mb11_AddCutLevel(void* context, const double* ends, int count, double tolerance) {
    return Guard([&]{
        auto& r = Get(context);
        Check(count > 0 && ends && std::isfinite(tolerance) && tolerance>=0 ? S_OK : E_INVALIDARG, "Invalid cut level");
        Layer layer; layer.tolerance = tolerance;
        LayerBuilder builder(r,layer);
        for (int i = 0; i < count; ++i) builder.Add(ends+size_t(i)*6);
        builder.Flush();
        auto it = std::lower_bound(r.scene.levels.begin(),r.scene.levels.end(),tolerance,
            [](const Layer& a,double tol) { return a.tolerance > tol; });
        r.scene.levels.insert(it,std::move(layer));
    });
}
HRESULT __cdecl Mb11_Resize(void* context, int w, int h) {
    return Guard([&]{
        auto& r = Get(context);
        Check(w>0 && h>0 ? S_OK : E_INVALIDARG,"Invalid viewport resize");
        if (w==r.width && h==r.height && r.target) return;
        r.dc->OMSetRenderTargets(0,nullptr,nullptr);
        r.target.Reset(); r.maskTarget.Reset(); r.maskView.Reset();
        Check(r.swap->ResizeBuffers(0,w,h,DXGI_FORMAT_UNKNOWN,DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT), "Resize swap chain");
        Targets(r,w,h);
    });
}
HANDLE __cdecl Mb11_FrameLatency(void* context) { return context ? static_cast<Renderer*>(context)->latency : nullptr; }
HRESULT __cdecl Mb11_Draw(void* context, const double* camera, int stamp) { return Guard([&]{ Draw(Get(context),camera,stamp); }); }
HRESULT __cdecl Mb11_Present(void* context) {
    HRESULT result = E_FAIL;
    const HRESULT hr = Guard([&]{ result = Get(context).swap->Present(1,0); Check(result,"Present flip chain"); });
    return FAILED(hr) ? hr : result;
}
int __cdecl Mb11_SelectedCuts(void* context) { return context ? static_cast<Renderer*>(context)->selectedCuts : 0; }
const char* __cdecl Mb11_LastError() { return errorMessage; }
void __cdecl Mb11_Destroy(void* context) { delete static_cast<Renderer*>(context); }
