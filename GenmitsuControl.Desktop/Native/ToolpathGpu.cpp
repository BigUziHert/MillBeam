#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d9.h>
#include <d3dcompiler.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <cstdint>
#include <cstdio>
#include <cstring>
#include <mutex>
#include <new>
#include <limits>
#include <vector>

using Microsoft::WRL::ComPtr;

namespace
{
    // The C ABI owns one context. The managed caller must keep its SafeHandle alive across
    // every call, and detach the borrowed D3DImage surface before resize or destruction.
    thread_local char lastError[4096] = {};
    constexpr int maximumBatchSegments = 16384;
    constexpr UINT cutVertexStride = sizeof(float) * 8;
    constexpr UINT cutSegmentStride = cutVertexStride * 4;

    struct TimingQuery
    {
        ComPtr<IDirect3DQuery9> start, end, frequency, disjoint;
        bool pending = false;
        std::uint64_t serial = 0;
    };

    struct SourceBlock
    {
        int first = 0, count = 0;
        float minimum[3] = {}, maximum[3] = {};
    };

    struct Renderer
    {
        std::mutex gate;
        HWND window = nullptr;
        DWORD ownerThread = 0;
        ComPtr<IDirect3D9Ex> direct3D;
        ComPtr<IDirect3DDevice9Ex> device;
        ComPtr<IDirect3DVertexBuffer9> cuts;
        ComPtr<IDirect3DIndexBuffer9> indices;
        ComPtr<IDirect3DVertexDeclaration9> declaration;
        ComPtr<IDirect3DVertexShader9> vertexShader;
        ComPtr<IDirect3DPixelShader9> pixelShader;
        ComPtr<IDirect3DVertexShader9> depthVertexShader;
        ComPtr<IDirect3DPixelShader9> depthPixelShader;
        ComPtr<IDirect3DSurface9> depthSurface, multisampleColor;
        ComPtr<IDirect3DSurface9> surface;
        int width = 0, height = 0, segmentCount = 0;
        std::vector<SourceBlock> blocks;
        SourceBlock bounds;
        UINT maximumTextureWidth = 0, maximumTextureHeight = 0;
        TimingQuery timings[4];
        std::uint64_t serial = 0, measuredSerial = 0;
        double gpuMilliseconds = -1;
        char error[4096] = {};
    };

    HRESULT Fail(Renderer* renderer, HRESULT result, const char* operation, const char* detail = nullptr) noexcept
    {
        char* destination = renderer ? renderer->error : lastError;
        _snprintf_s(destination, 4096, _TRUNCATE, "%s failed (0x%08X)%s%s", operation,
            static_cast<unsigned int>(result), detail ? ": " : "", detail ? detail : "");
        if (renderer) strcpy_s(lastError, renderer->error);
        return result;
    }

    // Screen-space quads keep stroke width independent of camera direction and zoom. The
    // original endpoints stay immutable in their GPU buffer; only these camera constants change.
    constexpr const char* shaderSource = R"hlsl(
float4 CameraRight : register(c0);
float4 CameraUp : register(c1);
float4 Viewport : register(c2); // physical width, physical height, pixels per logical pixel, unused

struct VertexInput { float2 corner : POSITION0; float3 first : TEXCOORD0; float3 last : TEXCOORD1; };
struct VertexOutput { float4 position : POSITION0; float4 endpoints : TEXCOORD0;
#ifdef CUT_DEPTH
    float2 heights : TEXCOORD1;
    float2 depths : TEXCOORD2;
#endif
};
#ifdef CUT_DEPTH
float4 Facing : register(c3);  // Project group-local XYZ to normalized camera depth.
float4 Height : register(c4);  // XY = slope and bias mapping local Z to cutting height.
#endif

bool ClipSide(float direction, float distance, inout float first, inout float last)
{
    if (abs(direction) < 1e-20) return distance >= 0;
    float fraction = distance / direction;
    if (direction < 0) { if (fraction > last) return false; first = max(first, fraction); }
    else { if (fraction < first) return false; last = min(last, fraction); }
    return true;
}

VertexOutput VertexMain(VertexInput input)
{
    VertexOutput output;
    float2 first = float2(dot(float4(input.first, 1), CameraRight), dot(float4(input.first, 1), CameraUp));
    float2 last = float2(dot(float4(input.last, 1), CameraRight), dot(float4(input.last, 1), CameraUp));
    float2 span = last - first;
    float begin = 0, end = 1;
    float support = 0.8 * Viewport.z + 0.5;
    // Clip the center line before expanding its quad. The extra pixel leaves endpoint caps
    // outside the visible rectangle, while preserving crossings with both source ends offscreen.
    float margin = support + 1;
    bool visible = ClipSide(-span.x, first.x + margin, begin, end);
    visible = visible && ClipSide(span.x, Viewport.x + margin - first.x, begin, end);
    visible = visible && ClipSide(-span.y, first.y + margin, begin, end);
    visible = visible && ClipSide(span.y, Viewport.y + margin - first.y, begin, end);
    if (!visible)
    {
        output.position = float4(2, 2, 0, 1);
        output.endpoints = 0;
#ifdef CUT_DEPTH
        output.heights = 0;
        output.depths = 0;
#endif
        return output;
    }
    last = first + span * end;
    first = first + span * begin;
    span = last - first;
    float lengthSquared = dot(span, span);
    float2 direction = lengthSquared > 1e-12 ? span * rsqrt(max(lengthSquared, 1e-12)) : float2(1, 0);
    float2 normal = float2(-direction.y, direction.x);
    float2 position = lerp(first, last, input.corner.x)
        + direction * ((input.corner.x * 2 - 1) * support) + normal * (input.corner.y * support);
    output.position = float4(position.x * 2 / Viewport.x - 1, 1 - position.y * 2 / Viewport.y, 0, 1);
    output.endpoints = float4(first, last);
#ifdef CUT_DEPTH
    float2 heightEnds = float2(input.first.z, input.last.z) * Height.x + Height.y;
    float2 depthEnds = float2(dot(input.first, Facing.xyz), dot(input.last, Facing.xyz)) + Facing.w;
    float2 clippedDepth = lerp(depthEnds.xx, depthEnds.yy, float2(begin, end));
    output.depths = clippedDepth;
    output.heights = lerp(heightEnds.xx, heightEnds.yy, float2(begin, end));
    // An end-on pass shows the nearest endpoint, including for a downward plunge.
    if (lengthSquared < 1e-12)
    {
        output.heights = clippedDepth.x >= clippedDepth.y ? output.heights.xx : output.heights.yy;
        output.depths = max(clippedDepth.x, clippedDepth.y);
    }
#endif
    return output;
}

float4 PixelMain(float4 endpoints : TEXCOORD0,
#ifdef CUT_DEPTH
    float2 heights : TEXCOORD1, float2 depths : TEXCOORD2, out float sampleDepth : DEPTH,
#endif
    float2 pixel : VPOS) : COLOR0
{
    float2 span = endpoints.zw - endpoints.xy;
    float lengthSquared = dot(span, span);
#ifdef CUT_DEPTH
    float fraction = saturate(dot(pixel - endpoints.xy, span) / max(1e-12, lengthSquared));
    // The expanded cap vertices extend beyond the source endpoints. Determine
    // depth at the nearest point on the source stroke, just like its height.
    sampleDepth = lerp(depths.x, depths.y, fraction);
    float h = saturate(lerp(heights.x, heights.y, fraction));
    float4 color = float4(lerp(float3(68, 37, 132), float3(0, 151, 128), h) / 255, 1);
#else
    float4 color = float4(0, 140.0 / 255.0, 173.0 / 255.0, 1);
#endif
    if (lengthSquared < 1e-12)
    {
        // Match the existing raster's point-sized projection, including midpoint-to-even
        // rounding. A depth-aligned cut must not become a brighter, wider dot during orbit.
        float2 lower = floor(endpoints.xy);
        float2 remainder = endpoints.xy - lower;
        float2 nearest = lower;
        nearest.x += remainder.x > 0.5 || (remainder.x == 0.5 && frac(lower.x * 0.5) != 0) ? 1 : 0;
        nearest.y += remainder.y > 0.5 || (remainder.y == 0.5 && frac(lower.y * 0.5) != 0) ? 1 : 0;
        float2 offset = abs(pixel - nearest);
        float pointAlpha = offset.x < 0.25 && offset.y < 0.25 ? 180.0 / 255.0 : 0;
#ifdef CUT_DEPTH
        clip(pointAlpha - 0.001);
#endif
        return color * pointAlpha;
    }
#ifndef CUT_DEPTH
    float fraction = saturate(dot(pixel - endpoints.xy, span) / lengthSquared);
#endif
    float distance = length(pixel - (endpoints.xy + span * fraction));
    float alpha = saturate(0.8 * Viewport.z + 0.5 - distance);
    // Premultiplied BGRA surface. MAX blending preserves the existing coverage union at
    // overlaps; source-over per segment would incorrectly darken dense toolpath regions.
#ifdef CUT_DEPTH
    clip(alpha - 0.001);
#endif
    return color * alpha;
}
)hlsl";

    // Interaction-only singleton travel display. Settled views use the exact CPU raster.
    constexpr const char* rapidShaderSource = R"hlsl(
