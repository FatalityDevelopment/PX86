using System;
using System.Runtime.CompilerServices;

namespace PX86.N64Emulator.HWController
{
    internal static class GPUShader
    {
        public static int CompileUpscale(out byte[] spirv, out string error) => CompileShader(UpscaleCompute, out spirv, out error);

        private const string UpscaleCompute = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
layout(binding=0, rgba8) uniform readonly image2D inputImage;
layout(binding=1, rgba8) uniform writeonly image2D scaledImage;
layout(push_constant) uniform Settings { int width; int height; int filterMode; int reserved; } settings;

const float PI = 3.141592653589793;
vec4 pixel(ivec2 position) {
    return imageLoad(inputImage, clamp(position, ivec2(0), ivec2(settings.width - 1, settings.height - 1)));
}

float cubic(float x, float b, float c) {
    x = abs(x);
    if (x < 1.0) return ((12.0 - 9.0 * b - 6.0 * c) * x * x * x +
        (-18.0 + 12.0 * b + 6.0 * c) * x * x + 6.0 - 2.0 * b) / 6.0;
    if (x < 2.0) return ((-b - 6.0 * c) * x * x * x +
        (6.0 * b + 30.0 * c) * x * x + (-12.0 * b - 48.0 * c) * x +
        8.0 * b + 24.0 * c) / 6.0;
    return 0.0;
}

float sinc(float x) {
    float z = PI * x;
    return abs(x) < 0.00001 ? 1.0 : sin(z) / z;
}

float lanczos(float x, float radius) {
    x = abs(x);
    return x < radius ? sinc(x) * sinc(x / radius) : 0.0;
}

vec4 bilinear(vec2 uv) {
    ivec2 base = ivec2(floor(uv));
    vec2 t = fract(uv);
    return mix(mix(pixel(base), pixel(base + ivec2(1, 0)), t.x),
               mix(pixel(base + ivec2(0, 1)), pixel(base + ivec2(1, 1)), t.x), t.y);
}

vec4 convolution(vec2 uv, int filterMode) {
    ivec2 base = ivec2(floor(uv));
    float b = filterMode == 4 ? 0.0 : 1.0 / 3.0;
    float c = filterMode == 4 ? 0.5 : 1.0 / 3.0;
    int radius = filterMode == 6 ? 3 : 2;
    vec4 color = vec4(0.0);
    float weightSum = 0.0;
    for (int y = -2; y <= 3; y++) {
        if (y < 1 - radius || y > radius) continue;
        float wy = filterMode >= 5 ? lanczos(float(base.y + y) - uv.y, float(radius))
                                : cubic(float(base.y + y) - uv.y, b, c);
        for (int x = -2; x <= 3; x++) {
            if (x < 1 - radius || x > radius) continue;
            float wx = filterMode >= 5 ? lanczos(float(base.x + x) - uv.x, float(radius))
                                    : cubic(float(base.x + x) - uv.x, b, c);
            color += pixel(base + ivec2(x, y)) * (wx * wy);
            weightSum += wx * wy;
        }
    }
    return color / max(weightSum, 0.00001);
}

// Scale2x-inspired corner reconstruction: only act on clear, matching
// orthogonal edges, never blur a continuous area of identical source pixels.
vec4 edgeAware(vec2 uv) {
    ivec2 center = ivec2(floor(uv + 0.5));
    vec4 p = pixel(center);
    vec4 n = pixel(center + ivec2(0, -1));
    vec4 s = pixel(center + ivec2(0, 1));
    vec4 w = pixel(center + ivec2(-1, 0));
    vec4 e = pixel(center + ivec2(1, 0));
    vec2 quadrant = fract(uv + 0.5);
    if (all(lessThan(abs(n.rgb - s.rgb), vec3(0.05))) ||
        all(lessThan(abs(w.rgb - e.rgb), vec3(0.05)))) return p;
    vec4 candidate = p;
    if (quadrant.x < 0.5 && quadrant.y < 0.5 && distance(w.rgb, n.rgb) < 0.04) candidate = w;
    if (quadrant.x >= 0.5 && quadrant.y < 0.5 && distance(e.rgb, n.rgb) < 0.04) candidate = e;
    if (quadrant.x < 0.5 && quadrant.y >= 0.5 && distance(w.rgb, s.rgb) < 0.04) candidate = w;
    if (quadrant.x >= 0.5 && quadrant.y >= 0.5 && distance(e.rgb, s.rgb) < 0.04) candidate = e;
    return candidate;
}

void main() {
    ivec2 target = ivec2(gl_GlobalInvocationID.xy);
    float sourceScale = max(intBitsToFloat(settings.reserved), 1.0);
    float targetScale = max(sourceScale, 4.0);
    if (target.x >= int(ceil(float(settings.width) * targetScale / sourceScale)) ||
        target.y >= int(ceil(float(settings.height) * targetScale / sourceScale))) return;
    vec2 uv = (vec2(target) + 0.5) * (sourceScale / targetScale) - 0.5;
    int filterMode = settings.filterMode;
    vec4 color;
    if (filterMode == 2) {
        // Sharp bilinear: interpolate only near original pixel boundaries.
        vec2 t = clamp((fract(uv) - 0.5) * 3.0 + 0.5, 0.0, 1.0);
        color = bilinear(floor(uv) + t);
    } else if (filterMode == 7) {
        color = edgeAware(uv);
    } else {
        color = convolution(uv, filterMode == 8 ? 4 : filterMode);
        if (filterMode == 8) {
            // Mild detail sharpening. Suppress amplification of low-contrast
            // dithering and never produce values outside nearby source colors.
            vec4 low = (pixel(ivec2(floor(uv))) +
                        pixel(ivec2(floor(uv)) + ivec2(1, 0)) +
                        pixel(ivec2(floor(uv)) + ivec2(0, 1)) +
                        pixel(ivec2(floor(uv)) + ivec2(1, 1))) * 0.25;
            float contrast = length(color.rgb - low.rgb);
            float strength = smoothstep(0.035, 0.20, contrast) * 0.30;
            color.rgb += (color.rgb - low.rgb) * strength;
        }
    }
    imageStore(scaledImage, target, clamp(color, 0.0, 1.0));
}
""";

        public static int CompileVI(out byte[] spirv, out string error)
        {
            return CompileShader(VICompute, out spirv, out error);
        }

        // RDPSegments.TileVariant*: the features a tile variant compiles out.
        private static readonly string[] TileVariantDefines =
        [
            "",
            "#define NO_LOD_TILES\n",
            "#define NO_DEPTH\n",
            "#define NO_TEXTURE\n",
            "#define NO_TEXTURE\n#define NO_DEPTH\n"
        ];

        public static int CompileRDPTiles(int variant, out byte[] spirv, out string error) =>
            CompileShader(RDPTileCompute.Replace("#version 450", "#version 450\n" + TileVariantDefines[variant]), out spirv, out error);

        public static int CompileRDPFills(out byte[] spirv, out string error) => CompileShader(RDPFillCompute, out spirv, out error);

        public static int CompileEnhancedRDPFills(out byte[] spirv, out string error) => CompileShader(RDPEnhancedFillCompute, out spirv, out error);

        // The load pass's workgroups: TMEM's 1024 words, one per invocation, in
        // workgroups of RDPLoadCompute's LOAD_GROUP.
        public const uint LoadGroups = 1024 / 128;

        public static int CompileRDPLoads(out byte[] spirv, out string error) => CompileShader(RDPLoadCompute, out spirv, out error);

        public static int CompileRDPResolve(out byte[] spirv, out string error) => CompileShader(RDPResolveCompute, out spirv, out error);

        // Upscaled rendering rasterizes once, at the internal resolution. The native
        // RDRAM a segment draws is then resolved from the high-resolution samples, one
        // per native pixel (the middle sample of its lattice), with the native pass's
        // own packing: 16-bit color dithered by the draw's selector (recorded in the
        // sample) with its coverage bit, the hidden coverage (a fill's whole word, a
        // draw's low three bits), and compressed depth with its delta bits. A region is
        // one color or depth image rectangle of the segment.
        private const string RDPResolveCompute = """
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, binding = 0) buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 4) buffer HiddenCoverage { uint words[]; } hidden;
layout(r32ui, binding = 6) uniform readonly uimage2DArray enhancedImage;
layout(r32ui, binding = 7) uniform readonly uimage2DArray enhancedDepthImage;
layout(push_constant) uniform Region { uint kind; uint address; uint width; uint left; uint top; uint right; uint bottom; uint scale; } region;
uint ditherValue(uint x, uint y, uint selector) {
    // Both 4x4 patterns, four bits a pixel: some GPUs build a table again for every pixel.
    uint index = ((y & 3u) << 2u) | (x & 3u);
    if (selector == 0u) return ((index < 8u ? 0x35247160u : 0x06174253u) >> ((index & 7u) * 4u)) & 7u;
    if (selector == 1u) return ((index < 8u ? 0x37265140u : 0x26374051u) >> ((index & 7u) * 4u)) & 7u;
    if (selector == 2u) {
        uint noise = x * 1664525u + y * 1013904223u + 0x9e3779b9u;
        noise ^= noise >> 16u;
        noise *= 2246822519u;
        return (noise >> 16u) & 7u;
    }
    return 0u;
}
uint compressDepth(uint value) {
    uint exponent = 0u;
    uint offset = 0u;
    uint shift = 6u;
    if (value >= 0x3f800u) { exponent = 7u; offset = 0x3f800u; shift = 0u; }
    else if (value >= 0x3f000u) { exponent = 6u; offset = 0x3f000u; shift = 0u; }
    else if (value >= 0x3e000u) { exponent = 5u; offset = 0x3e000u; shift = 1u; }
    else if (value >= 0x3c000u) { exponent = 4u; offset = 0x3c000u; shift = 2u; }
    else if (value >= 0x38000u) { exponent = 3u; offset = 0x38000u; shift = 3u; }
    else if (value >= 0x30000u) { exponent = 2u; offset = 0x30000u; shift = 4u; }
    else if (value >= 0x20000u) { exponent = 1u; offset = 0x20000u; shift = 5u; }
    return (exponent << 11u) | ((value - offset) >> shift);
}
ivec3 enhancedPixel(uint index, ivec3 size) {
    return ivec3(int(index % uint(size.x)),
                 int((index / uint(size.x)) % uint(size.y)),
                 int(index / (uint(size.x) * uint(size.y))));
}
void main() {
    uint x = region.left + gl_GlobalInvocationID.x;
    uint y = region.top + gl_GlobalInvocationID.y;
    if (x >= region.right || y >= region.bottom) return;
    uint address = region.address + (y * region.width + x) * 2u;
    if (address > 8388606u) return;
    uint s = region.scale;
    uint index = (address >> 1u) * s * s + (s >> 1u) * s + (s >> 1u);
    uint shift = ((address >> 1u) & 1u) == 0u ? 16u : 0u;
    uint aux = address >> 1u;
    if (region.kind == 0u) {
        ivec3 size = imageSize(enhancedImage);
        if (index / (uint(size.x) * uint(size.y)) >= uint(size.z)) return;
        uint stored = imageLoad(enhancedImage, enhancedPixel(index, size)).r;
        if ((stored & 0x80u) == 0u) return;
        uvec3 c = uvec3(stored >> 24u, (stored >> 16u) & 255u, (stored >> 8u) & 255u);
        uint coverage = stored & 7u;
        if ((stored & 0x20u) != 0u)
            c = min(c + uvec3(ditherValue(x, y, (stored >> 3u) & 3u)), uvec3(255u));
        uint packed = ((c.r >> 3u) << 11u) | ((c.g >> 3u) << 6u) | ((c.b >> 3u) << 1u) | (coverage >> 2u);
        atomicAnd(ram.words[address >> 2u], ~(0xffffu << shift));
        atomicOr(ram.words[address >> 2u], packed << shift);
        hidden.words[aux] = (stored & 0x40u) != 0u ? coverage : ((hidden.words[aux] & ~7u) | coverage);
    } else {
        ivec3 size = imageSize(enhancedDepthImage);
        if (index / (uint(size.x) * uint(size.y)) >= uint(size.z)) return;
        uint stored = imageLoad(enhancedDepthImage, enhancedPixel(index, size)).r;
        if ((stored & 0x80000000u) == 0u) return;
        uint delta = (stored >> 18u) & 31u;
        uint packed = (compressDepth(stored & 0x3ffffu) << 2u) | (delta >> 2u);
        atomicAnd(ram.words[address >> 2u], ~(0xffffu << shift));
        atomicOr(ram.words[address >> 2u], packed << shift);
        hidden.words[aux] = (hidden.words[aux] & ~(3u << 3u)) | ((delta & 3u) << 3u);
    }
}
""";

        public static int CompileRDPWriteback(out byte[] spirv, out string error) => CompileShader(RDPWritebackCompute, out spirv, out error);

        // A batch's writeback into guest RDRAM: the words of one region the batch changed
        // (GPU-local RDRAM against its value before the batch). A word the RDP did not
        // change keeps whatever guest RDRAM holds, a CPU write made meanwhile included.
        private const string RDPWritebackCompute = """
#version 450
layout(local_size_x = 256) in;
layout(std430, binding = 0) buffer Guest { uint words[]; } guest;
layout(std430, binding = 9) readonly buffer Local { uint words[]; } local;
layout(std430, binding = 10) readonly buffer Before { uint words[]; } before;
layout(push_constant) uniform Region { uint first; uint count; } region;
void main() {
    uint i = gl_GlobalInvocationID.x;
    if (i >= region.count) return;
    uint w = region.first + i;
    uint value = local.words[w];
    if (value != before.words[w]) guest.words[w] = value;
}
""";

        public static int CompileEnhancedRDPTiles(bool localNative, int variant, out byte[] spirv, out string error)
        {
            string header = (localNative ? "#version 450\n#define ENHANCED\n#define ENHANCED_READONLY_NATIVE\n" :
                "#version 450\n#define ENHANCED\n") + TileVariantDefines[variant];
            return CompileShader(RDPTileCompute.Replace("#version 450", header), out spirv, out error);
        }

        internal static int CompileShader(string shaderSource, out byte[] spirv, out string error, [CallerMemberName] string name = "") =>
            ShaderCompiler.Compile(shaderSource, "n64_" + name, ShaderKind.Compute, false, out spirv, out error);

        // Scanout reads the N64 RDRAM byte-swapped backing directly on the GPU.
        private const string VICompute = """
#version 450
layout(local_size_x = 16, local_size_y = 16) in;
layout(std430, binding = 0) readonly buffer RDRAM { uint words[]; } rdram;
layout(rgba8, binding = 1) uniform writeonly image2D outputImage;
layout(std430, binding = 4) readonly buffer HiddenCoverage { uint words[]; } hidden;
layout(r32ui, binding = 6) uniform readonly uimage2DArray enhancedImage;
layout(push_constant) uniform VIParameters {
    uint width;
    uint height;
    uint origin;
    uint stride;
    uint control;
    uint xScale;
    uint yScale;
    uint srgbPresentation;
    uint renderScale;
    float renderFactor;
} vi;

uint readByte(uint address) {
    uint swapped = address ^ 3u;
    return (rdram.words[swapped >> 2u] >> ((swapped & 3u) * 8u)) & 255u;
}

vec3 readRGB(uint address, uint format) {
    if (format == 3u)
        return vec3(float(readByte(address)), float(readByte(address + 1u)),
                    float(readByte(address + 2u))) / 255.0;
    uint value = (readByte(address) << 8u) | readByte(address + 1u);
    return vec3(float((value >> 11u) & 31u), float((value >> 6u) & 31u),
                float((value >> 1u) & 31u)) / 31.0;
}
uint framebufferCoverage(uint address) {
    return hidden.words[address >> 1u] & 7u;
}
// The VI silhouette filter examines the six surrounding fully covered
// pixels in its hexagonal neighborhood, rather than averaging a single row.
vec3 silhouetteFilter(vec3 center, uint address, uint sourceX, uint sourceY,
                      uint format, uint bytesPerPixel, uint storedCoverage) {
    if (storedCoverage == 7u) return center;
    vec3 lowest = vec3(2.0);
    vec3 secondLowest = vec3(2.0);
    vec3 highest = vec3(-1.0);
    vec3 secondHighest = vec3(-1.0);
    uint count = 0u;
    for (int i = -1; i < 6; i++) {
        vec3 sampleColor = center;
        if (i >= 0) {
            int row = (i >> 1) - 1;
            ivec2 offset = ivec2(((i & 1) * 2 - 1) * (2 - abs(row)), row);
            int sx = int(sourceX) + offset.x;
            int sy = int(sourceY) + offset.y;
            if (sx < 0 || sy < 0 || sx >= int(vi.stride)) continue;
            int sampleAddress = int(address) + (offset.y * int(vi.stride) + offset.x) * int(bytesPerPixel);
            if (sampleAddress < 0 || uint(sampleAddress) > 8388608u - bytesPerPixel) continue;
            if (framebufferCoverage(uint(sampleAddress)) != 7u) continue;
            sampleColor = readRGB(uint(sampleAddress), format);
        }
        for (int c = 0; c < 3; c++) {
            float value = sampleColor[c];
            if (value < lowest[c]) {
                secondLowest[c] = lowest[c];
                lowest[c] = value;
            } else if (value < secondLowest[c]) secondLowest[c] = value;
            if (value > highest[c]) {
                secondHighest[c] = highest[c];
                highest[c] = value;
            } else if (value > secondHighest[c]) secondHighest[c] = value;
        }
        count++;
    }
    if (count < 2u) return center;
    vec3 backgroundDifference = secondLowest + secondHighest - center * 2.0;
    return clamp(center + backgroundDifference * (float(7u - storedCoverage) * 0.125), 0.0, 1.0);
}
vec3 divotFilter(vec3 color, uint address, uint sourceX,
                 uint format, uint bytesPerPixel, uint centerCoverage) {
    if (sourceX == 0u || sourceX + 1u >= vi.stride) return color;
    uint left = address - bytesPerPixel;
    uint right = address + bytesPerPixel;
    if (right > 8388608u - bytesPerPixel) return color;
    if ((centerCoverage & framebufferCoverage(left) & framebufferCoverage(right)) == 7u)
        return color;
    vec3 l = readRGB(left, format);
    vec3 r = readRGB(right, format);
    return clamp(color, min(l, r), max(l, r));
}

