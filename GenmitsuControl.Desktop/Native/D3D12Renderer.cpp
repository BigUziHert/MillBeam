// Hardware D3D12 implementation of the retained native viewport ABI.
#define NOMINMAX
#include "D3D11Renderer.h"
#include "ToolpathProjection.h"
#include "ViewerRefresh.h"
#include "ViewCubeData.h"
#include <d3d12.h>
#include <d3dcompiler.h>
#include <dxgi1_4.h>
#include <wrl/client.h>
#include <algorithm>
#include <array>
#include <cstdio>
#include <cstring>
#include <limits>
#include <memory>
#include <vector>

#pragma comment(lib, "d3d12.lib")
#pragma comment(lib, "dxgi.lib")
#pragma comment(lib, "d3dcompiler.lib")
#pragma comment(lib, "user32.lib")

namespace {
using Microsoft::WRL::ComPtr;
using namespace toolpath;
#include "D3D11Shaders.inl"

constexpr UINT FrameCount = 2;
constexpr DXGI_FORMAT ColorFormat = DXGI_FORMAT_B8G8R8A8_UNORM;
constexpr DXGI_FORMAT CoverageFormat = DXGI_FORMAT_R8G8_UNORM;
constexpr DXGI_FORMAT HeightCoverageFormat = DXGI_FORMAT_R8G8B8A8_UNORM;
constexpr DXGI_FORMAT DepthFormat = DXGI_FORMAT_D32_FLOAT;
using Instance = std::array<float, 6>;
struct HeightStrokeConstants {
    StrokeConstants stroke;
    Float4 depth, height;
};
thread_local char lastError[1024]{};
struct Failure {
    HRESULT result;
};

void Check(HRESULT result, const char* operation) {
    if (FAILED(result)) {
        std::snprintf(lastError, sizeof(lastError), "%s (0x%08lX)", operation, static_cast<unsigned long>(result));
        throw Failure{result};
    }
}
template <class F> HRESULT Guard(F action) noexcept {
    try {
        action();
        return S_OK;
    } catch (Failure failure) {
        return failure.result;
    } catch (const std::bad_alloc&) {
        std::snprintf(lastError, sizeof(lastError), "D3D12 allocation failed");
        return E_OUTOFMEMORY;
    } catch (...) {
        std::snprintf(lastError, sizeof(lastError), "Unexpected D3D12 renderer exception");
        return E_FAIL;
    }
}

struct Group {
    ComPtr<ID3D12Resource> vertices;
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
    std::vector<Vec> rapidPoints;
    std::vector<std::pair<size_t, size_t>> rapidRuns;
    double floor = 0;
};
struct Frame {
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    ComPtr<ID3D12Resource> target;
    // Camera-dependent connected rapids use disjoint upload pages until this
    // back buffer's fence completes. Immutable cut data lives in default memory.
    std::vector<ComPtr<ID3D12Resource>> rapidPages;
    std::vector<Instance> rapidScratch;
    UINT64 completedAt = 0;
    ComPtr<ID3D12Resource> cubeBuffer;
    UINT cubeCapacity = 0;
    UINT64 cubeVersion = 0;
};

// A recoverable allocation or map failure may interrupt command recording. Close the
// unfinished list without submitting it so the same frame can subsequently be reset.
struct UnsubmittedList {
    ID3D12GraphicsCommandList* commands;
    ~UnsubmittedList() {
        if (commands)
            commands->Close();
    }
};

struct Renderer {
    ComPtr<ID3D12Device> device;
    ComPtr<ID3D12CommandQueue> queue;
    ComPtr<ID3D12Fence> fence;
    ComPtr<IDXGISwapChain3> swap;
    ComPtr<ID3D12RootSignature> root;
    ComPtr<ID3D12PipelineState> strokes, composite;
    ComPtr<ID3D12PipelineState> depthOnly, visibleHeight, rapidOnHeight, heightComposite;
    ComPtr<ID3D12DescriptorHeap> targets, views, depthView;
    ComPtr<ID3D12Resource> coverage, depthTarget;
    ComPtr<ID3D12PipelineState> cubePipeline;
    ComPtr<ID3D12Resource> cubeAtlas;
    std::vector<float> cubeTriangles;
    UINT64 cubeVersion = 0;
    std::array<Frame, FrameCount> frames;
    Scene scene;
    HANDLE fenceEvent = nullptr, latency = nullptr;
    UINT64 nextFence = 1;
    UINT rtvSize = 0;
    int width = 0, height = 0, selectedCuts = 0;

