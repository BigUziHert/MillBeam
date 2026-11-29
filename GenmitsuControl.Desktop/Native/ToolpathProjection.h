#pragma once
#include <algorithm>
#include <array>
#include <cfloat>
#include <cmath>
#include <cstdint>
#include <utility>

namespace toolpath {
using Vec = std::array<double, 3>;
using Float4 = std::array<float, 4>;
struct Bounds {
    Vec lo{DBL_MAX, DBL_MAX, DBL_MAX}, hi{-DBL_MAX, -DBL_MAX, -DBL_MAX};
    void Add(const double *p) {
        for (size_t i = 0; i < 3; ++i) {
            lo[i] = std::min(lo[i], p[i]);
            hi[i] = std::max(hi[i], p[i]);
        }
    }
    Vec Center() const { return {(lo[0] + hi[0]) * .5, (lo[1] + hi[1]) * .5, (lo[2] + hi[2]) * .5}; }
};
constexpr size_t GroupSize = 16384, BlockSize = 512;
struct StrokeConstants {
    Float4 right{}, up{}, viewport{};
};
struct CompositeConstants {
    Float4 units{}, grid[2]{}, slots[2]{};
};
inline double DotDelta(const Vec &p, const double *center, const double *axis) {
    return (p[0] - center[0]) * axis[0] + (p[1] - center[1]) * axis[1] + (p[2] - center[2]) * axis[2];
}
struct Camera {
    const double *c;
    double sx, sy;
    double X(const Vec &p) const { return (c[12] * .5 + c[10] + DotDelta(p, c, c + 3) * c[9]) * sx; }
    double Y(const Vec &p) const { return (c[13] * .5 + c[11] - DotDelta(p, c, c + 6) * c[9]) * sy; }
    int Visibility(const Bounds &b, int w, int h) const {
        const Vec center = b.Center();
        const double x = X(center), y = Y(center);
        double rx = 0, ry = 0;
        for (size_t k = 0; k < 3; ++k) {
            const double extent = (b.hi[k] - b.lo[k]) * .5;
            rx += std::abs(c[3 + k]) * extent;
            ry += std::abs(c[6 + k]) * extent;
        }
        rx *= c[9] * sx;
        ry *= c[9] * sy;
        const double m = 3 + std::min(sx, sy);
        if (x + rx < -m || x - rx > w + m || y + ry < -m || y - ry > h + m)
            return -1;
        return x - rx >= -m && x + rx <= w + m && y - ry >= -m && y + ry <= h + m ? 1 : 0;
    }
};
using Point = std::array<double, 2>;
constexpr size_t ReducerCapacity = 512;
// Same 512-point, two-stage projected reducer as the production RapidLayer.
// Accumulated dash length includes the portions wholly outside the viewport.
template <class Emit> void ReduceRapid(const Vec *points, size_t count, const Camera &camera, Emit emit) {
    std::array<Point, ReducerCapacity> pending;
    const double tolerance = .325 * std::min(camera.sx, camera.sy), limit = tolerance * tolerance;
    size_t used = 0;
    auto squared = [](double x, double y) { return x * x + y * y; };
    auto flush = [&] {
        if (used <= 1)
            return;
        std::array<bool, ReducerCapacity> keep{};
        std::array<std::pair<size_t, size_t>, ReducerCapacity> stack;
        size_t depth = 0;
        stack[depth++] = {0, used - 1};
        keep[used - 1] = true;
        while (depth) {
            auto [lo, hi] = stack[--depth];
            double largest = limit;
            const double dx = pending[hi][0] - pending[lo][0], dy = pending[hi][1] - pending[lo][1];
            const double lengthSq = squared(dx, dy);
            size_t furthest = lo;
            for (size_t j = lo + 1; j < hi; ++j) {
                const double x = pending[j][0] - pending[lo][0], y = pending[j][1] - pending[lo][1];
                const double t = lengthSq > 0 ? std::clamp((x * dx + y * dy) / lengthSq, 0., 1.) : 0.;
                const double distance = squared(x - dx * t, y - dy * t);
                if (distance > largest) {
                    largest = distance;
                    furthest = j;
                }
            }
            if (furthest != lo) {
                keep[furthest] = true;
                stack[depth++] = {lo, furthest};
                stack[depth++] = {furthest, hi};
            }
        }
        for (size_t j = 1; j < used; ++j)
            if (keep[j])
                emit(pending[j]);
        pending[0] = pending[used - 1];
        used = 1;
    };
    Point last{camera.X(points[0]), camera.Y(points[0])};
    pending[used++] = last;
    emit(last);
    for (size_t i = 1; i < count; ++i) {
        last = {camera.X(points[i]), camera.Y(points[i])};
        if (squared(last[0] - pending[used - 1][0], last[1] - pending[used - 1][1]) <= limit)
            continue;
        pending[used++] = last;
        if (used == ReducerCapacity)
            flush();
    }
    if (pending[used - 1] != last)
        pending[used++] = last;
    flush();
}
inline void ProjectGrid(CompositeConstants &data, const Camera &camera, double floor) {
    const double *c = camera.c;
    const double dx = c[4] * c[8] - c[5] * c[7], dy = c[5] * c[6] - c[3] * c[8], dz = c[3] * c[7] - c[4] * c[6];
    int u = 0, v = 1;
    if (std::abs(dz) < .15) {
        v = 2;
        if (std::abs(dx) > std::abs(dy))
            u = 1;
        floor = 0;
    }
    const Vec origin{0, 0, floor};
    const double x = camera.X(origin) / camera.sx, y = camera.Y(origin) / camera.sy;
    const double determinant = std::abs(c[3 + u] * c[6 + v] - c[3 + v] * c[6 + u]) * c[9] * c[9];
    if (!std::isfinite(determinant) || determinant < 1e-24)
        return;
    const double desired = std::max(40., std::hypot(c[12], c[13]) / 85);
    const int axes[] = {u, v};
    for (int i = 0; i < 2; ++i) {
        const double ax = c[3 + axes[i]] * c[9], ay = -c[6 + axes[i]] * c[9];
        const double length = std::hypot(ax, ay), nx = -ay / length, ny = ax / length;
        const double axis = x * nx + y * ny, separation = determinant / length;
        const double units = c[16] != 0 ? 25.4 : 1.;
        const double ideal = desired / separation,
                     decade = units * std::pow(10., std::floor(std::log10(ideal / units)));
        const double fraction = ideal / decade;
        const int fine = fraction < 2 ? 1 : fraction < 5 ? 2 : 5, coarse = fraction < 2 ? 2 : fraction < 5 ? 5 : 10;
        const int slots = fraction < 2 ? 2 : 10;
        const double step = decade * separation;
        const double blend =
            std::clamp(std::nearbyint(16 * std::log(fraction / fine) / std::log(double(coarse) / fine)), 0., 16.) / 16;
        data.grid[i] = {float(nx), float(ny), float(std::remainder(axis, slots * step)), float(step)};
        data.slots[i] = {float(fine), float(coarse), float(blend), float(axis)};
    }
    data.units[3] = 1;
}
struct DepthRange {
    Vec forward{};
    double nearDepth = -DBL_MAX, farDepth = DBL_MAX, minZ = DBL_MAX, maxZ = -DBL_MAX, scale = 0, mid = 0;
    template <class Layer> DepthRange(const Layer &layer, const Camera &camera, int w, int h) {
        const double *c = camera.c;
        forward = {c[4] * c[8] - c[5] * c[7], c[5] * c[6] - c[3] * c[8], c[3] * c[7] - c[4] * c[6]};
        for (const auto &group : layer.groups) {
            minZ = std::min(minZ, group.bounds.lo[2]);
            maxZ = std::max(maxZ, group.bounds.hi[2]);
            if (camera.Visibility(group.bounds, w, h) < 0)
                continue;
            double center = DotDelta(group.origin, c, forward.data()), span = 0;
            for (size_t j = 0; j < 3; ++j)
                span += std::abs(forward[j]) * (group.bounds.hi[j] - group.bounds.lo[j]) * .5;
            nearDepth = std::max(nearDepth, center + span);
            farDepth = std::min(farDepth, center - span);
        }
        if (nearDepth > farDepth) {
            scale = .98 / (nearDepth - farDepth);
            mid = farDepth + (nearDepth - farDepth) * .5;
        }
    }
    std::pair<Float4, Float4> GetConstants(const Vec &origin, const Camera &camera) const {
        const double heightScale = maxZ > minZ ? 1. / (maxZ - minZ) : 0.;
        Float4 axis{float(forward[0] * scale), float(forward[1] * scale), float(forward[2] * scale),
                    float(.5 + (DotDelta(origin, camera.c, forward.data()) - mid) * scale)};
        Float4 height{float(heightScale), heightScale ? float((origin[2] - minZ) * heightScale) : 1.f, 0, 0};
        return {axis, height};
    }
};
} // namespace toolpath