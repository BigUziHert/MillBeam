// A DEPTH_COLOR variant uses source height and camera depth at the closest
// point on the stroke. All screen-space calculations use top-left coordinates.
constexpr char StrokeVertex[] = R"glsl(
layout(location=0) in vec3 start;
layout(location=1) in vec3 finish;
uniform vec4 right, up, viewport;
flat out vec4 endpoints;
flat out vec2 dash;
#ifdef DEPTH_COLOR
uniform vec4 depthAxis, heightAxis;
flat out vec2 depths, heights;
#endif
bool clipSide(float d, float distance, inout float begin, inout float end) {
    if (abs(d) < 1e-20) return distance >= 0.;
    float f = distance/d;
    if (d < 0.) { if (f > end) return false; begin=max(begin,f); }
    else { if (f < begin) return false; end=min(end,f); }
    return true;
}
void main() {
    gl_Position = vec4(2,2,0,1); endpoints=vec4(0); dash=vec2(0);
    vec2 a=vec2(dot(vec4(start,1),right),dot(vec4(start,1),up));
    vec2 b=vec2(dot(vec4(finish,1),right),dot(vec4(finish,1),up));
    vec2 span=b-a;
    float original=length(span), begin=0., end=1.;
    bool rapid=viewport.w!=0.;
    if (rapid && original==0.) return;
    float support=(rapid ? .5 : .8)*viewport.z+.5;
    float low=rapid ? 2. : support+1., high=rapid ? 1. : support+1.;
    if (!clipSide(-span.x,a.x+low,begin,end)) return;
    if (!clipSide(span.x,viewport.x+high-a.x,begin,end)) return;
    if (!clipSide(-span.y,a.y+low,begin,end)) return;
    if (!clipSide(span.y,viewport.y+high-a.y,begin,end)) return;
    b=a+span*end; a+=span*begin; span=b-a;
    float sq=dot(span,span);
    vec2 dir=sq>1e-12 ? span*inversesqrt(max(sq,1e-12)) : vec2(1,0);
    vec2 normal=vec2(-dir.y,dir.x);
    vec2 p=(gl_VertexID>=2 ? b+dir*support : a-dir*support)
        + ((gl_VertexID & 1)!=0 ? normal : -normal)*support;
    gl_Position=vec4((p+.5)*vec2(2,-2)/viewport.xy+vec2(-1,1),0,1);
    endpoints=vec4(a,b);
    dash=vec2(begin*original+(viewport.w==2. ? start.z : 0.),sqrt(sq));
#ifdef DEPTH_COLOR
    vec2 sourceDepth=vec2(dot(vec4(start,1),depthAxis),dot(vec4(finish,1),depthAxis));
    vec2 sourceHeight=vec2(start.z,finish.z)*heightAxis.x+heightAxis.y;
    depths=mix(sourceDepth.xx,sourceDepth.yy,vec2(begin,end));
    heights=mix(sourceHeight.xx,sourceHeight.yy,vec2(begin,end));
    if (sq<1e-12) {
        heights=depths.x>=depths.y ? heights.xx : heights.yy;
        depths=vec2(max(depths.x,depths.y));
    }
#endif
}
)glsl";

