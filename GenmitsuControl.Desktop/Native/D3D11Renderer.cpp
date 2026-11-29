#define NOMINMAX
#include "D3D11Renderer.h"
#include "ToolpathProjection.h"
#include "ViewerRefresh.h"
#include "ViewCubeData.h"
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
using namespace toolpath;
#include "D3D11Shaders.inl"

thread_local char errorMessage[2048]{};
struct Failure {
    HRESULT hr;
};
void Check(HRESULT hr, const char *stage) {
    if (FAILED(hr)) {
        std::snprintf(errorMessage, sizeof(errorMessage), "%s (0x%08lX)", stage, static_cast<unsigned long>(hr));
        throw Failure{hr};
    }
}
template <class F> HRESULT Guard(F f) noexcept {
    try {
        f();
        return S_OK;
    } catch (Failure e) {
        return e.hr;
    } catch (const std::bad_alloc &) {
        std::snprintf(errorMessage, sizeof(errorMessage), "Native allocation failed");
        return E_OUTOFMEMORY;
    } catch (...) {
        std::snprintf(errorMessage, sizeof(errorMessage), "Unexpected native exception");
        return E_FAIL;
    }
}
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
    std::vector<std::pair<size_t, size_t>> rapidRuns;
    double floor = 0;
};
struct Renderer {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> dc;
    ComPtr<IDXGISwapChain2> swap;
    ComPtr<ID3D11RenderTargetView> target, maskTarget;
    ComPtr<ID3D11ShaderResourceView> maskView;
    ComPtr<ID3D11VertexShader> strokeVS, compositeVS;
    ComPtr<ID3D11PixelShader> strokePS, compositePS;
    ComPtr<ID3D11InputLayout> layout;
    ComPtr<ID3D11VertexShader> depthVS;
    ComPtr<ID3D11PixelShader> depthPS, depthComposite;
    ComPtr<ID3D11DepthStencilState> nearestDepth, equalDepth;
    ComPtr<ID3D11DepthStencilView> depthTarget;
    ComPtr<ID3D11Buffer> depthConstants;
    ComPtr<ID3D11BlendState> maxCoverage;
    ComPtr<ID3D11RasterizerState> rasterizer;
    ComPtr<ID3D11Buffer> strokeConstants, compositeConstants;
    ComPtr<ID3D11Buffer> connectedBuffer;
    ComPtr<ID3D11VertexShader> cubeVS;
    ComPtr<ID3D11PixelShader> cubePS;
    ComPtr<ID3D11InputLayout> cubeLayout;
    ComPtr<ID3D11SamplerState> cubeSampler;
    ComPtr<ID3D11BlendState> cubeBlend;
    ComPtr<ID3D11ShaderResourceView> cubeAtlas;
    ComPtr<ID3D11Buffer> cubeBuffer;
    UINT cubeCapacity = 0, cubeCount = 0;
    UINT connectedCapacity = 0;
    HANDLE latency = nullptr;
    int width = 0, height = 0, selectedCuts = 0;
    Scene scene;
    ~Renderer() {
        if (dc) {
            dc->ClearState();
            dc->Flush();
        }
        if (latency)
            CloseHandle(latency);
    }
};
ComPtr<ID3DBlob> Compile(const char *entry, const char *profile, bool depth = false) {
    ComPtr<ID3DBlob> code, diagnostic;
    const D3D_SHADER_MACRO macros[] = {{"DEPTH_COLOR", "1"}, {nullptr, nullptr}};
    HRESULT hr =
        D3DCompile(Shaders, sizeof(Shaders) - 1, "D3D11Shaders", depth ? macros : nullptr, nullptr, entry, profile,
                   D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &code, &diagnostic);
    if (FAILED(hr) && diagnostic) {
        std::snprintf(errorMessage, sizeof(errorMessage), "%s: %s", entry,
                      static_cast<const char *>(diagnostic->GetBufferPointer()));
        throw Failure{hr};
    }
    Check(hr, entry);
    return code;
}
ComPtr<ID3D11Buffer> Constants(Renderer &r, UINT size) {
    D3D11_BUFFER_DESC desc{};
    desc.ByteWidth = size;
    desc.Usage = D3D11_USAGE_DYNAMIC;
    desc.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    ComPtr<ID3D11Buffer> buffer;
    Check(r.device->CreateBuffer(&desc, nullptr, &buffer), "Create constant buffer");
    return buffer;
}
void Targets(Renderer &r, int width, int height, bool depth = false) {
    ComPtr<ID3D11Texture2D> back;
    Check(r.swap->GetBuffer(0, IID_PPV_ARGS(&back)), "Get swap chain buffer");
    ComPtr<ID3D11RenderTargetView> target, maskTarget;
    ComPtr<ID3D11ShaderResourceView> view;
    Check(r.device->CreateRenderTargetView(back.Get(), nullptr, &target), "Create swap chain target");
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = depth ? DXGI_FORMAT_R8G8B8A8_UNORM : DXGI_FORMAT_R8G8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> mask;
    Check(r.device->CreateTexture2D(&desc, nullptr, &mask), "Create stroke coverage texture");
    Check(r.device->CreateRenderTargetView(mask.Get(), nullptr, &maskTarget), "Create coverage target");
    Check(r.device->CreateShaderResourceView(mask.Get(), nullptr, &view), "Create coverage view");
    ComPtr<ID3D11DepthStencilView> depthTarget;
    if (depth) {
        desc.Format = DXGI_FORMAT_D32_FLOAT;
        desc.BindFlags = D3D11_BIND_DEPTH_STENCIL;
        ComPtr<ID3D11Texture2D> texture;
        Check(r.device->CreateTexture2D(&desc, nullptr, &texture), "Create cut-depth texture");
        Check(r.device->CreateDepthStencilView(texture.Get(), nullptr, &depthTarget), "Create cut-depth target");
    }
    r.depthTarget = std::move(depthTarget);
    r.target = std::move(target);
    r.maskTarget = std::move(maskTarget);
    r.maskView = std::move(view);
    r.width = width;
    r.height = height;
}
void Initialize(Renderer &r, HWND hwnd) {
    ComPtr<IDXGIFactory2> factory;
    Check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "Create DXGI factory");
    const HMONITOR monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
    ComPtr<IDXGIAdapter1> adapter;
    for (UINT i = 0; !adapter; ++i) {
        ComPtr<IDXGIAdapter1> candidate;
        HRESULT hr = factory->EnumAdapters1(i, &candidate);
        if (hr == DXGI_ERROR_NOT_FOUND)
            break;
        Check(hr, "Enumerate adapter");
        DXGI_ADAPTER_DESC1 adapterDesc{};
        Check(candidate->GetDesc1(&adapterDesc), "Get adapter description");
        if (adapterDesc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)
            continue;
        for (UINT j = 0;; ++j) {
            ComPtr<IDXGIOutput> output;
            hr = candidate->EnumOutputs(j, &output);
            if (hr == DXGI_ERROR_NOT_FOUND)
                break;
            Check(hr, "Enumerate output");
            DXGI_OUTPUT_DESC desc{};
            Check(output->GetDesc(&desc), "Get output description");
            if (desc.Monitor == monitor) {
                adapter = candidate;
                break;
            }
        }
    }
    Check(adapter ? S_OK : DXGI_ERROR_NOT_FOUND, "No hardware adapter attached to viewport monitor");
    D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_0, D3D_FEATURE_LEVEL_10_1, D3D_FEATURE_LEVEL_10_0};
    Check(D3D11CreateDevice(adapter.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT, levels,
                            ARRAYSIZE(levels), D3D11_SDK_VERSION, &r.device, nullptr, &r.dc),
          "Create hardware D3D11 device");
    RECT rect{};
    Check(GetClientRect(hwnd, &rect) ? S_OK : HRESULT_FROM_WIN32(GetLastError()), "Get viewport dimensions");
    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = std::max<LONG>(1, rect.right - rect.left);
    desc.Height = std::max<LONG>(1, rect.bottom - rect.top);
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc.Count = 1;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.BufferCount = 2;
    desc.Scaling = DXGI_SCALING_STRETCH;
    desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    desc.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    ComPtr<IDXGISwapChain1> swap;
    Check(factory->CreateSwapChainForHwnd(r.device.Get(), hwnd, &desc, nullptr, nullptr, &swap),
          "Create flip-discard child swap chain");
    Check(swap.As(&r.swap), "Query IDXGISwapChain2");
    Check(r.swap->SetMaximumFrameLatency(1), "Set maximum frame latency");
    r.latency = r.swap->GetFrameLatencyWaitableObject();
    Check(r.latency ? S_OK : E_FAIL, "Acquire frame latency wait handle");
    auto code = Compile("strokeVS", "vs_4_0");
    Check(r.device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.strokeVS),
          "Create stroke vertex shader");
    D3D11_INPUT_ELEMENT_DESC elements[] = {
        {"START", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D11_INPUT_PER_INSTANCE_DATA, 1},
        {"FINISH", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 12, D3D11_INPUT_PER_INSTANCE_DATA, 1}};
    Check(r.device->CreateInputLayout(elements, ARRAYSIZE(elements), code->GetBufferPointer(), code->GetBufferSize(),
                                      &r.layout),
          "Create stroke input layout");
    code = Compile("strokePS", "ps_4_0");
    Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.strokePS),
          "Create stroke pixel shader");
    code = Compile("compositeVS", "vs_4_0");
    Check(r.device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.compositeVS),
          "Create composite vertex shader");
    code = Compile("compositePS", "ps_4_0");
    Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.compositePS),
          "Create composite pixel shader");
    D3D11_BLEND_DESC blend{};
    auto &rt = blend.RenderTarget[0];
    rt.BlendEnable = TRUE;
    rt.SrcBlend = rt.DestBlend = rt.SrcBlendAlpha = rt.DestBlendAlpha = D3D11_BLEND_ONE;
    rt.BlendOp = rt.BlendOpAlpha = D3D11_BLEND_OP_MAX;
    rt.RenderTargetWriteMask = D3D11_COLOR_WRITE_ENABLE_ALL;
    Check(r.device->CreateBlendState(&blend, &r.maxCoverage), "Create maximum coverage blend state");
    rt.DestBlend = rt.DestBlendAlpha = D3D11_BLEND_INV_SRC_ALPHA;
    rt.BlendOp = rt.BlendOpAlpha = D3D11_BLEND_OP_ADD;
    Check(r.device->CreateBlendState(&blend, &r.cubeBlend), "Create view cube blend state");
    auto cubeVertex = Compile("cubeVS", "vs_4_0");
    auto cubePixel = Compile("cubePS", "ps_4_0");
    Check(r.device->CreateVertexShader(cubeVertex->GetBufferPointer(), cubeVertex->GetBufferSize(), nullptr, &r.cubeVS),
          "Create view cube vertex shader");
    Check(r.device->CreatePixelShader(cubePixel->GetBufferPointer(), cubePixel->GetBufferSize(), nullptr, &r.cubePS),
          "Create view cube pixel shader");
    const D3D11_INPUT_ELEMENT_DESC cubeLayout[] = {
        {"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 8, D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 16, D3D11_INPUT_PER_VERTEX_DATA, 0}};
    Check(r.device->CreateInputLayout(cubeLayout, ARRAYSIZE(cubeLayout), cubeVertex->GetBufferPointer(),
                                      cubeVertex->GetBufferSize(), &r.cubeLayout), "Create view cube input layout");
    D3D11_SAMPLER_DESC sampler{};
    sampler.Filter = D3D11_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    sampler.AddressU = sampler.AddressV = sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sampler.MaxAnisotropy = 1;
    Check(r.device->CreateSamplerState(&sampler, &r.cubeSampler), "Create view cube sampler");
    D3D11_RASTERIZER_DESC rasterizer{};
    rasterizer.FillMode = D3D11_FILL_SOLID;
    rasterizer.CullMode = D3D11_CULL_NONE;
    rasterizer.DepthClipEnable = TRUE;
    Check(r.device->CreateRasterizerState(&rasterizer, &r.rasterizer), "Create stroke rasterizer");
    r.strokeConstants = Constants(r, sizeof(StrokeConstants));
    r.compositeConstants = Constants(r, sizeof(CompositeConstants));
    Targets(r, desc.Width, desc.Height);
}
struct DepthStrokeConstants {
    StrokeConstants stroke;
    Float4 depthAxis, heightAxis;
};
void PrepareDepth(Renderer &r) {
    if (!r.depthVS) {
        auto code = Compile("strokeVS", "vs_4_0", true);
        Check(r.device->CreateVertexShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.depthVS),
              "Create cut-depth vertex shader");
        code = Compile("strokePS", "ps_4_0", true);
        Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.depthPS),
              "Create cut-depth pixel shader");
        code = Compile("compositePS", "ps_4_0", true);
        Check(r.device->CreatePixelShader(code->GetBufferPointer(), code->GetBufferSize(), nullptr, &r.depthComposite),
              "Create cut-depth composite shader");
        D3D11_DEPTH_STENCIL_DESC desc{};
        desc.DepthEnable = TRUE;
        desc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ALL;
        desc.DepthFunc = D3D11_COMPARISON_GREATER_EQUAL;
        Check(r.device->CreateDepthStencilState(&desc, &r.nearestDepth), "Create nearest-depth state");
        desc.DepthWriteMask = D3D11_DEPTH_WRITE_MASK_ZERO;
        desc.DepthFunc = D3D11_COMPARISON_EQUAL;
        Check(r.device->CreateDepthStencilState(&desc, &r.equalDepth), "Create equal-depth state");
        r.depthConstants = Constants(r, sizeof(DepthStrokeConstants));
    }
    if (!r.depthTarget)
        Targets(r, r.width, r.height, true);
}
struct LayerBuilder {
    Renderer &r;
    Layer &layer;
    std::vector<std::array<double, 6>> pending;
    explicit LayerBuilder(Renderer &renderer, Layer &output) : r(renderer), layer(output) {
        pending.reserve(GroupSize);
    }
    void Add(const double *p) {
        pending.emplace_back();
        std::copy_n(p, 6, pending.back().begin());
        if (pending.size() == GroupSize)
            Flush();
    }
    void Flush() {
        if (pending.empty())
            return;
        Group group;
        group.count = static_cast<UINT>(pending.size());
        for (auto &s : pending) {
            group.bounds.Add(s.data());
            group.bounds.Add(s.data() + 3);
        }
        group.origin = group.bounds.Center();
        group.blocks.resize((pending.size() + BlockSize - 1) / BlockSize);
        std::vector<std::array<float, 6>> vertices(pending.size());
        for (size_t i = 0; i < pending.size(); ++i) {
            const auto &s = pending[i];
            auto &b = group.blocks[i / BlockSize];
            b.Add(s.data());
            b.Add(s.data() + 3);
            for (int k = 0; k < 6; ++k)
                vertices[i][k] = static_cast<float>(s[k] - group.origin[k % 3]);
        }
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = static_cast<UINT>(vertices.size() * sizeof(vertices[0]));
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        desc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
        D3D11_SUBRESOURCE_DATA data{};
        data.pSysMem = vertices.data();
        Check(r.device->CreateBuffer(&desc, &data, &group.buffer), "Upload immutable stroke instances");
        layer.count += static_cast<int>(group.count);
        layer.groups.emplace_back(std::move(group));
        pending.clear();
    }
};
template <class T> void WriteConstants(Renderer &r, ID3D11Buffer *buffer, const T &data) {
    D3D11_MAPPED_SUBRESOURCE map{};
    Check(r.dc->Map(buffer, 0, D3D11_MAP_WRITE_DISCARD, 0, &map), "Write frame constants");
    std::memcpy(map.pData, &data, sizeof(data));
    r.dc->Unmap(buffer, 0);
}
void DrawLayer(Renderer &r, const Layer &layer, bool rapid, const Camera &camera, const DepthRange *depth = nullptr) {
    const double *c = camera.c;
    StrokeConstants constants;
    for (int i = 0; i < 3; ++i) {
        constants.right[i] = static_cast<float>(c[3 + i] * c[9] * camera.sx);
        constants.up[i] = static_cast<float>(-c[6 + i] * c[9] * camera.sy);
    }
    constants.viewport = {float(r.width), float(r.height), float(std::min(camera.sx, camera.sy)), rapid ? 1.f : 0.f};
    UINT stride = 6 * sizeof(float), offset = 0;
    for (const auto &group : layer.groups) {
        const int visibility = camera.Visibility(group.bounds, r.width, r.height);
        if (visibility < 0)
            continue;
        constants.right[3] = static_cast<float>(camera.X(group.origin));
        constants.up[3] = static_cast<float>(camera.Y(group.origin));
        if (depth) {
            const auto [axis, height] = depth->GetConstants(group.origin, camera);
            WriteConstants(r, r.depthConstants.Get(), DepthStrokeConstants{constants, axis, height});
        } else
            WriteConstants(r, r.strokeConstants.Get(), constants);
        auto *buffer = group.buffer.Get();
        r.dc->IASetVertexBuffers(0, 1, &buffer, &stride, &offset);
        if (visibility > 0) {
            r.dc->DrawInstanced(4, group.count, 0, 0);
            continue;
        }
        UINT begin = 0, count = 0;
        for (size_t i = 0; i < group.blocks.size(); ++i) {
            if (camera.Visibility(group.blocks[i], r.width, r.height) >= 0) {
                const auto first = static_cast<UINT>(i * BlockSize);
                if (!count)
                    begin = first;
                count += std::min(static_cast<UINT>(BlockSize), group.count - first);
            } else if (count) {
                r.dc->DrawInstanced(4, count, 0, begin);
                count = 0;
            }
        }
        if (count)
            r.dc->DrawInstanced(4, count, 0, begin);
    }
}
void DrawConnectedRapids(Renderer &r, const Camera &camera) {
    if (r.scene.rapidRuns.empty())
        return;
    auto &dc = r.dc;
    const double dpi = std::min(camera.sx, camera.sy);
    StrokeConstants constants{{1, 0, 0, 0}, {0, 1, 0, 0}, {float(r.width), float(r.height), float(dpi), 2}};
    WriteConstants(r, r.strokeConstants.Get(), constants);
    const UINT capacity = static_cast<UINT>(std::min(r.scene.rapidPoints.size(), GroupSize));
    if (r.connectedCapacity < capacity) {
        D3D11_BUFFER_DESC desc{};
        desc.ByteWidth = capacity * 6 * sizeof(float);
        desc.Usage = D3D11_USAGE_DYNAMIC;
        desc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
        ComPtr<ID3D11Buffer> buffer;
        Check(r.device->CreateBuffer(&desc, nullptr, &buffer), "Create connected rapid buffer");
        r.connectedBuffer = std::move(buffer);
        r.connectedCapacity = capacity;
    }
    using Instance = std::array<float, 6>;
    UINT used = 0, stride = sizeof(Instance), offset = 0;
    Instance *output = nullptr;
    auto flush = [&] {
        if (!used)
            return;
        dc->Unmap(r.connectedBuffer.Get(), 0);
        output = nullptr;
        dc->IASetVertexBuffers(0, 1, r.connectedBuffer.GetAddressOf(), &stride, &offset);
        dc->DrawInstanced(4, used, 0, 0);
        used = 0;
    };
    for (const auto &[first, count] : r.scene.rapidRuns) {
        Point previous{};
        bool started = false;
        double phase = 0;
        ReduceRapid(r.scene.rapidPoints.data() + first, count, camera, [&](Point next) {
            if (started) {
                if (!output) {
                    D3D11_MAPPED_SUBRESOURCE map{};
                    Check(dc->Map(r.connectedBuffer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &map),
                          "Map connected rapid buffer");
                    output = static_cast<Instance *>(map.pData);
                }
                output[used++] = {float(previous[0]), float(previous[1]), float(std::fmod(phase, 7 * dpi)),
                                  float(next[0]),     float(next[1]),     0};
                phase += std::hypot(next[0] - previous[0], next[1] - previous[1]);
                if (used == r.connectedCapacity)
                    flush();
            }
            previous = next;
            started = true;
        });
    }
    flush();
}
void Draw(Renderer &r, const double *c) {
    Check(c && c[9] > 0 && c[12] > 0 && c[13] > 0 && r.target ? S_OK : E_INVALIDARG, "Invalid camera or viewport");
    const Camera camera{c, r.width / c[12], r.height / c[13]};
    const Layer *cuts = &r.scene.cuts;
    const bool depth = c[17] != 0 && cuts->count > 0;
    if (depth)
        PrepareDepth(r);
    else
        for (const auto &level : r.scene.levels)
            if (level.tolerance * c[9] <= .025) {
                cuts = &level;
                break;
            }
    r.selectedCuts = cuts->count;
    D3D11_VIEWPORT vp{0, 0, float(r.width), float(r.height), 0, 1};
    r.dc->RSSetViewports(1, &vp);
    r.dc->RSSetState(r.rasterizer.Get());
    const float zero[4]{};
    r.dc->OMSetRenderTargets(1, r.maskTarget.GetAddressOf(), nullptr);
    r.dc->ClearRenderTargetView(r.maskTarget.Get(), zero);
    r.dc->OMSetBlendState(r.maxCoverage.Get(), nullptr, UINT_MAX);
    r.dc->IASetInputLayout(r.layout.Get());
    r.dc->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    if (depth) {
        // Find the nearest stroke at each covered pixel, then retain maximum coverage for ties.
        const DepthRange range(*cuts, camera, r.width, r.height);
        r.dc->VSSetShader(r.depthVS.Get(), nullptr, 0);
        r.dc->PSSetShader(r.depthPS.Get(), nullptr, 0);
        r.dc->VSSetConstantBuffers(0, 1, r.depthConstants.GetAddressOf());
        r.dc->PSSetConstantBuffers(0, 1, r.depthConstants.GetAddressOf());
        r.dc->ClearDepthStencilView(r.depthTarget.Get(), D3D11_CLEAR_DEPTH, 0, 0);
        r.dc->OMSetRenderTargets(0, nullptr, r.depthTarget.Get());
        r.dc->OMSetDepthStencilState(r.nearestDepth.Get(), 0);
        DrawLayer(r, *cuts, false, camera, &range);
        r.dc->OMSetRenderTargets(1, r.maskTarget.GetAddressOf(), r.depthTarget.Get());
        r.dc->OMSetDepthStencilState(r.equalDepth.Get(), 0);
        DrawLayer(r, *cuts, false, camera, &range);
        r.dc->OMSetRenderTargets(1, r.maskTarget.GetAddressOf(), nullptr);
        r.dc->OMSetDepthStencilState(nullptr, 0);
    }
    r.dc->VSSetShader(r.strokeVS.Get(), nullptr, 0);
    r.dc->PSSetShader(r.strokePS.Get(), nullptr, 0);
    r.dc->VSSetConstantBuffers(0, 1, r.strokeConstants.GetAddressOf());
    r.dc->PSSetConstantBuffers(0, 1, r.strokeConstants.GetAddressOf());
    if (!depth)
        DrawLayer(r, *cuts, false, camera);
    if (c[14] != 0) {
        DrawLayer(r, r.scene.rapids, true, camera);
        DrawConnectedRapids(r, camera);
    }
    CompositeConstants data;
    data.units = {float(1 / camera.sx), float(1 / camera.sy), float(std::min(camera.sx, camera.sy)), 0};
    if (c[15] != 0)
        ProjectGrid(data, camera, r.scene.floor);
    WriteConstants(r, r.compositeConstants.Get(), data);
    r.dc->OMSetRenderTargets(1, r.target.GetAddressOf(), nullptr);
    r.dc->OMSetBlendState(nullptr, nullptr, UINT_MAX);
    r.dc->IASetInputLayout(nullptr);
    r.dc->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    r.dc->VSSetShader(r.compositeVS.Get(), nullptr, 0);
    r.dc->PSSetShader(depth ? r.depthComposite.Get() : r.compositePS.Get(), nullptr, 0);
    r.dc->PSSetConstantBuffers(1, 1, r.compositeConstants.GetAddressOf());
    r.dc->PSSetShaderResources(0, 1, r.maskView.GetAddressOf());
    r.dc->Draw(3, 0);
    if (r.cubeCount && r.cubeAtlas) {
        constexpr UINT stride = viewcube::VertexStride, offset = 0;
        r.dc->OMSetBlendState(r.cubeBlend.Get(), nullptr, UINT_MAX);
        r.dc->IASetInputLayout(r.cubeLayout.Get());
        r.dc->IASetVertexBuffers(0, 1, r.cubeBuffer.GetAddressOf(), &stride, &offset);
        r.dc->VSSetShader(r.cubeVS.Get(), nullptr, 0);
        r.dc->PSSetShader(r.cubePS.Get(), nullptr, 0);
        r.dc->PSSetShaderResources(0, 1, r.cubeAtlas.GetAddressOf());
        r.dc->PSSetSamplers(0, 1, r.cubeSampler.GetAddressOf());
        r.dc->Draw(r.cubeCount, 0);
    }
    ID3D11ShaderResourceView *empty = nullptr;
    r.dc->PSSetShaderResources(0, 1, &empty);
}
Renderer &Get(void *p) {
    Check(p ? S_OK : E_POINTER, "Missing renderer");
    return *static_cast<Renderer *>(p);
}
} // namespace