    UINT64 Signal() {
        const UINT64 value = nextFence++;
        Check(queue->Signal(fence.Get(), value), "Signal D3D12 queue fence");
        return value;
    }
    void Wait(UINT64 value) {
        if (!value)
            return;
        const UINT64 completed = fence->GetCompletedValue();
        if (completed == UINT64_MAX)
            Check(device->GetDeviceRemovedReason(), "D3D12 device removed");
        if (completed >= value)
            return;
        Check(fence->SetEventOnCompletion(value, fenceEvent), "Arm D3D12 frame fence");
        Check(WaitForSingleObject(fenceEvent, INFINITE) == WAIT_OBJECT_0 ? S_OK : E_FAIL, "Wait for D3D12 frame fence");
        if (fence->GetCompletedValue() == UINT64_MAX)
            Check(device->GetDeviceRemovedReason(), "D3D12 device removed while waiting");
    }
    void Idle() { Wait(Signal()); }
    D3D12_CPU_DESCRIPTOR_HANDLE Rtv(UINT index) const {
        auto handle = targets->GetCPUDescriptorHandleForHeapStart();
        handle.ptr += SIZE_T(index) * rtvSize;
        return handle;
    }
    ~Renderer() {
        if (queue && fence && fenceEvent) {
            try {
                Idle();
            } catch (...) {
            }
        }
        if (latency)
            CloseHandle(latency);
        if (fenceEvent)
            CloseHandle(fenceEvent);
    }
};

Renderer& Get(void* handle) {
    Check(handle ? S_OK : E_POINTER, "Missing D3D12 renderer");
    return *static_cast<Renderer*>(handle);
}
D3D12_HEAP_PROPERTIES Heap(D3D12_HEAP_TYPE type) {
    D3D12_HEAP_PROPERTIES heap{};
    heap.Type = type;
    heap.CreationNodeMask = 1;
    heap.VisibleNodeMask = 1;
    return heap;
}
ComPtr<ID3D12Resource> Buffer(Renderer& r, UINT64 size, D3D12_HEAP_TYPE type, D3D12_RESOURCE_STATES state) {
    const auto heap = Heap(type);
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_BUFFER;
    desc.Width = size;
    desc.Height = 1;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc.Count = 1;
    desc.Layout = D3D12_TEXTURE_LAYOUT_ROW_MAJOR;
    ComPtr<ID3D12Resource> resource;
    Check(
        r.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, state, nullptr, IID_PPV_ARGS(&resource)),
        "Allocate D3D12 vertex buffer");
    return resource;
}
void Transition(ID3D12GraphicsCommandList* commands, ID3D12Resource* resource, D3D12_RESOURCE_STATES before,
                D3D12_RESOURCE_STATES after) {
    D3D12_RESOURCE_BARRIER barrier{};
    barrier.Type = D3D12_RESOURCE_BARRIER_TYPE_TRANSITION;
    barrier.Transition = {resource, D3D12_RESOURCE_BARRIER_ALL_SUBRESOURCES, before, after};
    commands->ResourceBarrier(1, &barrier);
}
void VertexView(ID3D12GraphicsCommandList* commands, ID3D12Resource* resource, UINT count) {
    const D3D12_VERTEX_BUFFER_VIEW view{resource->GetGPUVirtualAddress(), UINT(count * sizeof(Instance)),
                                        UINT(sizeof(Instance))};
    commands->IASetVertexBuffers(0, 1, &view);
}
ComPtr<ID3DBlob> Compile(const char* entry, const char* profile, bool depth = false) {
    ComPtr<ID3DBlob> blob, diagnostic;
    const D3D_SHADER_MACRO macros[] = {{"DEPTH_COLOR", "1"}, {nullptr, nullptr}};
    const HRESULT hr =
        D3DCompile(Shaders, sizeof(Shaders) - 1, "MillBeam toolpath", depth ? macros : nullptr, nullptr, entry, profile,
                   D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &blob, &diagnostic);
    if (FAILED(hr) && diagnostic) {
        std::snprintf(lastError, sizeof(lastError), "%s: %s", entry,
                      static_cast<const char*>(diagnostic->GetBufferPointer()));
        throw Failure{hr};
    }
    Check(hr, entry);
    return blob;
}
void CreatePipeline(Renderer& r) {
    D3D12_DESCRIPTOR_RANGE texture{};
    texture.RangeType = D3D12_DESCRIPTOR_RANGE_TYPE_SRV;
    texture.NumDescriptors = 1;
    std::array<D3D12_ROOT_PARAMETER, 3> bindings{};
    bindings[0].ParameterType = bindings[1].ParameterType = D3D12_ROOT_PARAMETER_TYPE_32BIT_CONSTANTS;
    bindings[0].Constants = {0, 0, UINT(sizeof(HeightStrokeConstants) / 4)};
    bindings[1].Constants = {1, 0, UINT(sizeof(CompositeConstants) / 4)};
    bindings[1].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
    bindings[2].ParameterType = D3D12_ROOT_PARAMETER_TYPE_DESCRIPTOR_TABLE;
    bindings[2].DescriptorTable = {1, &texture};
    bindings[2].ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
    D3D12_ROOT_SIGNATURE_DESC sig{};
    sig.NumParameters = UINT(bindings.size());
    sig.pParameters = bindings.data();
    D3D12_STATIC_SAMPLER_DESC cubeSampler{};
    cubeSampler.Filter = D3D12_FILTER_MIN_MAG_LINEAR_MIP_POINT;
    cubeSampler.AddressU = cubeSampler.AddressV = cubeSampler.AddressW = D3D12_TEXTURE_ADDRESS_MODE_CLAMP;
    cubeSampler.MaxAnisotropy = 1;
    cubeSampler.ComparisonFunc = D3D12_COMPARISON_FUNC_NEVER;
    cubeSampler.ShaderVisibility = D3D12_SHADER_VISIBILITY_PIXEL;
    sig.NumStaticSamplers = 1;
    sig.pStaticSamplers = &cubeSampler;
    sig.Flags = D3D12_ROOT_SIGNATURE_FLAG_ALLOW_INPUT_ASSEMBLER_INPUT_LAYOUT;
    ComPtr<ID3DBlob> serialized, errors;
    Check(D3D12SerializeRootSignature(&sig, D3D_ROOT_SIGNATURE_VERSION_1, &serialized, &errors),
          "Serialize D3D12 root signature");
    Check(r.device->CreateRootSignature(0, serialized->GetBufferPointer(), serialized->GetBufferSize(),
                                        IID_PPV_ARGS(&r.root)),
          "Create D3D12 root signature");

    D3D12_GRAPHICS_PIPELINE_STATE_DESC state{};
    state.pRootSignature = r.root.Get();
    state.SampleMask = UINT_MAX;
    state.RasterizerState.FillMode = D3D12_FILL_MODE_SOLID;
    state.RasterizerState.CullMode = D3D12_CULL_MODE_NONE;
    state.RasterizerState.DepthClipEnable = TRUE;
    state.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO;
    state.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_ALWAYS;
    state.DepthStencilState.FrontFace = state.DepthStencilState.BackFace = {
        D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_KEEP, D3D12_STENCIL_OP_KEEP, D3D12_COMPARISON_FUNC_ALWAYS};
    state.PrimitiveTopologyType = D3D12_PRIMITIVE_TOPOLOGY_TYPE_TRIANGLE;
    state.NumRenderTargets = 1;
    state.SampleDesc.Count = 1;
    auto& blend = state.BlendState.RenderTarget[0];
    blend.BlendEnable = TRUE;
    blend.SrcBlend = blend.DestBlend = blend.SrcBlendAlpha = blend.DestBlendAlpha = D3D12_BLEND_ONE;
    blend.BlendOp = blend.BlendOpAlpha = D3D12_BLEND_OP_MAX;
    blend.LogicOp = D3D12_LOGIC_OP_NOOP;
    blend.RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
    D3D12_INPUT_ELEMENT_DESC layout[] = {
        {"START", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 0, D3D12_INPUT_CLASSIFICATION_PER_INSTANCE_DATA, 1},
        {"FINISH", 0, DXGI_FORMAT_R32G32B32_FLOAT, 0, 12, D3D12_INPUT_CLASSIFICATION_PER_INSTANCE_DATA, 1}};
    state.InputLayout = {layout, ARRAYSIZE(layout)};
    auto setShaders = [&](const ComPtr<ID3DBlob>& vs, const ComPtr<ID3DBlob>& ps, DXGI_FORMAT format,
                          ComPtr<ID3D12PipelineState>& target) {
        state.VS = {vs->GetBufferPointer(), vs->GetBufferSize()};
        state.PS = {ps->GetBufferPointer(), ps->GetBufferSize()};
        state.RTVFormats[0] = format;
        Check(r.device->CreateGraphicsPipelineState(&state, IID_PPV_ARGS(&target)), "Create D3D12 graphics pipeline");
    };
    auto strokeVS = Compile("strokeVS", "vs_5_0"), strokePS = Compile("strokePS", "ps_5_0");
    setShaders(strokeVS, strokePS, CoverageFormat, r.strokes);
    setShaders(strokeVS, strokePS, HeightCoverageFormat, r.rapidOnHeight);

    auto heightVS = Compile("strokeVS", "vs_5_0", true), heightPS = Compile("strokePS", "ps_5_0", true);
    state.DSVFormat = DepthFormat;
    state.DepthStencilState.DepthEnable = TRUE;
    state.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_GREATER_EQUAL;
    state.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ALL;
    blend.RenderTargetWriteMask = 0;
    setShaders(heightVS, heightPS, HeightCoverageFormat, r.depthOnly);
    state.DepthStencilState.DepthFunc = D3D12_COMPARISON_FUNC_EQUAL;
    state.DepthStencilState.DepthWriteMask = D3D12_DEPTH_WRITE_MASK_ZERO;
    blend.RenderTargetWriteMask = D3D12_COLOR_WRITE_ENABLE_ALL;
    setShaders(heightVS, heightPS, HeightCoverageFormat, r.visibleHeight);

    state.DepthStencilState.DepthEnable = FALSE;
    state.DSVFormat = DXGI_FORMAT_UNKNOWN;
    state.InputLayout = {};
    blend.BlendEnable = FALSE;
    auto compositeVS = Compile("compositeVS", "vs_5_0");
    setShaders(compositeVS, Compile("compositePS", "ps_5_0"), ColorFormat, r.composite);
    setShaders(compositeVS, Compile("compositePS", "ps_5_0", true), ColorFormat, r.heightComposite);
    D3D12_INPUT_ELEMENT_DESC cubeLayout[] = {
        {"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
        {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 8, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0},
        {"COLOR", 0, DXGI_FORMAT_R32G32B32A32_FLOAT, 0, 16, D3D12_INPUT_CLASSIFICATION_PER_VERTEX_DATA, 0}};
    state.InputLayout = {cubeLayout, ARRAYSIZE(cubeLayout)};
    blend.BlendEnable = TRUE;
    blend.SrcBlend = blend.SrcBlendAlpha = D3D12_BLEND_ONE;
    blend.DestBlend = blend.DestBlendAlpha = D3D12_BLEND_INV_SRC_ALPHA;
    blend.BlendOp = blend.BlendOpAlpha = D3D12_BLEND_OP_ADD;
    setShaders(Compile("cubeVS", "vs_5_0"), Compile("cubePS", "ps_5_0"), ColorFormat, r.cubePipeline);
}
void CreateCoverage(Renderer& r, int width, int height, bool depth) {
    D3D12_RESOURCE_DESC desc{};
    desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
    desc.Width = width;
    desc.Height = height;
    desc.DepthOrArraySize = 1;
    desc.MipLevels = 1;
    desc.SampleDesc.Count = 1;
    desc.Format = depth ? HeightCoverageFormat : CoverageFormat;
    desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_RENDER_TARGET;
    const auto heap = Heap(D3D12_HEAP_TYPE_DEFAULT);
    ComPtr<ID3D12Resource> coverage, depthTarget;
    D3D12_CLEAR_VALUE transparent{};
    transparent.Format = desc.Format;
    Check(r.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc,
                                            D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, &transparent,
                                            IID_PPV_ARGS(&coverage)),
          "Allocate D3D12 coverage mask");
    if (depth) {
        desc.Format = DepthFormat;
        desc.Flags = D3D12_RESOURCE_FLAG_ALLOW_DEPTH_STENCIL | D3D12_RESOURCE_FLAG_DENY_SHADER_RESOURCE;
        D3D12_CLEAR_VALUE farthest{};
        farthest.Format = DepthFormat;
        farthest.DepthStencil.Depth = 0;
        Check(r.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_DEPTH_WRITE,
                                                &farthest, IID_PPV_ARGS(&depthTarget)),
              "Allocate D3D12 cut depth");
        r.device->CreateDepthStencilView(depthTarget.Get(), nullptr, r.depthView->GetCPUDescriptorHandleForHeapStart());
    }
    r.device->CreateRenderTargetView(coverage.Get(), nullptr, r.Rtv(FrameCount));
    r.device->CreateShaderResourceView(coverage.Get(), nullptr, r.views->GetCPUDescriptorHandleForHeapStart());
    r.coverage = std::move(coverage);
    r.depthTarget = std::move(depthTarget);
}
void CreateTargets(Renderer& r, int width, int height, bool depth = false) {
    for (UINT i = 0; i < FrameCount; ++i) {
        Check(r.swap->GetBuffer(i, IID_PPV_ARGS(&r.frames[i].target)), "Get D3D12 flip buffer");
        r.device->CreateRenderTargetView(r.frames[i].target.Get(), nullptr, r.Rtv(i));
    }
    CreateCoverage(r, width, height, depth);
    r.width = width;
    r.height = height;
}
void Initialize(Renderer& r, HWND hwnd) {
    ComPtr<IDXGIFactory4> factory;
    Check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)), "Create D3D12 DXGI factory");
    HMONITOR monitor = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
    for (UINT i = 0; !r.device; ++i) {
        ComPtr<IDXGIAdapter1> adapter;
        HRESULT hr = factory->EnumAdapters1(i, &adapter);
        if (hr == DXGI_ERROR_NOT_FOUND)
            break;
        Check(hr, "Enumerate D3D12 adapters");
        DXGI_ADAPTER_DESC1 desc{};
        Check(adapter->GetDesc1(&desc), "Read D3D12 adapter");
        if (desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE)
            continue;
        for (UINT j = 0;; ++j) {
            ComPtr<IDXGIOutput> output;
            hr = adapter->EnumOutputs(j, &output);
            if (hr == DXGI_ERROR_NOT_FOUND)
                break;
            Check(hr, "Enumerate D3D12 adapter outputs");
            DXGI_OUTPUT_DESC display{};
            Check(output->GetDesc(&display), "Read D3D12 output");
            if (display.Monitor != monitor)
                continue;
            Check(D3D12CreateDevice(adapter.Get(), D3D_FEATURE_LEVEL_11_0, IID_PPV_ARGS(&r.device)),
                  "Create hardware D3D12 device");
            break;
        }
    }
    Check(r.device ? S_OK : DXGI_ERROR_NOT_FOUND, "No D3D12 hardware adapter on this monitor");
    D3D12_COMMAND_QUEUE_DESC queueDesc{};
    queueDesc.Type = D3D12_COMMAND_LIST_TYPE_DIRECT;
    Check(r.device->CreateCommandQueue(&queueDesc, IID_PPV_ARGS(&r.queue)), "Create D3D12 direct queue");
    Check(r.device->CreateFence(0, D3D12_FENCE_FLAG_NONE, IID_PPV_ARGS(&r.fence)), "Create D3D12 frame fence");
    r.fenceEvent = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    Check(r.fenceEvent ? S_OK : HRESULT_FROM_WIN32(GetLastError()), "Create D3D12 fence event");
    RECT client{};
    Check(GetClientRect(hwnd, &client) ? S_OK : HRESULT_FROM_WIN32(GetLastError()), "Get D3D12 viewport size");
    DXGI_SWAP_CHAIN_DESC1 swap{};
    swap.Width = std::max<LONG>(1, client.right - client.left);
    swap.Height = std::max<LONG>(1, client.bottom - client.top);
    swap.Format = ColorFormat;
    swap.SampleDesc.Count = 1;
    swap.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    swap.BufferCount = FrameCount;
    swap.Scaling = DXGI_SCALING_STRETCH;
    swap.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    swap.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    swap.Flags = DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT;
    ComPtr<IDXGISwapChain1> chain;
    Check(factory->CreateSwapChainForHwnd(r.queue.Get(), hwnd, &swap, nullptr, nullptr, &chain),
          "Create HWND D3D12 flip swap chain");
    Check(chain.As(&r.swap), "Query D3D12 swap chain");
    Check(r.swap->SetMaximumFrameLatency(1), "Set D3D12 maximum frame latency");
    r.latency = r.swap->GetFrameLatencyWaitableObject();
    Check(r.latency ? S_OK : E_FAIL, "Get D3D12 frame-latency handle");
    for (auto& frame : r.frames) {
        Check(r.device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&frame.allocator)),
              "Create D3D12 frame allocator");
        Check(r.device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, frame.allocator.Get(), nullptr,
                                          IID_PPV_ARGS(&frame.commands)),
              "Create D3D12 frame list");
        Check(frame.commands->Close(), "Close initial D3D12 frame list");
    }
    D3D12_DESCRIPTOR_HEAP_DESC descriptors{};
    descriptors.Type = D3D12_DESCRIPTOR_HEAP_TYPE_RTV;
    descriptors.NumDescriptors = FrameCount + 1;
    Check(r.device->CreateDescriptorHeap(&descriptors, IID_PPV_ARGS(&r.targets)),
          "Create D3D12 render-target descriptors");
    r.rtvSize = r.device->GetDescriptorHandleIncrementSize(descriptors.Type);
    descriptors.Type = D3D12_DESCRIPTOR_HEAP_TYPE_DSV;
    descriptors.NumDescriptors = 1;
    Check(r.device->CreateDescriptorHeap(&descriptors, IID_PPV_ARGS(&r.depthView)), "Create D3D12 depth descriptor");
    descriptors.Type = D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV;
    descriptors.NumDescriptors = 2; // Coverage, then view cube atlas.
    descriptors.Flags = D3D12_DESCRIPTOR_HEAP_FLAG_SHADER_VISIBLE;
    Check(r.device->CreateDescriptorHeap(&descriptors, IID_PPV_ARGS(&r.views)), "Create D3D12 shader descriptors");
    CreatePipeline(r);
    CreateTargets(r, swap.Width, swap.Height);
}