// The top five bits of each channel, as the filter below compares them.
ivec3 readChannels(uint address, uint format) {
    uint word = rdram.words[address >> 2u];
    if (format == 3u) return ivec3(word >> 27u, (word >> 19u) & 31u, (word >> 11u) & 31u);
    uint value = (address & 2u) == 0u ? word >> 16u : word;
    return ivec3((value >> 11u) & 31u, (value >> 6u) & 31u, (value >> 1u) & 31u);
}
// The VI's dither filter (control bit 16): a fully covered pixel moves an eighth of
// a step towards each of its eight neighbors, which takes the RDP's dithering out.
vec3 ditherFilter(vec3 color, uint address, uint sourceX, uint format, uint bytesPerPixel) {
    ivec3 center = readChannels(address, format);
    ivec3 sum = ivec3(0);
    for (int row = -1; row <= 1; row++) {
        for (int column = -1; column <= 1; column++) {
            int x = int(sourceX) + column;
            int neighbor = int(address) + (row * int(vi.stride) + column) * int(bytesPerPixel);
            if (x < 0 || x >= int(vi.stride) || neighbor < 0 || uint(neighbor) > 8388608u - bytesPerPixel) continue;
            sum += sign(readChannels(uint(neighbor), format) - center);
        }
    }
    return clamp(color + vec3(sum) / (format == 3u ? 255.0 : 248.0), 0.0, 1.0);
}

void main() {
    uvec2 pixel = gl_GlobalInvocationID.xy;
    if (pixel.x >= uint(ceil(float(vi.width) * vi.renderFactor)) ||
        pixel.y >= uint(ceil(float(vi.height) * vi.renderFactor))) return;

    uint format = vi.control & 3u;
    vec4 color = vec4(0.0, 0.0, 0.0, 1.0);
    if (format == 2u || format == 3u) {
        // VI scale fields are 10.10 fixed point; zero scale is not a valid image.
        uint stepX = vi.xScale & 4095u;
        uint stepY = vi.yScale & 4095u;
        if (stepX != 0u && stepY != 0u && vi.stride != 0u) {
            float sourceXF = 0.0;
            float sourceYF = 0.0;
            uint sourceX, sourceY;
            if (vi.renderFactor == 1.0) {
                uint x = ((vi.xScale >> 16u) & 4095u) + pixel.x * stepX;
                uint y = ((vi.yScale >> 16u) & 4095u) + pixel.y * stepY;
                sourceX = x >> 10u;
                sourceY = y >> 10u;
            } else {
                // VI starts at its programmed 10.10 phase. Scale the per-pixel
                // step, not the sampling origin: adding a half output pixel here
                // moves enhanced scanout away from the native first source row.
                sourceXF = float((vi.xScale >> 16u) & 4095u) / 1024.0 +
                    float(pixel.x) * float(stepX) / (1024.0 * vi.renderFactor);
                sourceYF = float((vi.yScale >> 16u) & 4095u) / 1024.0 +
                    float(pixel.y) * float(stepY) / (1024.0 * vi.renderFactor);
                sourceX = uint(sourceXF);
                sourceY = uint(sourceYF);
            }
            uint bytesPerPixel = format == 3u ? 4u : 2u;
            uint address = (vi.origin & 0x00ffffffu) + (sourceY * vi.stride + sourceX) * bytesPerPixel;
            if (address < 8388608u && 8388608u - address >= bytesPerPixel) {
                uint enhanced = 0u;
                if (vi.renderFactor > 1.0) {
                    // RDP stores a fixed, integer renderScale x renderScale
                    // lattice per native framebuffer pixel. The requested
                    // renderFactor controls the VI output dimensions only.
                    // Resolve the selected lattice sample within the native
                    // pixel read above, avoiding fractional-origin rounding.
                    uint subX = min(vi.renderScale - 1u,
                        uint((sourceXF - float(sourceX)) * float(vi.renderScale)));
                    uint subY = min(vi.renderScale - 1u,
                        uint((sourceYF - float(sourceY)) * float(vi.renderScale)));
                    uint index = (address >> 1u) * vi.renderScale * vi.renderScale +
                        subY * vi.renderScale + subX;
                    ivec3 size = imageSize(enhancedImage);
                    uint layerPixels = uint(size.x) * uint(size.y);
                    if (index / layerPixels < uint(size.z)) {
                        enhanced = imageLoad(enhancedImage, ivec3(int(index % uint(size.x)),
                            int((index / uint(size.x)) % uint(size.y)), int(index / layerPixels))).r;
                    }
                }
                if (enhanced != 0u) {
                    color = vec4(float((enhanced >> 24u) & 255u), float((enhanced >> 16u) & 255u),
                                 float((enhanced >> 8u) & 255u), 255.0) / 255.0;
                } else {
                    color = vec4(readRGB(address, format), 1.0);
                    uint coverageValue = framebufferCoverage(address);
                    uint aaMode = (vi.control >> 8u) & 3u;
                    if ((vi.control & 65536u) != 0u && (coverageValue == 7u || aaMode >= 2u))
                        color.rgb = ditherFilter(color.rgb, address, sourceX, format, bytesPerPixel);
                    if (aaMode < 2u)
                        color.rgb = silhouetteFilter(color.rgb, address, sourceX, sourceY,
                                                      format, bytesPerPixel, coverageValue);
                    if (aaMode < 2u && (vi.control & 16u) != 0u)
                        color.rgb = divotFilter(color.rgb, address, sourceX,
                                                format, bytesPerPixel, coverageValue);
                }
            }
        }
    }
    // UNORM swapchain blits do not perform sRGB conversion. Encode when needed.
    if (vi.srgbPresentation != 0u) {
        vec3 low = color.rgb * 12.92;
        vec3 high = 1.055 * pow(color.rgb, vec3(1.0 / 2.4)) - 0.055;
        color.rgb = mix(high, low, lessThanEqual(color.rgb, vec3(0.0031308)));
    }
    imageStore(outputImage, ivec2(pixel), color);
}
""";
        private const string RDPTileCompute = """
