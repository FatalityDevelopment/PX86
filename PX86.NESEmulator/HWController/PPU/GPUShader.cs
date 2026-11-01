using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.NESEmulator.HWController
{
    internal static partial class GPUShader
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
    if (target.x >= settings.width * 4 || target.y >= settings.height * 4) return;
    vec2 uv = (vec2(target) + 0.5) * 0.25 - 0.5;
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

        public static int CompilePPU(out byte[] spirv, out string error) => CompileShader(PPUCompute, out spirv, out error);

        private static int CompileShader(string shaderSource, out byte[] spirv, out string error)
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
                "nes_ppu.comp\0"u8.ToArray(), "main\0"u8.ToArray(), options);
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
                        error = "Vulkan PPU shader compiler returned invalid SPIR-V length: " + size;
                    }
                }
                else
                {
                    error = Marshal.PtrToStringUTF8(resultError(result)) ?? "Vulkan PPU shader compilation failed.";
                }

                release(result);
            }
            else
            {
                error = "Vulkan PPU shader compiler returned no result.";
            }

            freeOptions(options);
            freeCompiler(compiler);
            NativeLibrary.Free(library);
            return code;
        }

    }
}