constexpr char StrokeFragment[] = R"glsl(
uniform vec4 viewport;
flat in vec4 endpoints;
flat in vec2 dash;
#ifdef DEPTH_COLOR
flat in vec2 depths, heights;
#endif
out vec4 mask;
void main() {
    vec2 pixel=vec2(gl_FragCoord.x,viewport.y-gl_FragCoord.y)-.5;
    vec2 delta=pixel-endpoints.xy, span=endpoints.zw-endpoints.xy;
    float sq=dot(span,span), alpha;
    float t=clamp(dot(delta,span)/max(sq,1e-12),0.,1.);
    if (sq<1e-12) {
        alpha=all(lessThan(abs(pixel-roundEven(endpoints.xy)),vec2(.25))) ? 180./255. : 0.;
    } else {
        if (viewport.w!=0.) {
            bool steep=abs(span.y)>abs(span.x);
            float major=steep ? span.y : span.x;
            float along=clamp((steep ? delta.y : delta.x)/((major<0. ? -1.:1.)*max(abs(major),1e-6)),0.,1.);
            if (mod((dash.x+along*dash.y)/viewport.z,7.)>=4.) discard;
        }
        alpha=clamp((viewport.w!=0. ? .5 : .8)*viewport.z+.5-length(delta-span*t),0.,1.);
    }
#ifdef DEPTH_COLOR
    if (alpha<.001) discard;
    gl_FragDepth=clamp(mix(depths.x,depths.y,t),0.,1.);
    mask=vec4(alpha,0,clamp(mix(heights.x,heights.y,t),0.,1.)*alpha,0);
#else
    mask=viewport.w!=0. ? vec4(0,alpha,0,0) : vec4(alpha,0,0,0);
#endif
}
)glsl";

constexpr char CubeVertex[] = R"glsl(
layout(location=0) in vec2 position;
layout(location=1) in vec2 texcoord;
layout(location=2) in vec4 color;
out vec2 uv;
out vec4 tint;
void main() {
    gl_Position = vec4(position, 0., 1.);
    uv = texcoord;
    tint = color;
}
)glsl";

constexpr char CubeFragment[] = R"glsl(
uniform sampler2D atlas;
in vec2 uv;
in vec4 tint;
out vec4 result;
void main() {
    result = texture(atlas, uv) * tint;
}
)glsl";

constexpr char CompositeVertex[] = R"glsl(
void main() {
    gl_Position=vec4(gl_VertexID==1 ? 3. : -1., gl_VertexID==2 ? -3. : 1.,0,1);
}
)glsl";

constexpr char CompositeFragment[] = R"glsl(
uniform sampler2D coverage;
uniform vec4 units, grid0, grid1, slots0, slots1;
uniform int heightColor;
out vec4 result;
vec2 gridCoverage(vec2 p,vec4 grid,vec4 slots) {
    float d=dot(grid.xy,p), slot=roundEven((d-grid.z)/grid.w);
    float lineDistance=slot*grid.w+grid.z, axisDistance=slots.w;
    if (any(lessThan(abs(grid.xy),vec2(1e-7)))) {
        bool vertical=abs(grid.x)>.5;
        float signN=vertical ? grid.x : grid.y, physical=vertical ? units.x : units.y;
        lineDistance=signN*(floor(signN*lineDistance/physical)+.5)*physical;
        axisDistance=signN*(floor(signN*axisDistance/physical)+.5)*physical;
    }
    float line=clamp(1.-abs(d-lineDistance)*units.z,0.,1.);
    float axis=clamp(1.-abs(d-axisDistance)*units.z,0.,1.);
    bool fine=mod(abs(slot),slots.x)==0., coarse=mod(abs(slot),slots.y)==0.;
    return vec2(line*((fine ? 1.-slots.z : 0.)+(coarse ? slots.z : 0.)),axis);
}
void main() {
    vec3 color=vec3(243,249,255)/255.;
    if (units.w!=0.) {
        vec2 p=vec2(gl_FragCoord.x,float(textureSize(coverage,0).y)-gl_FragCoord.y)*units.xy;
        vec2 a=gridCoverage(p,grid0,slots0), b=gridCoverage(p,grid1,slots1);
        color=mix(color,vec3(191,210,224)/255.,1.-(1.-a.x)*(1.-b.x));
        color=mix(color,vec3(154,185,206)/255.,1.-(1.-a.y)*(1.-b.y));
    }
    vec3 mask=texelFetch(coverage,ivec2(gl_FragCoord.xy),0).rgb;
    color=mix(color,vec3(165,184,199)/255.,mask.g);
    vec3 cut=vec3(0,140,173)/255.;
    if (heightColor!=0 && mask.r>0.)
        cut=mix(vec3(68,37,132),vec3(0,151,128),clamp(mask.b/mask.r,0.,1.))/255.;
    result=vec4(mix(color,cut,mask.r),1);
}
)glsl";
