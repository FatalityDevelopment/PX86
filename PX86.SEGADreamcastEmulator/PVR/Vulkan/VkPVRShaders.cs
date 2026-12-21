namespace PX86.SEGADreamcastEmulator.PVR
{
    // PVR ISP/TSP on the GPU. Coordinates are native frame pixels (the viewport
    // scales them); textures are decoded from the GPU copy of texture memory, and
    // the finished frame is written back into it in the FB_W pixel format.
    internal static class PVRRasterShaders
    {
        // How far below 1 the largest 1/w is stored; a power of two, so it changes no mantissa.
        public const float DepthScale = 5.421010862427522e-20f;     // 2^-64

        // Depth is 1/w and compares by the upper 24 bits of its float. Stored as that float,
        // scaled; or, where the device has no float depth, as those bits' position in [0, 1).
        private const string StoreDepth = """
layout(constant_id = 0) const bool floatDepth = true;
const float depthScale = 5.421010862427522e-20;
float storeDepth(float d) {
    if (!(d > 0.0)) return 0.0;
    uint bits = floatBitsToUint(d);
    return floatDepth ? min(1.0, uintBitsToFloat(bits & 0xFFFFFF00u) * depthScale) : float(bits >> 8) / 8388608.0;
}
""";

        public const string Vertex = """
#version 450
layout(std430, binding=1) readonly buffer Geometry { uint w[]; } g;
layout(push_constant) uniform Frame {
    vec2 size; float scale; uint volumeStart; uint volumeCount; uint faceStart;
    uint cornerStart, polyStart, alternateStart;
} frame;
""" + StoreDepth + """
layout(location=0) out vec2 uv;
layout(location=1) out vec4 baseColor;
layout(location=2) out vec4 offsetColor;
layout(location=3) flat out uvec4 words;
layout(location=4) noperspective out float depthValue;
layout(location=5) noperspective out float invW;
layout(location=6) flat out uvec4 clipTexture;
float f(uint i) { return uintBitsToFloat(g.w[i]); }
void main() {
    uint corner = frame.cornerStart + uint(gl_VertexIndex) * 3u;
    uint v = g.w[corner], c = g.w[corner + 1u], p = frame.polyStart + g.w[corner + 2u] * 8u;
    words = uvec4(g.w[p], g.w[p + 1u], g.w[p + 2u], g.w[p + 3u]);
    clipTexture = uvec4(g.w[p + 4u], g.w[p + 5u], g.w[p + 6u], frame.scale > 1.0 ? g.w[p + 7u] : 0u);
    uint at = v * 13u;
    float x = f(at), y = f(at + 1u), z = f(at + 2u);
    invW = z;
    depthValue = (words.w & 0x1000u) != 0u ? f(p + 6u) : z;
    // Z is 1/w: w = 1/z gives perspective-correct varyings. The rasterizer's depth is never
    // below the one the fragment shader stores, so hidden fragments can be rejected unshaded.
    float w = 1.0 / z;
    vec2 ndc = vec2(x, y) / frame.size * 2.0 - 1.0;
    float bound = floatDepth ? min(1.0, max(depthValue, 0.0) * depthScale * 1.001953125) : 1.0;
    gl_Position = vec4(ndc * w, bound * w, w);
    uint colors = c * 13u + 5u;
    if ((words.w & 0x2000u) != 0u) {
        at = frame.alternateStart + v * 10u;
        uv = vec2(f(at), f(at + 1u));
        colors = frame.alternateStart + c * 10u + 2u;
    } else uv = vec2(f(at + 3u), f(at + 4u));
    baseColor = vec4(f(colors + 1u), f(colors + 2u), f(colors + 3u), f(colors));
    offsetColor = vec4(f(colors + 5u), f(colors + 6u), f(colors + 7u), f(colors + 4u));
}
""";

        // Guest texture memory as colors.
        private const string TextureSource = """
uint reg(uint a) { return mem.words[(0x800000u + a) >> 2]; }
uint vbyte(uint o) { o &= 0x7fffffu; return (mem.words[o >> 2] >> ((o & 3u) * 8u)) & 255u; }
uint vhalf(uint o) { o &= 0x7ffffeu; return (mem.words[o >> 2] >> ((o & 2u) * 8u)) & 0xffffu; }

uint spread(uint v) {
    v = (v | (v << 8)) & 0x00FF00FFu;
    v = (v | (v << 4)) & 0x0F0F0F0Fu;
    v = (v | (v << 2)) & 0x33333333u;
    v = (v | (v << 1)) & 0x55555555u;
    return v;
}
// Morton order: V in the even bits, U in the odd bits; rectangles are squares of
// the short side laid along the long side.
uint twiddle(uint x, uint y, uint w, uint h) {
    uint s = min(w, h);
    uint block = w > h ? x / s : y / s;
    uint m = s - 1u;
    return block * s * s + (spread(y & m) | (spread(x & m) << 1));
}

uint e5(uint v) { v &= 31u; return (v << 3) | (v >> 2); }
uint e6(uint v) { v &= 63u; return (v << 2) | (v >> 4); }
uint e4(uint v) { v &= 15u; return (v << 4) | v; }
uint c1555(uint c) { return ((c & 0x8000u) != 0u ? 0xFF000000u : 0u) | (e5(c >> 10) << 16) | (e5(c >> 5) << 8) | e5(c); }
uint c565(uint c) { return 0xFF000000u | (e5(c >> 11) << 16) | (e6(c >> 5) << 8) | e5(c); }
uint c4444(uint c) { return (e4(c >> 12) << 24) | (e4(c >> 8) << 16) | (e4(c >> 4) << 8) | e4(c); }
uint decode16(uint format, uint c) { return format == 1u ? c565(c) : format == 2u ? c4444(c) : c1555(c); }
uint paletteColor(uint index) {
    uint entry = reg(0x1000u + (index & 1023u) * 4u);
    uint f = reg(0x108u) & 3u;
    return f == 0u ? c1555(entry & 0xffffu) : f == 1u ? c565(entry & 0xffffu) : f == 2u ? c4444(entry & 0xffffu) : entry;
}
vec4 argb(uint c) { return vec4((c >> 16) & 255u, (c >> 8) & 255u, c & 255u, c >> 24) / 255.0; }

const uint MIP16[11] = uint[](0x6u, 0x8u, 0x10u, 0x30u, 0xB0u, 0x2B0u, 0xAB0u, 0x2AB0u, 0xAAB0u, 0x2AAB0u, 0xAAAB0u);
const uint MIPVQ[11] = uint[](0x0u, 0x1u, 0x2u, 0x6u, 0x16u, 0x56u, 0x156u, 0x556u, 0x1556u, 0x5556u, 0x15556u);

uint texAddress, texIndices, texWidth, texHeight, texStride, texFormat, texPalette;
bool texTwiddled, texVQ;

void setupTexture(uint tsp, uint tcw) {
    uint logW = 3u + ((tsp >> 3) & 7u);
    texWidth = 8u << ((tsp >> 3) & 7u);
    texHeight = 8u << (tsp & 7u);
    texFormat = (tcw >> 27) & 7u;
    texVQ = (tcw & 0x40000000u) != 0u;
    bool mip = (tcw & 0x80000000u) != 0u;
    bool palette = texFormat == 5u || texFormat == 6u;
    texTwiddled = palette || (tcw & 0x04000000u) == 0u;
    uint selector = (tcw >> 21) & 0x3Fu;
    texPalette = texFormat == 5u ? selector << 4 : (selector >> 4) << 8;
    texStride = texWidth;
    if (!palette && !texTwiddled && (tcw & 0x02000000u) != 0u) texStride = (reg(0xE4u) & 31u) * 32u;
    texAddress = (tcw & 0x1FFFFFu) << 3;
    texIndices = texAddress + 2048u;
    if (mip && texTwiddled) {
        uint l = min(logW, 10u);
        if (texVQ) texIndices += MIPVQ[l];
        else if (texFormat == 6u) texAddress += MIP16[l] >> 1;
        else if (texFormat == 5u) texAddress += MIP16[l] >> 2;
        else texAddress += MIP16[l];
    }
}

uint yuv(uint y, uint u, uint v) {
    float fu = float(u) - 128.0, fv = float(v) - 128.0, fy = float(y);
    int r = int(fy + 1.375 * fv), g = int(fy - 0.34375 * fu - 0.6875 * fv), b = int(fy + 1.71875 * fu);
    return 0xFF000000u | (uint(clamp(r, 0, 255)) << 16) | (uint(clamp(g, 0, 255)) << 8) | uint(clamp(b, 0, 255));
}

// The 16 bits of a direct-color texel.
uint texel16(uint x, uint y) {
    if (texVQ) {
        uint index = vbyte(texIndices + twiddle(x >> 1, y >> 1, max(1u, texWidth >> 1), max(1u, texHeight >> 1)));
        return vhalf(texAddress + index * 8u + (((x & 1u) << 1) | (y & 1u)) * 2u);
    }
    uint i = texTwiddled ? twiddle(x, y, texWidth, texHeight) : y * texStride + x;
    return vhalf(texAddress + i * 2u);
}

// Bump texels store elevation S and azimuth R. The endpoint 255 denotes
// the full angle. Keep the normal independent of the polygon's light.
uint bumpNormal(uint sr) {
    uvec2 angles = uvec2(sr >> 8, sr & 255u);
    angles += uvec2(equal(angles, uvec2(255u)));
    float s = float(angles.x) * (1.57079632679 / 256.0);
    float r = float(angles.y) * (6.28318530718 / 256.0);
    return packSnorm4x8(vec4(cos(s) * cos(r), sin(s), cos(s) * sin(r), 0.0));
}

uint texel(uint x, uint y) {
    if (texFormat == 4u) return bumpNormal(texel16(x, y));
    if (texVQ) return (texFormat == 5u || texFormat == 6u) ? 0xFF808080u : decode16(texFormat, texel16(x, y));
    if (texFormat == 5u) {
        uint i = twiddle(x, y, texWidth, texHeight);
        uint nib = (vbyte(texAddress + (i >> 1)) >> ((i & 1u) * 4u)) & 15u;
        return paletteColor(texPalette + nib);
    }
    if (texFormat == 6u) {
        uint i = twiddle(x, y, texWidth, texHeight);
        return paletteColor(texPalette + vbyte(texAddress + i));
    }
    if (texFormat == 3u) {
        uint even = x & ~1u;
        uint i0 = texTwiddled ? twiddle(even, y, texWidth, texHeight) : y * texStride + even;
        uint i1 = texTwiddled ? twiddle(even + 1u, y, texWidth, texHeight) : i0 + 1u;
        uint w0 = vhalf(texAddress + i0 * 2u), w1 = vhalf(texAddress + i1 * 2u);
        return yuv((x & 1u) == 0u ? w0 >> 8 : w1 >> 8, w0 & 255u, w1 & 255u);
    }
    return decode16(texFormat, texel16(x, y));
}
""";

        public const string Fragment = """
#version 450
layout(std430, binding=0) readonly buffer Memory { uint words[]; } mem;
layout(std430, binding=1) readonly buffer Vertices { float v[]; } vb;
layout(std430, binding=2) readonly buffer Heap { uint texels[]; } heap;
layout(push_constant) uniform Frame {
    vec2 size; float scale; uint volumeStart; uint volumeCount; uint faceStart;
    uint cornerStart, polyStart, alternateStart;
} frame;
""" + StoreDepth + """
layout(location=0) in vec2 uv;
layout(location=1) in vec4 baseColor;
layout(location=2) in vec4 offsetColor;
layout(location=3) flat in uvec4 words;
layout(location=4) noperspective in float depthValue;
layout(location=5) noperspective in float invW;
layout(location=6) flat in uvec4 clipTexture;
layout(location=0) out vec4 outColor;
layout(constant_id = 1) const bool opaqueOnly = false;
layout(depth_less) out float gl_FragDepth;

""" + TextureSource + """
// A bump polygon uses offset ARGB as K1, K2, K3, Q. Evaluate brightness
// per texel before filtering so azimuth wrap does not reverse the normal.
vec3 bumpLight;

// A texel of the decoded copy, or of guest memory where the texture has none.
vec4 fetch(uint x, uint y) {
    uint base = clipTexture.y;
    uint i = y * texWidth + x;
    if (texFormat == 4u) {
        uint packedNormal = base == 0u ? texel(x, y) : heap.texels[base + i];
        float alpha = offsetColor.a + dot(bumpLight, unpackSnorm4x8(packedNormal).xyz);
        return vec4(1.0, 1.0, 1.0, clamp(alpha, 0.0, 1.0));
    }
    if (base == 0u) return argb(texel(x, y));
    if (texFormat == 3u || texFormat == 5u || texFormat == 6u) return argb(heap.texels[base + i]);
    return argb(decode16(texFormat, (heap.texels[base + (i >> 1)] >> ((i & 1u) * 16u)) & 0xffffu));
}

int wrapCoord(int c, int size, bool clampIt, bool flip) {
    if (clampIt) return clamp(c, 0, size - 1);
    if (flip) {
        int period = size * 2;
        c = c % period; if (c < 0) c += period;
        return c < size ? c : period - 1 - c;
    }
    c = c % size;
    return c < 0 ? c + size : c;
}

vec4 sampleTexture(uint tsp, vec2 st) {
    bool flipU = (tsp & 0x00040000u) != 0u, flipV = (tsp & 0x00020000u) != 0u;
    bool clampU = (tsp & 0x00010000u) != 0u, clampV = (tsp & 0x00008000u) != 0u;
    int w = int(texWidth), h = int(texHeight);
    vec2 p = st * vec2(w, h);
    if (((tsp >> 13) & 3u) == 0u) {
        ivec2 q = ivec2(floor(p));
        return fetch(uint(wrapCoord(q.x, w, clampU, flipU)), uint(wrapCoord(q.y, h, clampV, flipV)));
    }
    // Keep upscaled 1:1 sprites and glyphs inside their first and last texel centers.
    if (clipTexture.w != 0u) {
        vec2 lo = vec2(clipTexture.z & 65535u, clipTexture.z >> 16);
        vec2 hi = vec2(clipTexture.w & 65535u, clipTexture.w >> 16);
        p = clamp(p, lo + 0.5, hi - 0.5);
    }
    p -= 0.5;
    ivec2 b = ivec2(floor(p));
    vec2 f = p - vec2(b);
    uint xa = uint(wrapCoord(b.x, w, clampU, flipU)), xb = uint(wrapCoord(b.x + 1, w, clampU, flipU));
    uint ya = uint(wrapCoord(b.y, h, clampV, flipV)), yb = uint(wrapCoord(b.y + 1, h, clampV, flipV));
    return mix(mix(fetch(xa, ya), fetch(xb, ya), f.x),
               mix(fetch(xa, yb), fetch(xb, yb), f.x), f.y);
}

// Fog: 0/3 look-up table on 1/w, 1 per-vertex (offset alpha).
void applyFog(uint mode, float z, float vertexFog, inout vec4 c) {
    float factor;
    uint color;
    if (mode == 1u) {
        factor = vertexFog;
        color = reg(0xB4u);
    } else {
        uint density = reg(0xB8u);
        float scale = float((density >> 8) & 255u) / 128.0 * exp2(float(int(density << 24) >> 24));
        float w = z > 0.0 ? 1.0 / z : 0.0;
        float fz = clamp(w * scale, 1.0, 255.9999);
        float e = floor(log2(fz));
        float m = fz * 16.0 / exp2(e) - 16.0;
        int idx = clamp(int(floor(m)) + int(e) * 16, 0, 127);
        uint entry = reg(0x200u + uint(idx) * 4u);
        float hi = float((entry >> 8) & 255u) / 255.0, lo = float(entry & 255u) / 255.0;
        factor = mix(hi, lo, m - floor(m));
        color = reg(0xB0u);
    }
    vec3 fc = vec3((color >> 16) & 255u, (color >> 8) & 255u, color & 255u) / 255.0;
    if (mode == 3u) { c = vec4(fc, factor); return; }
    c.rgb = mix(c.rgb, fc, factor);
}

// User tile clip: mode 2 keeps the tiles inside the rectangle, 3 those outside.
bool clipped(uint clip, vec2 p) {
    uint mode = (clip >> 24) & 3u;
    if (mode < 2u) return false;
    uvec2 tile = uvec2(p) / 32u;
    bool inside = tile.x >= (clip & 63u) && tile.y >= ((clip >> 6) & 63u) &&
                  tile.x <= ((clip >> 12) & 63u) && tile.y <= ((clip >> 18) & 63u);
    return inside != (mode == 2u);
}

// Translucent modifier volumes at this fragment: parity of each volume's faces
// in front of it (1/w larger), resolved as inclusion or exclusion. A volume whose
// screen bounds miss the fragment has no faces in front of it.
bool insideVolumes(vec2 p, float z) {
    for (uint v = 0u; v < frame.volumeCount; v++) {
        uint h = frame.volumeStart + v * 8u;
        uint end = floatBitsToUint(vb.v[h + 6u]);
        bool parity = false;
        if (p.x >= vb.v[h] && p.y >= vb.v[h + 1u] && p.x <= vb.v[h + 2u] && p.y <= vb.v[h + 3u]) {
            uint first = floatBitsToUint(vb.v[h + 4u]), count = floatBitsToUint(vb.v[h + 5u]);
            for (uint i = 0u; i < count; i++) {
                uint o = frame.faceStart + (first + i) * 12u;
                vec3 a = vec3(vb.v[o], vb.v[o + 1u], vb.v[o + 2u]);
                vec3 b = vec3(vb.v[o + 3u], vb.v[o + 4u], vb.v[o + 5u]);
                vec3 c = vec3(vb.v[o + 6u], vb.v[o + 7u], vb.v[o + 8u]);
                float area = (b.x - a.x) * (c.y - a.y) - (c.x - a.x) * (b.y - a.y);
                if (area == 0.0 || clipped(floatBitsToUint(vb.v[o + 9u]), p)) continue;
                float w1 = ((p.x - a.x) * (c.y - a.y) - (c.x - a.x) * (p.y - a.y)) / area;
                float w2 = ((b.x - a.x) * (p.y - a.y) - (p.x - a.x) * (b.y - a.y)) / area;
                float w0 = 1.0 - w1 - w2;
                if (w0 >= 0.0 && w1 >= 0.0 && w2 >= 0.0 && w0 * a.z + w1 * b.z + w2 * c.z > z) parity = !parity;
            }
        }
        if (end == 1u ? parity : !parity) return true;
    }
    return false;
}

void main() {
    uint isp = words.x, tsp = words.y, tcw = words.z, list = words.w;
    vec2 nativePosition = gl_FragCoord.xy / frame.scale;
    if (clipped(clipTexture.x, nativePosition)) discard;
    bool inVolume = (list & 0xE00u) != 0u && insideVolumes(nativePosition, invW);
    if ((list & 0x200u) != 0u && inVolume) discard;
    if ((list & 0x400u) != 0u && !inVolume) discard;
    vec4 base = baseColor;
    if ((tsp & 0x00100000u) == 0u) base.a = 1.0;
    vec4 c;
    if ((isp & 0x02000000u) != 0u) {
        setupTexture(tsp, tcw);
        if (texFormat == 4u) {
            float q = offsetColor.b * (6.28318530718 * 255.0 / 256.0);
            bumpLight = vec3(offsetColor.g * cos(q), offsetColor.r, offsetColor.g * sin(q));
        }
        vec4 t = sampleTexture(tsp, uv);
        if ((tsp & 0x00080000u) != 0u) t.a = 1.0;
        uint shading = (tsp >> 6) & 3u;
        if (shading == 0u) c = t;
        else if (shading == 1u) c = vec4(t.rgb * base.rgb, t.a);
        else if (shading == 2u) c = vec4(mix(base.rgb, t.rgb, t.a), base.a);
        else c = t * base;
        if (texFormat != 4u && (isp & 0x01000000u) != 0u) c.rgb += offsetColor.rgb;
    } else c = base;
    uint fogMode = (tsp >> 22) & 3u;
    if (fogMode != 2u) applyFog(fogMode, invW, offsetColor.a, c);
    // Cheap shadow: inside a modifier volume the surface takes FPU_SHAD_SCALE.
    if ((list & 0x100u) != 0u || ((list & 0x800u) != 0u && inVolume)) c.rgb *= float(reg(0x74u) & 255u) / 256.0;
    c = clamp(c, 0.0, 1.0);
    if ((list & 0xFFu) == 4u && c.a < float(reg(0x11Cu) & 255u) / 255.0) discard;
    if (opaqueOnly && c.a < 254.5 / 255.0) discard;
    outColor = c;
    gl_FragDepth = storeDepth(depthValue);
}
""";

        // Changed texture memory: one workgroup per 64-word block, writing the words its mask
        // names (headers: block, mask low, mask high, 0).
        public const string Changes = """
#version 450
layout(local_size_x = 64) in;
layout(std430, binding = 0) writeonly buffer Memory { uint words[]; } mem;
layout(std430, binding = 1) readonly buffer List { uint w[]; } list;
layout(push_constant) uniform Params { uint dataStart; uint pad0, pad1, pad2; } pc;
void main() {
    uint header = gl_WorkGroupID.x * 4u, i = gl_LocalInvocationIndex;
    if (((list.w[header + 1u + (i >> 5)] >> (i & 31u)) & 1u) == 0u) return;
    mem.words[list.w[header] * 64u + i] = list.w[pc.dataStart + gl_WorkGroupID.x * 64u + i];
}
""";

        // One texture into the heap: two 16-bit colors or one expanded color or normal per word.
        public const string Decode = """
#version 450
layout(local_size_x = 4, local_size_y = 8) in;
layout(std430, binding = 0) readonly buffer Memory { uint words[]; } mem;
layout(std430, binding = 1) writeonly buffer Heap { uint texels[]; } heap;
layout(push_constant) uniform Params { uint tsp, tcw, base, pad; } pc;
""" + TextureSource + """
void main() {
    setupTexture(pc.tsp, pc.tcw);
    uvec2 p = gl_GlobalInvocationID.xy;
    if (texFormat >= 3u && texFormat <= 6u) heap.texels[pc.base + p.y * texWidth + p.x] = texel(p.x, p.y);
    else heap.texels[pc.base + p.y * (texWidth >> 1) + p.x] = texel16(p.x * 2u, p.y) | (texel16(p.x * 2u + 1u, p.y) << 16);
}
""";

        // Framebuffer write (FB_W_*): one invocation per 32-bit word of a framebuffer
        // row, merging the packed pixels that fall in it (bytes outside the clip keep
        // their contents). The rendered image is box-sampled down to native pixels.
        public const string Writeback = """
#version 450
layout(local_size_x = 64) in;
layout(std430, binding = 0) buffer Memory { uint words[]; } mem;
layout(binding = 1, rgba8) uniform readonly image2D frame;
layout(push_constant) uniform Params {
    uint x0, x1, y0, start;
    uint stride, ctrl, halve, renderW;
    uint renderH; float scale; float lineScale, firstLine;
} pc;

vec4 nativePixel(uint px, uint y) {
    vec4 sum = vec4(0.0);
    uint spans = pc.halve != 0u ? 2u : 1u;
    for (uint h = 0u; h < spans; h++) {
        float rx = float(px * spans + h);
        for (int j = 0; j < 2; j++)
        for (int i = 0; i < 2; i++) {
            ivec2 at = ivec2((rx + 0.25 + 0.5 * float(i)) * pc.scale, ((float(y) + 0.25 + 0.5 * float(j)) * pc.lineScale + pc.firstLine) * pc.scale);
            at = clamp(at, ivec2(0), ivec2(int(float(pc.renderW) * pc.scale) - 1, int(float(pc.renderH) * pc.scale) - 1));
            sum += imageLoad(frame, at);
        }
    }
    return sum / float(4u * spans);
}

uint packPixel(uint px, uint y, uint mode) {
    uvec4 c = uvec4(round(clamp(nativePixel(px, y), 0.0, 1.0) * 255.0));
    uint r = c.r, g = c.g, b = c.b, a = c.a;
    uint kval = (pc.ctrl >> 8) & 255u, threshold = (pc.ctrl >> 16) & 255u;
    if (mode == 0u) return ((kval & 0x80u) << 8) | ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
    if (mode == 1u) return ((r >> 3) << 11) | ((g >> 2) << 5) | (b >> 3);
    if (mode == 2u) return ((a >> 4) << 12) | ((r >> 4) << 8) | ((g >> 4) << 4) | (b >> 4);
    if (mode == 3u) return (a >= threshold ? 0x8000u : 0u) | ((r >> 3) << 10) | ((g >> 3) << 5) | (b >> 3);
    if (mode == 4u) return b | (g << 8) | (r << 16);
    if (mode == 5u) return (kval << 24) | (r << 16) | (g << 8) | b;
    return (a << 24) | (r << 16) | (g << 8) | b;
}

void main() {
    uint mode = pc.ctrl & 7u;
    uint bpp = mode == 4u ? 3u : mode >= 5u ? 4u : 2u;
    uint y = pc.y0 + gl_GlobalInvocationID.y;
    uint rowStart = pc.start + y * pc.stride;
    uint first = rowStart + pc.x0 * bpp, end = rowStart + (pc.x1 + 1u) * bpp;
    uint word = (first >> 2) + gl_GlobalInvocationID.x;
    if (word * 4u >= end) return;
    // 32-bit path address -> 64-bit interleaved storage.
    uint a = (word * 4u) & 0x7FFFFCu;
    uint index = ((((a >> 20) & 4u) | ((a & 0x3FFFFCu) << 1)) >> 2);
    uint value = mem.words[index];
    uint cachedPixel = 0xFFFFFFFFu, packed = 0u;
    for (uint b = 0u; b < 4u; b++) {
        uint address = word * 4u + b;
        if (address < first || address >= end) continue;
        uint rel = address - rowStart;
        uint px = rel / bpp;
        if (px != cachedPixel) { packed = packPixel(px, y, mode); cachedPixel = px; }
        uint byteValue = (packed >> ((rel % bpp) * 8u)) & 255u;
        value = (value & ~(255u << (b * 8u))) | (byteValue << (b * 8u));
    }
    mem.words[index] = value;
}
""";
    }
}