#version 450
#extension GL_KHR_shader_subgroup_ballot : require
// One workgroup owns a tile (TILE_W x TILE_ROWS pixels) of every color image in the segment and
// runs the segment's operations that touch the tile in command order. Each
// invocation owns one linear pixel pair (an aligned 16-bit color/depth word),
// so no two invocations write the same word, and keeps the words it touches in
// registers until the target changes or the segment ends.
// RDPSegments.TileWidth/TileHeight match TILE_W/TILE_ROWS.
// A native invocation owns a pixel pair (one 32-bit RDRAM word of a 16-bit
// image). Enhanced samples are independent 32-bit values, so an enhanced
// invocation owns one sample: the tile's operations run on twice as many
// invocations, each with half the serial work per operation.
#ifdef ENHANCED
#define LANES 1u
#define TILE_X_INVOCATIONS 16
#else
#define LANES 2u
#define TILE_X_INVOCATIONS 8
#endif
#define TILE_ROWS_I 8
#define TILE_W (LANES * uint(TILE_X_INVOCATIONS))
#define TILE_ROWS uint(TILE_ROWS_I)
#define GROUP (uint(TILE_X_INVOCATIONS) * TILE_ROWS)
layout(local_size_x = TILE_X_INVOCATIONS, local_size_y = TILE_ROWS_I) in;
layout(std430, binding = 0) buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 3) restrict readonly buffer Ops { uvec4 words[]; } ops;
layout(std430, binding = 8) readonly buffer TileBins { uint words[]; } bins;
layout(std430, binding = 4) buffer HiddenCoverage { uint words[]; } hidden;
layout(std430, binding = 5) readonly buffer Versions { uint words[]; } versions;
#ifdef ENHANCED
layout(r32ui, binding = 6) uniform uimage2DArray enhancedImage;
layout(r32ui, binding = 7) uniform uimage2DArray enhancedDepthImage;
// One invocation owns two enhanced sample positions (no other invocation of the
// dispatch touches them), so its image accesses go straight to the images in
// program order: a register cache of the latest values (tags, values, valid and
// dirty masks, flushed on target changes) measured slower on every RDP capture,
// with identical results.
ivec3 enhancedPixel(uint index);
void flushEnhancedCache() {
}
uint readEnhancedColor(uint lane, uint index) {
    return imageLoad(enhancedImage, enhancedPixel(index)).r;
}
uint readEnhancedDepth(uint lane, uint index) {
    return imageLoad(enhancedDepthImage, enhancedPixel(index)).r;
}
void writeEnhancedColor(uint lane, uint index, uint value) {
    imageStore(enhancedImage, enhancedPixel(index), uvec4(value, 0u, 0u, 0u));
}
void writeEnhancedDepth(uint lane, uint index, uint value) {
    imageStore(enhancedDepthImage, enhancedPixel(index), uvec4(value, 0u, 0u, 0u));
}
#endif
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; uint binBase; uint binStride; uint binTiles; uint binMode; uint enhancedBinBase; uint enhancedBinTiles; uint enhancedShifts; } seg;
#ifdef ENHANCED
ivec3 enhancedPixel(uint index) {
    // Width and rows are powers of two (GPU.CreateEnhancedImage).
    int across = int(seg.enhancedShifts & 31u), down = int(seg.enhancedShifts >> 5u);
    return ivec3(bitfieldExtract(index, 0, across), bitfieldExtract(index, across, down - across), down < 32 ? index >> uint(down) : 0u);
}
#endif
// Every invocation of a tile walks the same operations, read from this read-only
// buffer where they are used. Held in variables they need more registers than smaller
// GPUs have, and the spills cost twenty times the drawing itself.
#define DRAWWORD(i) ops.words[opBase + ((i) >> 2u)][(i) & 3u]
// Word index of the current operation (DPC.DrawOperation, 128 words).
uint opBase;
#define CMD(i) DRAWWORD(64u + (i))
#define DRAWROW(i) ops.words[opBase + 16u + ((i) >> 2u)]
#define DRAW_KIND DRAWWORD(0u)
#define DRAW_OPCODE DRAWWORD(3u)
#define DRAW_ADDRESS DRAWWORD(4u)
#define DRAW_WIDTH DRAWWORD(5u)
#define DRAW_SIZE DRAWWORD(6u)
#define DRAW_DEPTH DRAWWORD(7u)
#define DRAW_LEFT DRAWWORD(8u)
#define DRAW_TOP DRAWWORD(9u)
#define DRAW_RIGHT DRAWWORD(10u)
#define DRAW_BOTTOM DRAWWORD(11u)
#define DRAW_SC_LEFT DRAWWORD(12u)
#define DRAW_SC_TOP DRAWWORD(13u)
#define DRAW_SC_RIGHT DRAWWORD(14u)
#define DRAW_SC_BOTTOM DRAWWORD(15u)
#define DRAW_FILL_COLOR DRAWWORD(16u)
#define DRAW_PRIM_COLOR DRAWWORD(17u)
#define DRAW_ENV_COLOR DRAWWORD(19u)
#define DRAW_MODES_HI DRAWWORD(22u)
#define DRAW_MODES_LO DRAWWORD(23u)
#define DRAW_COMBINE_HI DRAWWORD(24u)
#define DRAW_COMBINE_LO DRAWWORD(25u)
#define DRAW_TILE_FORMAT DRAWWORD(30u)
#define DRAW_TILE_SIZE DRAWWORD(31u)
#define DRAW_TILE_LINE DRAWWORD(32u)
#define DRAW_TILE_TMEM DRAWWORD(33u)
#define DRAW_TILE_S DRAWWORD(35u)
#define DRAW_TILE_T DRAWWORD(36u)
#define DRAW_TILE_BOUNDS_S DRAWWORD(38u)
#define DRAW_TILE_BOUNDS_T DRAWWORD(39u)
#define DRAW_FLAGS (DRAWWORD(34u) | ((DRAWWORD(20u) & 255u) << 8u) | ((DRAW_KIND == 3u ? DRAWWORD(37u) : DRAWWORD(18u)) << 16u))
void loadDraw(uint op) { opBase = op * 32u; }
uint tmemBase;
uint pairStart;
uint pairRow;
#ifdef ENHANCED
// The invocation's enhanced sample (LANES == 1) split into its native pixel and
// subpixel, fixed while the target is: computed once per target, not per draw.
uint pairNativeX, pairNativeY, pairSubX, pairSubY;
#endif
// Reuse the framebuffer-relative coordinates for every draw to the same
// target. The address/stride pair is unchanged until the tile loop flushes
// its cached framebuffer words.
uint pairX;
uint pairY;
// Slots: 0-1 color words (16-bit images use slot 0 for both pixels), 2 depth
// word, 3-4 color coverage, 5-6 the second coverage entry of a 32-bit pixel,
// 7-8 depth coverage. Slots 0-2 are RDRAM words; the rest are coverage words.
// Each slot is a scalar pair (tag, value), not an array element: no indexed
// private arrays, so the slots stay in registers.
#ifdef ENHANCED_READONLY_NATIVE
// Enhanced samples update the R32_UINT color/depth images exclusively.
// Native RDRAM and hidden coverage are immutable during this pass; the native
// raster dispatch that commits them follows after a Vulkan barrier. A private
// nine-entry dirty write cache here costs registers and tag checks without
// caching any writes. Use ordinary read-only device-local buffer accesses
// only on the enhanced image's uninitialized fallback paths.
uint loadSlot0(uint index) { return ram.words[index]; }
uint loadSlot1(uint index) { return ram.words[index]; }
uint loadSlot2(uint index) { return ram.words[index]; }
uint loadSlot3(uint index) { return hidden.words[index]; }
uint loadSlot4(uint index) { return hidden.words[index]; }
uint loadSlot7(uint index) { return hidden.words[index]; }
uint loadSlot8(uint index) { return hidden.words[index]; }
uint loadColor(uint lane, uint index) { return ram.words[index]; }
uint loadCoverage(uint lane, uint index) { return hidden.words[index]; }
uint loadDepthCoverage(uint lane, uint index) { return hidden.words[index]; }
void cacheFlush() { }
#else
uint cacheTag0 = 0xffffffffu, cacheTag1 = 0xffffffffu, cacheTag2 = 0xffffffffu, cacheTag3 = 0xffffffffu, cacheTag4 = 0xffffffffu, cacheTag7 = 0xffffffffu, cacheTag8 = 0xffffffffu;
uint cacheValue0, cacheValue1, cacheValue2, cacheValue3, cacheValue4, cacheValue7, cacheValue8;
uint cacheDirty;
// Fixed backing and dirty-bit identity eliminate the dynamic nine-way slot selector.
// Each invocation owns these cached words; eviction order and RDRAM writes stay unchanged.
uint loadSlot0(uint index) {
    if (cacheTag0 != index) {
        if ((cacheDirty & 1u) != 0u) ram.words[cacheTag0] = cacheValue0;
        cacheDirty &= ~1u;
        cacheTag0 = index;
        cacheValue0 = ram.words[index];
    }
    return cacheValue0;
}
void storeSlot0(uint index, uint value) {
    if (cacheTag0 != index) {
        if ((cacheDirty & 1u) != 0u) ram.words[cacheTag0] = cacheValue0;
        cacheDirty &= ~1u;
        cacheTag0 = index;
    }
    cacheValue0 = value;
    cacheDirty |= 1u;
}
uint loadSlot1(uint index) {
    if (cacheTag1 != index) {
        if ((cacheDirty & 2u) != 0u) ram.words[cacheTag1] = cacheValue1;
        cacheDirty &= ~2u;
        cacheTag1 = index;
        cacheValue1 = ram.words[index];
    }
    return cacheValue1;
}
void storeSlot1(uint index, uint value) {
    if (cacheTag1 != index) {
        if ((cacheDirty & 2u) != 0u) ram.words[cacheTag1] = cacheValue1;
        cacheDirty &= ~2u;
        cacheTag1 = index;
    }
    cacheValue1 = value;
    cacheDirty |= 2u;
}
uint loadSlot2(uint index) {
    if (cacheTag2 != index) {
        if ((cacheDirty & 4u) != 0u) ram.words[cacheTag2] = cacheValue2;
        cacheDirty &= ~4u;
        cacheTag2 = index;
        cacheValue2 = ram.words[index];
    }
    return cacheValue2;
}
void storeSlot2(uint index, uint value) {
    if (cacheTag2 != index) {
        if ((cacheDirty & 4u) != 0u) ram.words[cacheTag2] = cacheValue2;
        cacheDirty &= ~4u;
        cacheTag2 = index;
    }
    cacheValue2 = value;
    cacheDirty |= 4u;
}
uint loadSlot3(uint index) {
    if (cacheTag3 != index) {
        if ((cacheDirty & 8u) != 0u) hidden.words[cacheTag3] = cacheValue3;
        cacheDirty &= ~8u;
        cacheTag3 = index;
        cacheValue3 = hidden.words[index];
    }
    return cacheValue3;
}
void storeSlot3(uint index, uint value) {
    if (cacheTag3 != index) {
        if ((cacheDirty & 8u) != 0u) hidden.words[cacheTag3] = cacheValue3;
        cacheDirty &= ~8u;
        cacheTag3 = index;
    }
    cacheValue3 = value;
    cacheDirty |= 8u;
}
uint loadSlot4(uint index) {
    if (cacheTag4 != index) {
        if ((cacheDirty & 16u) != 0u) hidden.words[cacheTag4] = cacheValue4;
        cacheDirty &= ~16u;
        cacheTag4 = index;
        cacheValue4 = hidden.words[index];
    }
    return cacheValue4;
}
void storeSlot4(uint index, uint value) {
    if (cacheTag4 != index) {
        if ((cacheDirty & 16u) != 0u) hidden.words[cacheTag4] = cacheValue4;
        cacheDirty &= ~16u;
        cacheTag4 = index;
    }
    cacheValue4 = value;
    cacheDirty |= 16u;
}
uint loadSlot7(uint index) {
    if (cacheTag7 != index) {
        if ((cacheDirty & 128u) != 0u) hidden.words[cacheTag7] = cacheValue7;
        cacheDirty &= ~128u;
        cacheTag7 = index;
        cacheValue7 = hidden.words[index];
    }
    return cacheValue7;
}
void storeSlot7(uint index, uint value) {
    if (cacheTag7 != index) {
        if ((cacheDirty & 128u) != 0u) hidden.words[cacheTag7] = cacheValue7;
        cacheDirty &= ~128u;
        cacheTag7 = index;
    }
    cacheValue7 = value;
    cacheDirty |= 128u;
}
uint loadSlot8(uint index) {
    if (cacheTag8 != index) {
        if ((cacheDirty & 256u) != 0u) hidden.words[cacheTag8] = cacheValue8;
        cacheDirty &= ~256u;
        cacheTag8 = index;
        cacheValue8 = hidden.words[index];
    }
    return cacheValue8;
}
void storeSlot8(uint index, uint value) {
    if (cacheTag8 != index) {
        if ((cacheDirty & 256u) != 0u) hidden.words[cacheTag8] = cacheValue8;
        cacheDirty &= ~256u;
        cacheTag8 = index;
    }
    cacheValue8 = value;
    cacheDirty |= 256u;
}
// Lane is 0 or 1; 16-bit framebuffer data always uses slot 0.
uint loadColor(uint lane, uint index) { return lane == 0u ? loadSlot0(index) : loadSlot1(index); }
void storeColor(uint lane, uint index, uint value) {
    if (lane == 0u) storeSlot0(index, value);
    else storeSlot1(index, value);
}
uint loadCoverage(uint lane, uint index) { return lane == 0u ? loadSlot3(index) : loadSlot4(index); }
void storeCoverage(uint lane, uint index, uint value) {
    if (lane == 0u) storeSlot3(index, value);
    else storeSlot4(index, value);
}
uint loadDepthCoverage(uint lane, uint index) { return lane == 0u ? loadSlot7(index) : loadSlot8(index); }
void storeDepthCoverage(uint lane, uint index, uint value) {
    if (lane == 0u) storeSlot7(index, value);
    else storeSlot8(index, value);
}
void cacheFlush() {
    // All nine slots have fixed backing buffers. Flush them directly instead
    // of repeatedly selecting a slot through the dynamic cacheEvict ladder.
    if ((cacheDirty &   1u) != 0u) ram.words[cacheTag0] = cacheValue0;
    if ((cacheDirty &   2u) != 0u) ram.words[cacheTag1] = cacheValue1;
    if ((cacheDirty &   4u) != 0u) ram.words[cacheTag2] = cacheValue2;
    if ((cacheDirty &   8u) != 0u) hidden.words[cacheTag3] = cacheValue3;
    if ((cacheDirty &  16u) != 0u) hidden.words[cacheTag4] = cacheValue4;
    if ((cacheDirty & 128u) != 0u) hidden.words[cacheTag7] = cacheValue7;
    if ((cacheDirty & 256u) != 0u) hidden.words[cacheTag8] = cacheValue8;
    cacheDirty = 0u;
    cacheTag0 = cacheTag1 = cacheTag2 = cacheTag3 = cacheTag4 =
        cacheTag7 = cacheTag8 = 0xffffffffu;
}
#endif
float fixed16(uint x) { return float(int(x)) / 65536.0; }
// Span edges are rounded to odd eighths: a nonzero 14-bit fraction
// raises the low eighth bit. Ordinary floor() drops this hardware
// sticky bit and can leave visible cracks between adjoining triangles.
ivec4 edgeEighths(ivec4 value) {
    return ((value >> 13) & ~1) | ivec4(notEqual((value >> 1) & 8191, ivec4(0)));
}
int edgeEighth(int value) {
    uint x = uint(value);
    int eighth = (value >> 13) & ~1;
    if (((x >> 1u) & 8191u) != 0u) eighth |= 1;
    return eighth;
}
uvec4 tmemWords(uvec4 a) {
    a = tmemBase + ((a & 4095u) >> 2u);
    return uvec4(versions.words[a.x], versions.words[a.y], versions.words[a.z], versions.words[a.w]);
}
uvec4 tmemHalfwords(uvec4 words, uvec4 a) { return (words >> ((~a & 2u) * 8u)) & 65535u; }
uvec4 tmemBytes(uvec4 words, uvec4 a) { return (words >> ((~a & 3u) * 8u)) & 255u; }
// Clamp before mask/mirror, for a texel and its neighbor.
ivec2 tileCoordinates(ivec2 coordinate, uint config, uint bounds) {
    uint maskBits = min((config >> 4u) & 15u, 10u);
    if (((config >> 9u) & 1u) != 0u || maskBits == 0u)
        coordinate = clamp(coordinate, 0, max(0, (int(bounds >> 12u) - int(bounds & 4095u)) / 4));
    if (maskBits == 0u) return coordinate;
    int mask = int((1u << maskBits) - 1u);
    ivec2 mirrored = ivec2(((config >> 8u) & 1u) != 0u ? mask : 0) * ((coordinate >> int(maskBits)) & 1);
    return (coordinate & mask) ^ mirrored;
}
float tileShift(uint config) {
    uint shift = config & 15u;
    return shift == 0u ? 1.0 : shift > 10u ? float(1u << (16u - shift)) : 1.0 / float(1u << shift);
}
vec4 sampleTexel(float ss, float tt, bool second) {
    uint configS = second ? CMD(48u) : DRAW_TILE_S;
    uint configT = second ? CMD(49u) : DRAW_TILE_T;
    uint boundsS = second ? CMD(50u) : DRAW_TILE_BOUNDS_S;
    uint boundsT = second ? CMD(51u) : DRAW_TILE_BOUNDS_T;
    // RDP texture coordinates have five fractional bits.
    float fs = ss / 32.0;
    float ft = tt / 32.0;
    fs *= tileShift(configS);
    ft *= tileShift(configT);
    fs -= float(boundsS & 4095u) / 4.0;
    ft -= float(boundsT & 4095u) / 4.0;

    // Copy cycle bypasses filtering and samples the source texel directly.
    // OtherModes high bits 13 and 12 are sample_type and mid_texel;
    // bilerp0/bilerp1 are independent bits 11 and 10. In one-cycle
    // mode, the second set of combiner/texture settings is active.
    uint cycle = (DRAW_MODES_HI >> 20u) & 3u;
    uint bilerpBit = second ? 10u : cycle == 1u ? 11u : 10u;
    bool filtered = cycle != 2u && ((DRAW_MODES_HI >> 13u) & 1u) != 0u && ((DRAW_MODES_HI >> bilerpBit) & 1u) != 0u;

    // RDP texel centers are at integer S/T coordinates, not at the
    // half-texel positions used by ordinary graphics texture samplers.
    // Its optional midpoint correction uses all four texels only when
    // both fractional components equal 0.5.
    vec2 weights = vec2(fract(fs), fract(ft));
    bool middle = filtered && ((DRAW_MODES_HI >> 12u) & 1u) != 0u &&
        abs(weights.x - 0.5) < 0.015625 && abs(weights.y - 0.5) < 0.015625;
    ivec2 columns = tileCoordinates(ivec2(floor(vec2(fs, filtered ? fs + 1.0 : fs))), configS, boundsS);
    ivec2 rows = tileCoordinates(ivec2(floor(vec2(ft, filtered ? ft + 1.0 : ft))), configT, boundsT);
    // RDP three-point filtering consumes only the three texels of either
    // triangular half: its corner first, then the two beside the diagonal.
    // The last texel serves the midpoint correction only.
    if (weights.x + weights.y > 1.0) {
        weights = 1.0 - weights;
        columns = columns.yx;
        rows = rows.yx;
    }
    if (!filtered) weights = vec2(0.0);
    uvec4 texS = uvec4(max(columns.xyxy, 0));
    uvec4 texT = uvec4(max(rows.xxyy, 0));

    uint line = second ? CMD(44u) : DRAW_TILE_LINE;
    uint base = second ? CMD(45u) : DRAW_TILE_TMEM;
    uint format = second ? CMD(46u) : DRAW_TILE_FORMAT;
    uint size = second ? CMD(47u) : DRAW_TILE_SIZE;
    uint palette = second ? CMD(52u) : (DRAW_FLAGS & 15u);
    // A palette lookup is selected by OtherModes.TLUT enable, not by the
    // tile-format field alone. TLUT index addressing depends on both tile
    // size and format, with the hardware decoder's 16-entry selection.
    bool lookup = (DRAW_MODES_HI & 0x8000u) != 0u;
    uint mode = (size << 2u) | ((format + 2u) & 3u);
    bool nibbles = lookup ? mode <= 3u : size == 0u;
    bool halves = lookup ? mode <= 2u : size == 0u;
    bool pairs = lookup ? mode > 7u && mode != 11u && mode != 15u : size >= 2u;
    // Tile.Line counts 64-bit TMEM words even for planar RGBA32.
    // Each of its RG and BA planes advances by the full line stride.
    uvec4 address = base * 8u + texT * (line * 8u) + ((texS << (pairs ? 1u : 0u)) >> (halves ? 1u : 0u));
    address ^= (texT & 1u) << 2u;
    // Indexed texels occupy the lower TMEM banks; palette entries live
    // exclusively in the upper banks, with four copies of each entry.
    // RGBA32 stores R/G in low TMEM and B/A in high TMEM.
    bool planar = !lookup && format == 0u && size == 3u;
    if (lookup || planar) address &= 2047u;
    uvec4 words = tmemWords(address);
    uvec4 raw = !lookup && size >= 2u ? tmemHalfwords(words, address) : tmemBytes(words, address);
    if (nibbles) raw = (raw >> ((~texS & 1u) * 4u)) & 15u;
    if (lookup || planar) {
        uvec4 upper = lookup ? 2048u + ((nibbles ? raw | (palette << 4u) : raw) & 255u) * 8u : address + 2048u;
        uvec4 entries = tmemHalfwords(tmemWords(upper), upper);
        raw = lookup ? entries : (raw << 16u) | entries;
    }
    // Every format is four fields of the raw texel: a shift and a largest value each.
    uvec4 shifts = uvec4(0u);
    uvec4 limits = uvec4(255u);
    if (lookup ? ((DRAW_MODES_HI >> 14u) & 1u) == 0u : format == 0u && size == 2u) {
        shifts = uvec4(11u, 6u, 1u, 0u);
        limits = uvec4(31u, 31u, 31u, 1u);
    } else if (lookup || (format == 3u && size == 2u)) {
        shifts = uvec4(8u, 8u, 8u, 0u);
    } else if (planar) {
        shifts = uvec4(24u, 16u, 8u, 0u);
    } else if (size == 0u) {
        if (format == 2u || format == 0u) raw += palette * 16u;
        else if (format == 3u) {
            shifts = uvec4(1u, 1u, 1u, 0u);
            limits = uvec4(7u, 7u, 7u, 1u);
        } else limits = uvec4(15u);
    } else if (format == 3u && size == 1u) {
        shifts = uvec4(4u, 4u, 4u, 0u);
        limits = uvec4(15u);
    } else if (format == 4u) {
        raw = tmemBytes(words, address);
    } else if (size != 1u || (format != 0u && format != 2u)) {
        raw = uvec4(0u);
    }
    vec4 red = vec4((raw >> shifts.x) & limits.x) / float(limits.x);
    vec4 green = vec4((raw >> shifts.y) & limits.y) / float(limits.y);
    vec4 blue = vec4((raw >> shifts.z) & limits.z) / float(limits.z);
    vec4 alpha = vec4((raw >> shifts.w) & limits.w) / float(limits.w);
    if (!lookup && format == 1u && size == 2u) {
        // YUV16 shares U and V between a pair of adjacent Y samples.
        // All three YUV bytes are in the same aligned TMEM word.
        vec4 u = vec4(words >> 24u) - 128.0;
        vec4 v = vec4((words >> 8u) & 255u) - 128.0;
        vec4 y = vec4((words >> ((~address & 2u) * 8u)) & 255u);
        int k0 = int(CMD(62u) << 23u) >> 23;
        int k1 = int((CMD(62u) >> 9u) << 23u) >> 23;
        int k2 = int(CMD(63u) << 23u) >> 23;
        int k3 = int((CMD(63u) >> 9u) << 23u) >> 23;
        red = clamp((y + float(k0) * v * (1.0 / 128.0)) / 255.0, 0.0, 1.0);
        green = clamp((y + float(k1) * u * (1.0 / 128.0) + float(k2) * v * (1.0 / 128.0)) / 255.0, 0.0, 1.0);
        blue = clamp((y + float(k3) * u * (1.0 / 128.0)) / 255.0, 0.0, 1.0);
        alpha = vec4(1.0);
    }
    if (middle)
        return vec4(dot(red, vec4(0.25)), dot(green, vec4(0.25)), dot(blue, vec4(0.25)), dot(alpha, vec4(0.25)));
    vec4 first = vec4(red.x, green.x, blue.x, alpha.x);
    return first + weights.x * (vec4(red.y, green.y, blue.y, alpha.y) - first) +
        weights.y * (vec4(red.z, green.z, blue.z, alpha.z) - first);
}
// N64 color combiner: RGB and alpha each compute (A - B) * C + D.
// In one-cycle mode, the second set of mux fields is the active set.
// The native pixel being drawn, for the noise input.
uint noiseX, noiseY;
float noiseInput() {
    // Noise is part of the original RDP pixel state, not a new random
    // value for every enhanced sample of that pixel.
    uint seed = noiseX * 1664525u + noiseY * 1013904223u + 0x9e3779b9u;
    seed ^= seed >> 16u;
    seed *= 2246822519u;
    return float((seed >> 24u) & 255u) / 255.0;
}
float currentLodFraction = 0.0;
vec4 unpackRGBA(uint word) {
    return vec4(float((word >> 24u) & 255u), float((word >> 16u) & 255u),
                float((word >> 8u) & 255u), float(word & 255u)) / 255.0;
}
vec4 framebufferRGBA(uint pixel, uint size) {
    if (size == 3u) return unpackRGBA(pixel);
    // An 8-bit color image reads its byte as R, G and B (memory alpha is
    // the full-coverage 0xE0, set from oldCoverage by the caller).
    if (size == 1u) return vec4(vec3(float(pixel & 255u) / 255.0), 1.0);
    return vec4(float((pixel >> 11u) & 31u) / 31.0,
                float((pixel >> 6u) & 31u) / 31.0,
                float((pixel >> 1u) & 31u) / 31.0, float(pixel & 1u));
}
// Blender cycle 0 is the GBL_c1 field (bits 31..18 step 4); cycle 1 is GBL_c2.
// 1-cycle mode uses cycle 0, unlike the combiner, which uses its cycle 1.
// Only the final cycle of a non-forced blend normalizes by (A + B); the first
// cycle of 2-cycle mode and every FORCE_BL blend are plain P*A + M*B.
vec3 blendColorInput(uint select, vec3 incoming, vec3 memoryColor, vec3 blendColor, vec3 fogColor) {
    vec3 low = mix(incoming, memoryColor, bvec3((select & 1u) != 0u));
    vec3 high = mix(blendColor, fogColor, bvec3((select & 1u) != 0u));
    return mix(low, high, bvec3((select & 2u) != 0u));
}
vec4 blendCycle(uint cycle, bool normalize, vec4 incoming, vec4 memoryColor, vec4 blendColor, vec4 fogColor, float shadeAlpha) {
    uint mux = DRAW_MODES_LO >> (cycle == 0u ? 18u : 16u);
    vec4 alphas = vec4(equal(uvec4((mux >> 8u) & 3u), uvec4(0u, 1u, 2u, 3u)));
    float av = dot(alphas, vec4(incoming.a, fogColor.a, shadeAlpha, 0.0));
    alphas = vec4(equal(uvec4(mux & 3u), uvec4(0u, 1u, 2u, 3u)));
    float bv = dot(alphas, vec4(1.0 - av, memoryColor.a, 1.0, 0.0));
    vec3 blended = blendColorInput((mux >> 12u) & 3u, incoming.rgb, memoryColor.rgb, blendColor.rgb, fogColor.rgb) * av +
        blendColorInput((mux >> 4u) & 3u, incoming.rgb, memoryColor.rgb, blendColor.rgb, fogColor.rgb) * bv;
    float sum = av + bv;
    if (normalize) blended = sum > 0.0 ? blended / sum : incoming.rgb;
    return vec4(clamp(blended, 0.0, 1.0), incoming.a);
}
// A blender cycle reads memory color when P or M selects it (selector 1).
bool blendCycleReadsMemory(uint cycle) {
    uint shift = cycle == 0u ? 0u : 2u;
    return ((DRAW_MODES_LO >> (30u - shift)) & 3u) == 1u || ((DRAW_MODES_LO >> (22u - shift)) & 3u) == 1u;
}
vec3 colorMux(uint select, uint operand, vec4 combined, vec4 texel, vec4 texel1, vec4 shade,
              vec4 primitive, vec4 environment) {
    if (select == 0u) return combined.rgb;
    if (select == 1u) return texel.rgb;
    if (select == 2u) return texel1.rgb;
    if (select == 3u) return primitive.rgb;
    if (select == 4u) return shade.rgb;
    if (select == 5u) return environment.rgb;
    if (operand == 0u) {
        if (select == 6u) return vec3(1.0);
        if (select == 7u) return vec3(noiseInput());
    }
    if (operand == 1u) {
        if (select == 6u) return unpackRGBA(CMD(56u)).rgb; // KEY_CENTER
        if (select == 7u) return vec3(float(int(CMD(59u) << 23u) >> 23) / 255.0); // K4
    }
    if (operand == 3u && select == 6u) return vec3(1.0);
    if (operand == 2u) {
        if (select == 6u) return unpackRGBA(CMD(57u)).rgb; // KEY_SCALE
        if (select == 7u) return vec3(combined.a);
        if (select == 8u) return vec3(texel.a);
        if (select == 9u) return vec3(texel1.a);
        if (select == 10u) return vec3(primitive.a);
        if (select == 11u) return vec3(shade.a);
        if (select == 12u) return vec3(environment.a);
        if (select == 13u) return vec3(currentLodFraction);
        if (select == 14u) return vec3(float(CMD(55u) & 255u) / 255.0);
        if (select == 15u) return vec3(float(int(CMD(60u) << 23u) >> 23) / 255.0); // K5
    }
    return vec3(0.0);
}
float alphaMux(uint select, uint operand, vec4 combined, vec4 texel, vec4 texel1, vec4 shade,
               vec4 primitive, vec4 environment) {
    // Alpha coefficient C has a different mux table from coefficients
    // A, B and D. Only C encodes LOD fraction at 0 and primitive LOD
    // fraction at 6. The other three muxes encode 1.0 at 6 and 0.0 at 7.
    if (select == 0u) return operand == 2u ? currentLodFraction : combined.a;
    if (select == 1u) return texel.a;
    if (select == 2u) return texel1.a;
    if (select == 3u) return primitive.a;
    if (select == 4u) return shade.a;
    if (select == 5u) return environment.a;
    if (select == 6u) return operand == 2u ? float(CMD(55u) & 255u) / 255.0 : 1.0;
    return 0.0;
}
vec4 combineCycle(uint cycle, vec4 combined, vec4 texel, vec4 texel1, vec4 shade,
                  vec4 primitive, vec4 environment) {
    uint a = cycle == 0u ? (DRAW_COMBINE_HI >> 20u) & 15u : (DRAW_COMBINE_HI >> 5u) & 15u;
    uint b = cycle == 0u ? (DRAW_COMBINE_LO >> 28u) & 15u : (DRAW_COMBINE_LO >> 24u) & 15u;
    uint c = cycle == 0u ? (DRAW_COMBINE_HI >> 15u) & 31u : DRAW_COMBINE_HI & 31u;
    uint e = cycle == 0u ? (DRAW_COMBINE_LO >> 15u) & 7u : (DRAW_COMBINE_LO >> 6u) & 7u;
    uint aa = cycle == 0u ? (DRAW_COMBINE_HI >> 12u) & 7u : (DRAW_COMBINE_LO >> 21u) & 7u;
    uint ab = cycle == 0u ? (DRAW_COMBINE_LO >> 12u) & 7u : (DRAW_COMBINE_LO >> 3u) & 7u;
    uint ac = cycle == 0u ? (DRAW_COMBINE_HI >> 9u) & 7u : (DRAW_COMBINE_LO >> 18u) & 7u;
    uint ad = cycle == 0u ? (DRAW_COMBINE_LO >> 9u) & 7u : DRAW_COMBINE_LO & 7u;
    vec3 rgb = (colorMux(a, 0u, combined, texel, texel1, shade, primitive, environment) -
                colorMux(b, 1u, combined, texel, texel1, shade, primitive, environment)) *
                colorMux(c, 2u, combined, texel, texel1, shade, primitive, environment) +
                colorMux(e, 3u, combined, texel, texel1, shade, primitive, environment);
    float alpha = (alphaMux(aa, 0u, combined, texel, texel1, shade, primitive, environment) -
                   alphaMux(ab, 1u, combined, texel, texel1, shade, primitive, environment)) *
                   alphaMux(ac, 2u, combined, texel, texel1, shade, primitive, environment) +
                   alphaMux(ad, 3u, combined, texel, texel1, shade, primitive, environment);
    return clamp(vec4(rgb, alpha), 0.0, 1.0);
}
uint ditherValue(uint x, uint y, uint selector) {
    // Both 4x4 patterns, four bits a pixel: some GPUs build a table again for every pixel.
    uint index = ((y & 3u) << 2u) | (x & 3u);
    if (selector == 0u) return ((index < 8u ? 0x35247160u : 0x06174253u) >> ((index & 7u) * 4u)) & 7u;
    if (selector == 1u) return ((index < 8u ? 0x37265140u : 0x26374051u) >> ((index & 7u) * 4u)) & 7u;
    if (selector == 2u) {
        uint noise = x * 1664525u + y * 1013904223u + 0x9e3779b9u;
        noise ^= noise >> 16u;
        noise *= 2246822519u;
        return (noise >> 16u) & 7u;
    }
    return 0u;
}
uint combineWord(uint oldWord, uint pixel, uint lane) {
    return lane == 0u ? (oldWord & 0x0000ffffu) | (pixel << 16u)
                      : (oldWord & 0xffff0000u) | pixel;
}
// 8-bit color images: four pixels share an RDRAM word, owned by up to two
// invocations (and, at unaligned tile edges, two workgroups). Each byte has
// one owner, so byte-masked atomics on the word keep the neighbours' bytes;
// these words never enter the per-invocation slot cache.
uint byteShift(uint address) { return (3u - (address & 3u)) * 8u; }
uint loadColorByte(uint address) {
    return (ram.words[address >> 2u] >> byteShift(address)) & 255u;
}
void storeColorByte(uint address, uint value) {
    uint shift = byteShift(address);
    atomicAnd(ram.words[address >> 2u], ~(255u << shift));
    atomicOr(ram.words[address >> 2u], (value & 255u) << shift);
}
// Z memory holds a 14-bit exponent/mantissa and two high Delta-Z bits.
// Compare against expanded 18-bit 15.3 Z, not against the stored word.
uint expandDepth(uint encoded) {
    uint exponent = (encoded >> 11u) & 7u;
    uint mantissa = encoded & 2047u;
    return (mantissa << (6u - min(exponent, 6u))) + 0x40000u - (0x40000u >> exponent);
}
uint compressDepth(uint value) {
    uint exponent = 0u;
    uint offset = 0u;
    uint shift = 6u;
    if (value >= 0x3f800u) { exponent = 7u; offset = 0x3f800u; shift = 0u; }
    else if (value >= 0x3f000u) { exponent = 6u; offset = 0x3f000u; shift = 0u; }
    else if (value >= 0x3e000u) { exponent = 5u; offset = 0x3e000u; shift = 1u; }
    else if (value >= 0x3c000u) { exponent = 4u; offset = 0x3c000u; shift = 2u; }
    else if (value >= 0x38000u) { exponent = 3u; offset = 0x38000u; shift = 3u; }
    else if (value >= 0x30000u) { exponent = 2u; offset = 0x30000u; shift = 4u; }
    else if (value >= 0x20000u) { exponent = 1u; offset = 0x20000u; shift = 5u; }
    return (exponent << 11u) | ((value - offset) >> shift);
}
// Stored depth contains the high two bits of log2(dZ); the low two
// reside in the two hidden RDRAM bits, represented in the GPU metadata.
uint depthTolerance(uint a, uint b) {
    uint m = max(a, b);
    return (1u << uint(findMSB(max(m, 1u)))) << 3u;
}
bool depthPass(uint mode, uint incoming, uint stored, uint tolerance,
               uint incomingDelta, uint oldCoverage, inout uint coverageCount,
               out bool blendRequired) {
    bool overflow = oldCoverage + coverageCount >= 8u;
    bool infront = incoming < stored;
    bool farther = incoming + tolerance >= stored;
    bool nearer = incoming <= stored + tolerance;
    bool maximum = stored == 0x3ffffu;
    bool antialias = (DRAW_MODES_LO & 8u) != 0u;
    bool force = (DRAW_MODES_LO & (1u << 14u)) != 0u;
    blendRequired = force || (antialias && !overflow && farther);
    if (mode == 0u) return maximum || (overflow ? infront : nearer);
    if (mode == 1u) {
        if (infront && farther && overflow) {
            uint dz = uint(findMSB(max(incomingDelta, 1u)));
            uint amount = ((stored >> dz) - (incoming >> dz)) & 15u;
            coverageCount = max(1u, min(8u, (amount * coverageCount) >> 3u));
            return true;
        }
        return maximum || (overflow ? infront : nearer);
    }
    if (mode == 2u) return infront || maximum;
    return !maximum && farther && nearer;
}
uint depthDelta(int gradX, int gradY) {
    // The RDP sums the absolute integer halves of dZ/dX and dZ/dY,
    // then rounds the result to a power of two for the delta-Z test.
    uint magnitude = uint(min(32768, abs(gradX >> 16) + abs(gradY >> 16)));
    if (magnitude <= 1u) return 1u;
    return 1u << uint(findMSB(magnitude - 1u) + 1);
}
uint compressDelta(uint value) {
    return uint(findMSB(max(value, 1u)));
}
// The old pixel and depth are read once, before texturing. The test runs there too unless the
// draw's coverage depends on its alpha. It lives through the whole texture and combiner work,
// so it holds only what cannot be worked out again: registers are what smaller GPUs run out of.
struct PixelDepthState {
    uint z;        // incoming Z, bits 18-22 log2 of its delta
    uint coverage; // incoming, bits 4-7 old
    uint stored;   // old Z, bits 18-22 its delta
    bool blendRequired;
#ifdef ENHANCED
    uint previousColorSample;
#endif
};
uint colorAddress(uint nativeX, uint nativeY) {
    return DRAW_ADDRESS + (nativeY * DRAW_WIDTH + nativeX) * (DRAW_SIZE == 1u ? 1u : DRAW_SIZE == 2u ? 2u : 4u);
}
uint depthAddress(uint nativeX, uint nativeY) {
    return DRAW_DEPTH + (nativeY * DRAW_WIDTH + nativeX) * 2u;
}
#ifdef ENHANCED
uint enhancedIndex(uint address) {
    uint scale = seg.tilesX;
    return (address >> 1u) * scale * scale + pairSubY * scale + pairSubX;
}
#endif
uint pixelZ(uint zIndex, bool primitiveZ, float dx, float dy, float subpixelX, float subpixelY, float edgeOffset) {
    if (primitiveZ)
        return (((DRAW_FLAGS >> 16u) & 32767u) << 3u) | (compressDelta(max(1u, (CMD(55u) >> 8u) & 65535u)) << 18u);
    int gradX = int(CMD(zIndex + 1u));
    int gradY = int(CMD(zIndex + 3u));
    float z = float(int(CMD(zIndex)));
    z += (dx + subpixelX) * float(gradX);
    z += (dy + edgeOffset) * float(int(CMD(zIndex + 2u)));
    z += (subpixelY - edgeOffset) * float(gradY);
    return uint(clamp(z / 8192.0, 0.0, 262143.0)) | (compressDelta(depthDelta(gradX, gradY)) << 18u);
}
bool readPixelState(uint nativeX, uint nativeY, uint lane, bool depthEnabled, bool imageRead, inout PixelDepthState p) {
    uint address = colorAddress(nativeX, nativeY);
    if (address > 8388608u - (DRAW_SIZE == 1u ? 1u : DRAW_SIZE == 2u ? 2u : 4u)) return false;
    uint oldCoverage = 7u;
#ifdef ENHANCED
    // A read-only opaque draw does not need the previous enhanced color.
    // When image-read is enabled, the enhanced coverage supersedes native
    // coverage if it is initialized; fetch native coverage only for fallback.
    // Forced blending still needs the previous color without image-read.
    p.previousColorSample = 0u;
    if (imageRead || (DRAW_MODES_LO & (1u << 14u)) != 0u) {
        p.previousColorSample = readEnhancedColor(lane, enhancedIndex(address));
        if (imageRead)
            oldCoverage = (p.previousColorSample & 0x80u) != 0u ?
                p.previousColorSample & 7u : loadCoverage(lane, address >> 1u) & 7u;
    }
#else
    // 8-bit images always read back as fully covered (memory alpha 0xE0).
    if (imageRead && DRAW_SIZE != 1u) oldCoverage = loadCoverage(lane, address >> 1u) & 7u;
#endif
    p.coverage |= oldCoverage << 4u;
    p.stored = 0u;
    if (!depthEnabled) return true;
    address = depthAddress(nativeX, nativeY);
    if (address > 8388606u) return false;
    if ((DRAW_MODES_LO & 0x10u) == 0u) return true;
#ifdef ENHANCED
    // An initialized enhanced sample holds the exact Z and delta.
    uint previousSample = readEnhancedDepth(lane, enhancedIndex(address));
    if ((previousSample & 0x80000000u) != 0u) {
        p.stored = previousSample & 0x7fffffu;
    } else
#endif
    {
        uint oldDepth = loadSlot2(address >> 2u);
        oldDepth = ((address >> 1u) & 1u) == 0u ? oldDepth >> 16u : oldDepth & 65535u;
        p.stored = expandDepth(oldDepth >> 2u) |
            ((((oldDepth & 3u) << 2u) | ((loadDepthCoverage(lane, address >> 1u) >> 3u) & 3u)) << 18u);
    }
    return true;
}
bool testPixel(float alpha, bool depthEnabled, uint zMode, inout PixelDepthState p) {
    uint incoming = p.coverage & 15u;
    uint oldCoverage = p.coverage >> 4u;
    if ((DRAW_MODES_LO & (1u << 12u)) != 0u)
        incoming = uint(clamp(round(float(incoming) * alpha), 0.0, 8.0));
    if (incoming == 0u) return false;
    p.blendRequired = (DRAW_MODES_LO & (1u << 14u)) != 0u ||
        ((DRAW_MODES_LO & 8u) != 0u && oldCoverage + incoming < 8u);
    bool visible = true;
    if (depthEnabled && (DRAW_MODES_LO & 0x10u) != 0u) {
        uint newDelta = 1u << (p.z >> 18u);
        uint tolerance = depthTolerance(newDelta, 1u << (p.stored >> 18u));
        visible = depthPass(zMode, p.z & 0x3ffffu, p.stored & 0x3ffffu, tolerance, newDelta, oldCoverage, incoming, p.blendRequired);
    }
    p.coverage = incoming | (oldCoverage << 4u);
    return visible;
}
uint highHalves(uint whole, uint fraction) { return (whole & 0xffff0000u) | (fraction >> 16u); }
uint lowHalves(uint whole, uint fraction) { return (whole << 16u) | (fraction & 65535u); }
uvec4 shadeWords(uint index) {
    uvec2 high = uvec2(CMD(index), CMD(index + 1u));
    uvec2 low = uvec2(CMD(index + 4u), CMD(index + 5u));
    return uvec4(high.xxyy & uvec4(0xffff0000u, 65535u, 0xffff0000u, 65535u)) * uvec4(1u, 65536u, 1u, 65536u) |
        ((low.xxyy >> uvec4(16u, 0u, 16u, 0u)) & 65535u);
}
void drawPixel(uint lane) {
#ifdef ENHANCED
    // Enhanced samples are keyed by 16-bit address; 8-bit images render only
    // in the native pass (GPU.BuildResolveRegions forces it for them).
    if (DRAW_WIDTH == 0u || DRAW_SIZE < 2u || DRAW_SIZE > 3u || DRAW_BOTTOM <= DRAW_TOP) return;
#else
    if (DRAW_WIDTH == 0u || DRAW_SIZE < 1u || DRAW_SIZE > 3u || DRAW_BOTTOM <= DRAW_TOP) return;
#endif
    uint scale = 1u;
#ifdef ENHANCED
    scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
#endif
    bool textureRectangle = DRAW_OPCODE == 0x24u || DRAW_OPCODE == 0x25u;
    bool rectangle = textureRectangle || DRAW_OPCODE == 0x36u;
    uint shadeIndex = 8u;
    uint texIndex = 8u + (((DRAW_OPCODE & 4u) != 0u) ? 16u : 0u);
    uint zIndex = texIndex + (((DRAW_OPCODE & 2u) != 0u) ? 16u : 0u);
    // Only triangles carry edge-walker coefficients. Texture and fill
    // rectangles can execute thousands of times per tile without ever using
    // the eight edge command words, so do not fetch/decode them for rectangles.
    int yhQuarter = 0, ymQuarter = 0, ylQuarter = 0, yhBaseQuarter = 0;
    int xhFixed = 0, xmFixed = 0, xlFixed = 0;
    int majorStep = 0, middleStep = 0, lowStep = 0, spanQuarter = 0;
    float yhBase = 0.0;
    bool flip = false, offsetSpan = false;
    uint drawFlags = DRAWWORD(61u);
    if (!rectangle) {
        yhQuarter = int(DRAWWORD(52u));
        ymQuarter = int(DRAWWORD(53u));
        ylQuarter = int(DRAWWORD(54u));
        // XH/XM use YH's scanline; XL is anchored to YM.
        yhBaseQuarter = yhQuarter & ~3;
        yhBase = float(yhBaseQuarter) * 0.25;
        xhFixed = int(DRAWWORD(55u));
        xmFixed = int(DRAWWORD(56u));
        xlFixed = int(DRAWWORD(57u));
        majorStep = int(DRAWWORD(58u));
        middleStep = int(DRAWWORD(59u));
        lowStep = int(DRAWWORD(60u));
        flip = (drawFlags & 1u) != 0u;
        offsetSpan = (majorStep < 0) == flip;
        spanQuarter = offsetSpan ? 3 : 0;
    }
    bool hasShade = !rectangle && (DRAW_OPCODE & 4u) != 0u;
    // A tile variant compiled without a feature serves only segments whose draws never
    // use it (RDPSegments.DrawFeatures): the feature's code is compiled out, not skipped.
#ifdef NO_TEXTURE
    const bool hasTexture = false;
#else
    bool hasTexture = textureRectangle || (!rectangle && (DRAW_OPCODE & 2u) != 0u);
#endif
    // Only textured operations consume TMEM versions. Skip this storage-buffer
    // lookup for fills, shaded triangles without texture, and plain rectangles.
    bool primitiveZ = (DRAW_MODES_LO & 4u) != 0u;
#ifdef NO_DEPTH
    const bool hasZ = false;
#else
    bool hasZ = (!rectangle && (DRAW_OPCODE & 1u) != 0u) || primitiveZ;
#endif
    uint cycleType = (DRAW_MODES_HI >> 20u) & 3u;
#ifdef NO_LOD_TILES
    const bool secondTile = false;
#else
    bool secondTile = (drawFlags & 2u) != 0u;
#endif
#ifdef NO_LOD_TILES
    const bool useLod = false;
#else
    bool useLod = (drawFlags & 8u) != 0u;
#endif
    // Decode immutable texture state once per draw. Previously both pixels
    // fetched these parameters again for every first/second texture sample.
    bool imageRead = (DRAW_MODES_LO & (1u << 6u)) != 0u;
    uint zMode = (DRAW_MODES_LO >> 10u) & 3u;

    bool perspective = hasTexture && !textureRectangle && (DRAW_MODES_HI & (1u << 19u)) != 0u;


    // Keep the original scalar interpolation order and fixed-point decoding,
    // but perform the command-word unpack only once for both pixel lanes.
    bool depthEnabled = hasZ && (DRAW_MODES_LO & 0x30u) != 0u &&
        DRAW_DEPTH != 0u && cycleType < 2u;
    bool earlyDepth = depthEnabled && (DRAW_MODES_LO & 0x10u) != 0u &&
        (DRAW_MODES_LO & ((1u << 12u) | 3u)) == 0u &&
        (DRAW_MODES_HI & (1u << 8u)) == 0u;
    do {
#ifdef ENHANCED
        uint x = pairX + lane;
        uint y = pairY;
        uint stride = DRAW_WIDTH * scale;
        if (x >= stride) { x -= stride; y++; }
        // Enhanced samples are independently stored, not packed RDRAM words.
        // The last pair of an odd-width scanline must not enter the next row.
        if (x >= uint(ceil(float(DRAW_WIDTH) * factor)) ||
            y >= uint(ceil(float(DRAW_BOTTOM) * factor))) continue;
        float pixelX = (float(x) + 0.5) / factor;
        float pixelY = (float(y) + 0.5) / factor;
        uint nativeX = pairNativeX;
        uint nativeY = pairNativeY;
        // The native interpolator evaluates attributes at integer pixel
        // coordinates. Center the enhanced subpixels on that same origin,
        // while keeping their physical positions for edge coverage.
        float attributeX = pixelX - 0.5;
        float attributeY = pixelY - 0.5;
#else
        uint x = pairX + lane;
        uint y = pairY;
        if (x >= DRAW_WIDTH) { x -= DRAW_WIDTH; y++; }
        if (y >= DRAW_BOTTOM) return;
        uint nativeX = x;
        uint nativeY = y;
        float pixelX = float(x);
        float pixelY = float(y);
#endif
        if (nativeY < DRAW_TOP) continue;
        if (nativeX < DRAW_LEFT || nativeX >= DRAW_RIGHT ||
            nativeX < DRAW_SC_LEFT || nativeX >= min(DRAW_SC_RIGHT, DRAW_WIDTH) ||
            nativeY < DRAW_SC_TOP || nativeY >= DRAW_SC_BOTTOM) continue;
        float dx = 0.0;
        float dy = 0.0;
        float texDx = 0.0;
        float texDy = 0.0;
        float edgeOffset = 0.0;
        float subpixelX = 0.0;
        float subpixelY = 0.0;
        uint coverage = 8u;
        bool cvbit = rectangle;
        if (rectangle) {
            if (nativeX < DRAW_LEFT || nativeX >= DRAW_RIGHT || nativeY < DRAW_TOP || nativeY >= DRAW_BOTTOM) continue;
            // Attributes are evaluated at the integer pixel (as for triangles): with
            // DsDx = 1, S lands exactly on texels; a half-texel offset would blend
            // every texel with its neighbour and reach past a tile's last texel.
#ifdef ENHANCED
            // Texture rectangles use the native RDP pixel's S/T coordinates.
            // Subpixel evaluation is appropriate for triangles, but it must
            // not advance a rectangle's texel index partway through a native
            // pixel: copy/point-sampled sprites otherwise acquire horizontal
            // seams when fractional S/T values cross a texel boundary.
            dx = float(nativeX) - float(DRAW_LEFT);
            dy = float(nativeY) - float(DRAW_TOP);
#else
            dx = pixelX - float(DRAW_LEFT);
            dy = pixelY - float(DRAW_TOP);
#endif
            texDx = dx;
            texDy = dy;
        } else {
#ifdef ENHANCED
            float yQuarter = pixelY * 4.0;
            bool covered = false;
            if (yQuarter >= float(yhQuarter) && yQuarter < float(ylQuarter)) {
                float major = (float(xhFixed) + (yQuarter - float(yhBaseQuarter)) * float(majorStep)) / 65536.0;
                float minor = yQuarter < float(ymQuarter)
                    ? (float(xmFixed) + (yQuarter - float(yhBaseQuarter)) * float(middleStep)) / 65536.0
                    : (float(xlFixed) + (yQuarter - float(ymQuarter)) * float(lowStep)) / 65536.0;
                float leftEdge = flip ? major : minor;
                float rightEdge = flip ? minor : major;
                covered = pixelX >= leftEdge && pixelX < rightEdge;
            }
            if (!covered) {
                // The hardware has eight checkerboard coverage points in a
                // native pixel, whereas enhanced pixel centers form a different
                // sample lattice. A very small triangle may cover a hardware
                // point without covering any enhanced center. Preserve that
                // coverage in the enhanced pixel containing the hardware point.
                ivec4 rows = int(nativeY) * 4 + ivec4(0, 1, 2, 3);
                uvec4 valid = uvec4(equal(uvec4(0u, 1u, 2u, 3u) * scale / 4u, uvec4(pairSubY))) &
                    uvec4(greaterThanEqual(rows, ivec4(yhQuarter))) & uvec4(lessThan(rows, ivec4(ylQuarter)));
                // Non-AA mode uses only the hardware's CVGBIT sample.
                bool antialias = (DRAW_MODES_LO & 8u) != 0u;
                if (!antialias) valid.yzw = uvec3(0u);
                if ((valid.x | valid.y | valid.z | valid.w) != 0u) {
                    ivec4 major = edgeEighths(xhFixed + (rows - yhBaseQuarter) * majorStep);
                    ivec4 minor = edgeEighths(mix(xlFixed + (rows - ymQuarter) * lowStep,
                        xmFixed + (rows - yhBaseQuarter) * middleStep, lessThan(rows, ivec4(ymQuarter))));
                    ivec4 first = int(nativeX) * 8 + ivec4(0, 2, 0, 2);
                    ivec4 left = flip ? major : minor;
                    ivec4 right = flip ? minor : major;
                    uvec4 inside = uvec4(equal(uvec4(0u, 1u, 0u, 1u) * scale / 4u, uvec4(pairSubX))) &
                        uvec4(greaterThanEqual(first, left)) & uvec4(lessThan(first, right));
                    if (antialias)
                        inside |= uvec4(equal(uvec4(2u, 3u, 2u, 3u) * scale / 4u, uvec4(pairSubX))) &
                            uvec4(greaterThanEqual(first + 4, left)) & uvec4(lessThan(first + 4, right));
                    inside &= valid;
                    covered = (inside.x | inside.y | inside.z | inside.w) != 0u;
                }
            }
            if (!covered) continue;
            // Evaluate the major-edge interpolation origin continuously at
            // the enhanced sample, not once per native scanline. Snapping it
            // to nativeY creates a one-pixel discontinuity in S/T/W on
            // sloping spans, visible as stretched texture bands.
            float spanYQuarter = attributeY * 4.0 + float(spanQuarter);
            float majorAtSpan = (float(xhFixed) +
                (spanYQuarter - float(yhBaseQuarter)) * float(majorStep)) / 65536.0;
            dx = attributeX - majorAtSpan;
            dy = attributeY - yhBase;
            // Shifting the major-edge origin to the last quarter-row also
            // requires the matching dV/de - dV/dy correction, as at 1x.
            edgeOffset = float(spanQuarter) * 0.25;
            texDx = dx;
            texDy = dy;
            coverage = 8u;
            cvbit = true;
#else
            // Evaluate each quarter-row's two hardware edges once for the
            // pixel pair, then derive the eight checkerboard sample bits.
            // A 32-bit 16bpp RDRAM word can straddle scanlines on odd widths:
            // reload the edges if the second lane changes Y.
            ivec4 edgeLeft, edgeRight;
            bvec4 edgeValid;
            int maxLeft, minRight, minLeft, maxRight;
            {
                ivec4 rows = int(y) * 4 + ivec4(0, 1, 2, 3);
                edgeValid = bvec4(uvec4(greaterThanEqual(rows, ivec4(yhQuarter))) & uvec4(lessThan(rows, ivec4(ylQuarter))));
                ivec4 major = edgeEighths(xhFixed + (rows - yhBaseQuarter) * majorStep);
                ivec4 minor = edgeEighths(mix(xlFixed + (rows - ymQuarter) * lowStep,
                    xmFixed + (rows - yhBaseQuarter) * middleStep, lessThan(rows, ivec4(ymQuarter))));
                edgeLeft = flip ? major : minor;
                edgeRight = flip ? minor : major;
                ivec4 low = mix(ivec4(2147483647), edgeLeft, edgeValid);
                ivec4 high = mix(ivec4(-2147483647), edgeLeft, edgeValid);
                minLeft = min(min(low.x, low.y), min(low.z, low.w));
                maxLeft = max(max(high.x, high.y), max(high.z, high.w));
                low = mix(ivec4(2147483647), edgeRight, edgeValid);
                high = mix(ivec4(-2147483647), edgeRight, edgeValid);
                minRight = min(min(low.x, low.y), min(low.z, low.w));
                maxRight = max(max(high.x, high.y), max(high.z, high.w));
            }
            if (!any(edgeValid)) continue;
            int pixelEighth = int(x) * 8;
            // Interior pixels take no individual sample tests. All four
            // subscanlines must exist and cover samples [0..6] for this path.
            if (all(edgeValid) && pixelEighth >= maxLeft &&
                pixelEighth + 6 < minRight) {
                coverage = 8u;
                cvbit = true;
            } else {
                // This conservative bound rejects only pixels that cannot
                // contain any checkerboard sample on any valid quarter-row.
                if (pixelEighth + 6 < minLeft || pixelEighth >= maxRight) continue;
                ivec4 first = pixelEighth + ivec4(0, 2, 0, 2);
                uvec4 inside = uvec4(edgeValid) & uvec4(greaterThanEqual(first, edgeLeft)) & uvec4(lessThan(first, edgeRight));
                uvec4 second = uvec4(edgeValid) & uvec4(greaterThanEqual(first + 4, edgeLeft)) & uvec4(lessThan(first + 4, edgeRight));
                uvec4 bits = (inside | (second << 1u)) << uvec4(0u, 2u, 4u, 6u);
                uint mask = bits.x | bits.y | bits.z | bits.w;
                if (mask == 0u) continue;
                coverage = uint(bitCount(mask));
                cvbit = (mask & 1u) != 0u;
                if (coverage != 8u) {
                    int firstSample = findLSB(mask);
                    int firstRow = firstSample >> 1;
                    subpixelX = float((firstSample & 1) * 2 + (firstRow & 1)) * 0.25;
                    subpixelY = float(firstRow) * 0.25;
                }
            }
            if ((DRAW_MODES_LO & 8u) == 0u && !cvbit) continue;
            // A span's interpolants are based on the major edge at the
            // selected quarter-row, not the geometric centroid of covered
            // samples. The last-quarter-row case adds 3/4 (dV/de - dV/dy)
            // to the row origin. Subpixel correction of shade and Z is
            // independent of the base texture/shade/depth interpolants.
            int spanYQuarter = int(y) * 4 + spanQuarter;
            int majorFixed = xhFixed + (spanYQuarter - yhBaseQuarter) * majorStep;
            // X's low eight fractional bits do not participate in the span
            // attribute correction (xfrac is 8 bits in the RDP edge walker).
            float majorAtSpan = float(majorFixed >> 8) / 256.0;
            dx = float(x) - majorAtSpan;
            dy = float(y) - yhBase;
            texDx = dx;
            texDy = dy;
            edgeOffset = offsetSpan ? 0.75 : 0.0;
            if (coverage == 8u) {
                subpixelX = 0.0;
                subpixelY = 0.0;
            }
#endif
        }
        // Many binned triangle pairs have no covered samples. Delay all TMEM,
        // shade, and depth constant decoding until the first covered pixel,
        // then reuse those constants for the second lane of this word.
        // Reject opaque occluded pixels before shade/texture/combiner work.
        // Alpha-tested, keyed and CVG_X_ALPHA modes retain late depth.
        PixelDepthState pixel;
        pixel.coverage = coverage;
        pixel.z = depthEnabled ? pixelZ(zIndex, primitiveZ, dx, dy, subpixelX, subpixelY, edgeOffset) : 0u;
        if (!readPixelState(nativeX, nativeY, lane, depthEnabled, imageRead, pixel)) continue;
        if (earlyDepth && !testPixel(1.0, depthEnabled, zMode, pixel)) continue;
        vec4 rgba = vec4(1.0);
        if (hasShade) {
            uvec4 gradient = shadeWords(shadeIndex + 2u);
            vec4 shade = vec4(ivec4(shadeWords(shadeIndex))) / 65536.0 +
                dx * (vec4(ivec4(gradient & ~31u)) / 65536.0) +
                subpixelX * (vec4(ivec4(gradient)) / 65536.0) +
                (dy + edgeOffset) * (vec4(ivec4(shadeWords(shadeIndex + 8u))) / 65536.0) +
                (subpixelY - edgeOffset) * (vec4(ivec4(shadeWords(shadeIndex + 10u))) / 65536.0);
            rgba = clamp(shade / 255.0, 0.0, 1.0);
        } else {
            rgba = hasTexture ? vec4(1.0) : vec4(float((DRAW_PRIM_COLOR >> 24u) & 255u),
                       float((DRAW_PRIM_COLOR >> 16u) & 255u), float((DRAW_PRIM_COLOR >> 8u) & 255u),
                       float(DRAW_PRIM_COLOR & 255u)) / 255.0;
        }
        vec4 texel = vec4(1.0);
        vec4 texel1 = vec4(1.0);
        currentLodFraction = 0.0;
        float texS = 0.0, texT = 0.0;
        if (textureRectangle) {
            // Texture rectangles include a second 64-bit coefficient word.
            // Copy mode advances four texels per RDP clock, so its horizontal
            // rectangle coefficient is divided by four per output pixel.
            // S/T are signed 10.5; the per-pixel derivatives are signed 5.10.
            // Convert the derivatives to 10.5 before sampleTexel divides by 32.
            float rectS, rectT, rectStepS, rectStepT;
            rectS = float(int(CMD(2u)) >> 16u);
            rectT = float(int(CMD(2u) << 16u) >> 16u);
            rectStepS = float(int(CMD(3u)) >> 16u) / 32.0;
            if (cycleType == 2u) rectStepS *= 0.25;
            rectStepT = float(int(CMD(3u) << 16u) >> 16u) / 32.0;
            texS = rectS + (DRAW_OPCODE == 0x24u ? dx : dy) * rectStepS;
            texT = rectT + (DRAW_OPCODE == 0x24u ? dy : dx) * rectStepT;
        } else if (hasTexture) {
            uvec4 whole = DRAWROW(texIndex), fraction = DRAWROW(texIndex + 4u);
            uint s0 = highHalves(whole.x, fraction.x), t0 = lowHalves(whole.x, fraction.x);
            uint sx = highHalves(whole.z, fraction.z), tx = lowHalves(whole.z, fraction.z);
            uvec4 wholeY = DRAWROW(texIndex + 8u), fractionY = DRAWROW(texIndex + 12u);
            uint se = highHalves(wholeY.x, fractionY.x), te = lowHalves(wholeY.x, fractionY.x);
            uint sy = highHalves(wholeY.z, fractionY.z), ty = lowHalves(wholeY.z, fractionY.z);
            uint w0 = highHalves(whole.y, fraction.y), wx = highHalves(whole.w, fraction.w);
            uint we = highHalves(wholeY.y, fractionY.y), wy = (wholeY.w & 0xffff0000u) | (fractionY.w & 65535u);
            float s = fixed16(s0) + texDx * fixed16(sx & ~31u) + (texDy + edgeOffset) * fixed16(se) - edgeOffset * fixed16(sy);
            float t = fixed16(t0) + texDx * fixed16(tx & ~31u) + (texDy + edgeOffset) * fixed16(te) - edgeOffset * fixed16(ty);
#ifdef ENHANCED
            // Derivatives must follow the same continuously evaluated span
            // origin as S/T/W. On a sloping major edge, dV/dy includes the
            // change in that edge's X position, not just dV/de.
            float majorSlope = 4.0 * float(majorStep) / 65536.0;
            float sGradX = fixed16(sx & ~31u);
            float tGradX = fixed16(tx & ~31u);
            float sGradY = fixed16(se) - majorSlope * sGradX;
            float tGradY = fixed16(te) - majorSlope * tGradX;
#endif
            if (perspective) {
                // The interpolated W coefficient contains signed 1.15 W.
                float wCoord = fixed16(w0) + texDx * fixed16(wx & ~31u) +
                    (texDy + edgeOffset) * fixed16(we) - edgeOffset * fixed16(wy);
                if (wCoord <= 0.0) continue;
                float reciprocalW = 32768.0 / wCoord;
#ifdef ENHANCED
                // Projected S/T gradients use the quotient rule. Using the
                // unprojected gradients for LOD causes view-angle-dependent
                // interpolation changes on perspective-textured polygons.
                if (useLod) {
                    float wGradX = fixed16(wx & ~31u);
                    float wGradY = fixed16(we) - majorSlope * wGradX;
                    float invW = 1.0 / wCoord;
                    sGradX = reciprocalW * (sGradX - s * wGradX * invW);
                    tGradX = reciprocalW * (tGradX - t * wGradX * invW);
                    sGradY = reciprocalW * (sGradY - s * wGradY * invW);
                    tGradY = reciprocalW * (tGradY - t * wGradY * invW);
                }
#endif
                s *= reciprocalW;
                t *= reciprocalW;
            }
            texS = s;
            texT = t;
            if (useLod) {
#ifdef ENHANCED
                // Render Size changes raster density, not the original texture LOD.
                float footprint = max(max(abs(sGradX), abs(tGradX)),
                                      max(abs(sGradY), abs(tGradY))) / 32.0;
#else
                float stepX = max(abs(fixed16(sx)), abs(fixed16(tx))) / 32.0;
                float stepY = max(abs(fixed16(sy)), abs(fixed16(ty))) / 32.0;
                float footprint = max(stepX, stepY);
#endif
                currentLodFraction = fract(log2(max(footprint, 1.0)));
            }
        }
        if (hasTexture) {
            tmemBase = DRAWWORD(49u) * 1024u;
#ifdef NO_LOD_TILES
            texel = sampleTexel(texS, texT, false);
#else
            for (int i = 0; i < (secondTile ? 2 : 1); i++) {
                vec4 color = sampleTexel(texS, texT, i != 0);
                if (i == 0) texel = color;
                else texel1 = color;
            }
#endif
        }
        float shadeAlpha = rgba.a;
        vec4 primitiveColor = unpackRGBA(DRAW_PRIM_COLOR);
        vec4 environmentColor = unpackRGBA(DRAW_ENV_COLOR);
        noiseX = nativeX;
        noiseY = nativeY;
        if (cycleType < 2u) {
            vec4 combined = vec4(0.0);
            for (uint cycle = cycleType == 1u ? 0u : 1u; cycle < 2u; cycle++)
                combined = combineCycle(cycle, combined, texel, texel1, rgba, primitiveColor, environmentColor);
            rgba = combined;
        } else {
            rgba = cycleType == 2u ? texel : primitiveColor;
        }
        // Chroma key calculates a new alpha from the RGB center, scale and
        // half-width programmed by SetKeyR/SetKeyGB. The color inputs and
        // widths are carried with each draw command to preserve command order.
        if ((DRAW_MODES_HI & (1u << 8u)) != 0u) {
            vec3 center = unpackRGBA(CMD(56u)).rgb * 255.0;
            vec3 scale = unpackRGBA(CMD(57u)).rgb * 255.0;
            vec3 width = vec3(float(CMD(61u) & 4095u),
                              float((CMD(58u) >> 12u) & 4095u),
                              float(CMD(58u) & 4095u));
            vec3 key = clamp((width - abs(rgba.rgb * 255.0 - center) * scale) / 255.0, 0.0, 1.0);
            rgba.a = min(key.r, min(key.g, key.b));
        }
        // OtherModes alpha-compare bit 0 selects threshold comparison.
        // Copy mode bypasses the blender, but still supports alpha cutouts.
        if ((DRAW_MODES_LO & 3u) != 0u) {
            uint compareMode = DRAW_MODES_LO & 3u;
            float threshold = (compareMode & 1u) != 0u ?
                float((DRAW_FLAGS >> 8u) & 255u) / 255.0 :
                float(ditherValue(nativeX, nativeY, 2u) * 32u + 16u) / 255.0;
            if (rgba.a <= threshold) continue;
        }
        if (!earlyDepth && !testPixel(rgba.a, depthEnabled, zMode, pixel)) continue;
        uint incomingCoverage = pixel.coverage & 15u;
        uint oldCoverage = pixel.coverage >> 4u;
        uint address = colorAddress(nativeX, nativeY);
        if ((DRAW_MODES_LO & (1u << 13u)) != 0u)
            rgba.a = float(incomingCoverage) * 0.125;
        uint destinationMode = (DRAW_MODES_LO >> 8u) & 3u;
        uint outputCoverage;
        if (destinationMode == 2u) outputCoverage = 7u;
        else if (destinationMode == 3u) outputCoverage = oldCoverage;
        else if (destinationMode == 1u) outputCoverage = (incomingCoverage + oldCoverage) & 7u;
        else outputCoverage = pixel.blendRequired ? min(7u, incomingCoverage + oldCoverage) : incomingCoverage - 1u;
        // The RDP blender reads the existing color image; color is not simply
        // replaced by the combiner result when blending is enabled.
        // Opaque cycles do not consume memory color. The existing 16-bit
        // packed-word write below still loads the old word before modifying
        // its half; 32-bit stores do not need any pre-read.
        // Hardware order: in 2-cycle mode blender cycle 0 always runs (fog);
        // the final cycle (cycle 0 in 1-cycle mode, cycle 1 in 2-cycle mode)
        // blends only when blending is required, and otherwise outputs its
        // P input unchanged.
        uint finalCycle = cycleType == 1u ? 1u : 0u;
        bool needsMemory = cycleType < 2u &&
            ((cycleType == 1u && blendCycleReadsMemory(0u)) ||
             (pixel.blendRequired && blendCycleReadsMemory(finalCycle)) ||
             (!pixel.blendRequired && ((DRAW_MODES_LO >> (finalCycle == 0u ? 30u : 28u)) & 3u) == 1u));
        if (cycleType < 2u) {
            vec4 memoryColor = vec4(0.0);
            if (needsMemory) {
#ifdef ENHANCED_READONLY_NATIVE
                if ((pixel.previousColorSample & 0x80u) != 0u) {
                    memoryColor = unpackRGBA(pixel.previousColorSample);
                } else {
                    uint oldPacked = loadColor(DRAW_SIZE == 3u ? lane : 0u, address >> 2u);
                    uint oldPixel = DRAW_SIZE == 2u ?
                        (((address >> 1u) & 1u) == 0u ? oldPacked >> 16u : oldPacked & 65535u) : oldPacked;
                    memoryColor = framebufferRGBA(oldPixel, DRAW_SIZE);
                }
#else
                uint oldPixel;
                if (DRAW_SIZE == 1u) {
                    oldPixel = loadColorByte(address);
                } else {
                    uint oldPacked = loadColor(DRAW_SIZE == 3u ? lane : 0u, address >> 2u);
                    oldPixel = DRAW_SIZE == 2u ?
                        (((address >> 1u) & 1u) == 0u ? oldPacked >> 16u : oldPacked & 65535u) : oldPacked;
                }
                memoryColor = framebufferRGBA(oldPixel, DRAW_SIZE);
#ifdef ENHANCED
                if ((pixel.previousColorSample & 0x80u) != 0u)
                    memoryColor = unpackRGBA(pixel.previousColorSample);
#endif
#endif
            }
            // Memory alpha is the stored coverage << 5, not the pixel's own alpha bit.
            memoryColor.a = float(oldCoverage * 32u) / 255.0;
            vec4 blendColor = unpackRGBA(CMD(54u));
            vec4 fogColor = unpackRGBA(CMD(53u));
            if (cycleType == 1u)
                rgba = blendCycle(0u, false, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
            if (pixel.blendRequired)
                rgba = blendCycle(finalCycle, (DRAW_MODES_LO & (1u << 14u)) == 0u, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
            else
                rgba.rgb = blendColorInput((DRAW_MODES_LO >> (finalCycle == 0u ? 30u : 28u)) & 3u, rgba.rgb, memoryColor.rgb, blendColor.rgb, fogColor.rgb);
        }
        // Color-on-coverage suppresses color replacement, not updates to
        // the hardware's coverage and depth state.
        bool writeZ = depthEnabled && (DRAW_MODES_LO & 0x20u) != 0u && zMode != 3u;
        bool colorOnCoverage = (DRAW_MODES_LO & (1u << 7u)) != 0u;
#ifndef ENHANCED
        // Two 8-bit pixels share one hidden-coverage entry, and 8-bit reads
        // never consult it, so only 16/32-bit images store coverage.
        if (DRAW_SIZE != 1u)
            storeCoverage(lane, address >> 1u, (loadCoverage(lane, address >> 1u) & ~7u) | outputCoverage);
        if (writeZ) {
            uint zAddress = depthAddress(nativeX, nativeY);
            uint delta = pixel.z >> 18u;
            storeSlot2(zAddress >> 2u, combineWord(loadSlot2(zAddress >> 2u),
                (compressDepth(pixel.z & 0x3ffffu) << 2u) | (delta >> 2u), (zAddress >> 1u) & 1u));
            uint depthMeta = loadDepthCoverage(lane, zAddress >> 1u);
            storeDepthCoverage(lane, zAddress >> 1u, (depthMeta & ~(3u << 3u)) | ((delta & 3u) << 3u));
        }
#else
        if (writeZ)
            writeEnhancedDepth(lane, enhancedIndex(depthAddress(nativeX, nativeY)),
                               0x80000000u | pixel.z | ((outputCoverage & 7u) << 23u));
#endif
        if (colorOnCoverage && oldCoverage + incomingCoverage < 8u) continue;
        uvec4 channels = uvec4(round(clamp(rgba, 0.0, 1.0) * 255.0));
#ifdef ENHANCED
        // Bits 5 and 3-4: the draw's dither selector, for the native resolve.
        writeEnhancedColor(lane, enhancedIndex(address),
                           (channels.r << 24u) | (channels.g << 16u) | (channels.b << 8u) |
                           0x80u | 0x20u | (((DRAW_MODES_HI >> 6u) & 3u) << 3u) | (outputCoverage & 7u));
#else
        if (DRAW_SIZE == 1u) {
            // The RDP stores the red channel of an 8-bit image.
            storeColorByte(address, channels.r);
        } else if (DRAW_SIZE == 2u) {
            uint dithering = ditherValue(x, y, (DRAW_MODES_HI >> 6u) & 3u);
            channels.rgb = min(channels.rgb + uvec3(dithering), uvec3(255u));
            uint packed = ((channels.r >> 3u) << 11u) | ((channels.g >> 3u) << 6u) |
                          ((channels.b >> 3u) << 1u) | (outputCoverage >> 2u);
            uint existing = loadSlot0(address >> 2u);
            storeSlot0(address >> 2u, combineWord(existing, packed, (address >> 1u) & 1u));
        } else {
            storeColor(lane, address >> 2u, (channels.r << 24u) | (channels.g << 16u) |
                (channels.b << 8u) | (outputCoverage << 5u) | (channels.a >> 3u));
        }
#endif
    } while (false);
}
// Fill-mode rectangles write FillColor words directly.
void fillOp() {
    if (DRAW_SIZE < 1u || DRAW_SIZE > 3u) return;
#ifdef ENHANCED
    if (DRAW_SIZE == 1u) return;
    uint scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
    for (uint lane = 0u; lane < LANES; lane++) {
        uint sx = pairX + lane;
        uint sy = pairY;
        uint stride = DRAW_WIDTH * scale;
        if (sx >= stride) { sx -= stride; sy++; }
        if (sy != pairRow) continue;
        if (sx >= uint(ceil(float(DRAW_WIDTH) * factor)) ||
            sy >= uint(ceil(float(DRAW_BOTTOM) * factor))) continue;
        uint x = pairNativeX;
        uint y = pairNativeY;
        if (x < max(DRAW_LEFT, DRAW_SC_LEFT) || x >= min(DRAW_RIGHT, min(DRAW_SC_RIGHT, DRAW_WIDTH)) ||
            y < max(DRAW_TOP, DRAW_SC_TOP) || y >= min(DRAW_BOTTOM, DRAW_SC_BOTTOM)) continue;
        uint address = DRAW_ADDRESS + (y * DRAW_WIDTH + x) * (DRAW_SIZE == 2u ? 2u : 4u);
        if (address > 8388608u - (DRAW_SIZE == 2u ? 2u : 4u)) continue;
        uint subX = pairSubX;
        uint subY = pairSubY;
        uint index = (address >> 1u) * scale * scale + subY * scale + subX;
        uint pixel = DRAW_SIZE == 3u ? DRAW_FILL_COLOR :
            (((address >> 1u) & 1u) == 0u ? DRAW_FILL_COLOR >> 16u : DRAW_FILL_COLOR & 65535u);
        vec4 rgba = framebufferRGBA(pixel, DRAW_SIZE);
        uvec3 rgb = uvec3(round(rgba.rgb * 255.0));
        uint fillCoverage = DRAW_SIZE == 3u ? (DRAW_FILL_COLOR >> 5u) & 7u :
            (pixel & 1u) != 0u ? 7u : 0u;
        // Bit 6: written by a fill (no dither; the hidden word is the coverage).
        uint packed = (rgb.r << 24u) | (rgb.g << 16u) | (rgb.b << 8u) |
            0x80u | 0x40u | fillCoverage;
        writeEnhancedColor(lane, index, packed);
        // Fill rectangles can clear the Z image. Mirror the native 16-bit
        // value into subpixel Z storage at its own physical RDRAM address,
        // so depth from a preceding frame cannot survive the clear.
        if (DRAW_SIZE == 2u) {
            uint z = expandDepth(pixel >> 2u);
            uint depthState = 0x80000000u | z | (((pixel & 3u) << 2u) << 18u) | (7u << 23u);
            writeEnhancedDepth(lane, index, depthState);
        }
    }
    return;
#endif
#ifndef ENHANCED_READONLY_NATIVE
    uint left = max(DRAW_LEFT, DRAW_SC_LEFT);
    uint top = max(DRAW_TOP, DRAW_SC_TOP);
    uint right = min(DRAW_RIGHT, min(DRAW_SC_RIGHT, DRAW_WIDTH));
    uint bottom = min(DRAW_BOTTOM, DRAW_SC_BOTTOM);
    if (left >= right || top >= bottom) return;
    for (uint lane = 0u; lane < LANES; lane++) {
        uint i = pairStart + lane;
        uint x = pairX + lane;
        uint y = pairY;
        if (x >= DRAW_WIDTH) { x -= DRAW_WIDTH; y++; }
        if (x < left || x >= right || y < top || y >= bottom) continue;
        if (DRAW_SIZE == 1u) {
            // The FillColor byte of the pixel's place in the word.
            uint address = DRAW_ADDRESS + i;
            if (address > 8388607u) continue;
            storeColorByte(address, DRAW_FILL_COLOR >> byteShift(address));
        } else if (DRAW_SIZE == 3u) {
            uint address = DRAW_ADDRESS + i * 4u;
            if (address > 8388604u) continue;
            storeColor(lane, address >> 2u, DRAW_FILL_COLOR);
            uint cvg = (DRAW_FILL_COLOR >> 5u) & 7u;
            storeCoverage(lane, address >> 1u, cvg);
            // Only fills write a 32-bit pixel's second entry, and nothing here reads it back.
            hidden.words[(address >> 1u) + 1u] = cvg;
        } else {
            uint address = DRAW_ADDRESS + i * 2u;
            if (address > 8388606u) continue;
            bool high = ((address >> 1u) & 1u) == 0u;
            uint value = loadSlot0(address >> 2u);
            value = high ? (value & 0x0000ffffu) | (DRAW_FILL_COLOR & 0xffff0000u)
                         : (value & 0xffff0000u) | (DRAW_FILL_COLOR & 0x0000ffffu);
            storeSlot0(address >> 2u, value);
            storeCoverage(lane, address >> 1u,
                       ((high ? DRAW_FILL_COLOR >> 16u : DRAW_FILL_COLOR) & 1u) != 0u ? 7u : 0u);
        }
    }
#endif
}
// Conservative: the operation's pixel bounds against the pixels this tile's
// pairs cover (one column past the tile, and with an odd stride the next
// row's first pixel, which pairs with a row's last).
bool tileHit(uint op, uint tx0, uint ty0) {
    uint b = op * 32u;
    uint kind = ops.words[b].x;
    if (kind == 0u || kind == 3u) return false;
    uint w = ops.words[b + 1u].y;
    uint size = ops.words[b + 1u].z;
#ifdef ENHANCED
    if (w == 0u || size < 2u || size > 3u) return false;
#else
    if (w == 0u || size < 1u || size > 3u) return false;
#endif
    uint l = ops.words[b + 2u].x;
    uint t = ops.words[b + 2u].y;
    uint r = ops.words[b + 2u].z;
    uint bo = ops.words[b + 2u].w;
    if (r <= l || bo <= t) return false;
#ifdef ENHANCED
    // A dispatched tile is 8x8 enhanced samples, not 8x8 native pixels.
    // Use its actual native pixel footprint for command rejection. The old
    // 8x8 native test included many unrelated draws at high render scales.
    uint scale = seg.tilesX;
    uint firstX = tx0 / scale;
    uint firstY = ty0 / scale;
    uint lastX = (tx0 + TILE_W - 1u) / scale;
    uint lastY = (ty0 + TILE_ROWS - 1u) / scale;
    if (!(firstX < w && l <= lastX && r > firstX &&
          t <= lastY && bo > firstY)) return false;
    return true;
#else
    if (tx0 >= w) return false;
    if (t < ty0 + TILE_ROWS && bo > ty0 && l < tx0 + TILE_W + 1u && r > tx0) return true;
    return (w & 1u) != 0u && tx0 + TILE_W >= w && l == 0u && t < ty0 + TILE_ROWS + 1u && bo > ty0 + 1u;
#endif
}
void main() {
    bool binned = seg.binBase != 0xffffffffu;
    uint tileWord = binned ? bins.words[seg.binBase + gl_WorkGroupID.x * 3u] : 0u;
#ifdef ENHANCED
    uint scale = seg.tilesX;
    uint tx0, ty0;
    // Native tile bins may carry conservative subtile masks in their upper
    // 16 bits. Compact enhanced lists instead use their original index and
    // dispatch exactly one workgroup per occupied subtile.
    bool compactEnhanced = binned && seg.enhancedBinBase != 0xffffffffu;
    bool maskedEnhanced = binned && !compactEnhanced && scale <= 4u;
    uint subtiles = scale * scale;
    uint tileIndex = compactEnhanced ? tileWord : (tileWord & 65535u);
    uint nativeIndex = compactEnhanced ? tileIndex / subtiles : tileIndex;
    uint subIndex = compactEnhanced ? tileIndex % subtiles : 0u;
    uint tileX = binned ? nativeIndex % seg.binStride : gl_WorkGroupID.x / scale;
    uint tileY = binned ? nativeIndex / seg.binStride : gl_WorkGroupID.y / scale;
    uint subX = compactEnhanced ? subIndex % scale :
        (binned ? gl_WorkGroupID.y % scale : gl_WorkGroupID.x % scale);
    uint subY = compactEnhanced ? subIndex / scale :
        (binned ? gl_WorkGroupID.y / scale : gl_WorkGroupID.y % scale);
    uint subtileBit = 1u << min(subY * scale + subX, 15u);
    // One workgroup-uniform check avoids all packet reads and raster work
    // for a subtile that has no potential draw at all.
    if (maskedEnhanced && ((tileWord >> 16u) & subtileBit) == 0u) return;
    tx0 = ((seg.tileStartX + tileX) * scale + subX) * TILE_W;
    ty0 = ((seg.tileStartY + tileY) * scale + subY) * TILE_ROWS;
#else
    uint tileIndex = tileWord & 65535u;
    uint tileX = binned ? tileIndex % seg.binStride : gl_WorkGroupID.x;
    uint tileY = binned ? tileIndex / seg.binStride : gl_WorkGroupID.y;
    uint tx0 = (tileX + seg.tileStartX) * TILE_W;
    uint ty0 = (tileY + seg.tileStartY) * TILE_ROWS;
#endif
    uint row = ty0 + gl_LocalInvocationID.y;
    pairRow = row;
#ifndef ENHANCED_READONLY_NATIVE
    cacheDirty = 0u;
#endif
    uint previous = 0xffffffffu;
    bool owns = false;
    uint binStart = 0u;
    uint begin = seg.first;
    uint end = seg.end;
    if (binned) {
        uint offset = seg.binBase + gl_WorkGroupID.x * 3u;
        binStart = bins.words[offset + 1u];
        begin = 0u;
        end = bins.words[offset + 2u];
    }
    {
        for (uint h = begin; h < end; h++) {
            uint encoded = binned ? bins.words[binStart + h] : 0u;
            // Uniform for the whole workgroup; the broadcast makes that explicit
            // for the shared-memory hit list, so packet reads stay scalar.
            uint op = subgroupBroadcastFirst(binned ? encoded & 65535u : h);
#ifdef ENHANCED
            // The CPU has already performed the conservative triangle and
            // rectangle subtile rejection for masked lists. Raster coverage
            // remains exact in drawPixel(); no redundant GPU tileHit is needed.
            if (maskedEnhanced && ((encoded >> 16u) & subtileBit) == 0u) continue;
            if (!maskedEnhanced && !tileHit(op, tx0, ty0)) continue;
#else
            if (!binned && !tileHit(op, tx0, ty0)) continue;
#endif
            loadDraw(op);
            // The target: the words with the address, width, size and depth address.
            bool sameTarget = previous != 0xffffffffu && ops.words[previous + 1u] == ops.words[opBase + 1u];
            previous = opBase;
            if (!sameTarget) {
                // A new target: its pixels map to this invocation by its stride.
#ifdef ENHANCED
                flushEnhancedCache();
#endif
                cacheFlush();
#ifdef ENHANCED
                uint width = DRAW_WIDTH * seg.tilesX;
#else
                uint width = DRAW_WIDTH;
#endif
                uint first = row * width + tx0;
#ifdef ENHANCED
                // The native pass aligns pairs to physical 32-bit RDRAM words.
                // Enhanced R32_UINT samples are independent, so that alignment
                // would shift every other scanline when width * scale is odd.
                pairStart = first + gl_LocalInvocationID.x * LANES;
#else
                pairStart = first + (first & 1u) + gl_LocalInvocationID.x * LANES;
#endif
                // Each invocation owns at most two adjacent pixels. Compute
                // the division only when its framebuffer address/stride changes,
                // rather than once per lane for every operation in the bin.
                pairX = width == 0u ? 0u : pairStart % width;
                pairY = width == 0u ? 0u : pairStart / width;
#ifdef ENHANCED
                pairNativeX = pairX / seg.tilesX;
                pairNativeY = pairY / seg.tilesX;
                pairSubX = pairX - pairNativeX * seg.tilesX;
                pairSubY = pairY - pairNativeY * seg.tilesX;
#endif
                owns = width != 0u && tx0 < width && pairStart < row * width + min(tx0 + TILE_W, width);
            }
            if (!owns) continue;
            if (DRAW_KIND == 1u && ((DRAW_MODES_HI >> 20u) & 3u) == 3u) fillOp();
            else for (uint lane = 0u; lane < LANES; lane++) drawPixel(lane);
        }
    }
#ifdef ENHANCED
    flushEnhancedCache();
#endif
    cacheFlush();
}
""";

        // Aligned 16-bit FillRectangle-only segments. One invocation owns a
        // complete 32-bit RDRAM word and its two independent coverage entries.
        // Repeated fills to the same framebuffer collapse into one ordered
        // final store per pixel pair, with no workgroup barriers or per-draw
        // command staging. Unsupported cases stay on the generic tile shader.
        private const string RDPFillCompute = """
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, binding = 0) buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
layout(std430, binding = 4) buffer HiddenCoverage { uint words[]; } hidden;
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; uint binBase; uint binStride; uint binTiles; uint binMode; uint enhancedBinBase; uint enhancedBinTiles; } seg;
void main() {
    uint x = (seg.tileStartX + gl_WorkGroupID.x) * 16u + gl_LocalInvocationID.x * 2u;
    uint y = (seg.tileStartY + gl_WorkGroupID.y) * 8u + gl_LocalInvocationID.y;
    uint start = seg.first * 128u;
    uint address = ops.words[start + 4u];
    uint width = ops.words[start + 5u];
    if (x + 1u >= width) return;
    uint fill = 0u;
    bool covered = false;
    for (uint op = seg.first; op < seg.end; op++) {
        uint b = op * 128u;
        uint left = max(ops.words[b + 8u], ops.words[b + 12u]);
        uint top = max(ops.words[b + 9u], ops.words[b + 13u]);
        uint right = min(ops.words[b + 10u], min(ops.words[b + 14u], width));
        uint bottom = min(ops.words[b + 11u], ops.words[b + 15u]);
        if (x >= left && x + 1u < right && y >= top && y < bottom) {
            fill = ops.words[b + 16u];
            covered = true;
        }
    }
    if (!covered) return;
    uint target = address + (y * width + x) * 2u;
    if (target > 8388604u) return;
    ram.words[target >> 2u] = fill;
    hidden.words[target >> 1u] = ((fill >> 16u) & 1u) != 0u ? 7u : 0u;
    hidden.words[(target >> 1u) + 1u] = (fill & 1u) != 0u ? 7u : 0u;
}
""";

        // Aligned 16-bit fill segments can populate native RDRAM and every
        // enhanced sample in one pass. Each invocation owns a complete native
        // 32-bit framebuffer word and its two coverage entries. The shader
        // replays overlapping fills in order and stores only the final value.
        private const string RDPEnhancedFillCompute = """