HRESULT __cdecl Mb11_Create(HWND hwnd, void **context) {
    if (context)
        *context = nullptr;
    return Guard([&] {
        Check(context && IsWindow(hwnd) ? S_OK : E_INVALIDARG, "Invalid viewport window or context output");
        auto r = std::make_unique<Renderer>();
        Initialize(*r, hwnd);
        *context = r.release();
    });
}
HRESULT __cdecl Mb11_Upload(void *context, const double *segments, int count) {
    return Guard([&] {
        auto &r = Get(context);
        Check(count >= 0 && (!count || segments) ? S_OK : E_INVALIDARG, "Invalid source segments");
        Scene staged;
        LayerBuilder cuts(r, staged.cuts), rapids(r, staged.rapids);
        for (int i = 0; i < count; ++i) {
            const double *s = segments + size_t(i) * 7;
            if (s[6] == 0)
                cuts.Add(s);
            else {
                const bool previous = i > 0 && s[-1] != 0 && std::equal(s, s + 3, s - 4);
                const bool next = i + 1 < count && s[13] != 0 && std::equal(s + 3, s + 6, s + 7);
                if (!previous && !next)
                    rapids.Add(s);
                else {
                    if (!previous) {
                        staged.rapidRuns.emplace_back(staged.rapidPoints.size(), 1);
                        staged.rapidPoints.push_back({s[0], s[1], s[2]});
                    }
                    ++staged.rapidRuns.back().second;
                    staged.rapidPoints.push_back({s[3], s[4], s[5]});
                }
            }
            staged.floor = std::min({staged.floor, s[2], s[5]});
        }
        cuts.Flush();
        rapids.Flush();
        r.scene = std::move(staged);
        r.selectedCuts = 0;
    });
}
HRESULT __cdecl Mb11_AddCutLevel(void *context, const double *ends, int count, double tolerance) {
    return Guard([&] {
        auto &r = Get(context);
        Check(count > 0 && ends && std::isfinite(tolerance) && tolerance >= 0 ? S_OK : E_INVALIDARG,
              "Invalid cut level");
        Layer layer;
        layer.tolerance = tolerance;
        LayerBuilder builder(r, layer);
        for (int i = 0; i < count; ++i)
            builder.Add(ends + size_t(i) * 6);
        builder.Flush();
        auto it = std::lower_bound(r.scene.levels.begin(), r.scene.levels.end(), tolerance,
                                   [](const Layer &a, double tol) { return a.tolerance > tol; });
        r.scene.levels.insert(it, std::move(layer));
    });
}
HRESULT __cdecl Mb11_Resize(void *context, int w, int h) {
    return Guard([&] {
        auto &r = Get(context);
        Check(w > 0 && h > 0 ? S_OK : E_INVALIDARG, "Invalid viewport resize");
        if (w == r.width && h == r.height && r.target)
            return;
        r.dc->OMSetRenderTargets(0, nullptr, nullptr);
        r.target.Reset();
        r.maskTarget.Reset();
        r.maskView.Reset();
        Check(r.swap->ResizeBuffers(0, w, h, DXGI_FORMAT_UNKNOWN, DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT),
              "Resize swap chain");
        Targets(r, w, h);
    });
}
HANDLE __cdecl Mb11_FrameLatency(void *context) {
    return context ? static_cast<Renderer *>(context)->latency : nullptr;
}
HRESULT __cdecl Mb11_SetCubeAtlas(void *context, const unsigned char *rgba, int width, int height) {
    return Guard([&] {
        auto &r = Get(context);
        Check(viewcube::ValidAtlas(rgba, width, height) ? S_OK : E_INVALIDARG, "Invalid view cube atlas");
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        desc.Usage = D3D11_USAGE_IMMUTABLE;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA source{rgba, UINT(width) * 4, 0};
        ComPtr<ID3D11Texture2D> texture;
        ComPtr<ID3D11ShaderResourceView> atlas;
        Check(r.device->CreateTexture2D(&desc, &source, &texture), "Upload view cube atlas");
        Check(r.device->CreateShaderResourceView(texture.Get(), nullptr, &atlas), "Create view cube atlas view");
        r.cubeAtlas = std::move(atlas);
    });
}
HRESULT __cdecl Mb11_SetCube(void *context, const float *vertices, int count) {
    return Guard([&] {
        auto &r = Get(context);
        Check(viewcube::ValidVertices(vertices, count) ? S_OK : E_INVALIDARG, "Invalid view cube triangles");
        if (count > 0) {
            if (UINT(count) > r.cubeCapacity) {
                D3D11_BUFFER_DESC desc{};
                UINT capacity = std::max(256U, UINT(count));
                desc.ByteWidth = capacity * viewcube::VertexStride;
                desc.Usage = D3D11_USAGE_DYNAMIC;
                desc.BindFlags = D3D11_BIND_VERTEX_BUFFER;
                desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
                ComPtr<ID3D11Buffer> buffer;
                Check(r.device->CreateBuffer(&desc, nullptr, &buffer), "Allocate view cube triangles");
                r.cubeBuffer = std::move(buffer);
                r.cubeCapacity = capacity;
            }
            D3D11_MAPPED_SUBRESOURCE map{};
            Check(r.dc->Map(r.cubeBuffer.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &map), "Update view cube triangles");
            std::memcpy(map.pData, vertices, size_t(count) * viewcube::VertexStride);
            r.dc->Unmap(r.cubeBuffer.Get(), 0);
        }
        r.cubeCount = UINT(count);
    });
}
HRESULT __cdecl Mb11_Draw(void *context, const double *camera, int) {
    return Guard([&] { Draw(Get(context), camera); });
}
HRESULT __cdecl Mb11_Present(void *context) {
    HRESULT result = E_FAIL;
    const HRESULT hr = Guard([&] {
        result = Get(context).swap->Present(1, 0);
        Check(result, "Present flip chain");
    });
    return FAILED(hr) ? hr : result;
}
int __cdecl Mb11_SelectedCuts(void *context) {
    return context ? static_cast<Renderer *>(context)->selectedCuts : 0;
}
const char *__cdecl Mb11_LastError() {
    return errorMessage;
}
void __cdecl Mb11_Destroy(void *context) {
    delete static_cast<Renderer *>(context);
}