// Interaction-only singleton rapid strokes; the full CPU raster remains the
// exact settled reference. Float dash boundaries can differ during motion.
float4 CameraRight : register(c0);
float4 CameraUp : register(c1);
float4 Viewport : register(c2);
struct VertexInput { float2 corner : POSITION0; float3 first : TEXCOORD0; float3 last : TEXCOORD1; };
struct VertexOutput { float4 position : POSITION0; float4 endpoints : TEXCOORD0; float2 dash : TEXCOORD1; };
bool ClipSide(float direction, float distance, inout float first, inout float last)
{
    if (abs(direction) < 1e-20) return distance >= 0;
    float fraction = distance / direction;
    if (direction < 0) { if (fraction > last) return false; first = max(first, fraction); }
    else { if (fraction < first) return false; last = min(last, fraction); }
    return true;
}
VertexOutput VertexMain(VertexInput input)
{
    VertexOutput output;
    float2 first = float2(dot(float4(input.first, 1), CameraRight), dot(float4(input.first, 1), CameraUp));
    float2 last = float2(dot(float4(input.last, 1), CameraRight), dot(float4(input.last, 1), CameraUp));
    float2 span = last - first;
    float originalLength = length(span);
    // The singleton CPU reducer emits no line for equal projected endpoints.
    if (originalLength == 0)
    {
        output.position = float4(2, 2, 0, 1); output.endpoints = 0; output.dash = 0;
        return output;
    }
    float begin = 0, end = 1;
    // Match PathRaster's physical two-pixel clip margin and original-source phase.
    bool visible = ClipSide(-span.x, first.x + 2, begin, end);
    visible = visible && ClipSide(span.x, Viewport.x + 1 - first.x, begin, end);
    visible = visible && ClipSide(-span.y, first.y + 2, begin, end);
    visible = visible && ClipSide(span.y, Viewport.y + 1 - first.y, begin, end);
    if (!visible)
    {
        output.position = float4(2, 2, 0, 1); output.endpoints = 0; output.dash = 0;
        return output;
    }
    last = first + span * end;
    first = first + span * begin;
    span = last - first;
    float lengthSquared = dot(span, span);
    float clippedLength = sqrt(lengthSquared);
    float2 direction = lengthSquared > 1e-12 ? span * rsqrt(max(lengthSquared, 1e-12)) : float2(1, 0);
    float2 normal = float2(-direction.y, direction.x);
    float support = 0.5 * Viewport.z + 0.5;
    float2 position = lerp(first, last, input.corner.x)
        + direction * ((input.corner.x * 2 - 1) * support) + normal * (input.corner.y * support);
    output.position = float4(position.x * 2 / Viewport.x - 1, 1 - position.y * 2 / Viewport.y, 0, 1);
    output.endpoints = float4(first, last);
    output.dash = float2(originalLength * begin, clippedLength);
    return output;
}
float4 PixelMain(float4 endpoints : TEXCOORD0, float2 dash : TEXCOORD1, float2 pixel : VPOS) : COLOR0
{
    float2 span = endpoints.zw - endpoints.xy;
    float lengthSquared = dot(span, span);
    float4 color = float4(165.0 / 255.0, 184.0 / 255.0, 199.0 / 255.0, 1);
    if (lengthSquared < 1e-12)
    {
        float2 lower = floor(endpoints.xy), remainder = endpoints.xy - lower, nearest = lower;
        nearest.x += remainder.x > 0.5 || (remainder.x == 0.5 && frac(lower.x * 0.5) != 0) ? 1 : 0;
        nearest.y += remainder.y > 0.5 || (remainder.y == 0.5 && frac(lower.y * 0.5) != 0) ? 1 : 0;
        float2 offset = abs(pixel - nearest);
        return color * (offset.x < 0.25 && offset.y < 0.25 ? 180.0 / 255.0 : 0);
    }
    bool steep = abs(span.y) > abs(span.x);
    float majorSpan = steep ? span.y : span.x;
    float majorDelta = steep ? pixel.y - endpoints.y : pixel.x - endpoints.x;
    float denominator = (majorSpan < 0 ? -1 : 1) * max(abs(majorSpan), 1e-6);
    // Signed major-axis fraction incorporates source reversal exactly as the CPU
    // traversal does. Orthogonal closest-point distance would shift dash columns.
    float fraction = saturate(majorDelta / denominator);
    float logicalDistance = (dash.x + fraction * dash.y) / Viewport.z;
    if (fmod(logicalDistance, 7) >= 4) return 0;
    float nearestFraction = saturate(dot(pixel - endpoints.xy, span) / lengthSquared);
    float distance = length(pixel - (endpoints.xy + span * nearestFraction));
    return color * saturate(0.5 * Viewport.z + 0.5 - distance);
}
)hlsl";

    struct ShaderBytecode { ComPtr<ID3DBlob> vertex, pixel; };
    ShaderBytecode compiledShaders[3];
    std::mutex shaderGate;

    HRESULT CompileShaders(Renderer& renderer, const char* source, ShaderBytecode& code, bool depth)
    {
        ComPtr<ID3DBlob> vertexCode, pixelCode, errors;
        const D3D_SHADER_MACRO defines[] = { {"CUT_DEPTH", "1"}, {nullptr, nullptr} };
        HRESULT result = D3DCompile(source, std::strlen(source), "MillBeam toolpath", depth ? defines : nullptr, nullptr,
            "VertexMain", "vs_3_0", D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_ENABLE_STRICTNESS, 0,
            &vertexCode, &errors);
        if (FAILED(result)) return Fail(&renderer, result, "Compile vertex shader",
            errors ? static_cast<const char*>(errors->GetBufferPointer()) : nullptr);
        errors.Reset();
        result = D3DCompile(source, std::strlen(source), "MillBeam toolpath", depth ? defines : nullptr, nullptr,
            "PixelMain", "ps_3_0", D3DCOMPILE_OPTIMIZATION_LEVEL3 | D3DCOMPILE_ENABLE_STRICTNESS, 0,
            &pixelCode, &errors);
        if (FAILED(result)) return Fail(&renderer, result, "Compile pixel shader",
            errors ? static_cast<const char*>(errors->GetBufferPointer()) : nullptr);
        code.vertex = std::move(vertexCode);
        code.pixel = std::move(pixelCode);
        return S_OK;
    }

    HRESULT CreateShaders(Renderer& renderer, bool rapid, bool depth = false)
    {
        std::lock_guard<std::mutex> lock(shaderGate);
        auto& code = compiledShaders[depth ? 2 : rapid ? 1 : 0];
        if (!code.vertex)
        {
            HRESULT result = CompileShaders(renderer, rapid ? rapidShaderSource : shaderSource, code, depth);
            if (FAILED(result)) return result;
        }
        HRESULT result = renderer.device->CreateVertexShader(static_cast<const DWORD*>(code.vertex->GetBufferPointer()),
            depth ? renderer.depthVertexShader.ReleaseAndGetAddressOf() : renderer.vertexShader.ReleaseAndGetAddressOf());
        if (FAILED(result)) return Fail(&renderer, result, "Create vertex shader");
        result = renderer.device->CreatePixelShader(static_cast<const DWORD*>(code.pixel->GetBufferPointer()),
            depth ? renderer.depthPixelShader.ReleaseAndGetAddressOf() : renderer.pixelShader.ReleaseAndGetAddressOf());
        if (FAILED(result)) return Fail(&renderer, result, "Create pixel shader");
        return S_OK;
    }

    HRESULT CreateGeometry(Renderer& renderer)
    {
        // Reuse this small index buffer for every source range. Retaining complete quads
        // avoids the severe throughput cost measured for millions of tiny SM3 instances.
        // Source endpoints remain exact floats; only their storage is repeated (128 B/segment).
        void* destination = nullptr;
        constexpr UINT indexBytes = maximumBatchSegments * 6 * sizeof(WORD);
        HRESULT result = renderer.device->CreateIndexBuffer(indexBytes, D3DUSAGE_WRITEONLY, D3DFMT_INDEX16,
            D3DPOOL_DEFAULT, &renderer.indices, nullptr);
        if (FAILED(result)) return Fail(&renderer, result, "Create quad indices");
        result = renderer.indices->Lock(0, indexBytes, &destination, 0);
        if (FAILED(result)) return Fail(&renderer, result, "Lock quad indices");
        auto* indices = static_cast<WORD*>(destination);
        for (int segment = 0; segment < maximumBatchSegments; segment++)
        {
            const WORD first = static_cast<WORD>(segment * 4);
            *indices++ = first;
            *indices++ = static_cast<WORD>(first + 1);
            *indices++ = static_cast<WORD>(first + 2);
            *indices++ = static_cast<WORD>(first + 2);
            *indices++ = static_cast<WORD>(first + 1);
            *indices++ = static_cast<WORD>(first + 3);
        }
        result = renderer.indices->Unlock();
        if (FAILED(result)) return Fail(&renderer, result, "Unlock quad indices");
        const D3DVERTEXELEMENT9 elements[] =
        {
            { 0, 0, D3DDECLTYPE_FLOAT2, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_POSITION, 0 },
            { 0, 8, D3DDECLTYPE_FLOAT3, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 0 },
            { 0, 20, D3DDECLTYPE_FLOAT3, D3DDECLMETHOD_DEFAULT, D3DDECLUSAGE_TEXCOORD, 1 },
            D3DDECL_END()
        };
        result = renderer.device->CreateVertexDeclaration(elements, &renderer.declaration);
        return FAILED(result) ? Fail(&renderer, result, "Create vertex declaration") : S_OK;
    }

    void CreateTimingQueries(Renderer& renderer)
    {
        for (auto& timing : renderer.timings)
        {
            if (FAILED(renderer.device->CreateQuery(D3DQUERYTYPE_TIMESTAMP, &timing.start))
                || FAILED(renderer.device->CreateQuery(D3DQUERYTYPE_TIMESTAMP, &timing.end))
                || FAILED(renderer.device->CreateQuery(D3DQUERYTYPE_TIMESTAMPFREQ, &timing.frequency))
                || FAILED(renderer.device->CreateQuery(D3DQUERYTYPE_TIMESTAMPDISJOINT, &timing.disjoint)))
            {
                timing.start.Reset(); timing.end.Reset(); timing.frequency.Reset(); timing.disjoint.Reset();
            }
        }
    }

    void PollTimings(Renderer& renderer)
    {
        for (auto& timing : renderer.timings)
        {
            if (!timing.pending) continue;
            UINT64 first = 0, last = 0, frequency = 0;
            BOOL disjoint = TRUE;
            // Never flush or wait for profiling. A busy GPU may omit a timing sample instead
            // of blocking input, and these timings are not displayed-frame measurements.
            if (timing.end->GetData(&last, sizeof(last), 0) != S_OK
                || timing.start->GetData(&first, sizeof(first), 0) != S_OK
                || timing.frequency->GetData(&frequency, sizeof(frequency), 0) != S_OK
                || timing.disjoint->GetData(&disjoint, sizeof(disjoint), 0) != S_OK) continue;
            timing.pending = false;
            if (!disjoint && frequency != 0 && last >= first && timing.serial > renderer.measuredSerial)
            {
                renderer.gpuMilliseconds = static_cast<double>(last - first) * 1000.0 / static_cast<double>(frequency);
                renderer.measuredSerial = timing.serial;
            }
        }
    }

    struct ProjectedBounds
    {
        double left, top, right, bottom;
    };

    ProjectedBounds ProjectBounds(const SourceBlock& block, const float* right, const float* up)
    {
        ProjectedBounds projected = { right[3], up[3], right[3], up[3] };
        double xMagnitude = std::abs(static_cast<double>(right[3]));
        double yMagnitude = std::abs(static_cast<double>(up[3]));
        for (int axis = 0; axis < 3; axis++)
        {
            const double x0 = static_cast<double>(right[axis]) * block.minimum[axis];
            const double x1 = static_cast<double>(right[axis]) * block.maximum[axis];
            const double y0 = static_cast<double>(up[axis]) * block.minimum[axis];
            const double y1 = static_cast<double>(up[axis]) * block.maximum[axis];
            projected.left += std::min(x0, x1); projected.right += std::max(x0, x1);
            projected.top += std::min(y0, y1); projected.bottom += std::max(y0, y1);
            xMagnitude += std::max(std::abs(x0), std::abs(x1));
            yMagnitude += std::max(std::abs(y0), std::abs(y1));
        }
        // Enclose the GPU's float dot products as well as their exact double evaluation.
        // This deliberately overestimates roundoff, including cancellation at extreme zoom.
        const double xError = xMagnitude * (16.0 * std::numeric_limits<float>::epsilon());
        const double yError = yMagnitude * (16.0 * std::numeric_limits<float>::epsilon());
        projected.left -= xError; projected.right += xError;
        projected.top -= yError; projected.bottom += yError;
        return projected;
    }

    HRESULT DrawRange(Renderer& renderer, int first, int count)
    {
        const int end = first + count;
        for (; first < end; first += maximumBatchSegments)
        {
            const int batchCount = std::min(maximumBatchSegments, end - first);
            HRESULT result = renderer.device->SetStreamSource(0, renderer.cuts.Get(),
                static_cast<UINT>(first) * cutSegmentStride, cutVertexStride);
            if (FAILED(result)) return result;
            result = renderer.device->DrawIndexedPrimitive(D3DPT_TRIANGLELIST,
                0, 0, static_cast<UINT>(batchCount) * 4, 0, static_cast<UINT>(batchCount) * 2);
            if (FAILED(result)) return result;
        }
        return S_OK;
    }

    constexpr int sourceBlockSize = 512;
    HRESULT DrawIntersectingRange(Renderer& renderer, const float* right, const float* up,
        float pixelScale, int first, int end)
    {
        const double margin = 0.8 * pixelScale + 2.5;
        int runStart = first, runCount = 0;
        for (int segment = first; segment < end;)
        {
            const SourceBlock& block = renderer.blocks[segment / sourceBlockSize];
            const int count = std::min(end, block.first + block.count) - segment;
            const ProjectedBounds projected = ProjectBounds(block, right, up);
            const bool visible = !(projected.right < -margin || projected.left > renderer.width + margin
                || projected.bottom < -margin || projected.top > renderer.height + margin);
            if (visible)
            {
                if (runCount == 0) runStart = segment;
                runCount += count;
            }
            else if (runCount)
            {
                const HRESULT result = DrawRange(renderer, runStart, runCount);
                if (FAILED(result)) return result;
                runCount = 0;
            }
            segment += count;
        }
        return DrawRange(renderer, runStart, runCount);
    }

    struct CutView
    {
        const float* offsets;
        double sx, sy;
        int first, count, groupSize;
        const float *depthAxes = nullptr, *depthOffsets = nullptr;
    };

    HRESULT DrawVisibleBlocks(Renderer& renderer, const float* right, const float* up, float pixelScale, const CutView* view)
    {
        if (!view)
        {
            const ProjectedBounds all = ProjectBounds(renderer.bounds, right, up);
            const double margin = 0.8 * pixelScale + 2.5;
            if (all.left >= -margin && all.right <= renderer.width + margin
                && all.top >= -margin && all.bottom <= renderer.height + margin)
                return DrawRange(renderer, 0, renderer.segmentCount);
            return DrawIntersectingRange(renderer, right, up, pixelScale, 0, renderer.segmentCount);
        }
        float axes[8];
        std::memcpy(axes, right, 4 * sizeof(float));
        std::memcpy(axes + 4, up, 4 * sizeof(float));
        int end = view->first + view->count;
        for (int group = 0, first = view->first; first < end; ++group, first += view->groupSize)
        {
            const float* offset = view->offsets + group * 3;
            if (offset[2] < 0) continue;
            axes[3] = static_cast<float>(offset[0] * view->sx);
            axes[7] = static_cast<float>(offset[1] * view->sy);
            HRESULT result = renderer.device->SetVertexShaderConstantF(0, axes, 2);
            if (FAILED(result)) return result;
            if (view->depthAxes)
            {
                const float* axis = view->depthAxes;
                const float* depth = view->depthOffsets + group * 2;
                const float constants[8] = { axis[0], axis[1], axis[2], depth[0], axis[3], depth[1], 0, 0 };
                result = renderer.device->SetVertexShaderConstantF(3, constants, 2);
                if (FAILED(result)) return result;
            }
            int count = std::min(end - first, view->groupSize);
            result = offset[2] > 0 ? DrawRange(renderer, first, count)
                : DrawIntersectingRange(renderer, axes, axes + 4, pixelScale, first, first + count);
            if (FAILED(result)) return result;
        }
        return S_OK;
    }

    template<typename Action> HRESULT WithRenderer(void* context, Action action) noexcept
    {
        auto* renderer = static_cast<Renderer*>(context);
        if (!renderer) return Fail(nullptr, E_POINTER, "Missing renderer context");
        try
        {
            std::lock_guard<std::mutex> lock(renderer->gate);
            return action(*renderer);
        }
        catch (const std::bad_alloc&) { return Fail(renderer, E_OUTOFMEMORY, "Native allocation"); }
        catch (...) { return Fail(renderer, E_FAIL, "Native rendering exception"); }
    }
}