struct Upload {
    Renderer& renderer;
    ComPtr<ID3D12CommandAllocator> allocator;
    ComPtr<ID3D12GraphicsCommandList> commands;
    std::vector<ComPtr<ID3D12Resource>> staging;

    explicit Upload(Renderer& r) : renderer(r) {
        Check(r.device->CreateCommandAllocator(D3D12_COMMAND_LIST_TYPE_DIRECT, IID_PPV_ARGS(&allocator)),
              "Create geometry upload allocator");
        Check(r.device->CreateCommandList(0, D3D12_COMMAND_LIST_TYPE_DIRECT, allocator.Get(), nullptr,
                                          IID_PPV_ARGS(&commands)),
              "Create geometry upload list");
    }
    ComPtr<ID3D12Resource> Copy(const std::vector<Instance>& instances) {
        const UINT64 bytes = instances.size() * sizeof(Instance);
        auto gpu = Buffer(renderer, bytes, D3D12_HEAP_TYPE_DEFAULT, D3D12_RESOURCE_STATE_COPY_DEST);
        auto cpu = Buffer(renderer, bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* dest = nullptr;
        D3D12_RANGE noRead{};
        Check(cpu->Map(0, &noRead, &dest), "Map D3D12 geometry staging buffer");
        std::memcpy(dest, instances.data(), static_cast<size_t>(bytes));
        cpu->Unmap(0, nullptr);
        staging.emplace_back(std::move(cpu));
        commands->CopyBufferRegion(gpu.Get(), 0, staging.back().Get(), 0, bytes);
        Transition(commands.Get(), gpu.Get(), D3D12_RESOURCE_STATE_COPY_DEST,
                   D3D12_RESOURCE_STATE_VERTEX_AND_CONSTANT_BUFFER);
        return gpu;
    }
    void Finish() {
        Check(commands->Close(), "Close geometry upload list");
        ID3D12CommandList* submit[] = {commands.Get()};
        renderer.queue->ExecuteCommandLists(1, submit);
        // The previous scene and the staging allocations stay alive up to this fence.
        renderer.Idle();
    }
};
struct LayerBuilder {
    Upload& upload;
    Layer& layer;
    std::vector<std::array<double, 6>> pending;
    LayerBuilder(Upload& batch, Layer& destination) : upload(batch), layer(destination) { pending.reserve(GroupSize); }
    void Add(const double* segment) {
        pending.emplace_back();
        std::copy_n(segment, 6, pending.back().begin());
        if (pending.size() == GroupSize)
            Flush();
    }
    void Flush() {
        if (pending.empty())
            return;
        Group group;
        group.count = static_cast<UINT>(pending.size());
        for (const auto& s : pending) {
            group.bounds.Add(s.data());
            group.bounds.Add(s.data() + 3);
        }
        group.origin = group.bounds.Center();
        group.blocks.resize((pending.size() + BlockSize - 1) / BlockSize);
        std::vector<Instance> instances(pending.size());
        for (size_t i = 0; i < pending.size(); ++i) {
            const auto& s = pending[i];
            auto& bounds = group.blocks[i / BlockSize];
            bounds.Add(s.data());
            bounds.Add(s.data() + 3);
            for (size_t j = 0; j < 6; ++j)
                instances[i][j] = static_cast<float>(s[j] - group.origin[j % 3]);
        }
        group.vertices = upload.Copy(instances);
        layer.count += static_cast<int>(group.count);
        layer.groups.emplace_back(std::move(group));
        pending.clear();
    }
};
void DrawLayer(Renderer& r, ID3D12GraphicsCommandList* list, const Layer& layer, const Camera& camera, bool rapid,
               const DepthRange* depth = nullptr) {
    StrokeConstants constants;
    const double* c = camera.c;
    for (int i = 0; i < 3; ++i) {
        constants.right[i] = float(c[3 + i] * c[9] * camera.sx);
        constants.up[i] = float(-c[6 + i] * c[9] * camera.sy);
    }
    constants.viewport = {float(r.width), float(r.height), float(std::min(camera.sx, camera.sy)), rapid ? 1.f : 0.f};
    for (const auto& group : layer.groups) {
        const int visibility = camera.Visibility(group.bounds, r.width, r.height);
        if (visibility < 0)
            continue;
        constants.right[3] = float(camera.X(group.origin));
        constants.up[3] = float(camera.Y(group.origin));
        if (depth) {
            const auto axes = depth->GetConstants(group.origin, camera);
            HeightStrokeConstants colored{constants, axes.first, axes.second};
            list->SetGraphicsRoot32BitConstants(0, UINT(sizeof(colored) / 4), &colored, 0);
        } else {
            list->SetGraphicsRoot32BitConstants(0, UINT(sizeof(constants) / 4), &constants, 0);
        }
        VertexView(list, group.vertices.Get(), group.count);
        if (visibility > 0) {
            list->DrawInstanced(4, group.count, 0, 0);
            continue;
        }
        UINT begin = 0, count = 0;
        for (size_t i = 0; i < group.blocks.size(); ++i) {
            if (camera.Visibility(group.blocks[i], r.width, r.height) >= 0) {
                const UINT first = static_cast<UINT>(i * BlockSize);
                if (!count)
                    begin = first;
                count += std::min(static_cast<UINT>(BlockSize), group.count - first);
            } else if (count) {
                list->DrawInstanced(4, count, 0, begin);
                count = 0;
            }
        }
        if (count)
            list->DrawInstanced(4, count, 0, begin);
    }
}
void DrawConnectedRapids(Renderer& r, Frame& frame, const Camera& camera) {
    if (r.scene.rapidRuns.empty())
        return;
    const double dpi = std::min(camera.sx, camera.sy);
    StrokeConstants constants{{1, 0, 0, 0}, {0, 1, 0, 0}, {float(r.width), float(r.height), float(dpi), 2}};
    frame.commands->SetGraphicsRoot32BitConstants(0, UINT(sizeof(constants) / 4), &constants, 0);
    const size_t capacity = std::min(r.scene.rapidPoints.size(), GroupSize);
    auto& vertices = frame.rapidScratch;
    vertices.clear();
    vertices.reserve(capacity);
    size_t pageIndex = 0;
    auto flush = [&] {
        if (vertices.empty())
            return;
        const auto bytes = capacity * sizeof(Instance);
        if (pageIndex == frame.rapidPages.size())
            frame.rapidPages.emplace_back();
        auto& page = frame.rapidPages[pageIndex++];
        if (!page || page->GetDesc().Width < bytes)
            page = Buffer(r, bytes, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* dest = nullptr;
        D3D12_RANGE noRead{};
        Check(page->Map(0, &noRead, &dest), "Map D3D12 connected rapid page");
        std::memcpy(dest, vertices.data(), vertices.size() * sizeof(Instance));
        D3D12_RANGE written{0, vertices.size() * sizeof(Instance)};
        page->Unmap(0, &written);
        VertexView(frame.commands.Get(), page.Get(), static_cast<UINT>(vertices.size()));
        frame.commands->DrawInstanced(4, static_cast<UINT>(vertices.size()), 0, 0);
        vertices.clear();
    };
    for (const auto& run : r.scene.rapidRuns) {
        bool started = false;
        Point previous{};
        double phase = 0;
        ReduceRapid(r.scene.rapidPoints.data() + run.first, run.second, camera, [&](Point next) {
            if (started) {
                vertices.push_back({float(previous[0]), float(previous[1]), float(std::fmod(phase, 7 * dpi)),
                                    float(next[0]), float(next[1]), 0});
                phase += std::hypot(next[0] - previous[0], next[1] - previous[1]);
                if (vertices.size() == capacity)
                    flush();
            }
            previous = next;
            started = true;
        });
    }
    flush();
}
void DrawCube(Renderer& r, Frame& frame, ID3D12GraphicsCommandList* list) {
    if (r.cubeTriangles.empty() || !r.cubeAtlas) return;
    const auto bytes = UINT(r.cubeTriangles.size() * sizeof(float));
    if (frame.cubeVersion != r.cubeVersion) {
        // Draw has already waited for this frame's fence. Other in-flight frames own distinct upload buffers.
        if (bytes > frame.cubeCapacity) {
            const UINT capacity = std::max(256 * viewcube::VertexStride, bytes);
            frame.cubeBuffer = Buffer(r, capacity, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
            frame.cubeCapacity = capacity;
        }
        D3D12_RANGE noRead{};
        void* dest = nullptr;
        Check(frame.cubeBuffer->Map(0, &noRead, &dest), "Map view cube triangles");
        std::memcpy(dest, r.cubeTriangles.data(), bytes);
        frame.cubeBuffer->Unmap(0, nullptr);
        frame.cubeVersion = r.cubeVersion;
    }
    auto atlas = r.views->GetGPUDescriptorHandleForHeapStart();
    atlas.ptr += r.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
    list->SetGraphicsRootDescriptorTable(2, atlas);
    list->SetPipelineState(r.cubePipeline.Get());
    const D3D12_VERTEX_BUFFER_VIEW vb{frame.cubeBuffer->GetGPUVirtualAddress(), bytes, viewcube::VertexStride};
    list->IASetVertexBuffers(0, 1, &vb);
    list->DrawInstanced(bytes / viewcube::VertexStride, 1, 0, 0);
}
void Draw(Renderer& r, const double* c) {
    Check(c && c[9] > 0 && c[12] > 0 && c[13] > 0 && r.coverage ? S_OK : E_INVALIDARG,
          "Invalid D3D12 camera or viewport");
    const bool depth = c[17] != 0 && r.scene.cuts.count > 0;
    if (depth != (r.depthTarget.Get() != nullptr)) {
        // Descriptor slots and the masks can still belong to the previous frame.
        // Ordinary uniform frames retain their compact two-channel coverage image.
        r.Idle();
        CreateCoverage(r, r.width, r.height, depth);
    }
    const Camera camera{c, r.width / c[12], r.height / c[13]};
    const Layer* cuts = &r.scene.cuts;
    if (!depth) {
        for (const auto& level : r.scene.levels) {
            if (level.tolerance * c[9] <= .025) {
                cuts = &level;
                break;
            }
        }
    }
    const UINT index = r.swap->GetCurrentBackBufferIndex();
    auto& frame = r.frames[index];
    auto* list = frame.commands.Get();
    r.Wait(frame.completedAt);
    Check(frame.allocator->Reset(), "Reset D3D12 frame allocator");
    Check(list->Reset(frame.allocator.Get(), r.strokes.Get()), "Reset D3D12 frame list");
    UnsubmittedList recording{list};
    list->SetGraphicsRootSignature(r.root.Get());
    D3D12_VIEWPORT viewport{0, 0, float(r.width), float(r.height), 0, 1};
    D3D12_RECT clip{0, 0, r.width, r.height};
    list->RSSetViewports(1, &viewport);
    list->RSSetScissorRects(1, &clip);
    auto mask = r.Rtv(FrameCount), back = r.Rtv(index);
    Transition(list, r.coverage.Get(), D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE, D3D12_RESOURCE_STATE_RENDER_TARGET);
    list->OMSetRenderTargets(1, &mask, FALSE, nullptr);
    const float transparent[4]{};
    list->ClearRenderTargetView(mask, transparent, 0, nullptr);
    list->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    if (depth) {
        const auto depthView = r.depthView->GetCPUDescriptorHandleForHeapStart();
        list->ClearDepthStencilView(depthView, D3D12_CLEAR_FLAG_DEPTH, 0, 0, 0, nullptr);
        list->OMSetRenderTargets(1, &mask, FALSE, &depthView);
        const DepthRange range(*cuts, camera, r.width, r.height);
        list->SetPipelineState(r.depthOnly.Get());
        DrawLayer(r, list, *cuts, camera, false, &range);
        list->SetPipelineState(r.visibleHeight.Get());
        DrawLayer(r, list, *cuts, camera, false, &range);
        list->OMSetRenderTargets(1, &mask, FALSE, nullptr);
        list->SetPipelineState(r.rapidOnHeight.Get());
    } else {
        DrawLayer(r, list, *cuts, camera, false);
    }
    if (c[14] != 0) {
        DrawLayer(r, list, r.scene.rapids, camera, true);
        DrawConnectedRapids(r, frame, camera);
    }
    Transition(list, r.coverage.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
    Transition(list, frame.target.Get(), D3D12_RESOURCE_STATE_PRESENT, D3D12_RESOURCE_STATE_RENDER_TARGET);
    CompositeConstants data{};
    data.units = {float(1 / camera.sx), float(1 / camera.sy), float(std::min(camera.sx, camera.sy)), 0};
    if (c[15] != 0)
        ProjectGrid(data, camera, r.scene.floor);
    list->SetPipelineState(depth ? r.heightComposite.Get() : r.composite.Get());
    list->OMSetRenderTargets(1, &back, FALSE, nullptr);
    list->IASetPrimitiveTopology(D3D_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
    list->SetGraphicsRoot32BitConstants(1, UINT(sizeof(data) / 4), &data, 0);
    ID3D12DescriptorHeap* resources[] = {r.views.Get()};
    list->SetDescriptorHeaps(1, resources);
    list->SetGraphicsRootDescriptorTable(2, r.views->GetGPUDescriptorHandleForHeapStart());
    list->DrawInstanced(3, 1, 0, 0);
    DrawCube(r, frame, list);
    Transition(list, frame.target.Get(), D3D12_RESOURCE_STATE_RENDER_TARGET, D3D12_RESOURCE_STATE_PRESENT);
    Check(list->Close(), "Close D3D12 frame list");
    recording.commands = nullptr;
    ID3D12CommandList* submit[] = {list};
    r.queue->ExecuteCommandLists(1, submit);
    frame.completedAt = r.Signal();
    r.selectedCuts = cuts->count;
}
} // namespace

HRESULT __cdecl Mb11_Create(HWND hwnd, void** context) {
    if (context)
        *context = nullptr;
    return Guard([&] {
        Check(context && IsWindow(hwnd) ? S_OK : E_INVALIDARG, "Invalid D3D12 viewport or output pointer");
        auto renderer = std::make_unique<Renderer>();
        Initialize(*renderer, hwnd);
        *context = renderer.release();
    });
}
HRESULT __cdecl Mb11_Upload(void* context, const double* segments, int count) {
    return Guard([&] {
        auto& r = Get(context);
        Check(count >= 0 && (!count || segments) ? S_OK : E_INVALIDARG, "Invalid D3D12 toolpath source");
        Scene staged;
        Upload upload(r);
        LayerBuilder cuts(upload, staged.cuts), rapids(upload, staged.rapids);
        for (int i = 0; i < count; ++i) {
            const double* s = segments + size_t(i) * 7;
            if (!s[6])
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
        upload.Finish();
        r.scene = std::move(staged);
        r.selectedCuts = 0;
        for (auto& frame : r.frames) {
            frame.rapidPages.clear();
            std::vector<Instance>().swap(frame.rapidScratch);
        }
    });
}
HRESULT __cdecl Mb11_AddCutLevel(void* context, const double* ends, int count, double tolerance) {
    return Guard([&] {
        auto& r = Get(context);
        Check(ends && count > 0 && std::isfinite(tolerance) && tolerance >= 0 ? S_OK : E_INVALIDARG,
              "Invalid D3D12 LOD");
        Layer level;
        level.tolerance = tolerance;
        Upload upload(r);
        LayerBuilder builder(upload, level);
        for (int i = 0; i < count; ++i)
            builder.Add(ends + size_t(i) * 6);
        builder.Flush();
        upload.Finish();
        auto where = std::lower_bound(r.scene.levels.begin(), r.scene.levels.end(), tolerance,
                                      [](const Layer& a, double b) { return a.tolerance > b; });
        r.scene.levels.insert(where, std::move(level));
    });
}
HRESULT __cdecl Mb11_Resize(void* context, int width, int height) {
    return Guard([&] {
        auto& r = Get(context);
        Check(width > 0 && height > 0 ? S_OK : E_INVALIDARG, "Invalid D3D12 viewport resize");
        if (r.width == width && r.height == height && r.coverage)
            return;
        r.Idle();
        const bool depth = r.depthTarget.Get() != nullptr;
        for (auto& frame : r.frames)
            frame.target.Reset();
        r.coverage.Reset();
        r.depthTarget.Reset();
        Check(r.swap->ResizeBuffers(FrameCount, width, height, ColorFormat,
                                    DXGI_SWAP_CHAIN_FLAG_FRAME_LATENCY_WAITABLE_OBJECT),
              "Resize D3D12 swap chain");
        CreateTargets(r, width, height, depth);
    });
}
HANDLE __cdecl Mb11_FrameLatency(void* context) {
    return context ? static_cast<Renderer*>(context)->latency : nullptr;
}
HRESULT __cdecl Mb11_SetCubeAtlas(void* context, const unsigned char* rgba, int width, int height) {
    return Guard([&] {
        auto& r = Get(context);
        Check(viewcube::ValidAtlas(rgba, width, height) ? S_OK : E_INVALIDARG, "Invalid view cube atlas");
        D3D12_RESOURCE_DESC desc{};
        desc.Dimension = D3D12_RESOURCE_DIMENSION_TEXTURE2D;
        desc.Width = width;
        desc.Height = height;
        desc.DepthOrArraySize = desc.MipLevels = 1;
        desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_R8G8B8A8_UNORM;
        const auto heap = Heap(D3D12_HEAP_TYPE_DEFAULT);
        ComPtr<ID3D12Resource> atlas;
        Check(r.device->CreateCommittedResource(&heap, D3D12_HEAP_FLAG_NONE, &desc, D3D12_RESOURCE_STATE_COPY_DEST,
                                                nullptr, IID_PPV_ARGS(&atlas)), "Allocate view cube atlas");
        D3D12_PLACED_SUBRESOURCE_FOOTPRINT footprint{};
        UINT64 total = 0;
        r.device->GetCopyableFootprints(&desc, 0, 1, 0, &footprint, nullptr, nullptr, &total);
        auto staging = Buffer(r, total, D3D12_HEAP_TYPE_UPLOAD, D3D12_RESOURCE_STATE_GENERIC_READ);
        void* mapped = nullptr;
        D3D12_RANGE noRead{};
        Check(staging->Map(0, &noRead, &mapped), "Map view cube atlas upload");
        auto* dest = static_cast<unsigned char*>(mapped) + footprint.Offset;
        const size_t stride = size_t(width) * 4;
        for (int row = 0; row < height; ++row)
            std::memcpy(dest + size_t(row) * footprint.Footprint.RowPitch, rgba + size_t(row) * stride, stride);
        staging->Unmap(0, nullptr);
        Upload upload(r);
        D3D12_TEXTURE_COPY_LOCATION source{};
        source.Type = D3D12_TEXTURE_COPY_TYPE_PLACED_FOOTPRINT;
        source.pResource = staging.Get();
        source.PlacedFootprint = footprint;
        D3D12_TEXTURE_COPY_LOCATION target{};
        target.Type = D3D12_TEXTURE_COPY_TYPE_SUBRESOURCE_INDEX;
        target.pResource = atlas.Get();
        upload.commands->CopyTextureRegion(&target, 0, 0, 0, &source, nullptr);
        Transition(upload.commands.Get(), atlas.Get(), D3D12_RESOURCE_STATE_COPY_DEST,
                   D3D12_RESOURCE_STATE_PIXEL_SHADER_RESOURCE);
        upload.Finish(); // Also protects the previous atlas descriptor from reuse while in flight.
        auto srv = r.views->GetCPUDescriptorHandleForHeapStart();
        srv.ptr += r.device->GetDescriptorHandleIncrementSize(D3D12_DESCRIPTOR_HEAP_TYPE_CBV_SRV_UAV);
        r.device->CreateShaderResourceView(atlas.Get(), nullptr, srv);
        r.cubeAtlas = std::move(atlas);
    });
}
HRESULT __cdecl Mb11_SetCube(void* context, const float* vertices, int count) {
    return Guard([&] {
        auto& r = Get(context);
        Check(viewcube::ValidVertices(vertices, count) ? S_OK : E_INVALIDARG, "Invalid view cube triangles");
        if (count == 0) r.cubeTriangles.clear();
        else r.cubeTriangles.assign(vertices, vertices + size_t(count) * 8);
        ++r.cubeVersion;
    });
}
HRESULT __cdecl Mb11_Draw(void* context, const double* camera, int) {
    return Guard([&] { Draw(Get(context), camera); });
}
HRESULT __cdecl Mb11_Present(void* context) {
    HRESULT present = S_OK;
    HRESULT result = Guard([&] {
        present = Get(context).swap->Present(1, 0);
        Check(present, "Present D3D12 flip chain");
    });
    return FAILED(result) ? result : present;
}
int __cdecl Mb11_SelectedCuts(void* context) {
    return context ? static_cast<Renderer*>(context)->selectedCuts : 0;
}
const char* __cdecl Mb11_LastError() {
    return lastError;
}
void __cdecl Mb11_Destroy(void* context) {
    delete static_cast<Renderer*>(context);
}
