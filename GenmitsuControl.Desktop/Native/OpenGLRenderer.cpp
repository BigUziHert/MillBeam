#define NOMINMAX
#include "OpenGLRenderer.h"
#include "OpenGLApi.h"
#include "ToolpathProjection.h"
#include "ViewerRefresh.h"
#include "ViewCubeData.h"
#include <cstdio>
#include <memory>
#include <vector>
#pragma comment(lib, "opengl32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "user32.lib")

namespace {
using namespace toolpath;
#include "OpenGLShaders.inl"
thread_local char lastError[2048]{};
struct Failure {
    HRESULT hr;
};
void Fail(const char *message, HRESULT hr = E_FAIL) {
    std::snprintf(lastError, sizeof(lastError), "%s", message);
    throw Failure{hr};
}
void WindowsFailure(const char *message) {
    const auto code = GetLastError();
    std::snprintf(lastError, sizeof(lastError), "%s (Win32 %lu)", message, code);
    throw Failure{code ? HRESULT_FROM_WIN32(code) : E_FAIL};
}
void GlCheck(const char *stage) {
    GLenum error = glGetError();
    if (error == GL_NO_ERROR)
        return;
    std::snprintf(lastError, sizeof(lastError), "%s (OpenGL 0x%X)", stage, error);
    throw Failure{error == GL_OUT_OF_MEMORY ? E_OUTOFMEMORY : E_FAIL};
}
template <class F> HRESULT Guard(F f) noexcept {
    try {
        f();
        return S_OK;
    } catch (Failure error) {
        return error.hr;
    } catch (const std::bad_alloc &) {
        std::snprintf(lastError, sizeof(lastError), "OpenGL geometry allocation failed");
        return E_OUTOFMEMORY;
    } catch (...) {
        std::snprintf(lastError, sizeof(lastError), "Unexpected OpenGL renderer exception");
        return E_FAIL;
    }
}
struct Buffer {
    OpenGLApi *api = nullptr;
    GLuint id = 0;
    explicit Buffer(OpenGLApi &glApi) : api(&glApi) { api->GenBuffers(1, &id); }
    Buffer(Buffer &&other) noexcept : api(other.api), id(std::exchange(other.id, 0)) {}
    Buffer &operator=(Buffer &&other) noexcept {
        if (this != &other) {
            if (id)
                api->DeleteBuffers(1, &id);
            api = other.api;
            id = std::exchange(other.id, 0);
        }
        return *this;
    }
    ~Buffer() {
        if (id)
            api->DeleteBuffers(1, &id);
    }
};
struct Group {
    Buffer buffer;
    Bounds bounds;
    Vec origin{};
    std::vector<Bounds> blocks;
    int count = 0;
    explicit Group(OpenGLApi &api) : buffer(api) {}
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
struct Program {
    GLuint id = 0;
    GLint right = -1, up = -1, viewport = -1, depth = -1, height = -1;
    GLint units = -1, grid[2]{-1, -1}, slots[2]{-1, -1}, heightColor = -1;
};
struct Renderer {
    HWND hwnd = nullptr;
    HDC dc = nullptr;
    HGLRC context = nullptr;
    OpenGLApi api;
    Program stroke, depthStroke, composite, cube;
    GLuint vao = 0, fbo = 0, mask = 0, depthBuffer = 0, connected = 0;
    GLuint cubeVao = 0, cubeBuffer = 0, cubeAtlas = 0;
    GLsizei cubeCount = 0;
    Scene scene;
    std::vector<std::array<float, 6>> stream;
    int width = 0, height = 0, selectedCuts = 0;
    ~Renderer() {
        // The presenter serializes destruction with all other calls on this thread.
        // Destroying a WGL context releases all of its remaining GL resources.
        scene = Scene{};
        if (context) {
            if (wglGetCurrentContext() == context)
                wglMakeCurrent(nullptr, nullptr);
            wglDeleteContext(context);
        }
        if (dc)
            ReleaseDC(hwnd, dc);
    }
};
Renderer &Get(void *context) {
    if (!context)
        Fail("Missing OpenGL renderer", E_POINTER);
    return *static_cast<Renderer *>(context);
}
GLuint Shader(OpenGLApi &api, GLenum type, const char *source, bool depth) {
    GLuint shader = api.CreateShader(type);
    const char *chunks[] = {"#version 330 core\n", depth ? "#define DEPTH_COLOR\n" : "", source};
    api.ShaderSource(shader, 3, chunks, nullptr);
    api.CompileShader(shader);
    GLint success = 0;
    api.GetShaderiv(shader, gl::CompileStatus, &success);
    if (!success) {
        char log[1800]{};
        api.GetShaderInfoLog(shader, sizeof(log) - 1, nullptr, log);
        api.DeleteShader(shader);
        std::snprintf(lastError, sizeof(lastError), "OpenGL shader compilation failed: %s", log);
        throw Failure{E_FAIL};
    }
    return shader;
}
Program Link(OpenGLApi &api, const char *vertex, const char *fragment, bool depth = false) {
    GLuint vs = Shader(api, gl::VertexShader, vertex, depth), fs = Shader(api, gl::FragmentShader, fragment, depth);
    Program p;
    p.id = api.CreateProgram();
    api.AttachShader(p.id, vs);
    api.AttachShader(p.id, fs);
    api.LinkProgram(p.id);
    api.DeleteShader(vs);
    api.DeleteShader(fs);
    GLint success = 0;
    api.GetProgramiv(p.id, gl::LinkStatus, &success);
    if (!success) {
        char log[1800]{};
        api.GetProgramInfoLog(p.id, sizeof(log) - 1, nullptr, log);
        std::snprintf(lastError, sizeof(lastError), "OpenGL shader link failed: %s", log);
        throw Failure{E_FAIL};
    }
    auto at = [&](const char *name) { return api.GetUniformLocation(p.id, name); };
    p.right = at("right");
    p.up = at("up");
    p.viewport = at("viewport");
    p.depth = at("depthAxis");
    p.height = at("heightAxis");
    p.units = at("units");
    p.grid[0] = at("grid0");
    p.grid[1] = at("grid1");
    p.slots[0] = at("slots0");
    p.slots[1] = at("slots1");
    p.heightColor = at("heightColor");
    return p;
}
void OpenContext(Renderer &r, HWND hwnd) {
    r.hwnd = hwnd;
    r.dc = GetDC(hwnd);
    if (!r.dc)
        WindowsFailure("Get OpenGL viewport DC");
    PIXELFORMATDESCRIPTOR pfd{};
    pfd.nSize = sizeof(pfd);
    pfd.nVersion = 1;
    pfd.dwFlags = PFD_DRAW_TO_WINDOW | PFD_SUPPORT_OPENGL | PFD_DOUBLEBUFFER;
    pfd.iPixelType = PFD_TYPE_RGBA;
    pfd.cColorBits = 32;
    pfd.iLayerType = PFD_MAIN_PLANE;
    int format = GetPixelFormat(r.dc);
    if (!format) {
        format = ChoosePixelFormat(r.dc, &pfd);
        if (!format || !SetPixelFormat(r.dc, format, &pfd))
            WindowsFailure("Set OpenGL pixel format");
    }
    PIXELFORMATDESCRIPTOR actual{};
    if (!DescribePixelFormat(r.dc, format, sizeof(actual), &actual))
        WindowsFailure("Read OpenGL pixel format");
    if ((actual.dwFlags & pfd.dwFlags) != pfd.dwFlags || actual.iPixelType != PFD_TYPE_RGBA || actual.cColorBits < 24 ||
        ((actual.dwFlags & PFD_GENERIC_FORMAT) && !(actual.dwFlags & PFD_GENERIC_ACCELERATED)))
        Fail("The viewport has no double-buffered hardware OpenGL pixel format");
    r.context = wglCreateContext(r.dc);
    if (!r.context || !wglMakeCurrent(r.dc, r.context))
        WindowsFailure("Activate WGL bootstrap context");
    using CreateCore = HGLRC(WINAPI *)(HDC, HGLRC, const int *);
    const auto create = OpenGLApi::Address<CreateCore>("wglCreateContextAttribsARB");
    if (!create)
        Fail("The display driver does not provide OpenGL core contexts");
    constexpr int attribs[] = {0x2091, 3, 0x2092, 3, 0x9126, 1, 0}; // WGL major, minor, core profile mask
    HGLRC core = create(r.dc, nullptr, attribs);
    if (!core)
        WindowsFailure("Create OpenGL 3.3 Core Profile context");
    wglMakeCurrent(nullptr, nullptr);
    wglDeleteContext(r.context);
    r.context = core;
    if (!wglMakeCurrent(r.dc, r.context))
        WindowsFailure("Activate OpenGL core context");
    GLint profile = 0;
    glGetIntegerv(gl::ContextProfileMask, &profile);
    if (!(profile & gl::CoreProfile))
        Fail("The driver did not return an OpenGL Core Profile context");
    if (auto missing = r.api.Load()) {
        std::snprintf(lastError, sizeof(lastError), "Missing OpenGL Core entry point %s", missing);
        throw Failure{E_FAIL};
    }
    using SetInterval = BOOL(WINAPI *)(int);
    auto sync = OpenGLApi::Address<SetInterval>("wglSwapIntervalEXT");
    if (sync && !sync(1))
        WindowsFailure("Enable synchronized OpenGL presentation");
    r.stroke = Link(r.api, StrokeVertex, StrokeFragment);
    r.depthStroke = Link(r.api, StrokeVertex, StrokeFragment, true);
    r.composite = Link(r.api, CompositeVertex, CompositeFragment);
    r.api.GenVertexArrays(1, &r.vao);
    r.api.BindVertexArray(r.vao);
    r.api.GenFramebuffers(1, &r.fbo);
    r.api.GenBuffers(1, &r.connected);
    glGenTextures(1, &r.mask);
    glDisable(GL_DITHER);
    glDisable(GL_CULL_FACE);
    GlCheck("Initialize OpenGL renderer");
}
void Resize(Renderer &r, int width, int height) {
    if (width <= 0 || height <= 0)
        Fail("Invalid OpenGL viewport dimensions", E_INVALIDARG);
    if (width == r.width && height == r.height)
        return;
    GLint maxSize = 0;
    glGetIntegerv(GL_MAX_TEXTURE_SIZE, &maxSize);
    if (width > maxSize || height > maxSize)
        Fail("Viewport exceeds OpenGL maximum texture size", E_INVALIDARG);
    glBindTexture(GL_TEXTURE_2D, r.mask);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, nullptr);
    glBindTexture(GL_TEXTURE_2D, 0);
    r.api.BindFramebuffer(gl::Framebuffer, r.fbo);
    r.api.FramebufferTexture2D(gl::Framebuffer, gl::ColorAttachment, GL_TEXTURE_2D, r.mask, 0);
    if (r.depthBuffer) {
        r.api.BindRenderbuffer(gl::Renderbuffer, r.depthBuffer);
        r.api.RenderbufferStorage(gl::Renderbuffer, gl::Depth32F, width, height);
    }
    if (r.api.CheckFramebufferStatus(gl::Framebuffer) != gl::FramebufferComplete)
        Fail("OpenGL stroke coverage framebuffer is incomplete");
    r.api.BindFramebuffer(gl::Framebuffer, 0);
    GlCheck("Resize OpenGL viewport");
    r.width = width;
    r.height = height;
}
using Instance = std::array<float, 6>;
struct Builder {
    OpenGLApi &api;
    Layer &layer;
    std::vector<std::array<double, 6>> points;
    void Add(const double *s) {
        points.emplace_back();
        std::copy_n(s, 6, points.back().begin());
        if (points.size() == GroupSize)
            Flush();
    }
    void Flush() {
        if (points.empty())
            return;
        Group group(api);
        group.count = static_cast<int>(points.size());
        for (auto &s : points) {
            group.bounds.Add(s.data());
            group.bounds.Add(s.data() + 3);
        }
        group.origin = group.bounds.Center();
        group.blocks.resize((points.size() + BlockSize - 1) / BlockSize);
        std::vector<Instance> vertices(points.size());
        for (size_t i = 0; i < points.size(); ++i) {
            auto &s = points[i];
            auto &block = group.blocks[i / BlockSize];
            block.Add(s.data());
            block.Add(s.data() + 3);
            for (int j = 0; j < 6; ++j)
                vertices[i][j] = float(s[j] - group.origin[j % 3]);
        }
        api.BindBuffer(gl::ArrayBuffer, group.buffer.id);
        api.BufferData(gl::ArrayBuffer, vertices.size() * sizeof(Instance), vertices.data(), gl::StaticDraw);
        GlCheck("Upload immutable OpenGL toolpath segments");
        layer.groups.push_back(std::move(group));
        layer.count += static_cast<int>(points.size());
        points.clear();
    }
};
void Upload(Renderer &r, const double *segments, int count) {
    if (count < 0 || (count && !segments))
        Fail("Invalid OpenGL source segments", E_INVALIDARG);
    Scene staged;
    Builder cuts{r.api, staged.cuts, {}}, rapids{r.api, staged.rapids, {}};
    for (int i = 0; i < count; ++i) {
        const double *s = segments + size_t(i) * 7;
        if (s[6] == 0)
            cuts.Add(s);
        else {
            bool previous = i > 0 && s[-1] != 0 && std::equal(s, s + 3, s - 4);
            bool next = i + 1 < count && s[13] != 0 && std::equal(s + 3, s + 6, s + 7);
            if (previous || next) {
                if (!previous) {
                    staged.rapidRuns.emplace_back(staged.rapidPoints.size(), 1);
                    staged.rapidPoints.push_back({s[0], s[1], s[2]});
                }
                ++staged.rapidRuns.back().second;
                staged.rapidPoints.push_back({s[3], s[4], s[5]});
            } else
                rapids.Add(s);
        }
        staged.floor = std::min({staged.floor, s[2], s[5]});
    }
    cuts.Flush();
    rapids.Flush();
    r.scene = std::move(staged);
    r.selectedCuts = 0;
}
void Instances(OpenGLApi &api, int first, int count) {
    const auto offset = size_t(first) * sizeof(Instance);
    api.VertexAttribPointer(0, 3, GL_FLOAT, GL_FALSE, sizeof(Instance), reinterpret_cast<const void *>(offset));
    api.VertexAttribPointer(1, 3, GL_FLOAT, GL_FALSE, sizeof(Instance),
                            reinterpret_cast<const void *>(offset + 3 * sizeof(float)));
    api.DrawArraysInstanced(GL_TRIANGLE_STRIP, 0, 4, count);
}
void DrawLayer(Renderer &r, const Layer &layer, bool rapid, const Camera &camera, const DepthRange *depth = nullptr) {
    auto &a = r.api;
    const auto &p = depth ? r.depthStroke : r.stroke;
    a.UseProgram(p.id);
    StrokeConstants constants;
    const double *c = camera.c;
    for (int i = 0; i < 3; ++i) {
        constants.right[i] = float(c[3 + i] * c[9] * camera.sx);
        constants.up[i] = float(-c[6 + i] * c[9] * camera.sy);
    }
    constants.viewport = {float(r.width), float(r.height), float(std::min(camera.sx, camera.sy)), rapid ? 1.f : 0.f};
    a.Uniform4fv(p.viewport, 1, constants.viewport.data());
    for (const auto &group : layer.groups) {
        const int visibility = camera.Visibility(group.bounds, r.width, r.height);
        if (visibility < 0)
            continue;
        constants.right[3] = float(camera.X(group.origin));
        constants.up[3] = float(camera.Y(group.origin));
        a.Uniform4fv(p.right, 1, constants.right.data());
        a.Uniform4fv(p.up, 1, constants.up.data());
        if (depth) {
            const auto [axis, height] = depth->GetConstants(group.origin, camera);
            a.Uniform4fv(p.depth, 1, axis.data());
            a.Uniform4fv(p.height, 1, height.data());
        }
        a.BindBuffer(gl::ArrayBuffer, group.buffer.id);
        if (visibility > 0) {
            Instances(a, 0, group.count);
            continue;
        }
        int first = 0, count = 0;
        for (size_t j = 0; j < group.blocks.size(); ++j) {
            if (camera.Visibility(group.blocks[j], r.width, r.height) >= 0) {
                const int offset = static_cast<int>(j * BlockSize);
                if (!count)
                    first = offset;
                count += std::min(int(BlockSize), group.count - offset);
            } else if (count) {
                Instances(a, first, count);
                count = 0;
            }
        }
        if (count)
            Instances(a, first, count);
    }
}
void ConnectedRapids(Renderer &r, const Camera &camera) {
    if (r.scene.rapidRuns.empty())
        return;
    auto &a = r.api;
    const auto &p = r.stroke;
    a.UseProgram(p.id);
    const double dpi = std::min(camera.sx, camera.sy);
    StrokeConstants constants{{1, 0, 0, 0}, {0, 1, 0, 0}, {float(r.width), float(r.height), float(dpi), 2}};
    a.Uniform4fv(p.right, 1, constants.right.data());
    a.Uniform4fv(p.up, 1, constants.up.data());
    a.Uniform4fv(p.viewport, 1, constants.viewport.data());
    a.BindBuffer(gl::ArrayBuffer, r.connected);
    r.stream.clear();
    auto flush = [&] {
        if (r.stream.empty())
            return;
        a.BufferData(gl::ArrayBuffer, r.stream.size() * sizeof(Instance), r.stream.data(), gl::StreamDraw);
        Instances(a, 0, static_cast<int>(r.stream.size()));
        r.stream.clear();
    };
    for (const auto &[first, count] : r.scene.rapidRuns) {
        Point previous{};
        double phase = 0;
        bool started = false;
        ReduceRapid(r.scene.rapidPoints.data() + first, count, camera, [&](Point next) {
            if (started) {
                r.stream.push_back({float(previous[0]), float(previous[1]), float(std::fmod(phase, 7 * dpi)),
                                    float(next[0]), float(next[1]), 0});
                phase += std::hypot(next[0] - previous[0], next[1] - previous[1]);
                if (r.stream.size() == GroupSize)
                    flush();
            }
            previous = next;
            started = true;
        });
    }
    flush();
}
void SetCubeAtlas(Renderer &r, const unsigned char *rgba, int width, int height) {
    if (!viewcube::ValidAtlas(rgba, width, height))
        Fail("Invalid OpenGL view cube atlas", E_INVALIDARG);
    auto &a = r.api;
    if (!r.cube.id) {
        r.cube = Link(a, CubeVertex, CubeFragment);
        a.UseProgram(r.cube.id);
        a.Uniform1i(a.GetUniformLocation(r.cube.id, "atlas"), 0);
        a.GenVertexArrays(1, &r.cubeVao);
        a.BindVertexArray(r.cubeVao);
        a.GenBuffers(1, &r.cubeBuffer);
        a.BindBuffer(gl::ArrayBuffer, r.cubeBuffer);
        a.VertexAttribPointer(0, 2, GL_FLOAT, GL_FALSE, viewcube::VertexStride, nullptr);
        a.VertexAttribPointer(1, 2, GL_FLOAT, GL_FALSE, viewcube::VertexStride, reinterpret_cast<const void *>(2 * sizeof(float)));
        a.VertexAttribPointer(2, 4, GL_FLOAT, GL_FALSE, viewcube::VertexStride, reinterpret_cast<const void *>(4 * sizeof(float)));
        for (GLuint attr = 0; attr < 3; ++attr)
            a.EnableVertexAttribArray(attr);
        glGenTextures(1, &r.cubeAtlas);
    }
    glBindTexture(GL_TEXTURE_2D, r.cubeAtlas);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, gl::ClampToEdge);
    glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, gl::ClampToEdge);
    glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA8, width, height, 0, GL_RGBA, GL_UNSIGNED_BYTE, rgba);
    GlCheck("Upload OpenGL view cube atlas");
}
void SetCube(Renderer &r, const float *vertices, int count) {
    if (!viewcube::ValidVertices(vertices, count) || (count && !r.cubeAtlas))
        Fail("Invalid OpenGL view cube triangles or missing atlas", E_INVALIDARG);
    if (count) {
        r.api.BindBuffer(gl::ArrayBuffer, r.cubeBuffer);
        r.api.BufferData(gl::ArrayBuffer, std::ptrdiff_t(count) * viewcube::VertexStride, vertices, gl::StreamDraw);
        GlCheck("Upload OpenGL view cube triangles");
    }
    r.cubeCount = count;
}
void Draw(Renderer &r, const double *c) {
    if (!c || !(c[9] > 0 && c[12] > 0 && c[13] > 0) || r.width == 0)
        Fail("Invalid OpenGL camera or viewport", E_INVALIDARG);
    auto &a = r.api;
    Camera camera{c, r.width / c[12], r.height / c[13]};
    bool depth = c[17] != 0 && r.scene.cuts.count > 0;
    const Layer *cuts = &r.scene.cuts;
    if (!depth)
        for (const auto &level : r.scene.levels)
            if (level.tolerance * c[9] <= .025) {
                cuts = &level;
                break;
            }
    r.selectedCuts = cuts->count;
    glViewport(0, 0, r.width, r.height);
    glBindTexture(GL_TEXTURE_2D, 0);
    a.BindFramebuffer(gl::Framebuffer, r.fbo);
    a.BindVertexArray(r.vao);
    a.EnableVertexAttribArray(0);
    a.EnableVertexAttribArray(1);
    a.VertexAttribDivisor(0, 1);
    a.VertexAttribDivisor(1, 1);
    glClearColor(0, 0, 0, 0);
    glClear(GL_COLOR_BUFFER_BIT);
    a.BlendEquation(gl::Maximum);
    glEnable(GL_BLEND);
    if (depth) {
        if (!r.depthBuffer) {
            a.GenRenderbuffers(1, &r.depthBuffer);
            a.BindRenderbuffer(gl::Renderbuffer, r.depthBuffer);
            a.RenderbufferStorage(gl::Renderbuffer, gl::Depth32F, r.width, r.height);
            a.FramebufferRenderbuffer(gl::Framebuffer, gl::DepthAttachment, gl::Renderbuffer, r.depthBuffer);
            if (a.CheckFramebufferStatus(gl::Framebuffer) != gl::FramebufferComplete)
                Fail("OpenGL cut depth buffer is incomplete");
        }
        const DepthRange range(*cuts, camera, r.width, r.height);
        glEnable(GL_DEPTH_TEST);
        glDepthMask(GL_TRUE);
        glClearDepth(0);
        glClear(GL_DEPTH_BUFFER_BIT);
        glDepthFunc(GL_GEQUAL);
        glColorMask(GL_FALSE, GL_FALSE, GL_FALSE, GL_FALSE);
        DrawLayer(r, *cuts, false, camera, &range);
        glDepthMask(GL_FALSE);
        glDepthFunc(GL_EQUAL);
        glColorMask(GL_TRUE, GL_TRUE, GL_TRUE, GL_TRUE);
        DrawLayer(r, *cuts, false, camera, &range);
        glDisable(GL_DEPTH_TEST);
        glDepthMask(GL_TRUE);
    } else
        DrawLayer(r, *cuts, false, camera);
    if (c[14] != 0) {
        DrawLayer(r, r.scene.rapids, true, camera);
        ConnectedRapids(r, camera);
    }
    glDisable(GL_BLEND);
    a.BindFramebuffer(gl::Framebuffer, 0);
    glBindTexture(GL_TEXTURE_2D, r.mask);
    a.UseProgram(r.composite.id);
    CompositeConstants comp;
    comp.units = {float(1 / camera.sx), float(1 / camera.sy), float(std::min(camera.sx, camera.sy)), 0};
    if (c[15] != 0)
        ProjectGrid(comp, camera, r.scene.floor);
    a.Uniform4fv(r.composite.units, 1, comp.units.data());
    a.Uniform1i(r.composite.heightColor, depth);
    for (int i = 0; i < 2; ++i) {
        a.Uniform4fv(r.composite.grid[i], 1, comp.grid[i].data());
        a.Uniform4fv(r.composite.slots[i], 1, comp.slots[i].data());
    }
    glDrawArrays(GL_TRIANGLES, 0, 3);
    if (r.cubeCount) {
        a.UseProgram(r.cube.id);
        a.BindVertexArray(r.cubeVao);
        glBindTexture(GL_TEXTURE_2D, r.cubeAtlas);
        a.BlendEquation(gl::Add);
        glBlendFunc(GL_ONE, GL_ONE_MINUS_SRC_ALPHA);
        glEnable(GL_BLEND);
        glDrawArrays(GL_TRIANGLES, 0, r.cubeCount);
        glDisable(GL_BLEND);
    }
    GlCheck("Draw OpenGL toolpath");
}
} // namespace