static HRESULT CreateRenderer(HWND window, void** context, bool rapidLayer) noexcept
{
    if (!context) return Fail(nullptr, E_POINTER, "Missing context output");
    *context = nullptr;
    if (!window) return Fail(nullptr, E_INVALIDARG, "Missing host window");
    const DWORD ownerThread = GetWindowThreadProcessId(window, nullptr);
    if (ownerThread == 0 || ownerThread != GetCurrentThreadId())
        return Fail(nullptr, E_INVALIDARG, "Create device on host window's message thread");
    auto* renderer = new (std::nothrow) Renderer();
    if (!renderer) return Fail(nullptr, E_OUTOFMEMORY, "Create renderer");
    renderer->window = window;
    renderer->ownerThread = ownerThread;
    HRESULT result = Direct3DCreate9Ex(D3D_SDK_VERSION, &renderer->direct3D);
    if (SUCCEEDED(result))
    {
        D3DPRESENT_PARAMETERS presentation = {};
        presentation.Windowed = TRUE;
        presentation.SwapEffect = D3DSWAPEFFECT_DISCARD;
        presentation.hDeviceWindow = window;
        presentation.BackBufferWidth = 1;
        presentation.BackBufferHeight = 1;
        presentation.BackBufferFormat = D3DFMT_UNKNOWN;
        presentation.PresentationInterval = D3DPRESENT_INTERVAL_IMMEDIATE;
        UINT adapter = D3DADAPTER_DEFAULT;
        HMONITOR monitor = MonitorFromWindow(window, MONITOR_DEFAULTTONEAREST);
        for (UINT i = 0; i < renderer->direct3D->GetAdapterCount(); ++i)
            if (renderer->direct3D->GetAdapterMonitor(i) == monitor) { adapter = i; break; }
        result = renderer->direct3D->CreateDeviceEx(adapter, D3DDEVTYPE_HAL, window,
            D3DCREATE_HARDWARE_VERTEXPROCESSING | D3DCREATE_MULTITHREADED | D3DCREATE_FPU_PRESERVE,
            &presentation, nullptr, &renderer->device);
    }
    if (FAILED(result))
    {
        Fail(renderer, result, "Create Direct3D9Ex device");
        delete renderer;
        return result;
    }
    D3DCAPS9 capabilities = {};
    result = renderer->device->GetDeviceCaps(&capabilities);
    if (FAILED(result) || capabilities.VertexShaderVersion < D3DVS_VERSION(3, 0)
        || capabilities.PixelShaderVersion < D3DPS_VERSION(3, 0)
        || !(capabilities.PrimitiveMiscCaps & D3DPMISCCAPS_BLENDOP))
    {
        result = FAILED(result) ? result : D3DERR_NOTAVAILABLE;
        Fail(renderer, result, "Required shader-model-3 and maximum blending support");
        delete renderer;
        return result;
    }
    renderer->maximumTextureWidth = capabilities.MaxTextureWidth;
    renderer->maximumTextureHeight = capabilities.MaxTextureHeight;
    result = CreateShaders(*renderer, rapidLayer);
    if (SUCCEEDED(result)) result = CreateGeometry(*renderer);
    if (FAILED(result)) { delete renderer; return result; }
    CreateTimingQueries(*renderer);
    *context = renderer;
    return S_OK;
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_Create(HWND window, void** context) noexcept
{
    return CreateRenderer(window, context, false);
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_CreateRapid(HWND window, void** context) noexcept
{
    return CreateRenderer(window, context, true);
}

// For ordinary travel sets use the cut device and render directly into its surface.
extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_CreateSharedRapid(void* source, void** context) noexcept
{
    if (!context) return Fail(nullptr, E_POINTER, "Missing rapid context output");
    *context = nullptr;
    return WithRenderer(source, [&](Renderer& parent) -> HRESULT
    {
        if (parent.ownerThread != GetCurrentThreadId()) return Fail(nullptr, E_INVALIDARG, "Create rapid layer on owner thread");
        auto* rapid = new (std::nothrow) Renderer();
        if (!rapid) return Fail(nullptr, E_OUTOFMEMORY, "Create shared rapid renderer");
        rapid->window = parent.window;
        rapid->ownerThread = parent.ownerThread;
        rapid->device = parent.device;
        rapid->indices = parent.indices;
        rapid->declaration = parent.declaration;
        rapid->maximumTextureWidth = parent.maximumTextureWidth;
        rapid->maximumTextureHeight = parent.maximumTextureHeight;
        HRESULT result = CreateShaders(*rapid, true);
        if (FAILED(result)) { delete rapid; return result; }
        CreateTimingQueries(*rapid);
        *context = rapid;
        return S_OK;
    });
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_UploadCuts(void* context,
    const float* endpointPairs, int segmentCount) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer) -> HRESULT
    {
        if (segmentCount < 0 || (segmentCount != 0 && !endpointPairs))
            return Fail(&renderer, E_INVALIDARG, "Invalid endpoint buffer");
        const std::uint64_t bytes = static_cast<std::uint64_t>(segmentCount) * cutSegmentStride;
        if (bytes > MAXUINT) return Fail(&renderer, E_INVALIDARG, "Endpoint buffer exceeds Direct3D9 allocation limit");
        if (segmentCount == 0)
        {
            renderer.cuts.Reset(); renderer.segmentCount = 0; renderer.blocks.clear();
            return S_OK;
        }
        constexpr int blockSize = sourceBlockSize;
        std::vector<SourceBlock> blocks;
        blocks.reserve((static_cast<size_t>(segmentCount) + blockSize - 1) / blockSize);
        SourceBlock bounds;
        for (int first = 0; first < segmentCount; first += blockSize)
        {
            SourceBlock block;
            block.first = first;
            block.count = std::min(blockSize, segmentCount - first);
            for (int axis = 0; axis < 3; axis++)
            {
                block.minimum[axis] = std::numeric_limits<float>::infinity();
                block.maximum[axis] = -std::numeric_limits<float>::infinity();
            }
            const size_t begin = static_cast<size_t>(first) * 6;
            const size_t end = begin + static_cast<size_t>(block.count) * 6;
            for (size_t index = begin; index < end; index += 3)
            for (int axis = 0; axis < 3; axis++)
            {
                const float value = endpointPairs[index + axis];
                if (!std::isfinite(value)) return Fail(&renderer, E_INVALIDARG, "Nonfinite endpoint position");
                block.minimum[axis] = std::min(block.minimum[axis], value);
                block.maximum[axis] = std::max(block.maximum[axis], value);
            }
            if (first == 0) bounds = block;
            else for (int axis = 0; axis < 3; axis++)
            {
                bounds.minimum[axis] = std::min(bounds.minimum[axis], block.minimum[axis]);
                bounds.maximum[axis] = std::max(bounds.maximum[axis], block.maximum[axis]);
            }
            blocks.push_back(block);
        }
        ComPtr<IDirect3DVertexBuffer9> cuts;
        HRESULT result = renderer.device->CreateVertexBuffer(static_cast<UINT>(bytes), D3DUSAGE_WRITEONLY, 0,
            D3DPOOL_DEFAULT, &cuts, nullptr);
        if (FAILED(result)) return Fail(&renderer, result, "Create immutable cut buffer");
        void* destination = nullptr;
        result = cuts->Lock(0, static_cast<UINT>(bytes), &destination, 0);
        if (FAILED(result)) return Fail(&renderer, result, "Lock immutable cut buffer");
        const float cornerData[8] = { 0, -1, 0, 1, 1, -1, 1, 1 };
        float* expanded = static_cast<float*>(destination);
        // Fill the GPU allocation directly; no expanded host array survives this upload.
        for (int segment = 0; segment < segmentCount; segment++)
        for (int corner = 0; corner < 4; corner++)
        {
            *expanded++ = cornerData[corner * 2];
            *expanded++ = cornerData[corner * 2 + 1];
            std::memcpy(expanded, endpointPairs + static_cast<size_t>(segment) * 6, 6 * sizeof(float));
            expanded += 6;
        }
        result = cuts->Unlock();
        if (FAILED(result)) return Fail(&renderer, result, "Unlock immutable cut buffer");
        renderer.cuts = cuts;
        renderer.segmentCount = segmentCount;
        renderer.blocks = std::move(blocks);
        renderer.bounds = bounds;
        return S_OK;
    });
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_Resize(void* context, int width, int height) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer) -> HRESULT
    {
        if (width < 1 || height < 1 || static_cast<UINT>(width) > renderer.maximumTextureWidth
            || static_cast<UINT>(height) > renderer.maximumTextureHeight)
            return Fail(&renderer, E_INVALIDARG, "Unsupported surface dimensions");
        if (width == renderer.width && height == renderer.height && renderer.surface) return S_OK;
        ComPtr<IDirect3DSurface9> surface;
        HRESULT result = renderer.device->CreateRenderTarget(width, height, D3DFMT_A8R8G8B8,
            D3DMULTISAMPLE_NONE, 0, FALSE, &surface, nullptr);
        if (FAILED(result)) return Fail(&renderer, result, "Create full-resolution surface");
        renderer.depthSurface.Reset();
        renderer.multisampleColor.Reset();
        renderer.surface = surface;
        renderer.width = width;
        renderer.height = height;
        return S_OK;
    });
}

