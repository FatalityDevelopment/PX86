using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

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

        private const int ComputeKind = 2;
        private const uint Vulkan13 = (1u << 22) | (3u << 12);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateCompiler();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeCompiler(IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr CreateOptions();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeOptions(IntPtr value);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetTarget(IntPtr options, int environment, uint version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Compile(IntPtr compiler, byte[] text, UIntPtr length, int kind, byte[] name, byte[] entry, IntPtr options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int Status(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate UIntPtr Length(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Bytes(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate IntPtr Error(IntPtr result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void FreeResult(IntPtr result);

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

        // DIAG: PX86_N64_TILE_DEFINES (comma list) adds #defines to every tile shader, for timing ablations.
        private static readonly string DiagTileDefines = string.Concat(
            (Environment.GetEnvironmentVariable("PX86_N64_TILE_DEFINES") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(name => "#define " + name.Trim() + "\n"));

        public static int CompileRDPTiles(int variant, out byte[] spirv, out string error) =>
            CompileShader(RDPTileCompute.Replace("#version 450", "#version 450\n" + DiagTileDefines + TileVariantDefines[variant]), out spirv, out error);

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
    const uint bayer[16] = uint[16](0u, 4u, 1u, 5u, 6u, 2u, 7u, 3u,
                                   1u, 5u, 0u, 4u, 7u, 3u, 6u, 2u);
    const uint magic[16] = uint[16](0u, 6u, 1u, 7u, 4u, 2u, 5u, 3u,
                                   3u, 5u, 2u, 4u, 7u, 1u, 6u, 0u);
    uint index = ((y & 3u) << 2u) | (x & 3u);
    if (selector == 0u) return magic[index];
    if (selector == 1u) return bayer[index];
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
                "#version 450\n#define ENHANCED\n") + DiagTileDefines + TileVariantDefines[variant];
            return CompileShader(RDPTileCompute.Replace("#version 450", header), out spirv, out error);
        }

        internal static int CompileShader(string shaderSource, out byte[] spirv, out string error)
        {
            spirv = Array.Empty<byte>();
            error = string.Empty;
            IntPtr library = IntPtr.Zero;
            string sdk = Environment.GetEnvironmentVariable("VULKAN_SDK") ?? string.Empty;

            if (!NativeLibrary.TryLoad("shaderc_shared.dll", out library) &&
                (sdk.Length == 0 || !NativeLibrary.TryLoad(Path.Combine(sdk, "Bin", "shaderc_shared.dll"), out library)))
            {
                error = "Vulkan shaderc_shared.dll is unavailable.";
                return -2;
            }

            string[] functions =
            {
                "shaderc_compiler_initialize", "shaderc_compiler_release", "shaderc_compile_options_initialize",
                "shaderc_compile_options_release", "shaderc_compile_options_set_target_env", "shaderc_compile_into_spv",
                "shaderc_result_get_compilation_status", "shaderc_result_get_length", "shaderc_result_get_bytes",
                "shaderc_result_get_error_message", "shaderc_result_release"
            };
            IntPtr[] exports = new IntPtr[functions.Length];
            for (int i = 0; i < functions.Length; i++)
            {
                if (!NativeLibrary.TryGetExport(library, functions[i], out exports[i]))
                {
                    error = "Vulkan shader compiler is missing " + functions[i];
                    NativeLibrary.Free(library);
                    return -2;
                }
            }

            CreateCompiler create = Marshal.GetDelegateForFunctionPointer<CreateCompiler>(exports[0]);
            FreeCompiler freeCompiler = Marshal.GetDelegateForFunctionPointer<FreeCompiler>(exports[1]);
            CreateOptions createOptions = Marshal.GetDelegateForFunctionPointer<CreateOptions>(exports[2]);
            FreeOptions freeOptions = Marshal.GetDelegateForFunctionPointer<FreeOptions>(exports[3]);
            SetTarget setTarget = Marshal.GetDelegateForFunctionPointer<SetTarget>(exports[4]);
            Compile compile = Marshal.GetDelegateForFunctionPointer<Compile>(exports[5]);
            Status status = Marshal.GetDelegateForFunctionPointer<Status>(exports[6]);
            Length length = Marshal.GetDelegateForFunctionPointer<Length>(exports[7]);
            Bytes bytes = Marshal.GetDelegateForFunctionPointer<Bytes>(exports[8]);
            Error resultError = Marshal.GetDelegateForFunctionPointer<Error>(exports[9]);
            FreeResult release = Marshal.GetDelegateForFunctionPointer<FreeResult>(exports[10]);

            IntPtr compiler = create();
            IntPtr options = createOptions();
            if (compiler == IntPtr.Zero || options == IntPtr.Zero)
            {
                error = "Vulkan shader compiler initialization failed.";
                if (compiler != IntPtr.Zero) freeCompiler(compiler);
                if (options != IntPtr.Zero) freeOptions(options);
                NativeLibrary.Free(library);
                return -2;
            }

            setTarget(options, 0, Vulkan13);
            byte[] source = Encoding.UTF8.GetBytes(shaderSource);
            IntPtr result = compile(compiler, source, (UIntPtr)source.Length, ComputeKind,
                "n64_vi.comp\0"u8.ToArray(), "main\0"u8.ToArray(), options);
            int code = -2;
            if (result != IntPtr.Zero)
            {
                if (status(result) == 0)
                {
                    ulong size = (ulong)length(result);
                    if (size >= 4 && (size & 3) == 0 && size <= 32 * 1024 * 1024)
                    {
                        spirv = new byte[(int)size];
                        Marshal.Copy(bytes(result), spirv, 0, (int)size);
                        code = 0;
                    }
                    else
                    {
                        error = "Vulkan VI shader compiler returned invalid SPIR-V length: " + size;
                    }
                }
                else
                {
                    error = Marshal.PtrToStringUTF8(resultError(result)) ?? "Vulkan VI shader compilation failed.";
                }

                release(result);
            }
            else
            {
                error = "Vulkan VI shader compiler returned no result.";
            }

            freeOptions(options);
            freeCompiler(compiler);
            NativeLibrary.Free(library);
            return code;
        }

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
    const ivec2 samples[6] = ivec2[6](
        ivec2(-1, -1), ivec2(1, -1), ivec2(-2, 0),
        ivec2(2, 0), ivec2(-1, 1), ivec2(1, 1));
    vec3 lowest = vec3(2.0);
    vec3 secondLowest = vec3(2.0);
    vec3 highest = vec3(-1.0);
    vec3 secondHighest = vec3(-1.0);
    uint count = 0u;
    for (int i = -1; i < 6; i++) {
        vec3 sampleColor = center;
        if (i >= 0) {
            ivec2 offset = samples[i];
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
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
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
ivec3 enhancedPixel(uint index, ivec3 size);
void flushEnhancedCache() {
}
uint readEnhancedColor(uint lane, uint index, ivec3 coord) {
    return imageLoad(enhancedImage, coord).r;
}
uint readEnhancedDepth(uint lane, uint index, ivec3 coord) {
    return imageLoad(enhancedDepthImage, coord).r;
}
void writeEnhancedColor(uint lane, uint index, uint value) {
    imageStore(enhancedImage, enhancedPixel(index, imageSize(enhancedImage)), uvec4(value, 0u, 0u, 0u));
}
void writeEnhancedDepth(uint lane, uint index, uint value) {
    imageStore(enhancedDepthImage, enhancedPixel(index, imageSize(enhancedDepthImage)), uvec4(value, 0u, 0u, 0u));
}
#endif
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; uint binBase; uint binStride; uint binTiles; uint binMode; uint enhancedBinBase; uint enhancedBinTiles; } seg;
#ifdef ENHANCED
ivec3 enhancedPixel(uint index, ivec3 size) {
    // GPU.CreateEnhancedImage makes the width a power of two, and one layer holds
    // every sample up to 8x: shifts and masks instead of three integer divisions.
    uint w = uint(size.x);
    if (size.z == 1 && (w & (w - 1u)) == 0u)
        return ivec3(int(index & (w - 1u)), int(index >> uint(findLSB(w))), 0);
    return ivec3(int(index % uint(size.x)),
                 int((index / uint(size.x)) % uint(size.y)),
                 int(index / (uint(size.x) * uint(size.y))));
}
#endif
shared uint scan[TILE_X_INVOCATIONS * TILE_ROWS_I];
shared uint hits[TILE_X_INVOCATIONS * TILE_ROWS_I];
// All pixel-pair invocations consume the same operation, and opBase is
// workgroup-uniform: its packet words are read straight from the read-only
// operation buffer at uniform addresses, which the compiler turns into scalar
// loads. The draw state and every constant decoded from it then live in scalar
// registers, not one vector register each (a shared-memory packet made them
// all per-lane values and held the tile shaders at the 256-VGPR limit).
#define DRAWWORD(i) ops.words[opBase + (i)]
struct Draw {
    uint kind; uint address; uint width; uint size; uint depth;
    uint scLeft; uint scTop; uint scRight; uint scBottom;
    uint opcode; uint modesHi; uint modesLo; uint flags;
    uint tileLine; uint tileTmem; uint tileFormat; uint tileSize;
    uint tileS; uint tileT; uint tileBoundsS; uint tileBoundsT;
    uint primColor; uint envColor; uint combineHi; uint combineLo;
    uint left; uint top; uint right; uint bottom; uint fillColor;
};
Draw d;
// Word index of the current operation (DPC.DrawOperation, 128 words).
uint opBase;
#define CMD(i) DRAWWORD(64u + (i))
void loadDraw(uint op) {
    opBase = op * 128u;
    // Fill-mode rectangles consume only their decoded header.
    uint kind = ops.words[opBase];
    uint modes = ops.words[opBase + 22u];
    if (kind == 1u && ((modes >> 20u) & 3u) == 3u) {
        d.kind = kind;
        d.modesHi = modes;
        d.opcode = ops.words[opBase + 3u];
        d.address = ops.words[opBase + 4u];
        d.width = ops.words[opBase + 5u];
        d.size = ops.words[opBase + 6u];
        d.depth = ops.words[opBase + 7u];
        d.left = ops.words[opBase + 8u];
        d.top = ops.words[opBase + 9u];
        d.right = ops.words[opBase + 10u];
        d.bottom = ops.words[opBase + 11u];
        d.scLeft = ops.words[opBase + 12u];
        d.scTop = ops.words[opBase + 13u];
        d.scRight = ops.words[opBase + 14u];
        d.scBottom = ops.words[opBase + 15u];
        d.fillColor = ops.words[opBase + 16u];
        return;
    }
    d.kind = kind;
    d.opcode = DRAWWORD(3u);
    d.address = DRAWWORD(4u);
    d.width = DRAWWORD(5u);
    d.size = DRAWWORD(6u);
    d.depth = DRAWWORD(7u);
    d.left = DRAWWORD(8u);
    d.top = DRAWWORD(9u);
    d.right = DRAWWORD(10u);
    d.bottom = DRAWWORD(11u);
    d.scLeft = DRAWWORD(12u);
    d.scTop = DRAWWORD(13u);
    d.scRight = DRAWWORD(14u);
    d.scBottom = DRAWWORD(15u);
    // Non-fill draws never consume the FillColor word.
    d.primColor = DRAWWORD(17u);
    d.modesHi = modes;
    d.modesLo = DRAWWORD(23u);
    // Copy/fill cycles never run the combiner. Its source words and
    // environment color need not be fetched in those operation modes.
    if (((modes >> 20u) & 3u) < 2u) {
        d.envColor = DRAWWORD(19u);
        d.combineHi = DRAWWORD(24u);
        d.combineLo = DRAWWORD(25u);
    }
    // All invocations of a tile process the same operation. Avoid fetching
    // texture descriptors for untextured triangles and rectangles; these
    // fields are consumed only by tileParams() on textured operations.
    bool usesTexture = d.opcode == 0x24u || d.opcode == 0x25u ||
        (d.opcode != 0x36u && (d.opcode & 2u) != 0u);
    if (usesTexture) {
        d.tileFormat = DRAWWORD(30u);
        d.tileSize = DRAWWORD(31u);
        d.tileLine = DRAWWORD(32u);
        d.tileTmem = DRAWWORD(33u);
        d.tileS = DRAWWORD(35u);
        d.tileT = DRAWWORD(36u);
        d.tileBoundsS = DRAWWORD(38u);
        d.tileBoundsT = DRAWWORD(39u);
    }
    d.flags = DRAWWORD(34u) | ((DRAWWORD(20u) & 255u) << 8u) |
        ((d.kind == 3u ? DRAWWORD(37u) : DRAWWORD(18u)) << 16u);
}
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
uint loadSlot5(uint index) { return hidden.words[index]; }
uint loadSlot6(uint index) { return hidden.words[index]; }
uint loadSlot7(uint index) { return hidden.words[index]; }
uint loadSlot8(uint index) { return hidden.words[index]; }
uint loadColor(uint lane, uint index) { return ram.words[index]; }
uint loadCoverage(uint lane, uint index) { return hidden.words[index]; }
uint loadCoverageHigh(uint lane, uint index) { return hidden.words[index]; }
uint loadDepthCoverage(uint lane, uint index) { return hidden.words[index]; }
void cacheFlush() { }
#else
uint cacheTag0 = 0xffffffffu, cacheTag1 = 0xffffffffu, cacheTag2 = 0xffffffffu, cacheTag3 = 0xffffffffu, cacheTag4 = 0xffffffffu, cacheTag5 = 0xffffffffu, cacheTag6 = 0xffffffffu, cacheTag7 = 0xffffffffu, cacheTag8 = 0xffffffffu;
uint cacheValue0, cacheValue1, cacheValue2, cacheValue3, cacheValue4, cacheValue5, cacheValue6, cacheValue7, cacheValue8;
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
uint loadSlot5(uint index) {
    if (cacheTag5 != index) {
        if ((cacheDirty & 32u) != 0u) hidden.words[cacheTag5] = cacheValue5;
        cacheDirty &= ~32u;
        cacheTag5 = index;
        cacheValue5 = hidden.words[index];
    }
    return cacheValue5;
}
void storeSlot5(uint index, uint value) {
    if (cacheTag5 != index) {
        if ((cacheDirty & 32u) != 0u) hidden.words[cacheTag5] = cacheValue5;
        cacheDirty &= ~32u;
        cacheTag5 = index;
    }
    cacheValue5 = value;
    cacheDirty |= 32u;
}
uint loadSlot6(uint index) {
    if (cacheTag6 != index) {
        if ((cacheDirty & 64u) != 0u) hidden.words[cacheTag6] = cacheValue6;
        cacheDirty &= ~64u;
        cacheTag6 = index;
        cacheValue6 = hidden.words[index];
    }
    return cacheValue6;
}
void storeSlot6(uint index, uint value) {
    if (cacheTag6 != index) {
        if ((cacheDirty & 64u) != 0u) hidden.words[cacheTag6] = cacheValue6;
        cacheDirty &= ~64u;
        cacheTag6 = index;
    }
    cacheValue6 = value;
    cacheDirty |= 64u;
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
uint loadCoverageHigh(uint lane, uint index) { return lane == 0u ? loadSlot5(index) : loadSlot6(index); }
void storeCoverageHigh(uint lane, uint index, uint value) {
    if (lane == 0u) storeSlot5(index, value);
    else storeSlot6(index, value);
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
    if ((cacheDirty &  32u) != 0u) hidden.words[cacheTag5] = cacheValue5;
    if ((cacheDirty &  64u) != 0u) hidden.words[cacheTag6] = cacheValue6;
    if ((cacheDirty & 128u) != 0u) hidden.words[cacheTag7] = cacheValue7;
    if ((cacheDirty & 256u) != 0u) hidden.words[cacheTag8] = cacheValue8;
    cacheDirty = 0u;
    cacheTag0 = cacheTag1 = cacheTag2 = cacheTag3 = cacheTag4 =
        cacheTag5 = cacheTag6 = cacheTag7 = cacheTag8 = 0xffffffffu;
}
#endif
float fixed16(uint x) { return float(int(x)) / 65536.0; }
// Span edges are rounded to odd eighths: a nonzero 14-bit fraction
// raises the low eighth bit. Ordinary floor() drops this hardware
// sticky bit and can leave visible cracks between adjoining triangles.
int edgeEighth(int value) {
    uint x = uint(value);
    int eighth = (value >> 13) & ~1;
    if (((x >> 1u) & 8191u) != 0u) eighth |= 1;
    return eighth;
}
uint getByte(uint a) {
    uint w = versions.words[tmemBase + ((a & 4095u) >> 2u)];
    return (w >> ((3u - (a & 3u)) * 8u)) & 255u;
}
// Packed TMEM reads avoid two storage-buffer loads for adjacent bytes.
uint getHalfword(uint a) {
    uint first = versions.words[tmemBase + ((a & 4095u) >> 2u)];
    uint lane = a & 3u;
    if (lane != 3u)
        return (first >> ((2u - lane) * 8u)) & 65535u;
    uint second = versions.words[tmemBase + (((a + 1u) & 4095u) >> 2u)];
    return ((first & 255u) << 8u) | (second >> 24u);
}
int tileCoordinate(int coordinate, uint config, int limit) {
    uint maskBits = min((config >> 4u) & 15u, 10u);
    bool clampEnabled = ((config >> 9u) & 1u) != 0u || maskBits == 0u;
    if (clampEnabled)
        coordinate = clamp(coordinate, 0, limit);
    if (maskBits != 0u) {
        int mask = int((1u << maskBits) - 1u);
        bool mirror = ((config >> 8u) & 1u) != 0u;
        int value = coordinate & mask;
        if (mirror && ((coordinate >> int(maskBits)) & 1) != 0)
            value = mask - value;
        return value;
    }
    return coordinate;
}
// A palette lookup is selected by OtherModes.TLUT enable, not by the
// tile-format field alone. The upper half of TMEM stores four copies of
// each 16-bit palette entry, one copy for each texture bank.
vec4 paletteTexel(uint index) {
    uint address = 2048u + (index & 255u) * 8u;
    uint packed = getHalfword(address);
    if (((d.modesHi >> 14u) & 1u) != 0u)
        return vec4(vec3(float(packed >> 8u) / 255.0), float(packed & 255u) / 255.0);
    return vec4(float((packed >> 11u) & 31u) / 31.0,
                float((packed >> 6u) & 31u) / 31.0,
                float((packed >> 1u) & 31u) / 31.0, float(packed & 1u));
}
struct TileParams {
    uint configS, configT;
    uint line, base, format, size, palette;
    int limitS, limitT;
    float shiftS, shiftT, originS, originT;
};
TileParams tileParams(bool second) {
    TileParams tile;
    tile.configS = second ? CMD(48) : d.tileS;
    tile.configT = second ? CMD(49) : d.tileT;
    uint boundsS = second ? CMD(50) : d.tileBoundsS;
    uint boundsT = second ? CMD(51) : d.tileBoundsT;
    tile.limitS = max(0, (int(boundsS >> 12u) - int(boundsS & 4095u)) / 4);
    tile.limitT = max(0, (int(boundsT >> 12u) - int(boundsT & 4095u)) / 4);
    tile.originS = float(boundsS & 4095u) / 4.0;
    tile.originT = float(boundsT & 4095u) / 4.0;
    uint shiftS = tile.configS & 15u;
    uint shiftT = tile.configT & 15u;
    tile.shiftS = shiftS == 0u ? 1.0 :
        shiftS > 10u ? float(1u << (16u - shiftS)) : 1.0 / float(1u << shiftS);
    tile.shiftT = shiftT == 0u ? 1.0 :
        shiftT > 10u ? float(1u << (16u - shiftT)) : 1.0 / float(1u << shiftT);
    tile.line = second ? CMD(44) : d.tileLine;
    tile.base = second ? CMD(45) : d.tileTmem;
    tile.format = second ? CMD(46) : d.tileFormat;
    tile.size = second ? CMD(47) : d.tileSize;
    tile.palette = second ? CMD(52) : (d.flags & 15u);
    return tile;
}
// Sample the already mapped texture coordinate: four bilinear taps reuse
// only two S and two T clamp/mask/mirror results.
vec4 texelMapped(int s, int t, TileParams tile) {
    // Tile.Line counts 64-bit TMEM words even for planar RGBA32.
    // Each of its RG and BA planes advances by the full line stride.
    uint rowBytes = tile.line * 8u;
    uint bytesPerTexel = tile.size >= 2u ? 2u : 1u;
    uint a = tile.base * 8u + uint(max(t, 0)) * rowBytes +
             (tile.size == 0u ? uint(max(s, 0)) / 2u : uint(max(s, 0)) * bytesPerTexel);
    if ((t & 1) != 0) a ^= 4u;
    bool lookupEnabled = (d.modesHi & 0x8000u) != 0u;
    if (lookupEnabled) {
        // TLUT index addressing depends on both tile size and format.
        // The hardware texture-LUT decoder uses this 16-entry selection.
        uint mode = (tile.size << 2u) | ((tile.format + 2u) & 3u);
        uint offset = mode <= 2u ? uint(max(s, 0)) >> 1u :
                      mode <= 7u || mode == 11u || mode == 15u ? uint(max(s, 0)) :
                      uint(max(s, 0)) * 2u;
        uint indexAddress = tile.base * 8u + uint(max(t, 0)) * rowBytes + offset;
        if ((t & 1) != 0) indexAddress ^= 4u;
        // Indexed texels occupy the lower TMEM banks; palette entries live
        // exclusively in the upper banks, with four copies of each entry.
        indexAddress &= 2047u;
        if (mode <= 3u) {
            uint packedIndex = getByte(indexAddress);
            uint nibble = (s & 1) == 0 ? packedIndex >> 4u : packedIndex & 15u;
            return paletteTexel((tile.palette << 4u) | nibble);
        }
        if (mode <= 7u || mode == 11u || mode == 15u)
            return paletteTexel(getByte(indexAddress));
        uint packedIndex = (getByte(indexAddress) << 8u) |
                            getByte((indexAddress + 1u) & 2047u);
        return paletteTexel(packedIndex >> 8u);
    }
    if (tile.size == 0u) {
        uint b0 = getByte(a);
        uint nibble = (s & 1) == 0 ? (b0 >> 4u) : (b0 & 15u);
        if (tile.format == 2u || tile.format == 0u) {
            float intensity = float(tile.palette * 16u + nibble) / 255.0;
            return vec4(intensity);
        }
        if (tile.format == 3u)
            return vec4(vec3(float(nibble >> 1u) / 7.0), float(nibble & 1u));
        float intensity = float(nibble) / 15.0;
        return vec4(intensity);
    }
    if (tile.format == 1u && tile.size == 2u) {
        // YUV16 shares U and V between a pair of adjacent Y samples.
        // All three YUV bytes are in the same aligned TMEM word.
        uint pairAddress = a & ~3u;
        uint packed = versions.words[tmemBase + ((pairAddress & 4095u) >> 2u)];
        float u = float(packed >> 24u) - 128.0;
        float v = float((packed >> 8u) & 255u) - 128.0;
        float y = float((a & 2u) == 0u ? (packed >> 16u) & 255u : packed & 255u);
        int k0 = int(CMD(62) << 23u) >> 23;
        int k1 = int((CMD(62) >> 9u) << 23u) >> 23;
        int k2 = int(CMD(63) << 23u) >> 23;
        int k3 = int((CMD(63) >> 9u) << 23u) >> 23;
        vec3 color = clamp(vec3(y + float(k0) * v * (1.0 / 128.0),
                                y + float(k1) * u * (1.0 / 128.0) + float(k2) * v * (1.0 / 128.0),
                                y + float(k3) * u * (1.0 / 128.0)) / 255.0, 0.0, 1.0);
        return vec4(color, 1.0);
    }
    if (tile.format == 0u && tile.size == 2u) {
        uint packed = getHalfword(a);
        return vec4(float((packed >> 11u) & 31u) / 31.0,
                    float((packed >> 6u) & 31u) / 31.0,
                    float((packed >> 1u) & 31u) / 31.0, float(packed & 1u));
    }
    if (tile.format == 0u && tile.size == 3u) {
        // RDP RGBA32 stores R/G in low TMEM and B/A in high TMEM.
        // All RGBA32 addresses are even: base and line strides are
        // multiples of 8, with a two-byte texel stride.
        uint low = a & 2047u;
        uint rg = getHalfword(low);
        uint ba = getHalfword(low + 2048u);
        return vec4(float(rg >> 8u), float(rg & 255u),
                    float(ba >> 8u), float(ba & 255u)) / 255.0;
    }
    if (tile.format == 3u && tile.size == 2u) {
        uint packed = getHalfword(a);
        return vec4(vec3(float(packed >> 8u) / 255.0), float(packed & 255u) / 255.0);
    }
    uint b0 = getByte(a);
    if (tile.format == 3u && tile.size == 1u)
        return vec4(vec3(float(b0 >> 4u) / 15.0), float(b0 & 15u) / 15.0);
    if (tile.format == 4u) {
        float intensity = float(b0) / 255.0;
        return vec4(intensity);
    }
    if ((tile.format == 2u || tile.format == 0u) && tile.size == 1u) {
        float intensity = float(b0) / 255.0;
        return vec4(intensity);
    }
    return vec4(0.0);
}
vec4 texelPoint(float fs, float ft, TileParams tile) {
    // Clamp before mask/mirror; retain the original point sample mapping.
    int s = tileCoordinate(int(floor(fs)), tile.configS, tile.limitS);
    int t = tileCoordinate(int(floor(ft)), tile.configT, tile.limitT);
    return texelMapped(s, t, tile);
}
vec4 sampleTexel(float ss, float tt, TileParams tile, bool second) {
    // RDP texture coordinates have five fractional bits.
    float fs = ss / 32.0;
    float ft = tt / 32.0;
    fs *= tile.shiftS;
    ft *= tile.shiftT;
    fs -= tile.originS;
    ft -= tile.originT;

    // Copy cycle bypasses filtering and samples the source texel directly.
    if (((d.modesHi >> 20u) & 3u) == 2u) return texelPoint(fs, ft, tile);
    // OtherModes high bits 13 and 12 are sample_type and mid_texel;
    // bilerp0/bilerp1 are independent bits 11 and 10. In one-cycle
    // mode, the second set of combiner/texture settings is active.
    uint cycle = (d.modesHi >> 20u) & 3u;
    uint bilerpBit = second ? 10u : cycle == 1u ? 11u : 10u;
    bool sampleType = ((d.modesHi >> 13u) & 1u) != 0u;
    bool bilerp = ((d.modesHi >> bilerpBit) & 1u) != 0u;
    if (!sampleType || !bilerp) return texelPoint(fs, ft, tile);

    // RDP texel centers are at integer S/T coordinates, not at the
    // half-texel positions used by ordinary graphics texture samplers.
    // Its optional midpoint correction uses all four texels only when
    // both fractional components equal 0.5.
    float u = fract(fs);
    float v = fract(ft);
    int s0 = tileCoordinate(int(floor(fs)), tile.configS, tile.limitS);
    int s1 = tileCoordinate(int(floor(fs + 1.0)), tile.configS, tile.limitS);
    int t0 = tileCoordinate(int(floor(ft)), tile.configT, tile.limitT);
    int t1 = tileCoordinate(int(floor(ft + 1.0)), tile.configT, tile.limitT);
    // RDP three-point filtering consumes only three texels for either
    // triangular half. The fourth texel is needed exclusively by the
    // optional midpoint correction; never fetch both diagonal corners
    // for an ordinary filtered pixel.
    vec4 c10 = texelMapped(s1, t0, tile);
    vec4 c01 = texelMapped(s0, t1, tile);
    bool midTexel = ((d.modesHi >> 12u) & 1u) != 0u;
    if (midTexel && abs(u - 0.5) < 0.015625 && abs(v - 0.5) < 0.015625) {
        vec4 c00 = texelMapped(s0, t0, tile);
        vec4 c11 = texelMapped(s1, t1, tile);
        return (c00 + c10 + c01 + c11) * 0.25;
    }
    if (u + v <= 1.0) {
        vec4 c00 = texelMapped(s0, t0, tile);
        return c00 + u * (c10 - c00) + v * (c01 - c00);
    }
    vec4 c11 = texelMapped(s1, t1, tile);
    return c11 + (1.0 - u) * (c01 - c11) + (1.0 - v) * (c10 - c11);
}
// N64 color combiner: RGB and alpha each compute (A - B) * C + D.
// In one-cycle mode, the second set of mux fields is the active set.
float currentNoise = 0.0;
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
vec3 blenderColor(uint selector, vec4 incoming, vec4 memoryColor, vec4 blendColor, vec4 fogColor) {
    if (selector == 0u) return incoming.rgb;
    if (selector == 1u) return memoryColor.rgb;
    if (selector == 2u) return blendColor.rgb;
    return fogColor.rgb;
}
float blenderAlpha(uint selector, float pixelAlpha, float shadeAlpha, float fogAlpha) {
    if (selector == 0u) return pixelAlpha;
    if (selector == 1u) return fogAlpha;
    if (selector == 2u) return shadeAlpha;
    return 0.0;
}
// Blender cycle 0 is the GBL_c1 field (bits 31..18 step 4); cycle 1 is GBL_c2.
// 1-cycle mode uses cycle 0, unlike the combiner, which uses its cycle 1.
// Only the final cycle of a non-forced blend normalizes by (A + B); the first
// cycle of 2-cycle mode and every FORCE_BL blend are plain P*A + M*B.
vec4 blendCycle(uint cycle, bool normalize, vec4 incoming, vec4 memoryColor, vec4 blendColor, vec4 fogColor, float shadeAlpha) {
    uint p = (d.modesLo >> (cycle == 0u ? 30u : 28u)) & 3u;
    uint a = (d.modesLo >> (cycle == 0u ? 26u : 24u)) & 3u;
    uint m = (d.modesLo >> (cycle == 0u ? 22u : 20u)) & 3u;
    uint b = (d.modesLo >> (cycle == 0u ? 18u : 16u)) & 3u;
    float av = blenderAlpha(a, incoming.a, shadeAlpha, fogColor.a);
    float bv = b == 0u ? 1.0 - av : b == 1u ? memoryColor.a : b == 2u ? 1.0 : 0.0;
    vec3 pc = blenderColor(p, incoming, memoryColor, blendColor, fogColor);
    vec3 mc = blenderColor(m, incoming, memoryColor, blendColor, fogColor);
    vec3 blended = pc * av + mc * bv;
    if (normalize) {
        float sum = av + bv;
        blended = sum > 0.0 ? blended / sum : incoming.rgb;
    }
    return vec4(clamp(blended, 0.0, 1.0), incoming.a);
}
// A blender cycle reads memory color when P or M selects it (selector 1).
bool blendCycleReadsMemory(uint cycle) {
    uint shift = cycle == 0u ? 0u : 2u;
    return ((d.modesLo >> (30u - shift)) & 3u) == 1u || ((d.modesLo >> (22u - shift)) & 3u) == 1u;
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
        if (select == 7u) return vec3(currentNoise);
    }
    if (operand == 1u) {
        if (select == 6u) return unpackRGBA(CMD(56)).rgb; // KEY_CENTER
        if (select == 7u) return vec3(float(int(CMD(59) << 23u) >> 23) / 255.0); // K4
    }
    if (operand == 3u && select == 6u) return vec3(1.0);
    if (operand == 2u) {
        if (select == 6u) return unpackRGBA(CMD(57)).rgb; // KEY_SCALE
        if (select == 7u) return vec3(combined.a);
        if (select == 8u) return vec3(texel.a);
        if (select == 9u) return vec3(texel1.a);
        if (select == 10u) return vec3(primitive.a);
        if (select == 11u) return vec3(shade.a);
        if (select == 12u) return vec3(environment.a);
        if (select == 13u) return vec3(currentLodFraction);
        if (select == 14u) return vec3(float(CMD(55) & 255u) / 255.0);
        if (select == 15u) return vec3(float(int(CMD(60) << 23u) >> 23) / 255.0); // K5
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
    if (select == 6u) return operand == 2u ? float(CMD(55) & 255u) / 255.0 : 1.0;
    return 0.0;
}
vec4 combineCycle(uint cycle, vec4 combined, vec4 texel, vec4 texel1, vec4 shade,
                  vec4 primitive, vec4 environment) {
    uint a = cycle == 0u ? (d.combineHi >> 20u) & 15u : (d.combineHi >> 5u) & 15u;
    uint b = cycle == 0u ? (d.combineLo >> 28u) & 15u : (d.combineLo >> 24u) & 15u;
    uint c = cycle == 0u ? (d.combineHi >> 15u) & 31u : d.combineHi & 31u;
    uint e = cycle == 0u ? (d.combineLo >> 15u) & 7u : (d.combineLo >> 6u) & 7u;
    uint aa = cycle == 0u ? (d.combineHi >> 12u) & 7u : (d.combineLo >> 21u) & 7u;
    uint ab = cycle == 0u ? (d.combineLo >> 12u) & 7u : (d.combineLo >> 3u) & 7u;
    uint ac = cycle == 0u ? (d.combineHi >> 9u) & 7u : (d.combineLo >> 18u) & 7u;
    uint ad = cycle == 0u ? (d.combineLo >> 9u) & 7u : d.combineLo & 7u;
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
    const uint bayer[16] = uint[16](0u, 4u, 1u, 5u, 6u, 2u, 7u, 3u,
                                   1u, 5u, 0u, 4u, 7u, 3u, 6u, 2u);
    const uint magic[16] = uint[16](0u, 6u, 1u, 7u, 4u, 2u, 5u, 3u,
                                   3u, 5u, 2u, 4u, 7u, 1u, 6u, 0u);
    uint index = ((y & 3u) << 2u) | (x & 3u);
    if (selector == 0u) return magic[index];
    if (selector == 1u) return bayer[index];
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
    const uint shifts[8] = uint[8](6u, 5u, 4u, 3u, 2u, 1u, 0u, 0u);
    const uint offsets[8] = uint[8](0u, 0x20000u, 0x30000u, 0x38000u,
                                      0x3c000u, 0x3e000u, 0x3f000u, 0x3f800u);
    return (mantissa << shifts[exponent]) + offsets[exponent];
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
    bool antialias = (d.modesLo & 8u) != 0u;
    bool force = (d.modesLo & (1u << 14u)) != 0u;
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
// Depth state is evaluated before texturing when incoming coverage does not
// depend on combiner alpha. Late evaluation remains for CVG_X_ALPHA draws.
// No framebuffer, depth or coverage stores occur in this function.
struct PixelDepthState {
    uint address, auxIndex, oldCoverage, incomingCoverage;
    uint depthAddress, depthLane, oldDepthWord, updatedZ, updatedDelta, zValue;
    bool blendRequired, writeZ;
#ifdef ENHANCED
    uint previousColorSample, enhancedIndex, depthIndex;
    ivec3 enhancedCoord, depthCoord;
#endif
};
bool preparePixelDepth(uint nativeX, uint nativeY, uint x, uint y, uint scale,
                       uint lane, uint coverage, float alpha, float dx, float dy,
                       float subpixelX, float subpixelY, float edgeOffset,
                       bool depthEnabled, bool primitiveZ, uint zMode,
                       bool imageRead, uint depthNewDelta,
                       float zBase, float zX, float zE, float zY,
                       out PixelDepthState p) {
    uint bytesPerPixel = d.size == 1u ? 1u : d.size == 2u ? 2u : 4u;
    p.address = d.address + (nativeY * d.width + nativeX) * bytesPerPixel;
    if (p.address > 8388608u - bytesPerPixel) return false;
    p.auxIndex = p.address >> 1u;
    p.incomingCoverage = coverage;
    if ((d.modesLo & (1u << 12u)) != 0u)
        p.incomingCoverage = uint(clamp(round(float(coverage) * alpha), 0.0, 8.0));
    if (p.incomingCoverage == 0u) return false;
#ifdef ENHANCED
    uint subX = pairSubX;
    uint subY = pairSubY;
    uint enhancedIndex = (p.address >> 1u) * scale * scale + subY * scale + subX;
    p.enhancedIndex = enhancedIndex;
    p.enhancedCoord = enhancedPixel(enhancedIndex, imageSize(enhancedImage));
    // A read-only opaque draw does not need the previous enhanced color.
    // When image-read is enabled, the enhanced coverage supersedes native
    // coverage if it is initialized; fetch native coverage only for fallback.
    // Forced blending still needs the previous color without image-read.
    p.previousColorSample = 0u;
    p.oldCoverage = 7u;
    if (imageRead || (d.modesLo & (1u << 14u)) != 0u) {
        p.previousColorSample = readEnhancedColor(lane, enhancedIndex, p.enhancedCoord);
        if (imageRead)
            p.oldCoverage = (p.previousColorSample & 0x80u) != 0u ?
                p.previousColorSample & 7u : loadCoverage(lane, p.auxIndex) & 7u;
    }
    p.depthCoord = ivec3(0);
    p.depthIndex = 0u;
#else
    // 8-bit images always read back as fully covered (memory alpha 0xE0).
    p.oldCoverage = imageRead && d.size != 1u ? (loadCoverage(lane, p.auxIndex) & 7u) : 7u;
#endif
    p.blendRequired = (d.modesLo & (1u << 14u)) != 0u ||
        ((d.modesLo & 8u) != 0u && p.oldCoverage + p.incomingCoverage < 8u);
    p.depthAddress = 0u;
    p.depthLane = 0u;
    p.oldDepthWord = 0u;
    p.updatedZ = 0u;
    p.updatedDelta = 0u;
    p.zValue = 0u;
    p.writeZ = false;
    if (!depthEnabled) return true;
    if (primitiveZ) {
        p.zValue = ((d.flags >> 16u) & 32767u) << 3u;
    } else {
        float z = zBase;
        z += (dx + subpixelX) * zX;
        z += (dy + edgeOffset) * zE;
        z += (subpixelY - edgeOffset) * zY;
        p.zValue = uint(clamp(z / 8192.0, 0.0, 262143.0));
    }
    p.depthAddress = d.depth + (nativeY * d.width + nativeX) * 2u;
    if (p.depthAddress > 8388606u) return false;
    // Write-only Z does not compare against the destination. In particular,
    // avoid an enhanced depth image load (and its native fallback reads) when
    // only updating Z. Native packed 16-bit Z still needs its companion word
    // for combineWord(), but not the delta/expansion calculations.
    p.writeZ = (d.modesLo & 0x20u) != 0u && zMode != 3u;
#ifdef ENHANCED
    uint depthIndex = (p.depthAddress >> 1u) * scale * scale + subY * scale + subX;
    p.depthIndex = depthIndex;
    p.depthCoord = enhancedPixel(depthIndex, imageSize(enhancedDepthImage));
#else
    p.depthLane = (p.depthAddress >> 1u) & 1u;
    if ((d.modesLo & 0x10u) != 0u || p.writeZ)
        p.oldDepthWord = loadSlot2(p.depthAddress >> 2u);
#endif
    if ((d.modesLo & 0x10u) != 0u) {
        uint previousZ;
        uint storedDelta;
#ifdef ENHANCED
        uint previousSample = readEnhancedDepth(lane, depthIndex, p.depthCoord);
        if ((previousSample & 0x80000000u) != 0u) {
            // An initialized enhanced sample holds the exact Z and delta.
            previousZ = previousSample & 0x3ffffu;
            storedDelta = 1u << ((previousSample >> 18u) & 31u);
        } else {
            uint nativeDepthWord = loadSlot2(p.depthAddress >> 2u);
            uint depthLane = (p.depthAddress >> 1u) & 1u;
            uint nativeDepth = depthLane == 0u ? nativeDepthWord >> 16u : nativeDepthWord & 65535u;
            previousZ = expandDepth(nativeDepth >> 2u);
            uint deltaCode = ((nativeDepth & 3u) << 2u) |
                ((loadDepthCoverage(lane, p.depthAddress >> 1u) >> 3u) & 3u);
            storedDelta = 1u << deltaCode;
        }
#else
        uint oldDepth = p.depthLane == 0u ? p.oldDepthWord >> 16u : p.oldDepthWord & 65535u;
        previousZ = expandDepth(oldDepth >> 2u);
        uint storedDeltaCode = ((oldDepth & 3u) << 2u) |
            ((loadDepthCoverage(lane, p.depthAddress >> 1u) >> 3u) & 3u);
        storedDelta = 1u << storedDeltaCode;
#endif
        uint tolerance = depthTolerance(depthNewDelta, storedDelta);
        if (!depthPass(zMode, p.zValue, previousZ, tolerance, depthNewDelta,
                       p.oldCoverage, p.incomingCoverage, p.blendRequired)) return false;
    }
    p.updatedDelta = compressDelta(depthNewDelta);
    p.updatedZ = (compressDepth(p.zValue) << 2u) | (p.updatedDelta >> 2u);
    return true;
}
void drawOp() {
#ifdef ENHANCED
    // Enhanced samples are keyed by 16-bit address; 8-bit images render only
    // in the native pass (GPU.BuildResolveRegions forces it for them).
    if (d.width == 0u || d.size < 2u || d.size > 3u || d.bottom <= d.top) return;
#else
    if (d.width == 0u || d.size < 1u || d.size > 3u || d.bottom <= d.top) return;
#endif
    uint startPixel = pairStart;
    uint scale = 1u;
#ifdef ENHANCED
    scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
#endif
    bool textureRectangle = d.opcode == 0x24u || d.opcode == 0x25u;
    bool rectangle = textureRectangle || d.opcode == 0x36u;
    uint shadeIndex = 8u;
    uint texIndex = 8u + (((d.opcode & 4u) != 0u) ? 16u : 0u);
    uint zIndex = texIndex + (((d.opcode & 2u) != 0u) ? 16u : 0u);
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
    bool hasShade = !rectangle && (d.opcode & 4u) != 0u;
    // A tile variant compiled without a feature serves only segments whose draws never
    // use it (RDPSegments.DrawFeatures): the feature's code is compiled out, not skipped.
#ifdef NO_TEXTURE
    const bool hasTexture = false;
#else
    bool hasTexture = textureRectangle || (!rectangle && (d.opcode & 2u) != 0u);
#endif
    // Only textured operations consume TMEM versions. Skip this storage-buffer
    // lookup for fills, shaded triangles without texture, and plain rectangles.
    bool primitiveZ = (d.modesLo & 4u) != 0u;
#ifdef NO_DEPTH
    const bool hasZ = false;
#else
    bool hasZ = (!rectangle && (d.opcode & 1u) != 0u) || primitiveZ;
#endif
    uint cycleType = (d.modesHi >> 20u) & 3u;
#ifdef NO_LOD_TILES
    const bool secondTile = false;
#else
    bool secondTile = (drawFlags & 2u) != 0u;
#endif
    bool useNoise = (drawFlags & 4u) != 0u;
#ifdef NO_LOD_TILES
    const bool useLod = false;
#else
    bool useLod = (drawFlags & 8u) != 0u;
#endif
    // Decode immutable texture state once per draw. Previously both pixels
    // fetched these parameters again for every first/second texture sample.
    TileParams primaryTile, secondaryTile;
    vec4 primitiveColor, environmentColor;
    bool imageRead = (d.modesLo & (1u << 6u)) != 0u;
    uint zMode = (d.modesLo >> 10u) & 3u;

    uint s0 = 0u, t0 = 0u, sx = 0u, tx = 0u, se = 0u, te = 0u, sy = 0u, ty = 0u;
    uint w0 = 0u, wx = 0u, we = 0u, wy = 0u;
    bool perspective = hasTexture && !textureRectangle && (d.modesHi & (1u << 19u)) != 0u;


    // Keep the original scalar interpolation order and fixed-point decoding,
    // but perform the command-word unpack only once for both pixel lanes.
    vec4 shadeBase, shadeX;
    vec4 shadeXFull, shadeE, shadeY;

    float rectS, rectT, rectStepS, rectStepT;

    bool depthEnabled = hasZ && (d.modesLo & 0x30u) != 0u &&
        d.depth != 0u && cycleType < 2u;
    uint depthNewDelta = 0u;
    float zBase = 0.0, zX = 0.0, zE = 0.0, zY = 0.0;

    bool earlyDepth = depthEnabled && (d.modesLo & 0x10u) != 0u &&
        (d.modesLo & ((1u << 12u) | 3u)) == 0u &&
        (d.modesHi & (1u << 8u)) == 0u;
    bool constantsReady = false;
#ifndef ENHANCED
    // Both pixels in a word normally share four quarter-scanline boundaries.
    // Retain the last row only; odd-width RDRAM words can cross a row boundary.
    int edgeRow = -1;
    int edgeLeft[4], edgeRight[4];
    uint edgeRows = 0u;
    int maxLeft = 0, minRight = 0, minLeft = 0, maxRight = 0;
#endif
    for (uint lane = 0u; lane < LANES; lane++) {
        uint i = startPixel + lane;
#ifdef ENHANCED
        if (i >= d.bottom * d.width * scale * scale) break;
        uint x = pairX + lane;
        uint y = pairY;
        uint stride = d.width * scale;
        if (x >= stride) { x -= stride; y++; }
        // Enhanced samples are independently stored, not packed RDRAM words.
        // The last pair of an odd-width scanline must not enter the next row.
        if (y != pairRow) continue;
        if (x >= uint(ceil(float(d.width) * factor)) ||
            y >= uint(ceil(float(d.bottom) * factor))) continue;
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
        if (i >= d.bottom * d.width) break;
        uint x = pairX + lane;
        uint y = pairY;
        if (x >= d.width) { x -= d.width; y++; }
        uint nativeX = x;
        uint nativeY = y;
        float pixelX = float(x);
        float pixelY = float(y);
#endif
        if (nativeY < d.top) continue;
        if (nativeX < d.left || nativeX >= d.right ||
            nativeX < d.scLeft || nativeX >= min(d.scRight, d.width) ||
            nativeY < d.scTop || nativeY >= d.scBottom) continue;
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
            if (nativeX < d.left || nativeX >= d.right || nativeY < d.top || nativeY >= d.bottom) continue;
            // Attributes are evaluated at the integer pixel (as for triangles): with
            // DsDx = 1, S lands exactly on texels; a half-texel offset would blend
            // every texel with its neighbour and reach past a tile's last texel.
#ifdef ENHANCED
            // Texture rectangles use the native RDP pixel's S/T coordinates.
            // Subpixel evaluation is appropriate for triangles, but it must
            // not advance a rectangle's texel index partway through a native
            // pixel: copy/point-sampled sprites otherwise acquire horizontal
            // seams when fractional S/T values cross a texel boundary.
            dx = float(nativeX) - float(d.left);
            dy = float(nativeY) - float(d.top);
#else
            dx = pixelX - float(d.left);
            dy = pixelY - float(d.top);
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
                uint sampleX = pairSubX;
                uint sampleY = pairSubY;
                for (int sy = 0; sy < 4 && !covered; sy++) {
                    if (uint(sy * int(scale) / 4) != sampleY) continue;
                    int syQuarter = int(nativeY) * 4 + sy;
                    if (syQuarter < yhQuarter || syQuarter >= ylQuarter) continue;
                    int edgeMajor = edgeEighth(xhFixed + (syQuarter - yhBaseQuarter) * majorStep);
                    int edgeMinor = edgeEighth(syQuarter < ymQuarter
                        ? xmFixed + (syQuarter - yhBaseQuarter) * middleStep
                        : xlFixed + (syQuarter - ymQuarter) * lowStep);
                    int edgeLeft = flip ? edgeMajor : edgeMinor;
                    int edgeRight = flip ? edgeMinor : edgeMajor;
                    for (int sx = 0; sx < 2; sx++) {
                        // Non-AA mode uses only the hardware's CVGBIT sample.
                        if ((d.modesLo & 8u) == 0u && (sy != 0 || sx != 0)) continue;
                        int xQuarter = (sx * 2 + (sy & 1));
                        if (uint(xQuarter * int(scale) / 4) != sampleX) continue;
                        int sampleEighth = int(nativeX) * 8 + xQuarter * 2;
                        if (sampleEighth >= edgeLeft && sampleEighth < edgeRight) {
                            covered = true;
                            break;
                        }
                    }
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
            if (edgeRow != int(y)) {
                edgeRow = int(y);
                edgeRows = 0u;
                maxLeft = -2147483647;
                minRight = 2147483647;
                minLeft = 2147483647;
                maxRight = -2147483647;
                for (int sub = 0; sub < 4; sub++) {
                    int yQuarter = int(y) * 4 + sub;
                    if (yQuarter < yhQuarter || yQuarter >= ylQuarter) continue;
                    int major = edgeEighth(xhFixed + (yQuarter - yhBaseQuarter) * majorStep);
                    int minor = edgeEighth(yQuarter < ymQuarter
                        ? xmFixed + (yQuarter - yhBaseQuarter) * middleStep
                        : xlFixed + (yQuarter - ymQuarter) * lowStep);
                    int left = flip ? major : minor;
                    int right = flip ? minor : major;
                    edgeLeft[sub] = left;
                    edgeRight[sub] = right;
                    edgeRows |= 1u << uint(sub);
                    maxLeft = max(maxLeft, left);
                    minRight = min(minRight, right);
                    minLeft = min(minLeft, left);
                    maxRight = max(maxRight, right);
                }
            }
            if (edgeRows == 0u) continue;
            int pixelEighth = int(x) * 8;
            // Interior pixels take no individual sample tests. All four
            // subscanlines must exist and cover samples [0..6] for this path.
            if (edgeRows == 15u && pixelEighth >= maxLeft &&
                pixelEighth + 6 < minRight) {
                coverage = 8u;
                cvbit = true;
            } else {
                // This conservative bound rejects only pixels that cannot
                // contain any checkerboard sample on any valid quarter-row.
                if (pixelEighth + 6 < minLeft || pixelEighth >= maxRight) continue;
                uint mask = 0u;
                for (int sub = 0; sub < 4; sub++) {
                    if ((edgeRows & (1u << uint(sub))) == 0u) continue;
                    int first = pixelEighth + (sub & 1) * 2;
                    int left = edgeLeft[sub];
                    int right = edgeRight[sub];
                    mask |= uint(first >= left && first < right) << uint(sub * 2);
                    mask |= uint(first + 4 >= left && first + 4 < right) << uint(sub * 2 + 1);
                }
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
            if ((d.modesLo & 8u) == 0u && !cvbit) continue;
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
        if (!constantsReady) {
            if (hasTexture) {
                tmemBase = DRAWWORD(49u) * 1024u;
                primaryTile = tileParams(false);
                if (secondTile) secondaryTile = tileParams(true);
            }
            if (cycleType != 2u || (!hasShade && !hasTexture))
                primitiveColor = unpackRGBA(d.primColor);
            if (cycleType < 2u)
                environmentColor = unpackRGBA(d.envColor);
            if (hasTexture && !textureRectangle) {
                s0 = (CMD(texIndex) & 0xffff0000u) | ((CMD(texIndex + 4u) >> 16u) & 65535u);
                t0 = (CMD(texIndex) << 16u) | (CMD(texIndex + 4u) & 65535u);
                sx = (CMD(texIndex + 2u) & 0xffff0000u) | ((CMD(texIndex + 6u) >> 16u) & 65535u);
                tx = (CMD(texIndex + 2u) << 16u) | (CMD(texIndex + 6u) & 65535u);
                se = (CMD(texIndex + 8u) & 0xffff0000u) | ((CMD(texIndex + 12u) >> 16u) & 65535u);
                te = (CMD(texIndex + 8u) << 16u) | (CMD(texIndex + 12u) & 65535u);
                sy = (CMD(texIndex + 10u) & 0xffff0000u) | ((CMD(texIndex + 14u) >> 16u) & 65535u);
                ty = (CMD(texIndex + 10u) << 16u) | (CMD(texIndex + 14u) & 65535u);
                if (perspective) {
                    w0 = (CMD(texIndex + 1u) & 0xffff0000u) | ((CMD(texIndex + 5u) >> 16u) & 65535u);
                    wx = (CMD(texIndex + 3u) & 0xffff0000u) | ((CMD(texIndex + 7u) >> 16u) & 65535u);
                    we = (CMD(texIndex + 9u) & 0xffff0000u) | ((CMD(texIndex + 13u) >> 16u) & 65535u);
                    wy = (CMD(texIndex + 11u) & 0xffff0000u) | (CMD(texIndex + 15u) & 65535u);
                }
            }
            if (hasShade) {
                for (uint c = 0u; c < 4u; c++) {
                    uint sh = (1u - (c & 1u)) * 16u;
                    uint index = shadeIndex + c / 2u;
                    uint base = ((CMD(index) >> sh) << 16u) |
                        ((CMD(index + 4u) >> sh) & 65535u);
                    uint gradX = ((CMD(index + 2u) >> sh) << 16u) |
                        ((CMD(index + 6u) >> sh) & 65535u);
                    uint gradE = ((CMD(index + 8u) >> sh) << 16u) |
                        ((CMD(index + 12u) >> sh) & 65535u);
                    uint gradY = ((CMD(index + 10u) >> sh) << 16u) |
                        ((CMD(index + 14u) >> sh) & 65535u);
                    shadeBase[int(c)] = fixed16(base);
                    shadeX[int(c)] = fixed16(gradX & ~31u);
                    shadeXFull[int(c)] = fixed16(gradX);
                    shadeE[int(c)] = fixed16(gradE);
                    shadeY[int(c)] = fixed16(gradY);
                }
            }
            if (textureRectangle) {
                rectS = float(int(CMD(2)) >> 16u);
                rectT = float(int(CMD(2) << 16u) >> 16u);
                rectStepS = float(int(CMD(3)) >> 16u) / 32.0;
                if (cycleType == 2u) rectStepS *= 0.25;
                rectStepT = float(int(CMD(3) << 16u) >> 16u) / 32.0;
            }
            if (depthEnabled) {
                if (primitiveZ) {
                    depthNewDelta = max(1u, (CMD(55) >> 8u) & 65535u);
                } else {
                    int gradX = int(CMD(zIndex + 1u));
                    int gradY = int(CMD(zIndex + 3u));
                    depthNewDelta = depthDelta(gradX, gradY);
                    zBase = float(int(CMD(zIndex)));
                    zX = float(gradX);
                    zE = float(int(CMD(zIndex + 2u)));
                    zY = float(gradY);
                }
            }
            constantsReady = true;
        }
        // Reject opaque occluded pixels before shade/texture/combiner work.
        // Alpha-tested, keyed and CVG_X_ALPHA modes retain late depth.
        PixelDepthState pixel;
        if (earlyDepth) {
            if (!preparePixelDepth(nativeX, nativeY, x, y, scale,
                lane, coverage, 1.0, dx, dy, subpixelX, subpixelY, edgeOffset,
                depthEnabled, primitiveZ, zMode, imageRead, depthNewDelta,
                zBase, zX, zE, zY, pixel)) continue;
        }
        vec4 rgba = vec4(1.0);
        if (hasShade) {
            for (uint c = 0u; c < 4u; c++) {
                float shade = shadeBase[int(c)] + dx * shadeX[int(c)] +
                    subpixelX * shadeXFull[int(c)] +
                    (dy + edgeOffset) * shadeE[int(c)] +
                    (subpixelY - edgeOffset) * shadeY[int(c)];
                rgba[int(c)] = clamp(shade / 255.0, 0.0, 1.0);
            }
        } else {
            rgba = hasTexture ? vec4(1.0) : vec4(float((d.primColor >> 24u) & 255u),
                       float((d.primColor >> 16u) & 255u), float((d.primColor >> 8u) & 255u),
                       float(d.primColor & 255u)) / 255.0;
        }
        vec4 texel = vec4(1.0);
        vec4 texel1 = vec4(1.0);
        currentLodFraction = 0.0;
        if (textureRectangle) {
            // Texture rectangles include a second 64-bit coefficient word.
            // Copy mode advances four texels per RDP clock, so its horizontal
            // rectangle coefficient is divided by four per output pixel.
            // S/T are signed 10.5; the per-pixel derivatives are signed 5.10.
            // Convert the derivatives to 10.5 before sampleTexel divides by 32.
            float s = rectS + (d.opcode == 0x24u ? dx : dy) * rectStepS;
            float t = rectT + (d.opcode == 0x24u ? dy : dx) * rectStepT;
            texel = sampleTexel(s, t, primaryTile, false);
            if (secondTile) texel1 = sampleTexel(s, t, secondaryTile, true);
        } else if (hasTexture) {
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
            texel = sampleTexel(s, t, primaryTile, false);
            if (secondTile) texel1 = sampleTexel(s, t, secondaryTile, true);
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
        // Noise is part of the original RDP pixel state, not a new random
        // value for every enhanced sample of that pixel.
        if (useNoise) {
            uint noiseSeed = nativeX * 1664525u + nativeY * 1013904223u + 0x9e3779b9u;
            noiseSeed ^= noiseSeed >> 16u;
            noiseSeed *= 2246822519u;
            currentNoise = float((noiseSeed >> 24u) & 255u) / 255.0;
        }
        float shadeAlpha = rgba.a;
        if (cycleType == 0u) {
            rgba = combineCycle(1u, vec4(0.0), texel, texel1, rgba,
                                primitiveColor, environmentColor);
        } else if (cycleType == 2u) {
            rgba = texel;
        } else if (cycleType == 1u) {
            vec4 primitive = primitiveColor;
            vec4 environment = environmentColor;
            vec4 shade = rgba;
            vec4 combined = combineCycle(0u, vec4(0.0), texel, texel1, shade, primitive, environment);
            rgba = combineCycle(1u, combined, texel, texel1, shade, primitive, environment);
        } else {
            rgba = primitiveColor;
        }
        // Chroma key calculates a new alpha from the RGB center, scale and
        // half-width programmed by SetKeyR/SetKeyGB. The color inputs and
        // widths are carried with each draw command to preserve command order.
        if ((d.modesHi & (1u << 8u)) != 0u) {
            vec3 center = unpackRGBA(CMD(56)).rgb * 255.0;
            vec3 scale = unpackRGBA(CMD(57)).rgb * 255.0;
            vec3 width = vec3(float(CMD(61) & 4095u),
                              float((CMD(58) >> 12u) & 4095u),
                              float(CMD(58) & 4095u));
            vec3 key = clamp((width - abs(rgba.rgb * 255.0 - center) * scale) / 255.0, 0.0, 1.0);
            rgba.a = min(key.r, min(key.g, key.b));
        }
        // OtherModes alpha-compare bit 0 selects threshold comparison.
        // Copy mode bypasses the blender, but still supports alpha cutouts.
        if ((d.modesLo & 3u) != 0u) {
            uint compareMode = d.modesLo & 3u;
            float threshold = (compareMode & 1u) != 0u ?
                float((d.flags >> 8u) & 255u) / 255.0 :
                float(ditherValue(nativeX, nativeY, 2u) * 32u + 16u) / 255.0;
            if (rgba.a <= threshold) continue;
        }
        if (!earlyDepth) {
            if (!preparePixelDepth(nativeX, nativeY, x, y, scale,
                lane, coverage, rgba.a, dx, dy, subpixelX, subpixelY, edgeOffset,
                depthEnabled, primitiveZ, zMode, imageRead, depthNewDelta,
                zBase, zX, zE, zY, pixel)) continue;
        }
        if ((d.modesLo & (1u << 13u)) != 0u)
            rgba.a = float(pixel.incomingCoverage) * 0.125;
        uint destinationMode = (d.modesLo >> 8u) & 3u;
        uint outputCoverage;
        if (destinationMode == 2u) outputCoverage = 7u;
        else if (destinationMode == 3u) outputCoverage = pixel.oldCoverage;
        else if (destinationMode == 1u) outputCoverage = (pixel.incomingCoverage + pixel.oldCoverage) & 7u;
        else outputCoverage = pixel.blendRequired ? min(7u, pixel.incomingCoverage + pixel.oldCoverage) : pixel.incomingCoverage - 1u;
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
             (!pixel.blendRequired && ((d.modesLo >> (finalCycle == 0u ? 30u : 28u)) & 3u) == 1u));
        if (cycleType < 2u && !needsMemory) {
            vec4 noMemory = vec4(0.0, 0.0, 0.0, float(pixel.oldCoverage * 32u) / 255.0);
            vec4 blendColor = unpackRGBA(CMD(54));
            vec4 fogColor = unpackRGBA(CMD(53));
            if (cycleType == 1u)
                rgba = blendCycle(0u, false, rgba, noMemory, blendColor, fogColor, shadeAlpha);
            if (pixel.blendRequired)
                rgba = blendCycle(finalCycle, (d.modesLo & (1u << 14u)) == 0u, rgba, noMemory, blendColor, fogColor, shadeAlpha);
            else
                rgba.rgb = blenderColor((d.modesLo >> (finalCycle == 0u ? 30u : 28u)) & 3u, rgba, noMemory, blendColor, fogColor);
        } else if (cycleType < 2u) {
#ifdef ENHANCED_READONLY_NATIVE
            vec4 memoryColor;
            if ((pixel.previousColorSample & 0x80u) != 0u) {
                memoryColor = unpackRGBA(pixel.previousColorSample);
            } else {
                uint oldPacked = loadColor(d.size == 3u ? lane : 0u, pixel.address >> 2u);
                uint oldPixel = d.size == 2u ?
                    (((pixel.address >> 1u) & 1u) == 0u ? oldPacked >> 16u : oldPacked & 65535u) : oldPacked;
                memoryColor = framebufferRGBA(oldPixel, d.size);
            }
#else
            uint oldPixel;
            if (d.size == 1u) {
                oldPixel = loadColorByte(pixel.address);
            } else {
                uint oldPacked = loadColor(d.size == 3u ? lane : 0u, pixel.address >> 2u);
                oldPixel = d.size == 2u ?
                    (((pixel.address >> 1u) & 1u) == 0u ? oldPacked >> 16u : oldPacked & 65535u) : oldPacked;
            }
            vec4 memoryColor = framebufferRGBA(oldPixel, d.size);
#ifdef ENHANCED
            if ((pixel.previousColorSample & 0x80u) != 0u)
                memoryColor = unpackRGBA(pixel.previousColorSample);
#endif
#endif
            // RDP memory alpha derives from stored coverage, not the
            // RGBA5553 coverage MSB treated as an ordinary alpha channel.
            // Hardware framebuffer alpha is coverage << 5 (0..224), not
            // (coverage + 1) / 8. This matters on partially covered edges.
            memoryColor.a = float(pixel.oldCoverage * 32u) / 255.0;
            vec4 blendColor = unpackRGBA(CMD(54));
            vec4 fogColor = unpackRGBA(CMD(53));
            if (cycleType == 1u)
                rgba = blendCycle(0u, false, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
            if (pixel.blendRequired)
                rgba = blendCycle(finalCycle, (d.modesLo & (1u << 14u)) == 0u, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
            else
                rgba.rgb = blenderColor((d.modesLo >> (finalCycle == 0u ? 30u : 28u)) & 3u, rgba, memoryColor, blendColor, fogColor);
        }
        // Color-on-coverage suppresses color replacement, not updates to
        // the hardware's coverage and depth state.
        bool colorOnCoverage = (d.modesLo & (1u << 7u)) != 0u;
#ifndef ENHANCED
        // Two 8-bit pixels share one hidden-coverage entry, and 8-bit reads
        // never consult it, so only 16/32-bit images store coverage.
        if (d.size != 1u)
            storeCoverage(lane, pixel.auxIndex, (loadCoverage(lane, pixel.auxIndex) & ~7u) | outputCoverage);
        if (pixel.writeZ) {
            storeSlot2(pixel.depthAddress >> 2u, combineWord(pixel.oldDepthWord, pixel.updatedZ, pixel.depthLane));
            uint depthMeta = loadDepthCoverage(lane, pixel.depthAddress >> 1u);
            storeDepthCoverage(lane, pixel.depthAddress >> 1u, (depthMeta & ~(3u << 3u)) | ((pixel.updatedDelta & 3u) << 3u));
        }
#else
        if (pixel.writeZ) {
            uint newDepth = 0x80000000u | (pixel.zValue & 0x3ffffu) |
                ((pixel.updatedDelta & 31u) << 18u) | ((outputCoverage & 7u) << 23u);
            writeEnhancedDepth(lane, pixel.depthIndex, newDepth);
        }
#endif
        if (colorOnCoverage && pixel.oldCoverage + pixel.incomingCoverage < 8u) continue;
        uvec4 channels = uvec4(round(clamp(rgba, 0.0, 1.0) * 255.0));
#ifdef ENHANCED
        // Bits 5 and 3-4: the draw's dither selector, for the native resolve.
        writeEnhancedColor(lane, pixel.enhancedIndex,
                           (channels.r << 24u) | (channels.g << 16u) | (channels.b << 8u) |
                           0x80u | 0x20u | (((d.modesHi >> 6u) & 3u) << 3u) | (outputCoverage & 7u));
#else
        if (d.size == 1u) {
            // The RDP stores the red channel of an 8-bit image.
            storeColorByte(pixel.address, channels.r);
        } else if (d.size == 2u) {
            uint dithering = ditherValue(x, y, (d.modesHi >> 6u) & 3u);
            channels.rgb = min(channels.rgb + uvec3(dithering), uvec3(255u));
            uint packed = ((channels.r >> 3u) << 11u) | ((channels.g >> 3u) << 6u) |
                          ((channels.b >> 3u) << 1u) | (outputCoverage >> 2u);
            uint existing = loadSlot0(pixel.address >> 2u);
            storeSlot0(pixel.address >> 2u, combineWord(existing, packed, (pixel.address >> 1u) & 1u));
        } else {
            storeColor(lane, pixel.address >> 2u, (channels.r << 24u) | (channels.g << 16u) |
                (channels.b << 8u) | (outputCoverage << 5u) | (channels.a >> 3u));
        }
#endif
    }
}
// Fill-mode rectangles write FillColor words directly.
void fillOp() {
    if (d.size < 1u || d.size > 3u) return;
#ifdef ENHANCED
    if (d.size == 1u) return;
    uint scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
    ivec3 enhancedExtent = imageSize(enhancedImage);
    ivec3 depthExtent = imageSize(enhancedDepthImage);
    for (uint lane = 0u; lane < LANES; lane++) {
        uint sx = pairX + lane;
        uint sy = pairY;
        uint stride = d.width * scale;
        if (sx >= stride) { sx -= stride; sy++; }
        if (sy != pairRow) continue;
        if (sx >= uint(ceil(float(d.width) * factor)) ||
            sy >= uint(ceil(float(d.bottom) * factor))) continue;
        uint x = pairNativeX;
        uint y = pairNativeY;
        if (x < max(d.left, d.scLeft) || x >= min(d.right, min(d.scRight, d.width)) ||
            y < max(d.top, d.scTop) || y >= min(d.bottom, d.scBottom)) continue;
        uint address = d.address + (y * d.width + x) * (d.size == 2u ? 2u : 4u);
        if (address > 8388608u - (d.size == 2u ? 2u : 4u)) continue;
        uint subX = pairSubX;
        uint subY = pairSubY;
        uint index = (address >> 1u) * scale * scale + subY * scale + subX;
        uint pixel = d.size == 3u ? d.fillColor :
            (((address >> 1u) & 1u) == 0u ? d.fillColor >> 16u : d.fillColor & 65535u);
        vec4 rgba = framebufferRGBA(pixel, d.size);
        uvec3 rgb = uvec3(round(rgba.rgb * 255.0));
        uint fillCoverage = d.size == 3u ? (d.fillColor >> 5u) & 7u :
            (pixel & 1u) != 0u ? 7u : 0u;
        // Bit 6: written by a fill (no dither; the hidden word is the coverage).
        uint packed = (rgb.r << 24u) | (rgb.g << 16u) | (rgb.b << 8u) |
            0x80u | 0x40u | fillCoverage;
        writeEnhancedColor(lane, index, packed);
        // Fill rectangles can clear the Z image. Mirror the native 16-bit
        // value into subpixel Z storage at its own physical RDRAM address,
        // so depth from a preceding frame cannot survive the clear.
        if (d.size == 2u) {
            uint z = expandDepth(pixel >> 2u);
            uint depthState = 0x80000000u | z | (((pixel & 3u) << 2u) << 18u) | (7u << 23u);
            writeEnhancedDepth(lane, index, depthState);
        }
    }
    return;
#endif
#ifndef ENHANCED_READONLY_NATIVE
    uint left = max(d.left, d.scLeft);
    uint top = max(d.top, d.scTop);
    uint right = min(d.right, min(d.scRight, d.width));
    uint bottom = min(d.bottom, d.scBottom);
    if (left >= right || top >= bottom) return;
    if (d.size == 1u) {
        // An 8-bit fill stores the FillColor byte selected by the pixel's
        // address lane (byte 0 of the word at address & 3 == 0).
        for (uint lane = 0u; lane < LANES; lane++) {
            uint x = pairX + lane;
            uint y = pairY;
            if (x >= d.width) { x -= d.width; y++; }
            if (x < left || x >= right || y < top || y >= bottom) continue;
            uint address = d.address + pairStart + lane;
            if (address > 8388607u) continue;
            storeColorByte(address, d.fillColor >> byteShift(address));
        }
        return;
    }
    // The ordinary 16-bit fill writes two independent halfwords and reads
    // the old 32-bit word twice. When this invocation owns a complete aligned
    // pair, store the fill word directly, preserving each pixel's coverage.
    // Keep the original lane path for edges, odd base addresses and row wraps.
    if (d.size == 2u && (d.address & 3u) == 0u) {
        if (pairX >= left && pairX + 1u < right &&
            pairY >= top && pairY < bottom) {
            uint address = d.address + pairStart * 2u;
            if (address <= 8388604u) {
                storeSlot0(address >> 2u, d.fillColor);
                storeSlot3(address >> 1u,
                           ((d.fillColor >> 16u) & 1u) != 0u ? 7u : 0u);
                storeSlot4((address >> 1u) + 1u,
                           (d.fillColor & 1u) != 0u ? 7u : 0u);
                return;
            }
        }
    }
    for (uint lane = 0u; lane < LANES; lane++) {
        uint i = pairStart + lane;
        uint x = pairX + lane;
        uint y = pairY;
        if (x >= d.width) { x -= d.width; y++; }
        if (x < left || x >= right || y < top || y >= bottom) continue;
        if (d.size == 3u) {
            uint address = d.address + i * 4u;
            if (address > 8388604u) continue;
            storeColor(lane, address >> 2u, d.fillColor);
            uint cvg = (d.fillColor >> 5u) & 7u;
            storeCoverage(lane, address >> 1u, cvg);
            storeCoverageHigh(lane, (address >> 1u) + 1u, cvg);
        } else {
            uint address = d.address + i * 2u;
            if (address > 8388606u) continue;
            bool high = ((address >> 1u) & 1u) == 0u;
            uint value = loadSlot0(address >> 2u);
            value = high ? (value & 0x0000ffffu) | (d.fillColor & 0xffff0000u)
                         : (value & 0xffff0000u) | (d.fillColor & 0x0000ffffu);
            storeSlot0(address >> 2u, value);
            storeCoverage(lane, address >> 1u,
                       ((high ? d.fillColor >> 16u : d.fillColor) & 1u) != 0u ? 7u : 0u);
        }
    }
#endif
}
// Conservative: the operation's pixel bounds against the pixels this tile's
// pairs cover (one column past the tile, and with an odd stride the next
// row's first pixel, which pairs with a row's last).
bool tileHit(uint op, uint tx0, uint ty0) {
    uint b = op * 128u;
    uint kind = ops.words[b];
    if (kind == 0u || kind == 3u) return false;
    uint w = ops.words[b + 5u];
    uint size = ops.words[b + 6u];
#ifdef ENHANCED
    if (w == 0u || size < 2u || size > 3u) return false;
#else
    if (w == 0u || size < 1u || size > 3u) return false;
#endif
    uint l = ops.words[b + 8u];
    uint t = ops.words[b + 9u];
    uint r = ops.words[b + 10u];
    uint bo = ops.words[b + 11u];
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
    if (kind == 2u) {
        // A parent tile covers more rows than one enhanced subtile. Reject
        // triangles outside this subtile before loading their drawing state.
        // Include every native coverage point used by the small-triangle path.
        int yh = int(ops.words[b + 52u]);
        int ym = int(ops.words[b + 53u]);
        int yl = int(ops.words[b + 54u]);
        int start = max(yh, int(firstY * 4u));
        int end = min(yl, int((lastY + 1u) * 4u));
        if (end <= start) return false;
        float baseY = float(yh & ~3);
        float xh = float(int(ops.words[b + 55u]));
        float xm = float(int(ops.words[b + 56u]));
        float xl = float(int(ops.words[b + 57u]));
        float dxh = float(int(ops.words[b + 58u]));
        float dxm = float(int(ops.words[b + 59u]));
        float dxl = float(int(ops.words[b + 60u]));
        vec2 major = xh + (vec2(start, end) - baseY) * dxh;
        float low = min(major.x, major.y);
        float high = max(major.x, major.y);
        if (start < ym) {
            vec2 upper = xm + (vec2(start, min(end, ym)) - baseY) * dxm;
            low = min(low, min(upper.x, upper.y));
            high = max(high, max(upper.x, upper.y));
        }
        if (end > ym) {
            vec2 lower = xl + (vec2(max(start, ym), end) - float(ym)) * dxl;
            low = min(low, min(lower.x, lower.y));
            high = max(high, max(lower.x, lower.y));
        }
        // Keep overflow cases on the original rasterizer path. Four pixels
        // also cover edge rounding and float precision in this rejection test.
        if (low < -2147480000.0 || high > 2147480000.0) return true;
        return float(firstX) <= high / 65536.0 + 4.0 &&
               float(lastX) >= low / 65536.0 - 4.0;
    }
    return true;
#else
    if (tx0 >= w) return false;
    if (t < ty0 + TILE_ROWS && bo > ty0 && l < tx0 + TILE_W + 1u && r > tx0) return true;
    return (w & 1u) != 0u && tx0 + TILE_W >= w && l == 0u && t < ty0 + TILE_ROWS + 1u && bo > ty0 + 1u;
#endif
}
void main() {
    uint local = gl_LocalInvocationIndex;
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
    uint keyAddress = 0xffffffffu, keyWidth = 0u, keySize = 0u, keyDepth = 0u;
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
    bool directWalk = binned || seg.end - seg.first <= 8u;
    for (uint chunk = begin; chunk < end; chunk += GROUP) {
        uint total;
        if (directWalk) {
            total = min(end - chunk, GROUP);
        } else {
            uint index = chunk + local;
            uint hit = index < end && tileHit(index, tx0, ty0) ? 1u : 0u;
            scan[local] = hit;
            barrier();
            if (local == 0u) {
                uint totalHits = 0u;
                for (uint j = 0u; j < GROUP; j++) {
                    if (scan[j] != 0u)
                        hits[totalHits++] = chunk + j;
                }
                scan[0] = totalHits;
            }
            barrier();
            total = scan[0];
        }
        for (uint h = 0u; h < total; h++) {
            uint encoded = binned ? bins.words[binStart + chunk + h] : 0u;
            // Uniform for the whole workgroup; the broadcast makes that explicit
            // for the shared-memory hit list, so packet reads stay scalar.
            uint op = subgroupBroadcastFirst(binned ? encoded & 65535u :
                (directWalk ? chunk + h : hits[h]));
#ifdef ENHANCED
            // The CPU has already performed the conservative triangle and
            // rectangle subtile rejection for masked lists. Raster coverage
            // remains exact in drawOp(); no redundant GPU tileHit is needed.
            if (maskedEnhanced && ((encoded >> 16u) & subtileBit) == 0u) continue;
            if (directWalk && !maskedEnhanced && !tileHit(op, tx0, ty0)) continue;
#else
            if (directWalk && !binned && !tileHit(op, tx0, ty0)) continue;
#endif
            loadDraw(op);
            if (d.address != keyAddress || d.width != keyWidth || d.size != keySize || d.depth != keyDepth) {
                // A new target: its pixels map to this invocation by its stride.
#ifdef ENHANCED
                flushEnhancedCache();
#endif
                cacheFlush();
                keyAddress = d.address;
                keyWidth = d.width;
                keySize = d.size;
                keyDepth = d.depth;
#ifdef ENHANCED
                uint width = d.width * seg.tilesX;
#else
                uint width = d.width;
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
            if (d.kind == 1u && ((d.modesHi >> 20u) & 3u) == 3u) fillOp();
            else drawOp();
        }
        if (!directWalk) barrier();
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
    const uint shifts[8] = uint[8](6u, 5u, 4u, 3u, 2u, 1u, 0u, 0u);
    const uint offsets[8] = uint[8](0u, 0x20000u, 0x30000u, 0x38000u,
                                      0x3c000u, 0x3e000u, 0x3f000u, 0x3f800u);
    return (mantissa << shifts[exponent]) + offsets[exponent];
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
