// Matrices use physical pixels for strokes and logical DIPs for the grid.
static constexpr char Shaders[] = R"hlsl(
cbuffer Stroke : register(b0) {
    float4 right, up, viewport;  // width, height, DPI scale, rapid
};
cbuffer Composite : register(b1) {
    float4 units;                // logical per physical pixel x/y, min DPI, show grid
    float4 grid0, grid1;         // normal xy, repeated phase, slot spacing
    float4 slots0, slots1;       // fine, coarse, blend/16, axis distance
    uint4 stamp;                 // enabled, view, render, checksum
};
Texture2D<float4> coverage : register(t0);

struct StrokeOutput {
    float4 position : SV_Position;
    nointerpolation float4 endpoints : TEXCOORD0;
    nointerpolation float2 dash : TEXCOORD1;
};
bool clipSide(float direction, float distance, inout float first, inout float last) {
    if (abs(direction) < 1e-20) return distance >= 0;
    float f = distance / direction;
    if (direction < 0) { if (f > last) return false; first = max(first, f); }
    else { if (f < first) return false; last = min(last, f); }
    return true;
}
StrokeOutput strokeVS(float3 start : START, float3 finish : FINISH, uint vertex : SV_VertexID) {
    StrokeOutput o;
    o.position = float4(2, 2, 0, 1); o.endpoints = 0; o.dash = 0;
    float2 a = float2(dot(float4(start, 1), right), dot(float4(start, 1), up));
    float2 b = float2(dot(float4(finish, 1), right), dot(float4(finish, 1), up));
    float2 span = b - a;
    float originalLength = length(span);
    bool rapid = viewport.w != 0;
    if (rapid && originalLength == 0) return o;
    float support = (rapid ? 0.5 : 0.8) * viewport.z + 0.5;
    float low = rapid ? 2 : support + 1, high = rapid ? 1 : support + 1;
    float begin = 0, end = 1;
    if (!clipSide(-span.x, a.x + low, begin, end)) return o;
    if (!clipSide(span.x, viewport.x + high - a.x, begin, end)) return o;
    if (!clipSide(-span.y, a.y + low, begin, end)) return o;
    if (!clipSide(span.y, viewport.y + high - a.y, begin, end)) return o;
    b = a + span * end; a = a + span * begin; span = b - a;
    float sq = dot(span, span);
    float2 dir = sq > 1e-12 ? span * rsqrt(max(sq, 1e-12)) : float2(1, 0);
    float2 perp = float2(-dir.y, dir.x);
    float2 p = (vertex >= 2 ? b : a) + (vertex >= 2 ? dir : -dir) * support
        + ((vertex & 1) ? perp : -perp) * support;
    // D3D9 pixel centers are integers; D3D11 sample centers are half-integers.
    o.position = float4((p + .5) * float2(2, -2) / viewport.xy + float2(-1, 1), 0, 1);
    o.endpoints = float4(a, b);
    o.dash = float2(begin * originalLength + (viewport.w == 2 ? start.z : 0), sqrt(sq));
    return o;
}
float4 strokePS(StrokeOutput input) : SV_Target {
    float2 pixel = input.position.xy - .5;
    float2 delta = pixel - input.endpoints.xy;
    float2 span = input.endpoints.zw - input.endpoints.xy;
    float sq = dot(span, span), alpha;
    if (sq < 1e-12) {
        alpha = all(abs(pixel - round(input.endpoints.xy)) < .25) ? 180.0/255 : 0;
    } else {
        if (viewport.w != 0) {
            bool steep = abs(span.y) > abs(span.x);
            float major = steep ? span.y : span.x;
            float along = saturate((steep ? delta.y : delta.x) /
                ((major < 0 ? -1 : 1) * max(abs(major), 1e-6)));
            if (fmod((input.dash.x + along * input.dash.y) / viewport.z, 7) >= 4) return 0;
        }
        float f = saturate(dot(delta, span) / sq);
        alpha = saturate((viewport.w != 0 ? .5 : .8) * viewport.z + .5 - length(delta - span * f));
    }
    return viewport.w != 0 ? float4(0, alpha, 0, 0) : float4(alpha, 0, 0, 0);
}
float4 compositeVS(uint id : SV_VertexID) : SV_Position {
    return float4(id == 1 ? 3 : -1, id == 2 ? -3 : 1, 0, 1);
}
float2 gridCoverage(float2 p, float4 grid, float4 slots) {
    float distance = dot(grid.xy, p);
    float slot = round((distance-grid.z) / grid.w);
    float lineDistance = slot * grid.w + grid.z;
    bool cardinal = any(abs(grid.xy) < 1e-7);
    bool vertical = abs(grid.x) > .5;
    float signN = vertical ? grid.x : grid.y;
    float physical = vertical ? units.x : units.y;
    float axisDistance = slots.w;
    if (cardinal) {
        lineDistance = signN * (floor(signN * lineDistance / physical) + .5) * physical;
        axisDistance = signN * (floor(signN * axisDistance / physical) + .5) * physical;
    }
    float lineWeight = saturate(1 - abs(distance-lineDistance)*units.z);
    float axisWeight = saturate(1 - abs(distance-axisDistance)*units.z);
    bool fine = fmod(abs(slot), slots.x) == 0;
    bool coarse = fmod(abs(slot), slots.y) == 0;
    return float2(lineWeight * ((fine ? 1-slots.z : 0) + (coarse ? slots.z : 0)), axisWeight);
}
float4 compositePS(float4 position : SV_Position) : SV_Target {
    uint2 pixel = (uint2)position.xy;
    if (stamp.x && pixel.y >= 4 && pixel.y < 8 && pixel.x >= 4 && pixel.x < 196) {
        uint b = (pixel.x - 4) / 2;
        uint word = b < 16 ? 0xCAFE : b < 48 ? stamp.y : b < 80 ? stamp.z : stamp.w;
        uint shift = b < 16 ? b : b < 48 ? b-16 : b < 80 ? b-48 : b-80;
        float gray = ((word >> shift) & 1) ? (240.0/255) : (16.0/255);
        return float4(gray, gray, gray, 1);
    }
    float3 color = float3(243,249,255)/255.0;
    if (units.w != 0) {
        float2 p = position.xy * units.xy;
        float2 a = gridCoverage(p, grid0, slots0), b = gridCoverage(p, grid1, slots1);
        color = lerp(color, float3(191,210,224)/255, 1 - (1-a.x)*(1-b.x));
        color = lerp(color, float3(154,185,206)/255, 1 - (1-a.y)*(1-b.y));
    }
    float2 masks = coverage.Load(int3(pixel, 0)).rg;
    color = lerp(color, float3(165,184,199)/255, masks.y);
    color = lerp(color, float3(0,140,173)/255, masks.x);
    return float4(color, 1);
}
)hlsl";