static HRESULT PrepareDepthTargets(Renderer& renderer)
{
    if (!renderer.depthPixelShader)
    {
        HRESULT result = CreateShaders(renderer, false, true);
        if (FAILED(result)) return result;
    }
    if (renderer.depthSurface) return S_OK;
    HRESULT status = E_FAIL;
    for (auto samples : { D3DMULTISAMPLE_4_SAMPLES, D3DMULTISAMPLE_2_SAMPLES, D3DMULTISAMPLE_NONE })
    {
        ComPtr<IDirect3DSurface9> color;
        if (samples != D3DMULTISAMPLE_NONE && FAILED(renderer.device->CreateRenderTarget(
            renderer.width, renderer.height, D3DFMT_A8R8G8B8, samples, 0, FALSE, &color, nullptr))) continue;
        for (auto format : { D3DFMT_D24S8, D3DFMT_D16 })
        {
            status = renderer.device->CreateDepthStencilSurface(renderer.width, renderer.height,
                format, samples, 0, TRUE, &renderer.depthSurface, nullptr);
            if (SUCCEEDED(status))
            {
                renderer.multisampleColor = std::move(color);
                return S_OK;
            }
        }
    }
    return Fail(&renderer, status, "Create depth-colored toolpath surface");
}

static HRESULT DrawToolpath(Renderer& renderer, const float* right4,
    const float* up4, float logicalPixelScale, bool behindCuts, const CutView* view = nullptr)
{
    if (!renderer.surface || !right4 || !up4 || !std::isfinite(logicalPixelScale) || logicalPixelScale <= 0)
        return Fail(&renderer, E_INVALIDARG, "Invalid render projection or surface");
    for (int index = 0; index < 4; index++)
        if (!std::isfinite(right4[index]) || !std::isfinite(up4[index]))
            return Fail(&renderer, E_INVALIDARG, "Nonfinite camera projection");
    auto drawFailure = [&](HRESULT failure, const char* operation)
    {
        HRESULT state = renderer.device->CheckDeviceState(renderer.window);
        return FAILED(state) ? Fail(&renderer, state, "Direct3D device state", operation)
                             : Fail(&renderer, failure, operation);
    };
    PollTimings(renderer);
    TimingQuery* timing = nullptr;
    for (auto& candidate : renderer.timings)
        if (candidate.start && !candidate.pending) { timing = &candidate; break; }
    if (timing)
    {
        timing->serial = ++renderer.serial;
        timing->disjoint->Issue(D3DISSUE_BEGIN);
        timing->frequency->Issue(D3DISSUE_END);
        timing->start->Issue(D3DISSUE_END);
    }
    const bool depth = view && view->depthAxes;
    if (depth)
    {
        HRESULT ready = PrepareDepthTargets(renderer);
        if (FAILED(ready)) return ready;
    }
    else if (renderer.depthSurface)
    {
        renderer.device->SetDepthStencilSurface(nullptr);
        renderer.depthSurface.Reset();
        renderer.multisampleColor.Reset();
    }
    auto* target = depth && renderer.multisampleColor ? renderer.multisampleColor.Get() : renderer.surface.Get();
    HRESULT result = renderer.device->SetRenderTarget(0, target);
    if (FAILED(result)) return drawFailure(result, "Bind toolpath surface");
    if (depth)
    {
        result = renderer.device->SetDepthStencilSurface(renderer.depthSurface.Get());
        if (FAILED(result)) return drawFailure(result, "Bind toolpath depth buffer");
    }
    const D3DVIEWPORT9 viewport = { 0, 0, static_cast<DWORD>(renderer.width), static_cast<DWORD>(renderer.height), 0, 1 };
    renderer.device->SetViewport(&viewport);
    const RECT scissor = { 0, 0, renderer.width, renderer.height };
    renderer.device->SetScissorRect(&scissor);
    renderer.device->SetRenderState(D3DRS_SCISSORTESTENABLE, TRUE);
    renderer.device->SetRenderState(D3DRS_ZENABLE, depth);
    renderer.device->SetRenderState(D3DRS_ZWRITEENABLE, depth);
    if (depth) renderer.device->SetRenderState(D3DRS_ZFUNC, D3DCMP_GREATEREQUAL);
    renderer.device->SetRenderState(D3DRS_STENCILENABLE, FALSE);
    renderer.device->SetRenderState(D3DRS_CULLMODE, D3DCULL_NONE);
    renderer.device->SetRenderState(D3DRS_ALPHATESTENABLE, FALSE);
    renderer.device->SetRenderState(D3DRS_ALPHABLENDENABLE, !depth);
    renderer.device->SetRenderState(D3DRS_SRCBLEND, behindCuts ? D3DBLEND_INVDESTALPHA : D3DBLEND_ONE);
    renderer.device->SetRenderState(D3DRS_DESTBLEND, D3DBLEND_ONE);
    renderer.device->SetRenderState(D3DRS_BLENDOP, behindCuts ? D3DBLENDOP_ADD : D3DBLENDOP_MAX);
    renderer.device->SetRenderState(D3DRS_SEPARATEALPHABLENDENABLE, FALSE);
    renderer.device->SetRenderState(D3DRS_SRGBWRITEENABLE, FALSE);
    renderer.device->SetRenderState(D3DRS_DITHERENABLE, FALSE);
    renderer.device->SetRenderState(D3DRS_MULTISAMPLEANTIALIAS, depth && renderer.multisampleColor);
    constexpr DWORD colorChannels = D3DCOLORWRITEENABLE_RED | D3DCOLORWRITEENABLE_GREEN
        | D3DCOLORWRITEENABLE_BLUE | D3DCOLORWRITEENABLE_ALPHA;
    renderer.device->SetRenderState(D3DRS_COLORWRITEENABLE, colorChannels);
    if (!behindCuts)
    {
        result = renderer.device->Clear(0, nullptr, D3DCLEAR_TARGET | (depth ? D3DCLEAR_ZBUFFER : 0), 0, 0, 0);
        if (FAILED(result)) return drawFailure(result, "Clear toolpath surface");
    }
    result = renderer.device->BeginScene();
    if (FAILED(result)) return drawFailure(result, "Begin toolpath render");
    const float viewportConstants[4] = { static_cast<float>(renderer.width), static_cast<float>(renderer.height), logicalPixelScale, 0 };
    renderer.device->SetVertexShader(depth ? renderer.depthVertexShader.Get() : renderer.vertexShader.Get());
    renderer.device->SetPixelShader(depth ? renderer.depthPixelShader.Get() : renderer.pixelShader.Get());
    renderer.device->SetVertexShaderConstantF(0, right4, 1);
    renderer.device->SetVertexShaderConstantF(1, up4, 1);
    renderer.device->SetVertexShaderConstantF(2, viewportConstants, 1);
    renderer.device->SetPixelShaderConstantF(2, viewportConstants, 1);
    renderer.device->SetVertexDeclaration(renderer.declaration.Get());
    renderer.device->SetIndices(renderer.indices.Get());
    if (depth)
    {
        // Establish the frontmost surviving stroke at each sample before writing
        // color. The next pass combines coverage only at that depth; an AA fringe
        // of a coplanar cut cannot erase an earlier, fully covered cut pixel.
        result = renderer.device->SetRenderState(D3DRS_COLORWRITEENABLE, 0);
        if (SUCCEEDED(result)) result = DrawVisibleBlocks(renderer, right4, up4, logicalPixelScale, view);
        if (SUCCEEDED(result)) result = renderer.device->SetRenderState(D3DRS_COLORWRITEENABLE, colorChannels);
        if (SUCCEEDED(result)) result = renderer.device->SetRenderState(D3DRS_ZWRITEENABLE, FALSE);
        if (SUCCEEDED(result)) result = renderer.device->SetRenderState(D3DRS_ZFUNC, D3DCMP_EQUAL);
        if (SUCCEEDED(result)) result = renderer.device->SetRenderState(D3DRS_ALPHABLENDENABLE, TRUE);
    }
    if (SUCCEEDED(result)) result = DrawVisibleBlocks(renderer, right4, up4, logicalPixelScale, view);
    const HRESULT ended = renderer.device->EndScene();
    if (depth)
    {
        renderer.device->SetDepthStencilSurface(nullptr);
        if (renderer.multisampleColor && SUCCEEDED(result) && SUCCEEDED(ended))
        {
            result = renderer.device->SetRenderTarget(0, renderer.surface.Get());
            if (SUCCEEDED(result)) result = renderer.device->StretchRect(target, nullptr,
                renderer.surface.Get(), nullptr, D3DTEXF_NONE);
        }
    }
    if (timing)
    {
        timing->end->Issue(D3DISSUE_END);
        timing->disjoint->Issue(D3DISSUE_END);
        timing->pending = true;
    }
    if (FAILED(result)) return drawFailure(result, "Draw retained toolpath quads");
    return FAILED(ended) ? drawFailure(ended, "End toolpath render") : S_OK;
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_RenderCuts(void* context,
    const float* right, const float* up, float pixelScale, const float* offsets, double sx, double sy,
    int first, int count, int groupSize) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer) -> HRESULT
    {
        if ((!offsets && count != 0) || first < 0 || count < 0 || first > renderer.segmentCount - count
            || groupSize <= 0 || !(sx > 0 && sy > 0) || !std::isfinite(sx) || !std::isfinite(sy))
            return Fail(&renderer, E_INVALIDARG, "Invalid cut group projection");
        CutView view = { offsets, sx, sy, first, count, groupSize };
        return DrawToolpath(renderer, right, up, pixelScale, false, &view);
    });
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_Render(void* context,
    const float* right4, const float* up4, float logicalPixelScale) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer)
    {
        return DrawToolpath(renderer, right4, up4, logicalPixelScale, false);
    });
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_RenderDepthCuts(void* context,
    const float* right, const float* up, float pixelScale, const float* offsets, double sx, double sy,
    int first, int count, int groupSize, const float* depthAxes, const float* depthOffsets) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer) -> HRESULT
    {
        if (!offsets || !depthAxes || !depthOffsets || first < 0 || count < 0 ||
            first > renderer.segmentCount - count || groupSize <= 0 || !(sx > 0 && sy > 0) ||
            !std::isfinite(sx) || !std::isfinite(sy))
            return Fail(&renderer, E_INVALIDARG, "Invalid depth-colored cut projection");
        CutView view = { offsets, sx, sy, first, count, groupSize, depthAxes, depthOffsets };
        return DrawToolpath(renderer, right, up, pixelScale, false, &view);
    });
}

extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_RenderRapidUnderCuts(void* context, void* cuts,
    const float* right4, const float* up4, float logicalPixelScale) noexcept
{
    return WithRenderer(context, [&](Renderer& rapid) -> HRESULT
    {
        auto* parent = static_cast<Renderer*>(cuts);
        if (!parent || parent->device.Get() != rapid.device.Get() || !parent->surface)
            return Fail(&rapid, E_INVALIDARG, "Rapid geometry and cut surface require the same device");
        // Both contexts publish only on this dispatcher. Hold a COM reference for
        // this draw but never retain an obsolete parent target across a resize.
        rapid.surface = parent->surface;
        rapid.width = parent->width;
        rapid.height = parent->height;
        HRESULT result = DrawToolpath(rapid, right4, up4, logicalPixelScale, true);
        rapid.surface.Reset();
        return result;
    });
}

extern "C" __declspec(dllexport) void* __cdecl MillBeamGpu_GetSurface(void* context) noexcept
{
    auto* renderer = static_cast<Renderer*>(context);
    if (!renderer) return nullptr;
    std::lock_guard<std::mutex> lock(renderer->gate);
    return renderer->surface.Get();
}

extern "C" __declspec(dllexport) double __cdecl MillBeamGpu_GetLastGpuMilliseconds(void* context) noexcept
{
    auto* renderer = static_cast<Renderer*>(context);
    if (!renderer) return -1;
    std::lock_guard<std::mutex> lock(renderer->gate);
    PollTimings(*renderer);
    return renderer->gpuMilliseconds;
}