#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, binding = 0) buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
layout(std430, binding = 4) buffer HiddenCoverage { uint words[]; } hidden;
layout(r32ui, binding = 6) uniform coherent uimage2DArray enhancedImage;
layout(r32ui, binding = 7) uniform coherent uimage2DArray enhancedDepthImage;
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; uint binBase; uint binStride; uint binTiles; uint binMode; uint enhancedBinBase; uint enhancedBinTiles; } seg;
ivec3 enhancedPixel(uint index, ivec3 size) {
    return ivec3(int(index % uint(size.x)), int((index / uint(size.x)) % uint(size.y)),
                 int(index / (uint(size.x) * uint(size.y))));
}
uint expandFillDepth(uint encoded) {
    uint exponent = (encoded >> 11u) & 7u;
    uint mantissa = encoded & 2047u;
    return (mantissa << (6u - min(exponent, 6u))) + 0x40000u - (0x40000u >> exponent);
}
uint fillSample(uint pixel) {
    // RGBA5551 -> round(RGB * 255 / 31), identical to framebufferRGBA.
    uint red = (((pixel >> 11u) & 31u) * 255u + 15u) / 31u;
    uint green = (((pixel >> 6u) & 31u) * 255u + 15u) / 31u;
    uint blue = (((pixel >> 1u) & 31u) * 255u + 15u) / 31u;
    return (red << 24u) | (green << 16u) | (blue << 8u) | 0x80u |
           (((pixel & 1u) != 0u) ? 7u : 0u);
}
void main() {
    uint x = (seg.tileStartX + gl_WorkGroupID.x) * 16u + gl_LocalInvocationID.x * 2u;
    uint y = (seg.tileStartY + gl_WorkGroupID.y) * 8u + gl_LocalInvocationID.y;
    uint start = seg.first * 128u;
    uint address = ops.words[start + 4u];
    uint width = ops.words[start + 5u];
    uint size = ops.words[start + 6u];
    if (x + 1u >= width) return;
    uint fill = 0u;
    bool covered = false;
    for (uint op = seg.first; op < seg.end; op++) {
        uint b = op * 128u;
        uint left = max(ops.words[b + 8u], ops.words[b + 12u]);
        uint top = max(ops.words[b + 9u], ops.words[b + 13u]);
        uint right = min(ops.words[b + 10u], min(ops.words[b + 14u], width));
        uint bottom = min(ops.words[b + 11u], ops.words[b + 15u]);
        if (x >= left && x + 1u < right && y >= top && y < bottom) {
            fill = ops.words[b + 16u];
            covered = true;
        }
    }
    if (!covered) return;
    uint bytesPerPixel = size == 2u ? 2u : 4u;
    uint target = address + (y * width + x) * bytesPerPixel;
    if (target > 8388608u - 2u * bytesPerPixel) return;
    if (size == 2u) ram.words[target >> 2u] = fill;
    else {
        ram.words[target >> 2u] = fill;
        ram.words[(target >> 2u) + 1u] = fill;
    }
    uint firstPixel = target >> 1u;
    uint scale = seg.binTiles; // Renderer supplies the integer sample scale.
    if (scale == 0u) return;
    ivec3 colorExtent = imageSize(enhancedImage);
    ivec3 depthExtent = imageSize(enhancedDepthImage);
    for (uint lane = 0u; lane < 2u; lane++) {
        uint pixel = size == 2u ? (lane == 0u ? fill >> 16u : fill & 65535u) : fill;
        uint halfword = firstPixel + lane * (size == 2u ? 1u : 2u);
        uint coverage = size == 2u ? ((pixel & 1u) != 0u ? 7u : 0u) : ((fill >> 5u) & 7u);
        hidden.words[halfword] = coverage;
        if (size == 3u) hidden.words[halfword + 1u] = coverage;
        // Bit 6: written by a fill (the native resolve sets the whole hidden word).
        uint color = size == 2u ? fillSample(pixel) | 0x40u :
            (fill & 0xffffff00u) | 0x80u | 0x40u | coverage;
        uint z = size == 2u ? expandFillDepth(pixel >> 2u) : 0u;
        uint depthState = 0x80000000u | z | (((pixel & 3u) << 2u) << 18u) | (7u << 23u);
        uint baseIndex = halfword * scale * scale;
        ivec3 colorCoord = enhancedPixel(baseIndex, colorExtent);
        ivec3 depthCoord = enhancedPixel(baseIndex, depthExtent);
        for (uint sampleIndex = 0u; sampleIndex < scale * scale; sampleIndex++) {
            imageStore(enhancedImage, colorCoord, uvec4(color, 0u, 0u, 0u));
            if (size == 2u)
                imageStore(enhancedDepthImage, depthCoord, uvec4(depthState, 0u, 0u, 0u));
            colorCoord.x++;
            if (colorCoord.x == colorExtent.x) {
                colorCoord.x = 0;
                colorCoord.y++;
                if (colorCoord.y == colorExtent.y) { colorCoord.y = 0; colorCoord.z++; }
            }
            depthCoord.x++;
            if (depthCoord.x == depthExtent.x) {
                depthCoord.x = 0;
                depthCoord.y++;
                if (depthCoord.y == depthExtent.y) { depthCoord.y = 0; depthCoord.z++; }
            }
        }
    }
}
""";

        private const string RDPLoadCompute = """
