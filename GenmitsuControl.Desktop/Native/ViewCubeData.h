#pragma once

namespace viewcube {
// The managed atlas contains the six face orientations and the screen-aligned controls.
constexpr int MaxAtlasSize = 4096;
constexpr int MaxVertices = 16383;
constexpr unsigned VertexStride = 8 * sizeof(float);
inline bool ValidAtlas(const unsigned char *rgba, int width, int height) {
    return rgba && width > 0 && height > 0 && width <= MaxAtlasSize && height <= MaxAtlasSize;
}
inline bool ValidVertices(const float *vertices, int count) {
    return count >= 0 && count <= MaxVertices && count % 3 == 0 && (count == 0 || vertices);
}
}