HRESULT __cdecl Mb11_Create(HWND hwnd, void **out) {
    if (out)
        *out = nullptr;
    return Guard([&] {
        if (!out || !IsWindow(hwnd))
            Fail("Invalid OpenGL host", E_INVALIDARG);
        auto r = std::make_unique<Renderer>();
        OpenContext(*r, hwnd);
        RECT rc{};
        if (!GetClientRect(hwnd, &rc))
            WindowsFailure("Get OpenGL viewport dimensions");
        Resize(*r, std::max<LONG>(rc.right, 1), std::max<LONG>(rc.bottom, 1));
        *out = r.release();
    });
}
HRESULT __cdecl Mb11_Upload(void *p, const double *s, int n) {
    return Guard([&] { Upload(Get(p), s, n); });
}
HRESULT __cdecl Mb11_AddCutLevel(void *p, const double *ends, int count, double tolerance) {
    return Guard([&] {
        auto &r = Get(p);
        if (!ends || count <= 0 || !(tolerance >= 0) || !std::isfinite(tolerance))
            Fail("Invalid OpenGL cut level", E_INVALIDARG);
        Layer layer;
        layer.tolerance = tolerance;
        Builder builder{r.api, layer, {}};
        for (int i = 0; i < count; ++i)
            builder.Add(ends + size_t(i) * 6);
        builder.Flush();
        auto at = std::lower_bound(r.scene.levels.begin(), r.scene.levels.end(), tolerance,
                                   [](const Layer &existing, double tol) { return existing.tolerance > tol; });
        r.scene.levels.insert(at, std::move(layer));
    });
}
HRESULT __cdecl Mb11_Resize(void *p, int width, int height) {
    return Guard([&] { Resize(Get(p), width, height); });
}
HRESULT __cdecl Mb11_SetCubeAtlas(void *p, const unsigned char *rgba, int width, int height) {
    return Guard([&] { SetCubeAtlas(Get(p), rgba, width, height); });
}
HRESULT __cdecl Mb11_SetCube(void *p, const float *vertices, int count) {
    return Guard([&] { SetCube(Get(p), vertices, count); });
}
HANDLE __cdecl Mb11_FrameLatency(void *) {
    return nullptr;
}
HRESULT __cdecl Mb11_Draw(void *p, const double *camera, int) {
    return Guard([&] { Draw(Get(p), camera); });
}
HRESULT __cdecl Mb11_Present(void *p) {
    return Guard([&] {
        if (!SwapBuffers(Get(p).dc))
            WindowsFailure("Present OpenGL viewport");
    });
}
int __cdecl Mb11_SelectedCuts(void *p) {
    return p ? static_cast<Renderer *>(p)->selectedCuts : 0;
}
const char *__cdecl Mb11_LastError() {
    return lastError;
}
void __cdecl Mb11_Destroy(void *p) {
    delete static_cast<Renderer *>(p);
}