extern "C" __declspec(dllexport) std::uint64_t __cdecl MillBeamGpu_GetLastGpuSample(void* context) noexcept
{
    auto* renderer = static_cast<Renderer*>(context);
    if (!renderer) return 0;
    std::lock_guard<std::mutex> lock(renderer->gate);
    PollTimings(*renderer);
    return renderer->measuredSerial;
}

// Diagnostic-only readback for exact bitmap comparisons. The normal display path never
// allocates this staging surface, waits for the GPU, or copies pixels back through the CPU.
extern "C" __declspec(dllexport) HRESULT __cdecl MillBeamGpu_ReadPixels(void* context,
    unsigned char* destination, int stride, int capacity) noexcept
{
    return WithRenderer(context, [&](Renderer& renderer) -> HRESULT
    {
        if (!renderer.surface || !destination || stride < static_cast<std::int64_t>(renderer.width) * 4
            || capacity < static_cast<std::int64_t>(stride) * renderer.height)
            return Fail(&renderer, E_INVALIDARG, "Invalid diagnostic pixel buffer");
        ComPtr<IDirect3DSurface9> staging;
        HRESULT result = renderer.device->CreateOffscreenPlainSurface(renderer.width, renderer.height,
            D3DFMT_A8R8G8B8, D3DPOOL_SYSTEMMEM, &staging, nullptr);
        if (FAILED(result)) return Fail(&renderer, result, "Create diagnostic staging surface");
        result = renderer.device->GetRenderTargetData(renderer.surface.Get(), staging.Get());
        if (FAILED(result)) return Fail(&renderer, result, "Read diagnostic pixels");
        D3DLOCKED_RECT locked = {};
        result = staging->LockRect(&locked, nullptr, D3DLOCK_READONLY);
        if (FAILED(result)) return Fail(&renderer, result, "Lock diagnostic pixels");
        for (int row = 0; row < renderer.height; row++)
            std::memcpy(destination + static_cast<size_t>(row) * stride,
                static_cast<const unsigned char*>(locked.pBits) + static_cast<size_t>(row) * locked.Pitch,
                static_cast<size_t>(renderer.width) * 4);
        result = staging->UnlockRect();
        return FAILED(result) ? Fail(&renderer, result, "Unlock diagnostic pixels") : S_OK;
    });
}

extern "C" __declspec(dllexport) const char* __cdecl MillBeamGpu_GetLastError(void* context) noexcept
{
    auto* renderer = static_cast<Renderer*>(context);
    if (renderer)
    {
        std::lock_guard<std::mutex> lock(renderer->gate);
        strcpy_s(lastError, renderer->error);
    }
    return lastError;
}

extern "C" __declspec(dllexport) void __cdecl MillBeamGpu_Destroy(void* context) noexcept
{
    // The caller's SafeHandle ensures no calls remain in flight. D3DImage must no longer
    // reference the surface; COM then releases all device and immutable geometry resources.
    auto* renderer = static_cast<Renderer*>(context);
    if (renderer && renderer->ownerThread != GetCurrentThreadId())
    {
        Fail(renderer, E_INVALIDARG, "Release device on host window's message thread");
        return;
    }
    delete renderer;
}