#version 450
// The pass follows a segment's ordered texture-load and TMEM-version events (the
// list GPU.BuildTmemEventLists writes at BinMode in the bin words). Each
// invocation owns one TMEM word for the whole pass: for a load it finds the item
// that writes its word (the highest-numbered one, as items applied in order leave
// it) and takes that item's value; for a version it stores its word. No
// invocation touches another's word, so the 1024 words spread over
// TMEM_WORDS / LOAD_GROUP workgroups (the whole GPU, not one compute unit) and
// every word is exactly what applying the loads in RDP order leaves. A workgroup
// fetches LOAD_GROUP events at a time into shared memory, one per invocation, so
// following the list costs one memory round trip per chunk, not one per event.
#define LOAD_GROUP 128u
layout(local_size_x = 128) in;
layout(std430, binding = 0) readonly buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 2) buffer TMEM { uint words[]; } tmem;
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
layout(std430, binding = 5) writeonly buffer Versions { uint words[]; } versions;
layout(std430, binding = 8) readonly buffer TileBins { uint words[]; } bins;
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; uint binBase; uint binStride; uint binTiles; uint binMode; uint enhancedBinBase; uint enhancedBinTiles; } seg;
struct Draw {
    uint opcode, left, top, right, bottom, flags;
    uint texAddress, texWidth, texSize, tileLine, tileTmem, tileSize;
};
Draw d;
uint sourceByte(uint address) {
    uint w = ram.words[address >> 2u];
    return (w >> (24u - ((address & 3u) * 8u))) & 255u;
}
// A complete texture DMA word is one aligned RDRAM read (two if unaligned).
// Preserve the original per-byte zero fill at the end of the 8 MiB backing.
uint sourceWord(uint address) {
    if (address > 8388604u) {
        uint packed = 0u;
        for (uint i = 0u; i < 4u; i++) {
            uint a = address + i;
            packed = (packed << 8u) | (a < 8388608u ? sourceByte(a) : 0u);
        }
        return packed;
    }
    uint aligned = address >> 2u;
    uint first = ram.words[aligned];
    uint shift = (address & 3u) * 8u;
    if (shift == 0u) return first;
    uint second = ram.words[aligned + 1u];
    return (first << shift) | (second >> (32u - shift));
}
uint sourceNibble(uint address, uint texel) {
    uint value = sourceByte(address + (texel >> 1u));
    return (texel & 1u) == 0u ? value >> 4u : value & 15u;
}
uint loadItems();
bool loadWordAt(uint rel, uint w, uint count, uint cols, uint rows, bool rgba32, inout uint value);
// The TMEM words item n of the current load writes: word indexes w0/w1 (NO_WRITE
// when none) and their values, exactly as the item loop wrote them. For LoadTile,
// row and col are item n's row and word within the row (n = row * row words +
// col; the caller knows them, so no division recovers them).
#define NO_WRITE 0xFFFFFFFFu
void itemWrites(uint n, uint itemRow, uint itemCol, out uint w0, out uint v0, out uint w1, out uint v1) {
    w0 = NO_WRITE; v0 = 0u; w1 = NO_WRITE; v1 = 0u;
    // LoadBlock uses 12.0 integer texel coordinates, unlike the 10.2
    // coordinates of LoadTile and LoadTLUT. Match the CPU dispatch count.
    uint cols = d.opcode == 0x33u ? d.right - d.left + 1u :
        ((d.right - d.left) >> 2u) + 1u;
    uint rows = d.opcode == 0x34u ? ((d.bottom - d.top) >> 2u) + 1u : 1u;
    uint bpp = 4u << d.texSize;
    uint byteCount = (cols * bpp + 7u) / 8u;
    uint rowBytes = (cols * bpp + 7u) / 8u;
    uint wordsPerRow = (rowBytes + 3u) >> 2u;
    uint sourceStride = (d.texWidth * bpp + 7u) >> 3u;
    uint sourceS = d.opcode == 0x33u ? d.left : d.left >> 2u;
    uint sourceT = d.opcode == 0x33u ? d.top : d.top >> 2u;
    uint base = d.texAddress + sourceT * sourceStride + ((sourceS * bpp) >> 3u);

    if (d.opcode == 0x30u) {
        // LoadTLUT expands one 16-bit palette entry into four identical halfwords.
        if (n >= cols) return;
        uint a = base + n * 2u;
        if (a + 1u >= 8388608u) return;
        uint dst = d.tileTmem * 8u + n * 8u;
        if (dst + 8u > 4096u) return;
        uint packed = (sourceByte(a) << 8u) | sourceByte(a + 1u);
        uint repeated = (packed << 16u) | packed;
        w0 = dst >> 2u; v0 = repeated;
        w1 = (dst + 4u) >> 2u; v1 = repeated;
        return;
    }

    if (d.texSize == 3u && d.tileSize == 3u) {
        // RGBA32 TMEM is split into 2 KiB RG and BA planes.
        uint groups = (cols + 1u) >> 1u;
        if (n >= groups * rows || groups == 0u) return;
        uint row = d.opcode == 0x34u ? itemRow : 0u;
        uint group = d.opcode == 0x34u ? itemCol : n;
        uint src = base + row * sourceStride + group * 8u;
        // RGBA32 uses separate RG and BA planes, but Tile.Line is still
        // measured in 64-bit words. Halving that stride overlaps rows.
        uint dst = d.tileTmem * 8u + (d.opcode == 0x34u ? row * d.tileLine * 8u + group * 4u : group * 4u);
        uint dxt = (d.flags >> 16u) & 4095u;
        uint line = d.opcode == 0x34u ? row : (group * dxt) >> 11u;
        if ((line & 1u) != 0u) dst ^= 4u;
        // The RG address wraps within its 2 KiB plane, so a tile based in
        // upper TMEM (TMEM >= 256) loads at the same plane offset.
        dst &= 2047u;
        uint first = sourceWord(src);
        uint second = sourceWord(src + 4u);
        w0 = dst >> 2u; v0 = (first & 0xffff0000u) | (second >> 16u);
        w1 = (dst + 2048u) >> 2u; v1 = (first << 16u) | (second & 0xffffu);
        return;
    }

    if (d.opcode == 0x33u) {
        // LoadBlock copies a contiguous texture span. Its DXT accumulator
        // controls the odd-line 32-bit word swap; it is not a one-row LoadTile.
        uint words = (byteCount + 3u) >> 2u;
        if (n >= words) return;
        uint src = base + n * 4u;
        uint dst = d.tileTmem * 8u + n * 4u;
        uint dxt = (d.flags >> 16u) & 4095u;
        uint line = ((n >> 1u) * dxt) >> 11u;
        if ((line & 1u) != 0u) dst ^= 4u;
        if (dst + 4u > 4096u) return;
        uint packed = 0u;
        if (d.texSize != 0u)
            packed = sourceWord(src);
        else if ((sourceS & 1u) == 0u)
            packed = sourceWord(d.texAddress + sourceT * sourceStride + (sourceS >> 1u) + n * 4u);
        else {
            for (uint i = 0u; i < 4u; i++) {
                uint srcTexel = sourceS + (n * 4u + i) * 2u;
                uint nibbleBase = d.texAddress + sourceT * sourceStride;
                uint first = nibbleBase + (srcTexel >> 1u) < 8388608u
                    ? sourceNibble(nibbleBase, srcTexel) : 0u;
                uint nextTexel = srcTexel + 1u;
                uint secondNibble = nibbleBase + (nextTexel >> 1u) < 8388608u
                    ? sourceNibble(nibbleBase, nextTexel) : 0u;
                packed = (packed << 8u) | ((first << 4u) | secondNibble);
            }
        }
        w0 = dst >> 2u; v0 = packed;
        return;
    }

    // LoadTile transfers consecutive texture image rows. TMEM uses the tile's
    // 64-bit word stride, with the 32-bit halves swapped on alternating lines.
    if (d.opcode != 0x34u || n >= wordsPerRow * rows || wordsPerRow == 0u) return;
    uint row = itemRow;
    uint offset = itemCol * 4u;
    uint dst = d.tileTmem * 8u + row * d.tileLine * 8u + offset;
    if ((row & 1u) != 0u) dst ^= 4u;
    if (dst + 4u > 4096u) return;
    uint packed = 0u;
    if (d.texSize != 0u)
        packed = sourceWord(base + row * sourceStride + offset);
    else if ((sourceS & 1u) == 0u)
        packed = sourceWord(d.texAddress + (sourceT + row) * sourceStride + (sourceS >> 1u) + offset);
    else {
        for (uint i = 0u; i < 4u; i++) {
            uint srcTexel = sourceS + (offset + i) * 2u;
            uint rowBase = d.texAddress + (sourceT + row) * sourceStride;
            uint first = rowBase + (srcTexel >> 1u) < 8388608u
                ? sourceNibble(rowBase, srcTexel) : 0u;
            uint nextTexel = srcTexel + 1u;
            uint secondNibble = rowBase + (nextTexel >> 1u) < 8388608u
                ? sourceNibble(rowBase, nextTexel) : 0u;
            packed = (packed << 8u) | ((first << 4u) | secondNibble);
        }
    }
    w0 = dst >> 2u; v0 = packed;
}
// Whether candidate item n writes TMEM word w; if so its value.
bool itemWritesWord(uint n, uint row, uint col, uint w, inout uint value) {
    uint w0, v0, w1, v1;
    itemWrites(n, row, col, w0, v0, w1, v1);
    if (w1 == w) { value = v1; return true; }
    if (w0 == w) { value = v0; return true; }
    return false;
}
// The current load's last write to TMEM word w (the highest-numbered item that
// writes it); value unchanged when the load does not write it. Every item that
// could write w is a candidate; candidates are tried from the highest down.
void loadWord(uint w, inout uint value) {
    uint count = loadItems();
    if (count == 0u) return;
    uint tmemBase = d.tileTmem * 8u;
    uint at = w * 4u;
    if (d.opcode == 0x30u) {
        // Item n writes bytes [tmemBase + 8n, + 8).
        if (at < tmemBase) return;
        uint n = (at - tmemBase) >> 3u;
        if (n < count) itemWritesWord(n, 0u, n, w, value);
        return;
    }
    uint cols = d.opcode == 0x33u ? d.right - d.left + 1u : ((d.right - d.left) >> 2u) + 1u;
    uint rows = d.opcode == 0x34u ? ((d.bottom - d.top) >> 2u) + 1u : 1u;
    bool rgba32 = d.texSize == 3u && d.tileSize == 3u;
    if (rgba32) {
        // RGBA32 addresses wrap within the 2 KiB plane (the BA plane mirrors RG),
        // so a byte is reached at every 2 KiB of the load's span. The highest
        // offset that the load writes belongs to its last writer.
        uint planeAt = at & 2047u;
        uint rel = (planeAt - (tmemBase & 2047u)) & 2047u;
        uint span = d.opcode == 0x33u ? count * 4u :
            (rows - 1u) * d.tileLine * 8u + ((cols + 1u) >> 1u) * 4u + 4u;
        for (uint k = (span + 2047u) >> 11u; k-- > 0u;)
            if (loadWordAt(rel + (k << 11u), w, count, cols, rows, true, value)) return;
        return;
    }
    if (at < tmemBase) return;
    loadWordAt(at - tmemBase, w, count, cols, rows, false, value);
}
// The load's last write to TMEM word w at byte offset rel from the tile's TMEM
// start (within one plane for RGBA32); false when no item writes it there.
bool loadWordAt(uint rel, uint w, uint count, uint cols, uint rows, bool rgba32, inout uint value) {
    if (d.opcode == 0x33u) {
        // One row: item n at byte 4n, swapped within its 8-byte pair.
        uint n = rel >> 2u;
        if ((n | 1u) < count && itemWritesWord(n | 1u, 0u, n | 1u, w, value)) return true;
        return (n & ~1u) < count && itemWritesWord(n & ~1u, 0u, n & ~1u, w, value);
    }
    // LoadTile: row r covers bytes [r * line8, + rowWords * 4), its 4-byte
    // halves swapped on odd rows. Rows may overlap when the line is short;
    // the highest row that covers the byte wins.
    uint rowWords = rgba32 ? (cols + 1u) >> 1u : (((cols * (4u << d.texSize) + 7u) / 8u) + 3u) >> 2u;
    if (rowWords == 0u || rows == 0u) return false;
    uint line8 = d.tileLine * 8u;
    uint rowBytes = rowWords * 4u;
    uint top = line8 == 0u ? rows - 1u : min(rows - 1u, rel / line8);
    // A zero line puts every row at the same bytes: only the highest even and the
    // highest odd row (the swap differs by parity) can be the last writer.
    uint lowest = line8 == 0u && rows > 2u ? rows - 2u : 0u;
    for (uint r = top + 1u; r-- > lowest;) {
        uint start = r * line8;
        if (line8 != 0u && start + rowBytes + 8u <= rel) break;
        uint off = (rel - start) ^ ((r & 1u) != 0u ? 4u : 0u);
        if (rel < start || off >= rowBytes) continue;
        if (itemWritesWord(r * rowWords + (off >> 2u), r, off >> 2u, w, value)) return true;
    }
    return false;
}
uint loadItems() {
    if (d.opcode != 0x30u && d.opcode != 0x33u && d.opcode != 0x34u) return 0u;
    // LoadBlock's S coordinates are integer texels (12.0).
    // LoadTile/LoadTLUT coordinates use quarter texels (10.2).
    uint columns = d.opcode == 0x33u ? d.right - d.left + 1u : ((d.right - d.left) >> 2u) + 1u;
    uint rows = d.opcode == 0x34u ? ((d.bottom - d.top) >> 2u) + 1u : 1u;
    uint bytes = d.texSize == 0u ? (columns + 1u) / 2u : d.texSize == 1u ? columns :
                 d.texSize == 2u ? columns * 2u : columns * 4u;
    return d.opcode == 0x30u ? columns :
        d.texSize == 3u && d.tileSize == 3u ? ((columns + 1u) / 2u) * rows : ((bytes + 3u) / 4u) * rows;
}
shared uint chunkKind[LOAD_GROUP], chunkVersion[LOAD_GROUP];
shared uint chunkOpcode[LOAD_GROUP], chunkLeft[LOAD_GROUP], chunkTop[LOAD_GROUP], chunkRight[LOAD_GROUP];
shared uint chunkBottom[LOAD_GROUP], chunkTexAddress[LOAD_GROUP], chunkTexWidth[LOAD_GROUP];
shared uint chunkTexSize[LOAD_GROUP], chunkTileSize[LOAD_GROUP], chunkTileLine[LOAD_GROUP];
shared uint chunkTileTmem[LOAD_GROUP], chunkFlags[LOAD_GROUP];
void main() {
    uint w = gl_GlobalInvocationID.x;
    uint t = gl_LocalInvocationIndex;
    uint events = bins.words[seg.binMode];
    uint value = tmem.words[w];
    bool tmemModified = false;
    for (uint chunk = 0u; chunk < events; chunk += LOAD_GROUP) {
        if (chunk != 0u) barrier();
        if (chunk + t < events) {
            // Only texture-DMA fields are needed in this shader. The rasterizer
            // consumes the remaining draw state in its separate pass.
            uint base = bins.words[seg.binMode + 1u + chunk + t] * 128u;
            chunkKind[t] = ops.words[base];
            chunkVersion[t] = ops.words[base + 49u];
            chunkOpcode[t] = ops.words[base + 3u];
            chunkLeft[t] = ops.words[base + 8u];
            chunkTop[t] = ops.words[base + 9u];
            chunkRight[t] = ops.words[base + 10u];
            chunkBottom[t] = ops.words[base + 11u];
            chunkTexAddress[t] = ops.words[base + 26u];
            chunkTexWidth[t] = ops.words[base + 27u];
            chunkTexSize[t] = ops.words[base + 28u];
            chunkTileSize[t] = ops.words[base + 31u];
            chunkTileLine[t] = ops.words[base + 32u];
            chunkTileTmem[t] = ops.words[base + 33u];
            chunkFlags[t] = ops.words[base + 34u] | ((ops.words[base + 20u] & 255u) << 8u) | (ops.words[base + 37u] << 16u);
        }
        barrier();
        uint chunkEvents = min(events - chunk, LOAD_GROUP);
        for (uint e = 0u; e < chunkEvents; e++) {
            if (chunkKind[e] == 3u) {
                tmemModified = true;
                d.opcode = chunkOpcode[e];
                d.left = chunkLeft[e];
                d.top = chunkTop[e];
                d.right = chunkRight[e];
                d.bottom = chunkBottom[e];
                d.texAddress = chunkTexAddress[e];
                d.texWidth = chunkTexWidth[e];
                d.texSize = chunkTexSize[e];
                d.tileSize = chunkTileSize[e];
                d.tileLine = chunkTileLine[e];
                d.tileTmem = chunkTileTmem[e];
                d.flags = chunkFlags[e];
                loadWord(w, value);
            } else {
                versions.words[chunkVersion[e] * 1024u + w] = value;
            }
        }
    }
    if (tmemModified)
        tmem.words[w] = value;
}

""";
    }
}
