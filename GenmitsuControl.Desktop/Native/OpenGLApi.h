#pragma once
#include <windows.h>
#include <GL/gl.h>
#include <cstddef>
#include <cstdint>

// The Windows SDK exports OpenGL 1.1. Newer entry points belong to the
// active adapter's driver, so keep its function table with the WGL context.
struct OpenGLApi {
    template <class T> static T Address(const char *name) {
        const auto address = wglGetProcAddress(name);
        const auto value = reinterpret_cast<std::intptr_t>(address);
        return value >= -1 && value <= 3 ? nullptr : reinterpret_cast<T>(address);
    }
#define GL33_PROCS(F)                                                                                                  \
    F(GLuint, CreateShader, GLenum)                                                                                    \
    F(void, ShaderSource, GLuint, GLsizei, const char *const *, const GLint *)                                         \
    F(void, CompileShader, GLuint)                                                                                     \
    F(void, GetShaderiv, GLuint, GLenum, GLint *)                                                                      \
    F(void, GetShaderInfoLog, GLuint, GLsizei, GLsizei *, char *)                                                      \
    F(void, DeleteShader, GLuint)                                                                                      \
    F(GLuint, CreateProgram, void)                                                                                     \
    F(void, AttachShader, GLuint, GLuint)                                                                              \
    F(void, LinkProgram, GLuint)                                                                                       \
    F(void, GetProgramiv, GLuint, GLenum, GLint *)                                                                     \
    F(void, GetProgramInfoLog, GLuint, GLsizei, GLsizei *, char *)                                                     \
    F(void, DeleteProgram, GLuint)                                                                                     \
    F(void, UseProgram, GLuint)                                                                                        \
    F(GLint, GetUniformLocation, GLuint, const char *)                                                                 \
    F(void, Uniform1i, GLint, GLint)                                                                                   \
    F(void, Uniform4fv, GLint, GLsizei, const GLfloat *)                                                               \
    F(void, Uniform4uiv, GLint, GLsizei, const GLuint *)                                                               \
    F(void, GenVertexArrays, GLsizei, GLuint *)                                                                        \
    F(void, DeleteVertexArrays, GLsizei, const GLuint *)                                                               \
    F(void, BindVertexArray, GLuint)                                                                                   \
    F(void, GenBuffers, GLsizei, GLuint *)                                                                             \
    F(void, DeleteBuffers, GLsizei, const GLuint *)                                                                    \
    F(void, BindBuffer, GLenum, GLuint)                                                                                \
    F(void, BufferData, GLenum, std::ptrdiff_t, const void *, GLenum)                                                  \
    F(void, EnableVertexAttribArray, GLuint)                                                                           \
    F(void, VertexAttribPointer, GLuint, GLint, GLenum, GLboolean, GLsizei, const void *)                              \
    F(void, VertexAttribDivisor, GLuint, GLuint)                                                                       \
    F(void, DrawArraysInstanced, GLenum, GLint, GLsizei, GLsizei)                                                      \
    F(void, GenFramebuffers, GLsizei, GLuint *)                                                                        \
    F(void, BindFramebuffer, GLenum, GLuint)                                                                           \
    F(void, DeleteFramebuffers, GLsizei, const GLuint *)                                                               \
    F(void, FramebufferTexture2D, GLenum, GLenum, GLenum, GLuint, GLint)                                               \
    F(GLenum, CheckFramebufferStatus, GLenum)                                                                          \
    F(void, GenRenderbuffers, GLsizei, GLuint *)                                                                       \
    F(void, BindRenderbuffer, GLenum, GLuint)                                                                          \
    F(void, RenderbufferStorage, GLenum, GLenum, GLsizei, GLsizei)                                                     \
    F(void, FramebufferRenderbuffer, GLenum, GLenum, GLenum, GLuint)                                                   \
    F(void, DeleteRenderbuffers, GLsizei, const GLuint *)                                                              \
    F(void, BlendEquation, GLenum)
#define DECLARE_GL(ret, name, ...) ret(APIENTRY *name)(__VA_ARGS__) = nullptr;
    GL33_PROCS(DECLARE_GL)
#undef DECLARE_GL
    const char *Load() {
#define LOAD_GL(ret, name, ...)                                                                                        \
    if (!(name = Address<decltype(name)>("gl" #name)))                                                                 \
        return "gl" #name;
        GL33_PROCS(LOAD_GL)
#undef LOAD_GL
        return nullptr;
    }
#undef GL33_PROCS
};

namespace gl {
constexpr GLenum VertexShader = 0x8B31, FragmentShader = 0x8B30, CompileStatus = 0x8B81, LinkStatus = 0x8B82;
constexpr GLenum ArrayBuffer = 0x8892, StaticDraw = 0x88E4, StreamDraw = 0x88E0;
constexpr GLenum Framebuffer = 0x8D40, Renderbuffer = 0x8D41, ColorAttachment = 0x8CE0, DepthAttachment = 0x8D00;
constexpr GLenum FramebufferComplete = 0x8CD5, Depth32F = 0x8CAC, Maximum = 0x8008;
constexpr GLenum Add = 0x8006, ClampToEdge = 0x812F;
constexpr GLenum ContextProfileMask = 0x9126, CoreProfile = 1;
} // namespace gl
