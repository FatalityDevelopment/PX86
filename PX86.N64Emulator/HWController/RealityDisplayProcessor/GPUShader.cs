using System;
using System.IO;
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

        public static int CompileRDPTiles(out byte[] spirv, out string error) => CompileShader(RDPTileCompute, out spirv, out error);

        public static int CompileRDPLoads(out byte[] spirv, out string error) => CompileShader(RDPLoadCompute, out spirv, out error);

        public static int CompileEnhancedRDPTiles(out byte[] spirv, out string error)
        {
            return CompileShader(RDPTileCompute.Replace("#version 450", "#version 450\n#define ENHANCED"), out spirv, out error);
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
// One workgroup owns a tile (TILE_W x TILE_ROWS pixels) of every color image in the segment and
// runs the segment's operations that touch the tile in command order. Each
// invocation owns one linear pixel pair (an aligned 16-bit color/depth word),
// so no two invocations write the same word, and keeps the words it touches in
// registers until the target changes or the segment ends.
// RDPSegments.TileWidth/TileHeight match TILE_W/TILE_ROWS.
#define TILE_PAIRS 4
#define TILE_ROWS_I 8
#define TILE_W (2u * uint(TILE_PAIRS))
#define TILE_ROWS uint(TILE_ROWS_I)
#define GROUP (uint(TILE_PAIRS) * TILE_ROWS)
layout(local_size_x = TILE_PAIRS, local_size_y = TILE_ROWS_I) in;
layout(std430, binding = 0) buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
layout(std430, binding = 4) buffer HiddenCoverage { uint words[]; } hidden;
layout(std430, binding = 5) readonly buffer Versions { uint words[]; } versions;
#ifdef ENHANCED
layout(r32ui, binding = 6) uniform coherent uimage2DArray enhancedImage;
layout(r32ui, binding = 7) uniform coherent uimage2DArray enhancedDepthImage;
#endif
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; } seg;
#ifdef ENHANCED
ivec3 enhancedPixel(uint index, ivec3 size) {
    return ivec3(int(index % uint(size.x)),
                 int((index / uint(size.x)) % uint(size.y)),
                 int(index / (uint(size.x) * uint(size.y))));
}
#endif
shared uint scan[TILE_PAIRS * TILE_ROWS_I];
shared uint hits[TILE_PAIRS * TILE_ROWS_I];
struct Draw {
    uint kind; uint address; uint width; uint size; uint depth;
    uint scLeft; uint scTop; uint scRight; uint scBottom;
    uint opcode; uint modesHi; uint modesLo; uint flags;
    uint texAddress; uint texWidth; uint texSize; uint texFormat;
    uint tileLine; uint tileTmem; uint tileFormat; uint tileSize;
    uint tileS; uint tileT; uint tileBoundsS; uint tileBoundsT;
    uint primColor; uint envColor; uint combineHi; uint combineLo;
    uint left; uint top; uint right; uint bottom; uint fillColor;
};
Draw d;
// Word index of the current operation (DPC.DrawOperation, 128 words).
uint opBase;
#define CMD(i) ops.words[opBase + 64u + (i)]
void loadDraw(uint op) {
    opBase = op * 128u;
    d.kind = ops.words[opBase];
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
    d.primColor = ops.words[opBase + 17u];
    d.envColor = ops.words[opBase + 19u];
    d.modesHi = ops.words[opBase + 22u];
    d.modesLo = ops.words[opBase + 23u];
    d.combineHi = ops.words[opBase + 24u];
    d.combineLo = ops.words[opBase + 25u];
    d.texAddress = ops.words[opBase + 26u];
    d.texWidth = ops.words[opBase + 27u];
    d.texSize = ops.words[opBase + 28u];
    d.texFormat = ops.words[opBase + 29u];
    d.tileFormat = ops.words[opBase + 30u];
    d.tileSize = ops.words[opBase + 31u];
    d.tileLine = ops.words[opBase + 32u];
    d.tileTmem = ops.words[opBase + 33u];
    d.tileS = ops.words[opBase + 35u];
    d.tileT = ops.words[opBase + 36u];
    d.tileBoundsS = ops.words[opBase + 38u];
    d.tileBoundsT = ops.words[opBase + 39u];
    d.flags = ops.words[opBase + 34u] | ((ops.words[opBase + 20u] & 255u) << 8u) |
        ((d.kind == 3u ? ops.words[opBase + 37u] : ops.words[opBase + 18u]) << 16u);
}
uint tmemBase;
uint pairStart;
uint pairRow;
// Slots: 0-1 color words (16-bit images use slot 0 for both pixels), 2 depth
// word, 3-4 color coverage, 5-6 the second coverage entry of a 32-bit pixel,
// 7-8 depth coverage. Slots 0-2 are RDRAM words; the rest are coverage words.
// Each slot is a scalar pair (tag, value), not an array element: no indexed
// private arrays, so the slots stay in registers.
uint cacheTag0 = 0xffffffffu, cacheTag1 = 0xffffffffu, cacheTag2 = 0xffffffffu, cacheTag3 = 0xffffffffu, cacheTag4 = 0xffffffffu, cacheTag5 = 0xffffffffu, cacheTag6 = 0xffffffffu, cacheTag7 = 0xffffffffu, cacheTag8 = 0xffffffffu;
uint cacheValue0, cacheValue1, cacheValue2, cacheValue3, cacheValue4, cacheValue5, cacheValue6, cacheValue7, cacheValue8;
uint cacheDirty;
void cacheWrite(uint slot, uint tag, uint value) {
    if (slot < 3u) ram.words[tag] = value;
    else hidden.words[tag] = value;
}
uint cacheRead(uint slot, uint index) {
    return slot < 3u ? ram.words[index] : hidden.words[index];
}
void cacheEvict(uint slot) {
    bool dirty = (cacheDirty & (1u << slot)) != 0u;
    cacheDirty &= ~(1u << slot);
    if (slot == 0u) { if (dirty) cacheWrite(slot, cacheTag0, cacheValue0); cacheTag0 = 0xffffffffu; }
    else if (slot == 1u) { if (dirty) cacheWrite(slot, cacheTag1, cacheValue1); cacheTag1 = 0xffffffffu; }
    else if (slot == 2u) { if (dirty) cacheWrite(slot, cacheTag2, cacheValue2); cacheTag2 = 0xffffffffu; }
    else if (slot == 3u) { if (dirty) cacheWrite(slot, cacheTag3, cacheValue3); cacheTag3 = 0xffffffffu; }
    else if (slot == 4u) { if (dirty) cacheWrite(slot, cacheTag4, cacheValue4); cacheTag4 = 0xffffffffu; }
    else if (slot == 5u) { if (dirty) cacheWrite(slot, cacheTag5, cacheValue5); cacheTag5 = 0xffffffffu; }
    else if (slot == 6u) { if (dirty) cacheWrite(slot, cacheTag6, cacheValue6); cacheTag6 = 0xffffffffu; }
    else if (slot == 7u) { if (dirty) cacheWrite(slot, cacheTag7, cacheValue7); cacheTag7 = 0xffffffffu; }
    else if (slot == 8u) { if (dirty) cacheWrite(slot, cacheTag8, cacheValue8); cacheTag8 = 0xffffffffu; }
}
uint cacheLoad(uint slot, uint index) {
    uint tag, value;
    if (slot == 0u) { tag = cacheTag0; value = cacheValue0; }
    else if (slot == 1u) { tag = cacheTag1; value = cacheValue1; }
    else if (slot == 2u) { tag = cacheTag2; value = cacheValue2; }
    else if (slot == 3u) { tag = cacheTag3; value = cacheValue3; }
    else if (slot == 4u) { tag = cacheTag4; value = cacheValue4; }
    else if (slot == 5u) { tag = cacheTag5; value = cacheValue5; }
    else if (slot == 6u) { tag = cacheTag6; value = cacheValue6; }
    else if (slot == 7u) { tag = cacheTag7; value = cacheValue7; }
    else if (slot == 8u) { tag = cacheTag8; value = cacheValue8; }
    else return 0u;
    if (tag == index) return value;
    cacheEvict(slot);
    value = cacheRead(slot, index);
    if (slot == 0u) { cacheTag0 = index; cacheValue0 = value; }
    else if (slot == 1u) { cacheTag1 = index; cacheValue1 = value; }
    else if (slot == 2u) { cacheTag2 = index; cacheValue2 = value; }
    else if (slot == 3u) { cacheTag3 = index; cacheValue3 = value; }
    else if (slot == 4u) { cacheTag4 = index; cacheValue4 = value; }
    else if (slot == 5u) { cacheTag5 = index; cacheValue5 = value; }
    else if (slot == 6u) { cacheTag6 = index; cacheValue6 = value; }
    else if (slot == 7u) { cacheTag7 = index; cacheValue7 = value; }
    else if (slot == 8u) { cacheTag8 = index; cacheValue8 = value; }
    return value;
}
void cacheStore(uint slot, uint index, uint value) {
    uint tag = 0xffffffffu;
    if (slot == 0u) tag = cacheTag0;
    else if (slot == 1u) tag = cacheTag1;
    else if (slot == 2u) tag = cacheTag2;
    else if (slot == 3u) tag = cacheTag3;
    else if (slot == 4u) tag = cacheTag4;
    else if (slot == 5u) tag = cacheTag5;
    else if (slot == 6u) tag = cacheTag6;
    else if (slot == 7u) tag = cacheTag7;
    else if (slot == 8u) tag = cacheTag8;
    if (tag != index) cacheEvict(slot);
    if (slot == 0u) { cacheTag0 = index; cacheValue0 = value; }
    else if (slot == 1u) { cacheTag1 = index; cacheValue1 = value; }
    else if (slot == 2u) { cacheTag2 = index; cacheValue2 = value; }
    else if (slot == 3u) { cacheTag3 = index; cacheValue3 = value; }
    else if (slot == 4u) { cacheTag4 = index; cacheValue4 = value; }
    else if (slot == 5u) { cacheTag5 = index; cacheValue5 = value; }
    else if (slot == 6u) { cacheTag6 = index; cacheValue6 = value; }
    else if (slot == 7u) { cacheTag7 = index; cacheValue7 = value; }
    else if (slot == 8u) { cacheTag8 = index; cacheValue8 = value; }
    cacheDirty |= 1u << slot;
}
void cacheFlush() {
    for (uint slot = 0u; slot < 9u; slot++) cacheEvict(slot);
}
uint colorSlot(uint lane) { return d.size == 3u ? lane : 0u; }
int sign14(uint x) { return int(x << 18u) >> 18; }
float fixed16(uint x) { return float(int(x)) / 65536.0; }
// X values are 28-bit signed; slope bits 29:2 are signed 28-bit.
// The slope is a quarter-scanline increment (YH/YM/YL have two fraction bits).
// The edge walker uses signed 28-bit X and quarter-scanline slopes.
// Its low X bit is ignored when the edge starts or increments.
int edgeFixed(uint word) { return (int(word << 4u) >> 4) & ~1; }
int edgeStep(uint word) { return (int(word << 2u) >> 4) & ~1; }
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
int tileCoordinate(int coordinate, uint config, uint bounds) {
    uint maskBits = min((config >> 4u) & 15u, 10u);
    bool clampEnabled = ((config >> 9u) & 1u) != 0u || maskBits == 0u;
    if (clampEnabled) {
        int limit = max(0, (int(bounds >> 12u) - int(bounds & 4095u)) / 4);
        coordinate = clamp(coordinate, 0, limit);
    }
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
    uint packed = (getByte(address) << 8u) | getByte(address + 1u);
    if (((d.modesHi >> 14u) & 1u) != 0u)
        return vec4(vec3(float(packed >> 8u) / 255.0), float(packed & 255u) / 255.0);
    return vec4(float((packed >> 11u) & 31u) / 31.0,
                float((packed >> 6u) & 31u) / 31.0,
                float((packed >> 1u) & 31u) / 31.0, float(packed & 1u));
}
vec4 texelPoint(float fs, float ft, bool second) {
    uint tileS = second ? CMD(48) : d.tileS;
    uint tileT = second ? CMD(49) : d.tileT;
    uint boundsS = second ? CMD(50) : d.tileBoundsS;
    uint boundsT = second ? CMD(51) : d.tileBoundsT;
    uint tileLine = second ? CMD(44) : d.tileLine;
    uint tileTmem = second ? CMD(45) : d.tileTmem;
    uint tileFormat = second ? CMD(46) : d.tileFormat;
    uint tileSize = second ? CMD(47) : d.tileSize;
    uint tilePalette = second ? CMD(52) : (d.flags & 15u);
    // Clamp is applied to the incoming coordinate BEFORE masking/mirroring.
    // The tile's clamp extent is in 10.2 units. Applying the mask first
    // allows out-of-range texels to wrap into the tile instead of holding
    // the border texel, which breaks sprites and font edges.
    int s = tileCoordinate(int(floor(fs)), tileS, boundsS);
    int t = tileCoordinate(int(floor(ft)), tileT, boundsT);
    // Tile.Line counts 64-bit TMEM words even for planar RGBA32.
    // Each of its RG and BA planes advances by the full line stride.
    uint rowBytes = tileLine * 8u;
    uint bytesPerTexel = tileSize >= 2u ? 2u : 1u;
    uint a = tileTmem * 8u + uint(max(t, 0)) * rowBytes +
             (tileSize == 0u ? uint(max(s, 0)) / 2u : uint(max(s, 0)) * bytesPerTexel);
    if ((t & 1) != 0) a ^= 4u;
    bool lookupEnabled = (d.modesHi & 0x8000u) != 0u;
    if (lookupEnabled) {
        // TLUT index addressing depends on both tile size and format.
        // The hardware texture-LUT decoder uses this 16-entry selection.
        uint mode = (tileSize << 2u) | ((tileFormat + 2u) & 3u);
        uint offset = mode <= 2u ? uint(max(s, 0)) >> 1u :
                      mode <= 7u || mode == 11u || mode == 15u ? uint(max(s, 0)) :
                      uint(max(s, 0)) * 2u;
        uint indexAddress = tileTmem * 8u + uint(max(t, 0)) * rowBytes + offset;
        if ((t & 1) != 0) indexAddress ^= 4u;
        // Indexed texels occupy the lower TMEM banks; palette entries live
        // exclusively in the upper banks, with four copies of each entry.
        indexAddress &= 2047u;
        if (mode <= 3u) {
            uint packedIndex = getByte(indexAddress);
            uint nibble = (s & 1) == 0 ? packedIndex >> 4u : packedIndex & 15u;
            return paletteTexel((tilePalette << 4u) | nibble);
        }
        if (mode <= 7u || mode == 11u || mode == 15u)
            return paletteTexel(getByte(indexAddress));
        uint packedIndex = (getByte(indexAddress) << 8u) |
                            getByte((indexAddress + 1u) & 2047u);
        return paletteTexel(packedIndex >> 8u);
    }
    uint b0 = getByte(a);
    if (tileSize == 0u) {
        uint nibble = (s & 1) == 0 ? (b0 >> 4u) : (b0 & 15u);
        if (tileFormat == 2u || tileFormat == 0u) {
            float intensity = float(tilePalette * 16u + nibble) / 255.0;
            return vec4(intensity);
        }
        if (tileFormat == 3u)
            return vec4(vec3(float(nibble >> 1u) / 7.0), float(nibble & 1u));
        float intensity = float(nibble) / 15.0;
        return vec4(intensity);
    }
    if (tileFormat == 1u && tileSize == 2u) {
        // YUV16 shares U and V between a pair of adjacent Y samples.
        uint pairAddress = a & ~3u;
        float u = float(getByte(pairAddress)) - 128.0;
        float v = float(getByte(pairAddress + 2u)) - 128.0;
        float y = float(getByte(a + 1u));
        int k0 = int(CMD(62) << 23u) >> 23;
        int k1 = int((CMD(62) >> 9u) << 23u) >> 23;
        int k2 = int(CMD(63) << 23u) >> 23;
        int k3 = int((CMD(63) >> 9u) << 23u) >> 23;
        vec3 color = clamp(vec3(y + float(k0) * v * (1.0 / 128.0),
                                y + float(k1) * u * (1.0 / 128.0) + float(k2) * v * (1.0 / 128.0),
                                y + float(k3) * u * (1.0 / 128.0)) / 255.0, 0.0, 1.0);
        return vec4(color, 1.0);
    }
    if (tileFormat == 0u && tileSize == 2u) {
        uint packed = (b0 << 8u) | getByte(a + 1u);
        return vec4(float((packed >> 11u) & 31u) / 31.0,
                    float((packed >> 6u) & 31u) / 31.0,
                    float((packed >> 1u) & 31u) / 31.0, float(packed & 1u));
    }
    if (tileFormat == 0u && tileSize == 3u) {
        // RDP RGBA32 stores R/G in low TMEM and B/A in high TMEM.
        uint low = a & 2047u;
        return vec4(float(getByte(low)), float(getByte((low + 1u) & 2047u)),
                    float(getByte(low + 2048u)), float(getByte(((low + 1u) & 2047u) + 2048u))) / 255.0;
    }
    if (tileFormat == 3u && tileSize == 2u)
        return vec4(vec3(float(b0) / 255.0), float(getByte(a + 1u)) / 255.0);
    if (tileFormat == 3u && tileSize == 1u)
        return vec4(vec3(float(b0 >> 4u) / 15.0), float(b0 & 15u) / 15.0);
    if (tileFormat == 4u) {
        float intensity = float(b0) / 255.0;
        return vec4(intensity);
    }
    if ((tileFormat == 2u || tileFormat == 0u) && tileSize == 1u) {
        float intensity = float(b0) / 255.0;
        return vec4(intensity);
    }
    return vec4(0.0);
}
vec4 sampleTexel(float ss, float tt, bool second) {
    uint tileS = second ? CMD(48) : d.tileS;
    uint tileT = second ? CMD(49) : d.tileT;
    uint boundsS = second ? CMD(50) : d.tileBoundsS;
    uint boundsT = second ? CMD(51) : d.tileBoundsT;
    // RDP texture coordinates have five fractional bits.
    float fs = ss / 32.0;
    float ft = tt / 32.0;
    uint shiftS = tileS & 15u;
    uint shiftT = tileT & 15u;
    if (shiftS != 0u) fs *= shiftS > 10u ? float(1u << (16u - shiftS)) : 1.0 / float(1u << shiftS);
    if (shiftT != 0u) ft *= shiftT > 10u ? float(1u << (16u - shiftT)) : 1.0 / float(1u << shiftT);
    fs -= float(boundsS & 4095u) / 4.0;
    ft -= float(boundsT & 4095u) / 4.0;

    // Copy cycle bypasses filtering and samples the source texel directly.
    if (((d.modesHi >> 20u) & 3u) == 2u) return texelPoint(fs, ft, second);
    // OtherModes high bits 13 and 12 are sample_type and mid_texel;
    // bilerp0/bilerp1 are independent bits 11 and 10. In one-cycle
    // mode, the second set of combiner/texture settings is active.
    uint cycle = (d.modesHi >> 20u) & 3u;
    uint bilerpBit = second ? 10u : cycle == 1u ? 11u : 10u;
    bool sampleType = ((d.modesHi >> 13u) & 1u) != 0u;
    bool bilerp = ((d.modesHi >> bilerpBit) & 1u) != 0u;
    if (!sampleType || !bilerp) return texelPoint(fs, ft, second);

    // RDP texel centers are at integer S/T coordinates, not at the
    // half-texel positions used by ordinary graphics texture samplers.
    // Its optional midpoint correction uses all four texels only when
    // both fractional components equal 0.5.
    float u = fract(fs);
    float v = fract(ft);
    vec4 c00 = texelPoint(fs, ft, second);
    vec4 c10 = texelPoint(fs + 1.0, ft, second);
    vec4 c01 = texelPoint(fs, ft + 1.0, second);
    vec4 c11 = texelPoint(fs + 1.0, ft + 1.0, second);
    bool midTexel = ((d.modesHi >> 12u) & 1u) != 0u;
    if (midTexel && abs(u - 0.5) < 0.015625 && abs(v - 0.5) < 0.015625)
        return (c00 + c10 + c01 + c11) * 0.25;
    if (u + v <= 1.0)
        return c00 + u * (c10 - c00) + v * (c01 - c00);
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
vec4 blendCycle(uint cycle, vec4 incoming, vec4 memoryColor, vec4 blendColor, vec4 fogColor, float shadeAlpha) {
    uint p = (d.modesLo >> (cycle == 0u ? 30u : 28u)) & 3u;
    uint a = (d.modesLo >> (cycle == 0u ? 26u : 24u)) & 3u;
    uint m = (d.modesLo >> (cycle == 0u ? 22u : 20u)) & 3u;
    uint b = (d.modesLo >> (cycle == 0u ? 18u : 16u)) & 3u;
    float av = blenderAlpha(a, incoming.a, shadeAlpha, fogColor.a);
    float bv = b == 0u ? 1.0 - av : b == 1u ? memoryColor.a : b == 2u ? 1.0 : 0.0;
    float sum = av + bv;
    vec3 pc = blenderColor(p, incoming, memoryColor, blendColor, fogColor);
    vec3 mc = blenderColor(m, incoming, memoryColor, blendColor, fogColor);
    return vec4(sum > 0.0 ? clamp((pc * av + mc * bv) / sum, 0.0, 1.0) : incoming.rgb, incoming.a);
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
bool needsTexel1(uint cycle) {
    uint rgbA = cycle == 0u ? (d.combineHi >> 20u) & 15u : (d.combineHi >> 5u) & 15u;
    uint rgbB = cycle == 0u ? (d.combineLo >> 28u) & 15u : (d.combineLo >> 24u) & 15u;
    uint rgbC = cycle == 0u ? (d.combineHi >> 15u) & 31u : d.combineHi & 31u;
    uint rgbD = cycle == 0u ? (d.combineLo >> 15u) & 7u : (d.combineLo >> 6u) & 7u;
    uint alphaA = cycle == 0u ? (d.combineHi >> 12u) & 7u : (d.combineLo >> 21u) & 7u;
    uint alphaB = cycle == 0u ? (d.combineLo >> 12u) & 7u : (d.combineLo >> 3u) & 7u;
    uint alphaC = cycle == 0u ? (d.combineHi >> 9u) & 7u : (d.combineLo >> 18u) & 7u;
    uint alphaD = cycle == 0u ? (d.combineLo >> 9u) & 7u : d.combineLo & 7u;
    return rgbA == 2u || rgbB == 2u || rgbC == 2u || rgbC == 9u || rgbD == 2u ||
           alphaA == 2u || alphaB == 2u || alphaC == 2u || alphaD == 2u;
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
void drawOp() {
    if (d.width == 0u || d.size < 2u || d.size > 3u || d.bottom <= d.top) return;
    uint startPixel = pairStart;
#ifdef ENHANCED
    uint scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
#endif
    bool textureRectangle = d.opcode == 0x24u || d.opcode == 0x25u;
    bool rectangle = textureRectangle || d.opcode == 0x36u;
    uint shadeIndex = 8u;
    uint texIndex = 8u + (((d.opcode & 4u) != 0u) ? 16u : 0u);
    uint zIndex = texIndex + (((d.opcode & 2u) != 0u) ? 16u : 0u);
    uint h = CMD(0);
    uint ymh = CMD(1);
    int yhQuarter = sign14(ymh & 16383u);
    int ymQuarter = sign14((ymh >> 16u) & 16383u);
    int ylQuarter = sign14(h & 16383u);
    // XH and XM are anchored to the integer scanline containing YH.
    // XL is anchored to YM. Y coordinates retain quarter-scanline precision.
    int yhBaseQuarter = yhQuarter & ~3;
    float yhBase = float(yhBaseQuarter) * 0.25;
    int xhFixed = edgeFixed(CMD(4));
    int xmFixed = edgeFixed(CMD(6));
    int xlFixed = edgeFixed(CMD(2));
    int majorStep = edgeStep(CMD(5));
    int middleStep = edgeStep(CMD(7));
    int lowStep = edgeStep(CMD(3));
    bool flip = (h & 0x00800000u) != 0u;
    // The RDP chooses the first or last quarter-row as its attribute
    // interpolation origin based on the major edge slope and handedness.
    bool offsetSpan = (majorStep < 0) == flip;
    int spanQuarter = offsetSpan ? 3 : 0;
    bool hasShade = !rectangle && (d.opcode & 4u) != 0u;
    bool hasTexture = textureRectangle || (!rectangle && (d.opcode & 2u) != 0u);
    bool primitiveZ = (d.modesLo & 4u) != 0u;
    bool hasZ = (!rectangle && (d.opcode & 1u) != 0u) || primitiveZ;

    for (uint lane = 0u; lane < 2u; lane++) {
        uint i = startPixel + lane;
#ifdef ENHANCED
        if (i >= d.bottom * d.width * scale * scale) break;
        uint x = i % (d.width * scale);
        uint y = i / (d.width * scale);
        // Enhanced samples are independently stored, not packed RDRAM words.
        // The last pair of an odd-width scanline must not enter the next row.
        if (y != pairRow) continue;
        if (x >= uint(ceil(float(d.width) * factor)) ||
            y >= uint(ceil(float(d.bottom) * factor))) continue;
        float pixelX = (float(x) + 0.5) / factor;
        float pixelY = (float(y) + 0.5) / factor;
        uint nativeX = x / scale;
        uint nativeY = y / scale;
        // The native interpolator evaluates attributes at integer pixel
        // coordinates. Center the enhanced subpixels on that same origin,
        // while keeping their physical positions for edge coverage.
        float attributeX = pixelX - 0.5;
        float attributeY = pixelY - 0.5;
#else
        if (i >= d.bottom * d.width) break;
        uint x = i % d.width;
        uint y = i / d.width;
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
                uint sampleX = x % scale;
                uint sampleY = y % scale;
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
            // Every triangle pixel has eight coverage samples on the RDP's
            // four-by-four checkerboard. Test both X samples at all four
            // Y subscanlines rather than accepting the first intersecting row.
            // The RDP corrects partially covered shade and depth at the
            // first covered sample, not the average of all covered samples.
            // The edge walker and coefficient interpolator are separate units.
            coverage = 0u;
            for (int sub = 0; sub < 4; sub++) {
                int yQuarter = int(y) * 4 + sub;
                if (yQuarter < yhQuarter || yQuarter >= ylQuarter) continue;
                int major = edgeEighth(xhFixed + (yQuarter - yhBaseQuarter) * majorStep);
                int minor = edgeEighth(yQuarter < ymQuarter
                    ? xmFixed + (yQuarter - yhBaseQuarter) * middleStep
                    : xlFixed + (yQuarter - ymQuarter) * lowStep);
                // Compare checkerboard sample positions in the same 10.3
                // fixed-point domain as the hardware's span-edge walker.
                int xLeft = flip ? major : minor;
                int xRight = flip ? minor : major;
                for (int subX = 0; subX < 2; subX++) {
                    // Hardware X samples are at 0, 2, 4, 6 eighths of a
                    // pixel, alternating pairs across the four Y rows.
                    // A half-eighth bias creates false edge coverage.
                    int sampleEighth = int(x) * 8 + (subX * 2 + (sub & 1)) * 2;
                    if (sampleEighth < xLeft || sampleEighth >= xRight) continue;
                    // The first coverage sample is CVGBIT. When AA_EN is
                    // disabled, the RDP accepts pixels using this bit rather
                    // than accepting any nonzero eight-sample coverage.
                    if (sub == 0 && subX == 0) cvbit = true;
                    if (coverage == 0u) {
                        subpixelX = float(subX * 2 + (sub & 1)) * 0.25;
                        subpixelY = float(sub) * 0.25;
                    }
                    coverage++;
                }
            }
            if (coverage == 0u) continue;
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
        vec4 rgba = vec4(1.0);
        if (hasShade) {
            for (uint c = 0u; c < 4u; c++) {
                uint sh = (1u - (c & 1u)) * 16u;
                uint base = ((CMD(shadeIndex + c / 2u) >> sh) << 16u) |
                    ((CMD(shadeIndex + 4u + c / 2u) >> sh) & 65535u);
                uint gradX = ((CMD(shadeIndex + 2u + c / 2u) >> sh) << 16u) |
                    ((CMD(shadeIndex + 6u + c / 2u) >> sh) & 65535u);
                uint gradE = ((CMD(shadeIndex + 8u + c / 2u) >> sh) << 16u) |
                    ((CMD(shadeIndex + 12u + c / 2u) >> sh) & 65535u);
                uint gradY = ((CMD(shadeIndex + 10u + c / 2u) >> sh) << 16u) |
                    ((CMD(shadeIndex + 14u + c / 2u) >> sh) & 65535u);
                float shade = fixed16(base) + dx * fixed16(gradX & ~31u) +
                    subpixelX * fixed16(gradX) +
                    (dy + edgeOffset) * fixed16(gradE) +
                    (subpixelY - edgeOffset) * fixed16(gradY);
                rgba[int(c)] = clamp(shade / 255.0, 0.0, 1.0);
            }
        } else {
            rgba = hasTexture ? vec4(1.0) : vec4(float((d.primColor >> 24u) & 255u),
                       float((d.primColor >> 16u) & 255u), float((d.primColor >> 8u) & 255u),
                       float(d.primColor & 255u)) / 255.0;
        }
        uint cycleType = (d.modesHi >> 20u) & 3u;
        vec4 texel = vec4(1.0);
        vec4 texel1 = vec4(1.0);
        bool sampleSecondTile = cycleType == 1u || (cycleType == 0u && needsTexel1(1u));
        currentLodFraction = 0.0;
        if (textureRectangle) {
            // Texture rectangles include a second 64-bit coefficient word.
            // Copy mode advances four texels per RDP clock, so its horizontal
            // rectangle coefficient is divided by four per output pixel.
            // S/T are signed 10.5; the per-pixel derivatives are signed 5.10.
            // Convert the derivatives to 10.5 before sampleTexel divides by 32.
            float stepS = float(int(CMD(3)) >> 16u) / 32.0;
            if (((d.modesHi >> 20u) & 3u) == 2u) stepS *= 0.25;
            float s = float(int(CMD(2)) >> 16u) +
                      (d.opcode == 0x24u ? dx : dy) * stepS;
            float t = float(int(CMD(2) << 16u) >> 16u) +
                      (d.opcode == 0x24u ? dy : dx) * (float(int(CMD(3) << 16u) >> 16u) / 32.0);
            texel = sampleTexel(s, t, false);
            if (sampleSecondTile) texel1 = sampleTexel(s, t, true);
        } else if (hasTexture) {
            uint s0 = (CMD(texIndex) & 0xffff0000u) | ((CMD(texIndex + 4u) >> 16u) & 65535u);
            uint t0 = (CMD(texIndex) << 16u) | (CMD(texIndex + 4u) & 65535u);
            uint sx = (CMD(texIndex + 2u) & 0xffff0000u) | ((CMD(texIndex + 6u) >> 16u) & 65535u);
            uint tx = (CMD(texIndex + 2u) << 16u) | (CMD(texIndex + 6u) & 65535u);
            uint se = (CMD(texIndex + 8u) & 0xffff0000u) | ((CMD(texIndex + 12u) >> 16u) & 65535u);
            uint te = (CMD(texIndex + 8u) << 16u) | (CMD(texIndex + 12u) & 65535u);
            uint sy = (CMD(texIndex + 10u) & 0xffff0000u) | ((CMD(texIndex + 14u) >> 16u) & 65535u);
            uint ty = (CMD(texIndex + 10u) << 16u) | (CMD(texIndex + 14u) & 65535u);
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
            if ((d.modesHi & (1u << 19u)) != 0u) {
                // The interpolated W coefficient contains signed 1.15 W
                // in its integer half. Restore that fixed-point scale when
                // dividing S/T: the RDP evaluates S * 32768 / W and
                // T * 32768 / W before converting to tile coordinates.
                uint w0 = (CMD(texIndex + 1u) & 0xffff0000u) |
                          ((CMD(texIndex + 5u) >> 16u) & 65535u);
                uint wx = (CMD(texIndex + 3u) & 0xffff0000u) |
                          ((CMD(texIndex + 7u) >> 16u) & 65535u);
                uint we = (CMD(texIndex + 9u) & 0xffff0000u) |
                          ((CMD(texIndex + 13u) >> 16u) & 65535u);
                uint wy = (CMD(texIndex + 11u) & 0xffff0000u) |
                          ((CMD(texIndex + 15u) >> 16u) & 65535u);
                float wCoord = fixed16(w0) + texDx * fixed16(wx & ~31u) +
                    (texDy + edgeOffset) * fixed16(we) - edgeOffset * fixed16(wy);
                if (wCoord <= 0.0) continue;
                float reciprocalW = 32768.0 / wCoord;
#ifdef ENHANCED
                // Projected S/T gradients use the quotient rule. Using the
                // unprojected gradients for LOD causes view-angle-dependent
                // interpolation changes on perspective-textured polygons.
                float wGradX = fixed16(wx & ~31u);
                float wGradY = fixed16(we) - majorSlope * wGradX;
                float invW = 1.0 / wCoord;
                sGradX = reciprocalW * (sGradX - s * wGradX * invW);
                tGradX = reciprocalW * (tGradX - t * wGradX * invW);
                sGradY = reciprocalW * (sGradY - s * wGradY * invW);
                tGradY = reciprocalW * (tGradY - t * wGradY * invW);
#endif
                s *= reciprocalW;
                t *= reciprocalW;
            }
            texel = sampleTexel(s, t, false);
            if (sampleSecondTile) texel1 = sampleTexel(s, t, true);
#ifdef ENHANCED
            // Compute the texture footprint in native screen-pixel units.
            // Render Size changes the raster sample density, not the game's
            // original texture LOD scale.
            float footprint = max(max(abs(sGradX), abs(tGradX)),
                                  max(abs(sGradY), abs(tGradY))) / 32.0;
#else
            float stepX = max(abs(fixed16(sx)), abs(fixed16(tx))) / 32.0;
            float stepY = max(abs(fixed16(sy)), abs(fixed16(ty))) / 32.0;
            float footprint = max(stepX, stepY);
#endif
            currentLodFraction = fract(log2(max(footprint, 1.0)));
        }
        // Noise is part of the original RDP pixel state, not a new random
        // value for every enhanced sample of that pixel.
        uint noiseSeed = nativeX * 1664525u + nativeY * 1013904223u + 0x9e3779b9u;
        noiseSeed ^= noiseSeed >> 16u;
        noiseSeed *= 2246822519u;
        currentNoise = float((noiseSeed >> 24u) & 255u) / 255.0;
        float shadeAlpha = rgba.a;
        if (cycleType == 0u) {
            rgba = combineCycle(1u, vec4(0.0), texel, texel1, rgba,
                                unpackRGBA(d.primColor), unpackRGBA(d.envColor));
        } else if (cycleType == 2u) {
            rgba = texel;
        } else if (cycleType == 1u) {
            vec4 primitive = unpackRGBA(d.primColor);
            vec4 environment = unpackRGBA(d.envColor);
            vec4 shade = rgba;
            vec4 combined = combineCycle(0u, vec4(0.0), texel, texel1, shade, primitive, environment);
            rgba = combineCycle(1u, combined, texel, texel1, shade, primitive, environment);
        } else {
            rgba = unpackRGBA(d.primColor);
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
        uint address = d.address + (nativeY * d.width + nativeX) * (d.size == 2u ? 2u : 4u);
#ifdef ENHANCED
        uint subX = x % scale;
        uint subY = y % scale;
        uint enhancedIndex = (address >> 1u) * scale * scale + subY * scale + subX;
        ivec3 enhancedCoord = enhancedPixel(enhancedIndex, imageSize(enhancedImage));
#endif
        if (address > 8388608u - (d.size == 2u ? 2u : 4u)) continue;
        uint auxIndex = address >> 1u;
        // With image_read_en disabled, the RDP reports maximum framebuffer
        // coverage regardless of the hidden bits in RDRAM.
        bool imageRead = (d.modesLo & (1u << 6u)) != 0u;
        uint oldCoverage = imageRead ? (cacheLoad(3u + lane, auxIndex) & 7u) : 7u;
#ifdef ENHANCED
        // A segment's enhanced pass executes before its native pass. Native
        // hidden coverage may therefore predate earlier enhanced draws in
        // this segment. Keep coverage with each enhanced color sample.
        uint previousColorSample = imageLoad(enhancedImage, enhancedCoord).r;
        if (imageRead && (previousColorSample & 0x80u) != 0u)
            oldCoverage = previousColorSample & 7u;
#endif
        uint incomingCoverage = coverage;
        // CVG_X_ALPHA reduces the incoming coverage. Alpha coverage selection
        // subsequently controls the blender alpha independently of the mask.
        if ((d.modesLo & (1u << 12u)) != 0u)
            incomingCoverage = uint(clamp(round(float(coverage) * rgba.a), 0.0, 8.0));
        if (incomingCoverage == 0u) continue;
        if ((d.modesLo & (1u << 13u)) != 0u)
            rgba.a = float(incomingCoverage) * 0.125;
        bool blendRequired = (d.modesLo & (1u << 14u)) != 0u ||
            ((d.modesLo & 8u) != 0u && oldCoverage + incomingCoverage < 8u);
        uint depthAddress = 0u;
        uint depthLane = 0u;
        uint oldDepthWord = 0u;
        uint updatedZ = 0u;
        uint updatedDelta = 0u;
        bool writeZ = false;
#ifdef ENHANCED
        ivec3 depthCoord = ivec3(0);
#endif
        uint zMode = (d.modesLo >> 10u) & 3u;
        uint zValue = 0u;
        if (hasZ && (d.modesLo & 0x30u) != 0u && d.depth != 0u && cycleType < 2u) {
            if (primitiveZ) {
                zValue = ((d.flags >> 16u) & 32767u) << 3u;
            } else {
                float z = float(int(CMD(zIndex)));
                z += (dx + subpixelX) * float(int(CMD(zIndex + 1u)));
                z += (dy + edgeOffset) * float(int(CMD(zIndex + 2u)));
                z += (subpixelY - edgeOffset) * float(int(CMD(zIndex + 3u)));
                zValue = uint(clamp(z / 8192.0, 0.0, 262143.0));
            }
            depthAddress = d.depth + (nativeY * d.width + nativeX) * 2u;
            if (depthAddress > 8388606u) continue;
            oldDepthWord = cacheLoad(2u, depthAddress >> 2u);
            depthLane = (depthAddress >> 1u) & 1u;
            uint oldDepth = depthLane == 0u ? oldDepthWord >> 16u : oldDepthWord & 65535u;
            uint previousZ = expandDepth(oldDepth >> 2u);
            uint storedDeltaCode = ((oldDepth & 3u) << 2u) |
                ((cacheLoad(7u + lane, depthAddress >> 1u) >> 3u) & 3u);
            uint storedDelta = 1u << storedDeltaCode;
#ifdef ENHANCED
            // Each high-resolution sample needs its own preceding Z and
            // coverage. Reading only the native Z for all samples allows
            // overlapping polygons to pass or fail at the wrong subpixels.
            // Index depth through the physical Z-image backing, not the
            // color-image backing: color and Z images are separate RDRAM ranges.
            uint depthIndex = (depthAddress >> 1u) * scale * scale +
                subY * scale + subX;
            depthCoord = enhancedPixel(depthIndex, imageSize(enhancedDepthImage));
            uint previousSample = imageLoad(enhancedDepthImage, depthCoord).r;
            if ((previousSample & 0x80000000u) != 0u) {
                previousZ = previousSample & 0x3ffffu;
                storedDelta = 1u << ((previousSample >> 18u) & 31u);
            }
#endif
            int gradX = primitiveZ ? 0 : int(CMD(zIndex + 1u));
            int gradY = primitiveZ ? 0 : int(CMD(zIndex + 3u));
            uint newDelta = primitiveZ ? max(1u, (CMD(55) >> 8u) & 65535u) :
                depthDelta(gradX, gradY);
            uint tolerance = depthTolerance(newDelta, storedDelta);
            if ((d.modesLo & 0x10u) != 0u &&
                !depthPass(zMode, zValue, previousZ, tolerance, newDelta,
                           oldCoverage, incomingCoverage, blendRequired)) continue;
            updatedDelta = compressDelta(newDelta);
            updatedZ = (compressDepth(zValue) << 2u) | (updatedDelta >> 2u);
            writeZ = (d.modesLo & 0x20u) != 0u && zMode != 3u;
        }
        uint destinationMode = (d.modesLo >> 8u) & 3u;
        uint outputCoverage;
        if (destinationMode == 2u) outputCoverage = 7u;
        else if (destinationMode == 3u) outputCoverage = oldCoverage;
        else if (destinationMode == 1u) outputCoverage = (incomingCoverage + oldCoverage) & 7u;
        else outputCoverage = blendRequired ? min(7u, incomingCoverage + oldCoverage) : incomingCoverage - 1u;
        // The RDP blender reads the existing color image; color is not simply
        // replaced by the combiner result when blending is enabled.
        if (cycleType < 2u) {
            uint oldPacked = cacheLoad(colorSlot(lane), address >> 2u);
            uint oldPixel = d.size == 2u ?
                (((address >> 1u) & 1u) == 0u ? oldPacked >> 16u : oldPacked & 65535u) : oldPacked;
            vec4 memoryColor = framebufferRGBA(oldPixel, d.size);
#ifdef ENHANCED
            if ((previousColorSample & 0x80u) != 0u)
                memoryColor = unpackRGBA(previousColorSample);
#endif
            // RDP memory alpha derives from stored coverage, not the
            // RGBA5553 coverage MSB treated as an ordinary alpha channel.
            // Hardware framebuffer alpha is coverage << 5 (0..224), not
            // (coverage + 1) / 8. This matters on partially covered edges.
            memoryColor.a = float(oldCoverage * 32u) / 255.0;
            vec4 blendColor = unpackRGBA(CMD(54));
            vec4 fogColor = unpackRGBA(CMD(53));
            if (blendRequired) {
                if (cycleType == 1u)
                    rgba = blendCycle(0u, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
                rgba = blendCycle(1u, rgba, memoryColor, blendColor, fogColor, shadeAlpha);
            }
        }
        // Color-on-coverage suppresses color replacement, not updates to
        // the hardware's coverage and depth state.
        bool colorOnCoverage = (d.modesLo & (1u << 7u)) != 0u;
#ifndef ENHANCED
        cacheStore(3u + lane, auxIndex, (cacheLoad(3u + lane, auxIndex) & ~7u) | outputCoverage);
        if (writeZ) {
            cacheStore(2u, depthAddress >> 2u, combineWord(oldDepthWord, updatedZ, depthLane));
            uint depthMeta = cacheLoad(7u + lane, depthAddress >> 1u);
            cacheStore(7u + lane, depthAddress >> 1u, (depthMeta & ~(3u << 3u)) | ((updatedDelta & 3u) << 3u));
        }
#else
        if (writeZ) {
            uint newDepth = 0x80000000u | (zValue & 0x3ffffu) |
                ((updatedDelta & 31u) << 18u) | ((outputCoverage & 7u) << 23u);
            imageStore(enhancedDepthImage, depthCoord, uvec4(newDepth, 0u, 0u, 0u));
        }
#endif
        if (colorOnCoverage && oldCoverage + incomingCoverage < 8u) continue;
        uvec4 channels = uvec4(round(clamp(rgba, 0.0, 1.0) * 255.0));
#ifdef ENHANCED
        imageStore(enhancedImage, enhancedCoord,
                   uvec4((channels.r << 24u) | (channels.g << 16u) | (channels.b << 8u) |
                         0x80u | (outputCoverage & 7u), 0u, 0u, 0u));
#else
        if (d.size == 2u) {
            uint dithering = ditherValue(x, y, (d.modesHi >> 6u) & 3u);
            channels.rgb = min(channels.rgb + uvec3(dithering), uvec3(255u));
            uint packed = ((channels.r >> 3u) << 11u) | ((channels.g >> 3u) << 6u) |
                          ((channels.b >> 3u) << 1u) | (outputCoverage >> 2u);
            uint existing = cacheLoad(0u, address >> 2u);
            cacheStore(0u, address >> 2u, combineWord(existing, packed, (address >> 1u) & 1u));
        } else {
            cacheStore(lane, address >> 2u, (channels.r << 24u) | (channels.g << 16u) |
                (channels.b << 8u) | (outputCoverage << 5u) | (channels.a >> 3u));
        }
#endif
    }
}
// Fill-mode rectangles write FillColor words directly.
void fillOp() {
    if (d.size != 2u && d.size != 3u) return;
#ifdef ENHANCED
    uint scale = seg.tilesX;
    float factor = uintBitsToFloat(seg.tilesY);
    for (uint lane = 0u; lane < 2u; lane++) {
        uint i = pairStart + lane;
        uint sx = i % (d.width * scale);
        uint sy = i / (d.width * scale);
        if (sy != pairRow) continue;
        if (sx >= uint(ceil(float(d.width) * factor)) ||
            sy >= uint(ceil(float(d.bottom) * factor))) continue;
        uint x = sx / scale;
        uint y = sy / scale;
        if (x < max(d.left, d.scLeft) || x >= min(d.right, min(d.scRight, d.width)) ||
            y < max(d.top, d.scTop) || y >= min(d.bottom, d.scBottom)) continue;
        uint address = d.address + (y * d.width + x) * (d.size == 2u ? 2u : 4u);
        if (address > 8388608u - (d.size == 2u ? 2u : 4u)) continue;
        uint subX = sx % scale;
        uint subY = sy % scale;
        uint index = (address >> 1u) * scale * scale + subY * scale + subX;
        ivec3 enhancedExtent = imageSize(enhancedImage);
        uint pixel = d.size == 3u ? d.fillColor :
            (((address >> 1u) & 1u) == 0u ? d.fillColor >> 16u : d.fillColor & 65535u);
        vec4 rgba = framebufferRGBA(pixel, d.size);
        uvec3 rgb = uvec3(round(rgba.rgb * 255.0));
        uint fillCoverage = d.size == 3u ? (d.fillColor >> 5u) & 7u :
            (pixel & 1u) != 0u ? 7u : 0u;
        uint packed = (rgb.r << 24u) | (rgb.g << 16u) | (rgb.b << 8u) |
            0x80u | fillCoverage;
        imageStore(enhancedImage, enhancedPixel(index, enhancedExtent),
                   uvec4(packed, 0u, 0u, 0u));
        // Fill rectangles can clear the Z image. Mirror the native 16-bit
        // value into subpixel Z storage at its own physical RDRAM address,
        // so depth from a preceding frame cannot survive the clear.
        if (d.size == 2u) {
            uint z = expandDepth(pixel >> 2u);
            uint depthState = 0x80000000u | z | (((pixel & 3u) << 2u) << 18u) | (7u << 23u);
            imageStore(enhancedDepthImage,
                       enhancedPixel(index, imageSize(enhancedDepthImage)),
                       uvec4(depthState, 0u, 0u, 0u));
        }
    }
    return;
#endif
    uint left = max(d.left, d.scLeft);
    uint top = max(d.top, d.scTop);
    uint right = min(d.right, min(d.scRight, d.width));
    uint bottom = min(d.bottom, d.scBottom);
    if (left >= right || top >= bottom) return;
    for (uint lane = 0u; lane < 2u; lane++) {
        uint i = pairStart + lane;
        uint x = i % d.width;
        uint y = i / d.width;
        if (x < left || x >= right || y < top || y >= bottom) continue;
        if (d.size == 3u) {
            uint address = d.address + i * 4u;
            if (address > 8388604u) continue;
            cacheStore(lane, address >> 2u, d.fillColor);
            uint cvg = (d.fillColor >> 5u) & 7u;
            cacheStore(3u + lane, address >> 1u, cvg);
            cacheStore(5u + lane, (address >> 1u) + 1u, cvg);
        } else {
            uint address = d.address + i * 2u;
            if (address > 8388606u) continue;
            bool high = ((address >> 1u) & 1u) == 0u;
            uint value = cacheLoad(0u, address >> 2u);
            value = high ? (value & 0x0000ffffu) | (d.fillColor & 0xffff0000u)
                         : (value & 0xffff0000u) | (d.fillColor & 0x0000ffffu);
            cacheStore(0u, address >> 2u, value);
            cacheStore(3u + lane, address >> 1u,
                       ((high ? d.fillColor >> 16u : d.fillColor) & 1u) != 0u ? 7u : 0u);
        }
    }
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
    if (w == 0u || size < 2u || size > 3u) return false;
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
    return firstX < w && l <= lastX && r > firstX &&
           t <= lastY && bo > firstY;
#else
    if (tx0 >= w) return false;
    if (t < ty0 + TILE_ROWS && bo > ty0 && l < tx0 + TILE_W + 1u && r > tx0) return true;
    return (w & 1u) != 0u && tx0 + TILE_W >= w && l == 0u && t < ty0 + TILE_ROWS + 1u && bo > ty0 + 1u;
#endif
}
void main() {
    uint local = gl_LocalInvocationIndex;
#ifdef ENHANCED
    uint tx0 = (gl_WorkGroupID.x + seg.tileStartX * seg.tilesX) * TILE_W;
    uint ty0 = (gl_WorkGroupID.y + seg.tileStartY * seg.tilesX) * TILE_ROWS;
#else
    uint tx0 = (gl_WorkGroupID.x + seg.tileStartX) * TILE_W;
    uint ty0 = (gl_WorkGroupID.y + seg.tileStartY) * TILE_ROWS;
#endif
    uint row = ty0 + gl_LocalInvocationID.y;
    pairRow = row;
    cacheDirty = 0u;
    uint keyAddress = 0xffffffffu, keyWidth = 0u, keySize = 0u, keyDepth = 0u;
    bool owns = false;
    // Short segments are cheaper to walk in command order directly. Their
    // tile test is uniform across the workgroup, so shared-memory compaction
    // and its three synchronization barriers are unnecessary.
    bool directWalk = seg.end - seg.first <= 8u;
    for (uint chunk = seg.first; chunk < seg.end; chunk += GROUP) {
        uint total;
        if (directWalk) {
            total = seg.end - chunk;
        } else {
            uint index = chunk + local;
            uint hit = index < seg.end && tileHit(index, tx0, ty0) ? 1u : 0u;
            scan[local] = hit;
            barrier();
            // Compact the larger segment's hit list in original command order.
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
            uint op = directWalk ? chunk + h : hits[h];
            if (directWalk && !tileHit(op, tx0, ty0)) continue;
            loadDraw(op);
            if (d.address != keyAddress || d.width != keyWidth || d.size != keySize || d.depth != keyDepth) {
                // A new target: its pixels map to this invocation by its stride.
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
                pairStart = first + gl_LocalInvocationID.x * 2u;
#else
                pairStart = first + (first & 1u) + gl_LocalInvocationID.x * 2u;
#endif
                owns = tx0 < width && pairStart < row * width + min(tx0 + TILE_W, width);
            }
            if (!owns) continue;
            tmemBase = ops.words[opBase + 49u] * 1024u;
            if (d.kind == 1u && ((d.modesHi >> 20u) & 3u) == 3u) fillOp();
            else drawOp();
        }
        if (!directWalk) barrier();
    }
    cacheFlush();
}
""";

        private const string RDPLoadCompute = """
#version 450
// One workgroup walks the segment in command order: texture loads update TMEM
// (held in shared memory), and at each draw marked TmemWrite the current TMEM
// is stored as that draw's TMEM version for the tile pass to sample.
layout(local_size_x = 256) in;
layout(std430, binding = 0) readonly buffer RDRAM { uint words[]; } ram;
layout(std430, binding = 2) buffer TMEM { uint words[]; } tmem;
layout(std430, binding = 3) readonly buffer Ops { uint words[]; } ops;
layout(std430, binding = 5) writeonly buffer Versions { uint words[]; } versions;
layout(push_constant) uniform Segment { uint first; uint end; uint tilesX; uint tilesY; uint tileStartX; uint tileStartY; } seg;
shared uint stmem[1024];
shared uint event[256];
struct Draw {
    uint kind; uint address; uint width; uint size; uint depth;
    uint scLeft; uint scTop; uint scRight; uint scBottom;
    uint opcode; uint modesHi; uint modesLo; uint flags;
    uint texAddress; uint texWidth; uint texSize; uint texFormat;
    uint tileLine; uint tileTmem; uint tileFormat; uint tileSize;
    uint tileS; uint tileT; uint tileBoundsS; uint tileBoundsT;
    uint primColor; uint envColor; uint combineHi; uint combineLo;
    uint left; uint top; uint right; uint bottom; uint fillColor;
};
Draw d;
// Word index of the current operation (DPC.DrawOperation, 128 words).
uint opBase;
#define CMD(i) ops.words[opBase + 64u + (i)]
void loadDraw(uint op) {
    opBase = op * 128u;
    d.kind = ops.words[opBase];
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
    d.primColor = ops.words[opBase + 17u];
    d.envColor = ops.words[opBase + 19u];
    d.modesHi = ops.words[opBase + 22u];
    d.modesLo = ops.words[opBase + 23u];
    d.combineHi = ops.words[opBase + 24u];
    d.combineLo = ops.words[opBase + 25u];
    d.texAddress = ops.words[opBase + 26u];
    d.texWidth = ops.words[opBase + 27u];
    d.texSize = ops.words[opBase + 28u];
    d.texFormat = ops.words[opBase + 29u];
    d.tileFormat = ops.words[opBase + 30u];
    d.tileSize = ops.words[opBase + 31u];
    d.tileLine = ops.words[opBase + 32u];
    d.tileTmem = ops.words[opBase + 33u];
    d.tileS = ops.words[opBase + 35u];
    d.tileT = ops.words[opBase + 36u];
    d.tileBoundsS = ops.words[opBase + 38u];
    d.tileBoundsT = ops.words[opBase + 39u];
    d.flags = ops.words[opBase + 34u] | ((ops.words[opBase + 20u] & 255u) << 8u) |
        ((d.kind == 3u ? ops.words[opBase + 37u] : ops.words[opBase + 18u]) << 16u);
}
uint sourceByte(uint address) {
    uint w = ram.words[address >> 2u];
    return (w >> (24u - ((address & 3u) * 8u))) & 255u;
}
uint sourceNibble(uint address, uint texel) {
    uint value = sourceByte(address + (texel >> 1u));
    return (texel & 1u) == 0u ? value >> 4u : value & 15u;
}
void loadItem(uint n) {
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
        stmem[dst >> 2u] = repeated;
        stmem[(dst + 4u) >> 2u] = repeated;
        return;
    }

    if (d.texSize == 3u && d.tileSize == 3u) {
        // RGBA32 TMEM is split into 2 KiB RG and BA planes. Each work item
        // owns a pair of texels, avoiding cross-invocation word writes.
        uint groups = (cols + 1u) >> 1u;
        if (n >= groups * rows || groups == 0u) return;
        uint row = d.opcode == 0x34u ? n / groups : 0u;
        uint group = d.opcode == 0x34u ? n % groups : n;
        uint src = base + row * sourceStride + group * 8u;
        // RGBA32 uses separate RG and BA planes, but Tile.Line is still
        // measured in 64-bit words. Halving that stride overlaps rows.
        uint dst = d.tileTmem * 8u + (d.opcode == 0x34u ? row * d.tileLine * 8u + group * 4u : group * 4u);
        uint dxt = (d.flags >> 16u) & 4095u;
        uint line = d.opcode == 0x34u ? row : (group * dxt) >> 11u;
        if ((line & 1u) != 0u) dst ^= 4u;
        if (dst + 4u > 2048u) return;
        uint p[8];
        for (uint i = 0u; i < 8u; i++) {
            uint pixel = group * 2u + i / 4u;
            uint a = src + i;
            // The RDP loads complete 64-bit words. Its final pair still
            // reads the trailing source bytes when the width is odd.
            p[i] = a < 8388608u ? sourceByte(a) : 0u;
        }
        stmem[dst >> 2u] = (p[0] << 24u) | (p[1] << 16u) | (p[4] << 8u) | p[5];
        stmem[(dst + 2048u) >> 2u] = (p[2] << 24u) | (p[3] << 16u) | (p[6] << 8u) | p[7];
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
        for (uint i = 0u; i < 4u; i++) {
            uint offset = n * 4u + i;
            uint a = src + i;
            // LoadBlock fetches complete words, including its final partial
            // logical span. Do not manufacture zero padding in TMEM.
            uint b = a < 8388608u ? sourceByte(a) : 0u;
            if (d.texSize == 0u) {
                uint srcTexel = sourceS + offset * 2u;
                uint nibbleBase = d.texAddress + sourceT * sourceStride;
                uint first = nibbleBase + (srcTexel >> 1u) < 8388608u
                    ? sourceNibble(nibbleBase, srcTexel) : 0u;
                uint nextTexel = srcTexel + 1u;
                uint secondNibble = nibbleBase + (nextTexel >> 1u) < 8388608u
                    ? sourceNibble(nibbleBase, nextTexel) : 0u;
                b = (first << 4u) | secondNibble;
            }
            packed = (packed << 8u) | b;
        }
        stmem[dst >> 2u] = packed;
        return;
    }

    // LoadTile transfers consecutive texture image rows. TMEM uses the tile's
    // 64-bit word stride, with the 32-bit halves swapped on alternating lines.
    if (d.opcode != 0x34u || n >= wordsPerRow * rows || wordsPerRow == 0u) return;
    uint row = n / wordsPerRow;
    uint offset = (n % wordsPerRow) * 4u;
    uint dst = d.tileTmem * 8u + row * d.tileLine * 8u + offset;
    if ((row & 1u) != 0u) dst ^= 4u;
    if (dst + 4u > 4096u) return;
    uint packed = 0u;
    for (uint i = 0u; i < 4u; i++) {
        uint a = base + row * sourceStride + offset + i;
        // LoadTile transfers whole TMEM words; the final incomplete texel
        // group contains source bytes, not fabricated zero texels.
        uint b = a < 8388608u ? sourceByte(a) : 0u;
        if (d.texSize == 0u) {
            uint srcTexel = sourceS + (offset + i) * 2u;
            uint rowBase = d.texAddress + (sourceT + row) * sourceStride;
            uint first = rowBase + (srcTexel >> 1u) < 8388608u
                ? sourceNibble(rowBase, srcTexel) : 0u;
            uint nextTexel = srcTexel + 1u;
            uint secondNibble = rowBase + (nextTexel >> 1u) < 8388608u
                ? sourceNibble(rowBase, nextTexel) : 0u;
            b = (first << 4u) | secondNibble;
        }
        packed = (packed << 8u) | b;
    }
    stmem[dst >> 2u] = packed;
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
void main() {
    uint t = gl_LocalInvocationIndex;
    for (uint i = t; i < 1024u; i += 256u) stmem[i] = tmem.words[i];
    memoryBarrierShared();
    barrier();
    // Operation headers are read 256 at a time, in parallel: the walk itself
    // touches only loads and version stores.
    for (uint chunk = seg.first; chunk < seg.end; chunk += 256u) {
        uint n = min(256u, seg.end - chunk);
        if (t < n) {
            uint b = (chunk + t) * 128u;
            uint kind = ops.words[b];
            event[t] = kind == 3u ? 1u : ops.words[b + 50u] != 0u ? 2u + ops.words[b + 49u] : 0u;
        }
        barrier();
        for (uint k = 0u; k < n; k++) {
            uint e = event[k];
            if (e == 1u) {
                loadDraw(chunk + k);
                uint count = loadItems();
                for (uint item = t; item < count; item += 256u) loadItem(item);
                memoryBarrierShared();
                barrier();
            } else if (e >= 2u) {
                uint v = (e - 2u) * 1024u;
                for (uint i = t; i < 1024u; i += 256u) versions.words[v + i] = stmem[i];
                barrier();
            }
        }
        barrier();
    }
    for (uint i = t; i < 1024u; i += 256u) tmem.words[i] = stmem[i];
}
""";
    }
}
