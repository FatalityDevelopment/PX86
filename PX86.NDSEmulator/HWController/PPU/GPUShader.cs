using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.NDSEmulator.HWController
{
    internal static class GPUShader
    {
        public static int CompileUpscale(out byte[] spirv, out string error) => CompileSource(UpscaleCompute, "upscale.comp\0", out spirv, out error);

        private const string UpscaleCompute = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
layout(binding=0, rgba8) uniform readonly image2D inputImage;
layout(binding=1, rgba8) uniform writeonly image2D scaledImage;
layout(push_constant) uniform Settings { int width; int height; int filterMode; int reserved; } settings;

const float PI = 3.141592653589793;
vec4 pixel(ivec2 position) {
    int halfHeight=settings.height/2;
    int top=int(gl_GlobalInvocationID.y)>=settings.height*2?halfHeight:0;
    return imageLoad(inputImage, clamp(position, ivec2(0,top), ivec2(settings.width - 1, top+halfHeight-1)));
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

        public static int CompilePPU(out byte[] spirv, out string error) =>
            CompileSource(PPUCompute, "nds_ppu.comp\0", out spirv, out error);

        public static int CompileCapture(out byte[] spirv, out string error) =>
            CompileSource(PPUCompute.Replace("#version 450", "#version 450\n#define CAPTURE 1"), "nds_capture.comp\0", out spirv, out error);

        public static int CompileLayers(out byte[] spirv, out string error) =>
            CompileSource(PPUCompute.Replace("#version 450", "#version 450\n#define LAYERS 1"), "nds_layers.comp\0", out spirv, out error);

        public static int CompileEnhanced(out byte[] spirv, out string error) =>
            CompileSource(EnhancedCompute, "nds_enhanced.comp\0", out spirv, out error);

        internal static int CompileSource(string shaderSource, string filename, out byte[] spirv, out string error)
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
                Encoding.UTF8.GetBytes(filename), "main\0"u8.ToArray(), options);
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

        // Edge-preserving reconstruction for bitmap and polygon-based NDS graphics.
        // Scale2x magnifies source dithering into large patterns; this filter instead
        // suppresses small color variations while respecting strong color boundaries.
        private const string EnhancedCompute = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
layout(binding=0, rgba8) uniform readonly image2D sourceImage;
layout(binding=1, rgba8) uniform writeonly image2D destinationImage;
layout(push_constant) uniform Dimensions {
    int width;
    int height;
    int pass;
} dimensions;

vec3 pixel(ivec2 point) {
    int halfHeight=dimensions.height/2;
    int top=int(gl_GlobalInvocationID.y)>=dimensions.height?halfHeight:0;
    return imageLoad(sourceImage, clamp(point, ivec2(0,top),
        ivec2(dimensions.width - 1, top+halfHeight-1))).rgb;
}

vec3 filtered(ivec2 point) {
    vec3 center = pixel(point);
    vec3 sum = center * 1.7;
    float total = 1.7;
    for (int y = -1; y <= 1; y++) {
        for (int x = -1; x <= 1; x++) {
            if (x == 0 && y == 0) continue;
            vec3 neighbor = pixel(point + ivec2(x, y));
            vec3 delta = neighbor - center;
            float spatial = (x == 0 || y == 0) ? 1.0 : 0.65;
            float weight = spatial / (1.0 + 16.0 * dot(delta, delta));
            sum += neighbor * weight;
            total += weight;
        }
    }
    return sum / total;
}

float cubicWeight(float distance) {
    float x = abs(distance);
    const float b = 1.0 / 3.0;
    const float c = 1.0 / 3.0;
    if (x < 1.0)
        return ((12.0 - 9.0 * b - 6.0 * c) * x * x * x +
                (-18.0 + 12.0 * b + 6.0 * c) * x * x + 6.0 - 2.0 * b) / 6.0;
    if (x < 2.0)
        return ((-b - 6.0 * c) * x * x * x +
                (6.0 * b + 30.0 * c) * x * x +
                (-12.0 * b - 48.0 * c) * x + 8.0 * b + 24.0 * c) / 6.0;
    return 0.0;
}

vec3 cubic(ivec2 basePoint, vec2 fraction) {
    vec3 color = vec3(0.0);
    for (int y = -1; y <= 2; y++) {
        float wy = cubicWeight(float(y) - fraction.y);
        for (int x = -1; x <= 2; x++)
            color += pixel(basePoint + ivec2(x, y)) *
                     (wy * cubicWeight(float(x) - fraction.x));
    }
    vec3 a = pixel(basePoint);
    vec3 b = pixel(basePoint + ivec2(1, 0));
    vec3 c = pixel(basePoint + ivec2(0, 1));
    vec3 d = pixel(basePoint + ivec2(1, 1));
    return clamp(color, min(min(a, b), min(c, d)), max(max(a, b), max(c, d)));
}

void main() {
    ivec2 outPoint = ivec2(gl_GlobalInvocationID.xy);
    if (outPoint.x >= dimensions.width * 2 || outPoint.y >= dimensions.height * 2)
        return;

    vec2 source = (vec2(outPoint) + 0.5) * 0.5 - 0.5;
    ivec2 basePoint = ivec2(floor(source));
    vec2 fraction = fract(source);
    vec3 result;
    if (dimensions.pass == 0) {
        vec3 a = filtered(basePoint);
        vec3 b = filtered(basePoint + ivec2(1, 0));
        vec3 c = filtered(basePoint + ivec2(0, 1));
        vec3 d = filtered(basePoint + ivec2(1, 1));
        result = mix(mix(a, b, fraction.x), mix(c, d, fraction.x), fraction.y);
    }
    else {
        result = cubic(basePoint, fraction);
    }
    imageStore(destinationImage, outPoint, vec4(clamp(result, 0.0, 1.0), 1.0));
}
""";

        // Every invocation builds one pixel from packed byte-addressed PPU storage.
        // All tile decoding, OAM lookup, priority and palette work executes on the GPU.
        private const string PPUCompute = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
#if defined(CAPTURE) || defined(LAYERS)
layout(std430,binding=0) buffer State {
#else
layout(std430,binding=0) readonly buffer State {
#endif
    uint words[];
}
state;
#if !defined(CAPTURE) && !defined(LAYERS)
layout(rgba8,binding=1) uniform writeonly image2D outputImage;
#endif
layout(push_constant) uniform Dimensions {
    int width;
    int height;
    int scale;
    int startupBlankMask;
}
dimensions;
int row, engine, scanline;
int byteAt(int address) {
    return int((state.words[address>>2]>>((address&3)*8))&255u);
}
int halfAt(int address) {
    if((address&3)==3)return byteAt(address)|(byteAt(address+1)<<8);
    return int((state.words[address>>2]>>((address&3)*8))&65535u);
}
int b(int offset) { return byteAt(scanline+engine*128+offset); }
int h(int a) { return halfAt(scanline+engine*128+a); }
int sh(int a) { return (h(a)<<16)>>16; }
int word(int a) { return int(state.words[(scanline+engine*128+a)>>2]); }
// The compact page map belongs to the VRAM snapshot, not necessarily to
// this visible line. Only lines with changed bank assignments need the
// register-based resolver; stable frames retain the ordinary page lookup.
bool useFrameMapping=true;
void selectMapping() {
    const int key=(0xA6400+0x1f0)/4;
    int lineKey=(scanline+0x104)/4;
    useFrameMapping=state.words[key]==state.words[lineKey] &&
        (state.words[key+1]&0x00ffffffu)==(state.words[lineKey+1]&0x00ffffffu) &&
        (state.words[key+2]&0xffffu)==(state.words[lineKey+2]&0xffffu);
}
const int vramOffsets[9]=int[9](0,0x20000,0x40000,0x60000,0x80000,0x90000,0x94000,0x98000,0xa0000);
const int vramSizes[9]=int[9](0x20000,0x20000,0x20000,0x20000,0x10000,0x4000,0x4000,0x8000,0x4000);
int lineBankAddress(int bank,int address,bool objectMemory) {
    int control=byteAt(scanline+0x104+bank+(bank>=7?1:0));
    if((control&128)==0)return -1;
    int mst=control&7,ofs=(control>>3)&3,base=-1;
    if(engine==0) {
        if(bank<4) {
            if(!objectMemory&&mst==1)base=ofs*0x20000;
            else if(objectMemory&&bank<2&&mst==2)base=(ofs&1)*0x20000;
        } else if(bank<=6&&mst==(objectMemory?2:1)) {
            base=bank==4?0:((ofs&1)*0x4000+(ofs&2)*0x8000);
        }
    } else if(objectMemory) {
        if((bank==3&&mst==4)||(bank==8&&mst==2))base=0;
    } else {
        if((bank==2&&mst==4)||(bank==7&&mst==1))base=0;
        else if(bank==8&&mst==1)base=0x8000;
    }
    int delta=address-base;
    return base>=0&&delta>=0&&delta<vramSizes[bank]?vramOffsets[bank]+delta:-1;
}
int mappedByte(int a, bool objectMemory) {
    int pageBase = objectMemory ? (engine==0?160:224) : (engine==0?0:128);
    int size = objectMemory ? (engine==0?0x40000:0x20000) : (engine==0?0x80000:0x20000);
    a &= size-1;
    if(!useFrameMapping) {
        int value=0;
        for(int bank=0;bank<9;bank++) {
            int offset=lineBankAddress(bank,a,objectMemory);
            if(offset>=0)value|=byteAt(offset);
        }
        return value;
    }
    int page=(pageBase+(a>>12))*9;
    int value=0;
    for(int bank=0;bank<9;bank++) {
        int offset=int(state.words[(0xA4000>>2)+page+bank]);
        if(offset<0)break;
        value|=byteAt(offset+(a&4095));
    }
    return value;
}
int vr(int a) { return mappedByte(a,false); }
int vh(int a) {
    if(!useFrameMapping||(a&4095)==4095)return vr(a)|(vr(a+1)<<8);
    int pageBase=engine==0?0:128;
    a&=engine==0?0x7ffff:0x1ffff;
    int page=(pageBase+(a>>12))*9;
    int value=0;
    for(int bank=0;bank<9;bank++) {
        int offset=int(state.words[(0xA4000>>2)+page+bank]);
        if(offset<0)break;
        value|=halfAt(offset+(a&4095));
    }
    return value;
}
int obj(int a) { return mappedByte(a,true); }
int objHalf(int a) { return obj(a)|(obj(a+1)<<8); }
int oh(int a) { return halfAt(scanline+0xA00+engine*0x400+a); }
int osh(int a) { return (oh(a)<<16)>>16; }
int pal(int index) { return halfAt(scanline+0x200+engine*0x400+(index&511)*2); }
int extendedBG(int layer,int control,int index,int palette) {
    int slot=layer;
    if(layer<2 && (control&8192)!=0)slot+=2;
    int address=slot*8192+palette*512+index*2, value=0;
    if(engine==0) {
        if((byteAt(scanline+0x108)&0x87)==0x84)value|=halfAt(0x80000+address);
        for(int bank=0;bank<2;bank++) {
            int cnt=byteAt(scanline+0x109+bank), offset=((cnt>>3)&1)*0x4000;
            if((cnt&0x87)==0x84 && address>=offset && address<offset+0x4000)
                value|=halfAt(0x90000+bank*0x4000+address-offset);
        }
    } else if((byteAt(scanline+0x10c)&0x87)==0x82)value=halfAt(0x98000+address);
    return value;
}
int extendedOBJ(int index,int palette) {
    int address=palette*512+index*2, value=0;
    if(engine==0) {
        for(int bank=0;bank<2;bank++)
            if((byteAt(scanline+0x109+bank)&0x87)==0x85)value|=halfAt(0x90000+bank*0x4000+address);
    } else if((byteAt(scanline+0x10d)&0x87)==0x83)value=halfAt(0xA0000+address);
    return value;
}
ivec3 rgb(int color) {
    return ivec3(color&31,(color>>5)&31,(color>>10)&31);
}
bool inside(int position,int limits) {
    int lo=limits>>8,hi=limits&255;
    return lo<=hi ? position>=lo&&position<hi : position>=lo||position<hi;
}
const ivec2 sizes[12]=ivec2[12](ivec2(8,8),ivec2(16,16),ivec2(32,32),ivec2(64,64),ivec2(16,8),ivec2(32,8),ivec2(32,16),ivec2(64,32),ivec2(8,16),ivec2(8,32),ivec2(16,32),ivec2(32,64));

// Geometry engine records contain clipped screen-space vertices, not pixels.
// The tile bitsets restrict each invocation to potentially visible polygons.
const int geomBase=0x196400/4, polygonBase=geomBase+4+192*64;
const int spriteBase=polygonBase+2048*84, captureBase=spriteBase+192*8;
const int layerBase=captureBase+256*192;
int geometryAlpha=31;
int textureByte(int address) {
    address&=0x7ffff;
    int slot=address>>17, value=0;
    uint banks=state.words[(scanline+0x104)>>2];
    for(int bank=0;bank<4;bank++) {
        int control=int((banks>>(bank*8))&255u);
        if((control&0x87)==0x83 && ((control>>3)&3)==slot)
            value|=byteAt(bank*0x20000+(address&0x1ffff));
    }
    return value;
}
int textureHalf(int address) {
    address&=0x7ffff;
    int slot=address>>17, value=0;
    uint banks=state.words[(scanline+0x104)>>2];
    for(int bank=0;bank<4;bank++) {
        int control=int((banks>>(bank*8))&255u);
        if((control&0x87)==0x83 && ((control>>3)&3)==slot)
            value|=halfAt(bank*0x20000+(address&0x1ffff));
    }
    return value;
}
int texturePalette(int address) {
    address&=0x1ffff;
    uint banks=state.words[(scanline+0x108)>>2];
    int value=0, control=int(banks&255u);
    if((control&0x87)==0x83 && address<0x10000) value|=halfAt(0x80000+address);
    for(int bank=0;bank<2;bank++) {
        control=int((banks>>((bank+1)*8))&255u);
        int offset=((control>>3)&1)*0x4000+((control>>4)&1)*0x10000;
        if((control&0x87)==0x83 && address>=offset && address<offset+0x4000)
            value|=halfAt(0x90000+bank*0x4000+address-offset);
    }
    return value;
}
int textureAxis(int x,int size,bool repeatAxis,bool flipAxis) {
    if(!repeatAxis)return clamp(x,0,size-1);
    if(flipAxis&&(x&size)!=0)return size-1-(x&(size-1));
    return x&(size-1);
}
ivec4 textureSample(uint param,uint palette,vec2 uv) {
    int format=int((param>>26)&7u);
    if(format==0)return ivec4(31);
    int width=8<<int((param>>20)&7u), height=8<<int((param>>23)&7u);
    int x=textureAxis(int(floor(uv.x)),width,(param&0x10000u)!=0u,(param&0x40000u)!=0u);
    int y=textureAxis(int(floor(uv.y)),height,(param&0x20000u)!=0u,(param&0x80000u)!=0u);
    int pixel=y*width+x, base=int(param&65535u)*8, palbase=int(palette)*(format==2?8:16);
    int index=0, alpha=31, color=0;
    if(format==7) {
        color=textureHalf(base+pixel*2);
        return ivec4(rgb(color),(color&0x8000)!=0?31:0);
    }
    if(format==5) {
        int tile=(y>>2)*(width>>2)+(x>>2), address=(base+tile*4)&0x7ffff;
        int descriptor=textureHalf(0x20000+((address&0x1ffff)>>1)+((address&0x40000)>>2));
        int mode=descriptor>>14;
        index=(textureByte(address+(y&3))>>((x&3)*2))&3;
        int offset=palbase+(descriptor&0x3fff)*4;
        if(index==3&&mode<2)return ivec4(0);
        ivec3 c;
        if(index<2 || mode==0 || mode==2)c=rgb(texturePalette(offset+index*2));
        else {
            ivec3 a=rgb(texturePalette(offset)),b=rgb(texturePalette(offset+2));
            c=mode==1?(a+b)/2:index==2?(a*5+b*3)/8:(a*3+b*5)/8;
        }
        return ivec4(c,31);
    }
    if(format==1) {
        int v=textureByte(base+pixel); index=v&31; alpha=((v>>5)<<2)|((v>>5)>>1);
    } else if(format==2)index=(textureByte(base+(pixel>>2))>>((pixel&3)*2))&3;
    else if(format==3)index=(textureByte(base+(pixel>>1))>>((pixel&1)*4))&15;
    else if(format==4)index=textureByte(base+pixel);
    else if(format==6) { int v=textureByte(base+pixel); index=v&7; alpha=v>>3; }
    if(format>=2&&format<=4&&index==0&&(param&0x20000000u)!=0u)alpha=0;
    return ivec4(rgb(texturePalette(palbase+index*2)),alpha);
}
vec4 geomPosition(int v) {
    return vec4(uintBitsToFloat(state.words[v]),uintBitsToFloat(state.words[v+1]),uintBitsToFloat(state.words[v+2]),uintBitsToFloat(state.words[v+3]));
}
vec2 geomUV(int v) { return vec2(uintBitsToFloat(state.words[v+4]),uintBitsToFloat(state.words[v+5])); }
float cross2(vec2 a,vec2 b) { return a.x*b.y-a.y*b.x; }
vec3 expand6(vec3 c) { return c*2.0+step(vec3(0.001),c); }
vec3 modulation(vec3 a,vec3 b) {
    return floor(((expand6(a)+1.0)*(expand6(b)+1.0)-1.0)/64.0)*0.5;
}
int geometryPixel(vec2 point, bool rawCapture) {
    int disp=halfAt(scanline+0x60), clear=halfAt(scanline+0x110)|(halfAt(scanline+0x112)<<16);
    int clearDepth=halfAt(scanline+0x114)&32767;
    vec3 result=vec3(rgb(clear));
    geometryAlpha=(clear>>16)&31;
    int depth=clearDepth*512+511;
    bool depthBackOpaque=false;
    bool wBuffer=(state.words[geomBase+1]&2u)!=0u;
    int tile=clamp(int(point.y)/16,0,11)*16+clamp(int(point.x)/16,0,15);
    int count=int(state.words[geomBase]);
    int lastID=-1, opaqueID=(clear>>24)&63;
    bool shadowMask=false;
    if((disp&0x4000)!=0) {
        int offset=halfAt(scanline+0x116);
        int ix=(int(point.x)+(offset&255))&255,iy=(int(point.y)+(offset>>8))&255;
        int pixel=(iy*256+ix)*2;
        int c=textureHalf(0x40000+pixel),d=textureHalf(0x60000+pixel);
        result=vec3(rgb(c)); geometryAlpha=(c&0x8000)!=0?31:0; depth=(d&32767)*512+511;
    }
    // The completed geometry bank is already ordered by the geometry engine.
    for(int wordIndex=0;wordIndex<(count+31)/32;wordIndex++) {
        uint bits=state.words[geomBase+4+tile*64+wordIndex];
        while(bits!=0u) {
            int bit=findLSB(bits); bits&=bits-1u;
            int polygon=wordIndex*32+bit;
            int record=polygonBase+polygon*84;
            uint attr=state.words[record+1],tex=state.words[record+2];
            int n=int(state.words[record]),alpha=int((attr>>16)&31u),format=int((tex>>26)&7u);
            int mode=int((attr>>4)&3u), id=int((attr>>24)&63u);

            int a=record+4;
            vec4 va=geomPosition(a);
            for(int t=1;t<n-1;t++) {
                int b=a+t*8,c=b+8;
                vec4 vb=geomPosition(b),vc=geomPosition(c);
                float area=cross2(vb.xy-va.xy,vc.xy-va.xy);
                if(abs(area)<0.000001)continue;
                vec3 bary;
                bary.y=cross2(point-va.xy,vc.xy-va.xy)/area;
                bary.z=cross2(vb.xy-va.xy,point-va.xy)/area;
                bary.x=1.0-bary.y-bary.z;
                if(any(lessThan(bary,vec3(-0.00001))))continue;
                // Difference interpolation preserves a constant attribute
                // exactly. A barycentric dot product can introduce unequal
                // depths even when all three vertices have identical Z/W.
                float reciprocal=va.w+bary.y*(vb.w-va.w)+bary.z*(vc.w-va.w);
                if(reciprocal<=0.0)break;
                int za=int(round(va.z*16777215.0)),zb=int(round(vb.z*16777215.0)),zc=int(round(vc.z*16777215.0));
                int z24=wBuffer?int(round(clamp(4096.0/reciprocal,0.0,16777215.0))):int(round(clamp(float(za)+bary.y*float(zb-za)+bary.z*float(zc-za),0.0,16777215.0)));
                bool front=area<0.0;
                bool depthFail=(attr&0x4000u)!=0u?abs(z24-depth)>(wBuffer?255:512):(z24>depth||(z24==depth&&!(front&&depthBackOpaque)));
                float z=float(z24)/16777215.0;
                if(mode==3&&id==0) { if(depthFail)shadowMask=true; break; }
                if(depthFail || (mode==3&&(!shadowMask||id==opaqueID)))break;
                if(alpha==0) {
                    // Wireframe uses the exterior edges of the original polygon, not fan diagonals.
                    bool edge=false;
                    for(int k=0;k<n;k++) {
                        vec2 u=geomPosition(a+k*8).xy,v=geomPosition(a+((k+1)%n)*8).xy;
                        vec2 d=v-u; float len=dot(d,d);
                        if(len>0.0 && length(point-(u+d*clamp(dot(point-u,d)/len,0.0,1.0)))<=0.5)edge=true;
                    }
                    if(!edge)break;
                }
                float wb=bary.y*vb.w/reciprocal,wc=bary.z*vc.w/reciprocal;
                vec3 ca=vec3(rgb(int(state.words[a+6])));
                vec3 color=ca+wb*(vec3(rgb(int(state.words[b+6])))-ca)+wc*(vec3(rgb(int(state.words[c+6])))-ca);
                vec2 uva=geomUV(a);
                vec2 uv=uva+wb*(geomUV(b)-uva)+wc*(geomUV(c)-uva);
                ivec4 texel=(disp&1)!=0?textureSample(tex,state.words[record+3],uv):ivec4(31);
                int opacity=alpha==0?31:alpha;
                if(texel.a==0&&mode!=1)break;
                if(mode==1) {
                    if(format!=0&&(disp&1)!=0)color=mix(color,vec3(texel.rgb),float(texel.a)/31.0);
                } else {
                    if(mode==2) {
                        vec3 toon=vec3(rgb(halfAt(scanline+0x180+clamp(int(color.r),0,31)*2)));
                        color=(disp&2)!=0?min(vec3(31),modulation(vec3(color.r),vec3(texel.rgb))+toon):modulation(toon,vec3(texel.rgb));
                    } else color=modulation(color,vec3(texel.rgb));
                    opacity=((opacity+1)*(texel.a+1)-1)>>5;
                }
                if((disp&128)!=0&&(attr&0x8000u)!=0u) {
                    int fog=halfAt(scanline+0x120)|(halfAt(scanline+0x122)<<16);
                    int offset=halfAt(scanline+0x124)&32767;
                    int shift=(disp>>8)&15, step=max(1,1024>>shift);
                    float fogIndex=clamp((z*32767.0-float(offset))/float(step),0.0,31.0);
                    int i=int(fogIndex);
                    float density=mix(float(byteAt(scanline+0x128+i)),float(byteAt(scanline+0x128+min(i+1,31))),fract(fogIndex))/128.0;
                    if((disp&64)==0)color=mix(color,vec3(rgb(fog)),density);
                    opacity=int(mix(float(opacity),float((fog>>16)&31),density));
                }
                if(opacity==0 || ((disp&4)!=0 && opacity<=int(byteAt(scanline+0x118)&31)))break;
                if(opacity<31 && lastID==id)break;
                if(opacity<31&&(disp&8)!=0&&geometryAlpha!=0)result=mix(result,color,float(opacity+1)/32.0);
                else result=color;
                geometryAlpha=max(geometryAlpha,opacity);
                if(opacity==31||(attr&0x800u)!=0u)depth=z24;
                depthBackOpaque=opacity==31&&!front;
                if(opacity==31)opaqueID=id;
                if(mode==3)shadowMask=false;
                lastID=opacity<31?id:-1;
                break;
            }
        }
    }
    if(geometryAlpha==0&&!rawCapture)return -1;
    ivec3 rgb5=ivec3(clamp(result,vec3(0),vec3(31)));
    return rgb5.r|(rgb5.g<<5)|(rgb5.b<<10);
}

int background(int layer,int x,int y,int mode,vec2 samplePoint) {
    int control=h(8+layer*2),sx=x,sy=y;
    int mosaic=h(0x4c);
    if((control&64)!=0) {
        sx-=sx%((mosaic&15)+1);
        sy-=sy%(((mosaic>>4)&15)+1);
    }
    if(engine==0 && layer==0 && (word(0)&8)!=0) {
        vec2 point=samplePoint+vec2(0.5);
        point.x=mod(point.x+float(h(0x10)&511),512.0);
        if(point.x>=256.0)return -1;
        return geometryPixel(point,false);
    }
    if(mode==7 || (mode==6 && (engine!=0 || layer!=2))) return -1;
    bool affine=mode==6 || layer==2 && (mode==2||mode==4||mode==5) || layer==3 && (mode==1||mode==2||mode==3||mode==4||mode==5);
    bool extended=layer==2 && mode==5 || layer==3 && mode>=3 && mode<=5;
    // DS mode 4 BG2 is ordinary affine, mode 5 BG2 is extended affine.
    int charBase=((control>>2)&15)*16384;
    int mapBase=((control>>8)&31)*2048;
    if(engine==0) {
        charBase+=((word(0)>>24)&7)*65536;
        mapBase+=((word(0)>>27)&7)*65536;
    }
    if(affine) {
        if((control&64)!=0)samplePoint=vec2(sx,sy);
        int matrix=0x20+(layer-2)*16;
        // The scanline snapshot already contains the internal affine origin,
        // including vertical stepping, mid-frame reloads and vertical mosaic.
        int rx=word(matrix+8),ry=word(matrix+12);
        int ax=(rx+sh(matrix)*sx)>>8,ay=(ry+sh(matrix+4)*sx)>>8;
        int size=128<<((control>>14)&3);
        int w=size, height=size;
        bool bitmap=mode==6 || (extended && (control&128)!=0);
        if(bitmap) {
            int sz=(control>>14)&3;
            if(mode==6) { w=sz==0?512:1024; height=sz==0?1024:512; }
            else { w=sz==0?128:sz==1?256:512; height=sz==0?128:sz==1?256:sz==2?256:512; }
        }
        if((control&8192)!=0) { ax&=w-1; ay&=height-1; }
        else if(ax<0||ay<0||ax>=w||ay>=height)return -1;
        if(bitmap) {
            int bitmapBase=mode==6?0:((control>>8)&31)*16384;
            if(mode!=6 && (control&4)!=0) {
                int color=vh(bitmapBase+(ay*w+ax)*2);
                return (color&32768)!=0?color:-1;
            }
            int color=vr(bitmapBase+ay*w+ax);
            return color==0?-1:pal(color);
        }
        int tileAddress=(ay>>3)*(size>>3)+(ax>>3);
        int tile=extended?vh(mapBase+tileAddress*2):vr(mapBase+tileAddress);
        int tx=ax&7,ty=ay&7;
        if(extended&&(tile&1024)!=0)tx=7-tx;
        if(extended&&(tile&2048)!=0)ty=7-ty;
        int color=vr(charBase+(tile&1023)*64+ty*8+tx);
        return color==0?-1:(extended&&(uint(word(0))&0x40000000u)!=0u?extendedBG(layer,control,color,tile>>12):pal(color));
    }
    sx=(sx+h(0x10+layer*4))&511;
    sy=(sy+h(0x12+layer*4))&511;
    int size=control>>14, wide=size&1,tall=(size>>1)&1;
    if(wide==0)sx&=255;
    if(tall==0)sy&=255;
    int block=(sx>>8)+(sy>>8)*(wide+1);
    int entry=vh(mapBase+block*2048+((sy&255)>>3)*64+((sx&255)>>3)*2);
    int tx=sx&7,ty=sy&7;
    if((entry&1024)!=0)tx=7-tx;
    if((entry&2048)!=0)ty=7-ty;
    bool eight=(control&128)!=0;
    int address=charBase+(entry&1023)*(eight?64:32)+ty*(eight?8:4)+(eight?tx:tx>>1);
    int color=vr(address);
    if(!eight)color=(color>>((tx&1)*4))&15;
    return color==0?-1:(eight&&(uint(word(0))&0x40000000u)!=0u?extendedBG(layer,control,color,entry>>12):pal(color+(eight?0:(entry>>12)*16)));
}
void objects(int x,int y,vec2 samplePoint,out int color,out int priority,out bool semi,out bool window,out int bitmapAlpha) {
    color=-1;
    priority=4;
    semi=false;
    window=false;
    bitmapAlpha=0;
    int display=word(0),budget=(display&0x800000)!=0?954:1210;
    for(int group=0;group<4;group++) {
      uint candidates=state.words[spriteBase+y*8+engine*4+group];
      while(candidates!=0u) {
        int i=group*32+findLSB(candidates); candidates&=candidates-1u;
        int a=i*8,at0=oh(a),at1=oh(a+2),at2=oh(a+4);
        bool affine=(at0&256)!=0;
        if(!affine&&(at0&512)!=0)continue;
        int shape=at0>>14;
        if(shape==3)continue;
        ivec2 size=sizes[shape*4+(at1>>14)],box=size;
        if(affine&&(at0&512)!=0)box*=2;
        int py=(y-(at0&255))&255;
        if(py>=box.y)continue;
        int cost=affine?box.x*2+10:box.x;
        int available=budget;
        budget-=cost;
        if(available<=0)return;
        int px=(x-(at1&511))&511;
        if(px>=box.x)continue;
        if((affine?px*2+10:px)>=available)continue;
        if((at0&4096)!=0) {
            int m=h(0x4c);
            px-=px%(((m>>8)&15)+1);
            py-=py%(((m>>12)&15)+1);
        }
        int tx=px,ty=py;
        if(affine) {
            int matrix=((at1>>9)&31)*32;
            {
                int xx=px-box.x/2,yy=py-box.y/2;
                tx=((osh(matrix+6)*xx+osh(matrix+14)*yy)>>8)+size.x/2;
                ty=((osh(matrix+22)*xx+osh(matrix+30)*yy)>>8)+size.y/2;
            }
        }
        else {
            if((at1&4096)!=0)tx=size.x-1-tx;
            if((at1&8192)!=0)ty=size.y-1-ty;
        }
        if(tx<0||ty<0||tx>=size.x||ty>=size.y)continue;
        int objMode=(at0>>10)&3;
        int tile=at2&1023;
        if(objMode==3) {
            int a=at2>>12;
            if(a==0)continue;
            int address;
            if((display&64)!=0) {
                if((display&32)!=0)continue;
                int boundary=engine==0&&(display&0x400000)!=0?256:128;
                address=tile*boundary+(ty*size.x+tx)*2;
            } else {
                int maskX=(display&32)!=0?31:15;
                int stride=(maskX+1)*8;
                address=(tile&maskX)*16+(tile&~maskX)*128+(ty*stride+tx)*2;
            }
            int pixel=objHalf(address),p=(at2>>10)&3;
            if((pixel&32768)!=0&&p<priority) {
                color=pixel; priority=p; semi=true; bitmapAlpha=a;
            }
            continue;
        }
        bool eight=(at0&8192)!=0;
        bool oneD=(display&16)!=0;
        int boundary=32<<((display>>20)&3);
        if(engine==1)boundary=min(boundary,128);
        int address;
        if(oneD) address=tile*boundary+((ty>>3)*(size.x>>3)+(tx>>3))*(eight?64:32);
        else address=((eight?tile&~1:tile)+(ty>>3)*32+(tx>>3)*(eight?2:1))*32;
        int packed=obj(address+(ty&7)*(eight?8:4)+(eight?(tx&7):(tx&7)>>1));
        int index=eight?packed:(packed>>((tx&1)*4))&15;
        if(index==0)continue;
        if(objMode==2) {
            window=true;
            continue;
        }
        int p=(at2>>10)&3;
        if(p<priority) {
            color=eight&&(uint(display)&0x80000000u)!=0u?extendedOBJ(index,at2>>12):pal(256+index+(eight?0:(at2>>12)*16));
            priority=p;
            semi=objMode==1;
            bitmapAlpha=0;
        }
      }
    }
}
// VRAM bitmap modes already contain the game's final pixels.  Their colors
// must use the normal NDS layer, priority and blending path; they cannot be
// reconstructed into higher-resolution polygon geometry here.
// Native 2D selection is evaluated once per DS pixel at any upscale size.
// Each record keeps both possible blend layers, their priority and window flags.
uint layerRecord(int color,int layer,int key) {
    return uint(color&32767)|(uint(layer)<<16)|(uint(key)<<19);
}
int layerKey(uint record) { return int((record>>19)&127u); }
uvec2 layers(int x,int y) {
    int display=word(0),mode=display&7;
    int objColor=-1,objPriority=4;
    bool semi=false,objWindow=false;
    int bitmapAlpha=0;
    if((display&4096)!=0)objects(x,y,vec2(x,y),objColor,objPriority,semi,objWindow,bitmapAlpha);
    int mask=63;
    if((display&0xe000)!=0) {
        mask=h(0x4a)&63;
        if((display&0x8000)!=0&&objWindow)mask=(h(0x4a)>>8)&63;
        if((display&0x4000)!=0&&inside(x,h(0x42))&&inside(y,h(0x46)))mask=(h(0x48)>>8)&63;
        if((display&0x2000)!=0&&inside(x,h(0x40))&&inside(y,h(0x44)))mask=h(0x48)&63;
    }
    bool has3D=engine==0&&(display&0x108)==0x108&&(mask&1)!=0;
    uint first=layerRecord(pal(0),5,98),second=first;
    for(int i=0;i<5;i++) {
        int c=-1,key=99;
        if(i==4) { if((mask&16)!=0) { c=objColor; key=objPriority*8; } }
        else if((display&(256<<i))!=0&&(mask&(1<<i))!=0&&!(has3D&&i==0)) {
            c=background(i,x,y,mode,vec2(x,y)); key=(h(8+i*2)&3)*8+i+1;
        }
        if(c<0)continue;
        uint candidate=layerRecord(c,i,key);
        if(i==4&&semi) {
            candidate|=1u<<26;
            candidate|=uint(bitmapAlpha&7)<<29;
            candidate|=uint(bitmapAlpha&8)<<12;
        }
        if(key<layerKey(first)) { second=first; first=candidate; }
        else if(key<layerKey(second))second=candidate;
    }
    if((mask&32)!=0)first|=1u<<27;
    if(has3D)first|=1u<<28;
    return uvec2(first,second);
}
ivec3 composite(int x,int y,vec2 samplePoint,uvec2 candidates) {
    int display=word(0);
    if((display&128)!=0)return ivec3(31);
    uint first=candidates.x,second=candidates.y;
    bool effects=(first&(1u<<27))!=0u,has3D=(first&(1u<<28))!=0u;
    if(has3D) {
        int key=(h(8)&3)*8+1;
        if(key<layerKey(second)) {
            int c=background(0,x,y,display&7,samplePoint);
            if(c>=0) {
                uint candidate=layerRecord(c,0,key);
                if(key<layerKey(first)) { second=first; first=candidate; }
                else second=candidate;
            }
        }
    }
    int firstLayer=int((first>>16)&7u),secondLayer=int((second>>16)&7u);
    ivec3 result=rgb(int(first)),below=rgb(int(second));
    int blend=h(0x50),effect=(blend>>6)&3;
    bool alpha=firstLayer==4&&(first&(1u<<26))!=0u;
    bool threeD=has3D&&firstLayer==0;
    bool target2=(blend&(256<<secondLayer))!=0;
    // The 3D engine supplies its own 5-bit alpha, including opaque alpha=31.
    // A selected second target forces this blend regardless of BLDCNT's
    // effect mode, first-target selection or the window effect-enable bit.
    // Never fall through to BLDALPHA for a topmost 3D pixel.
    if(threeD&&target2) {
        int a=geometryAlpha+1;
        result=(result*a+below*(32-a))>>5;
    } else if(alpha&&target2) {
        int a=min(h(0x52)&31,16),b=min((h(0x52)>>8)&31,16);
        int bitmapAlpha=int((first>>29)&7u)|int((first>>12)&8u);
        if(bitmapAlpha!=0) { a=bitmapAlpha+1; b=16-a; }
        result=min(ivec3(31),(result*a+below*b)>>4);
    } else if(effects&&(blend&(1<<firstLayer))!=0) {
        if(!threeD&&effect==1&&target2) {
            int a=min(h(0x52)&31,16),b=min((h(0x52)>>8)&31,16);
            result=min(ivec3(31),(result*a+below*b)>>4);
        }
        else if(effect==2)result+=((ivec3(31)-result)*min(h(0x54)&31,16))>>4;
        else if(effect==3)result-=(result*min(h(0x54)&31,16))>>4;
    }
    return result;
}
#if defined(LAYERS)
void main() {
    int x=int(gl_GlobalInvocationID.x), physicalY=int(gl_GlobalInvocationID.y);
    if(x>=256||physicalY>=384)return;
    int y=physicalY%192,physical=physicalY/192;
    row=y; scanline=0xA6400+y*0x1200;
    selectMapping();
    int power=halfAt(scanline+0x100);
    engine=(power&0x8000)!=0?physical:1-physical;
    int display=word(0),displayMode=(display>>16)&(engine==0?3:1);
    int outputIndex=layerBase+(physicalY*256+x)*2;
    uvec2 data=uvec2(0);
    if((power&1)!=0&&(engine==0||(power&512)!=0)&&(display&128)==0&&displayMode==1)
        data=layers(x,y);
    state.words[outputIndex]=data.x; state.words[outputIndex+1]=data.y;
}
#elif defined(CAPTURE)
void main() {
    int x=int(gl_GlobalInvocationID.x), y=dimensions.height;
    if(x>=256)return;
    row=y; engine=0; scanline=0xA6400+y*0x1200;
    selectMapping();
    if(dimensions.scale==2) {
        int py=int(gl_GlobalInvocationID.y);
        if(py>=192)return;
        int c=geometryPixel(vec2(x,py)+vec2(0.5),true);
        state.words[captureBase+py*256+x]=uint(c|(geometryAlpha!=0?0x8000:0));
        return;
    }
    if(gl_GlobalInvocationID.y!=0u)return;
    uint control=uint(word(0x64));
    int source=int((control>>29)&3u), a=0,b=0;
    if(source!=1) {
        if((control&0x01000000u)!=0u) {
            int c=geometryPixel(vec2(x,y)+vec2(0.5),true);
            a=c|(geometryAlpha!=0?0x8000:0);
        } else {
            ivec3 c=(word(0)&128)!=0?ivec3(31):composite(x,y,vec2(x,y),layers(x,y));
            a=c.r|(c.g<<5)|(c.b<<10)|0x8000;
        }
    }
    if(source!=0) {
        if((control&0x02000000u)!=0u) b=halfAt(0x17e400+(y*256+x)*2);
        else {
            int display=word(0),bank=(display>>18)&3;
            int offset=((display>>16)&3)==2?0:int((control>>26)&3u)*0x8000;
            if((byteAt(scanline+0x104+bank)&0x87)==0x80)b=halfAt(bank*0x20000+((offset+(y*256+x)*2)&0x1ffff));
        }
    }
    int result=a;
    if(source==1)result=b;
    else if(source>=2) {
        int wa=(a&0x8000)!=0?min(int(control&31u),16):0;
        int wb=(b&0x8000)!=0?min(int((control>>8)&31u),16):0;
        ivec3 c=min(ivec3(31),(rgb(a)*wa+rgb(b)*wb)>>4);
        result=c.r|(c.g<<5)|(c.b<<10)|((wa|wb)!=0?0x8000:0);
    }
    state.words[captureBase+x]=uint(result);
}
#else
void main() {
    ivec2 point=ivec2(gl_GlobalInvocationID.xy);
    if(point.x>=dimensions.width||point.y>=dimensions.height)return;
    int screenHeight=dimensions.height/2, physical=point.y/screenHeight;
    vec2 samplePoint=(vec2(point.x,point.y-physical*screenHeight)+vec2(0.5))*vec2(256.0/float(dimensions.width),192.0/float(screenHeight))-vec2(0.5);
    int x=clamp(int(floor(samplePoint.x+0.5)),0,255), y=clamp(int(floor(samplePoint.y+0.5)),0,191);
    row=y;
    scanline=0xA6400+y*0x1200;
    selectMapping();
    int power=halfAt(scanline+0x100);
    engine=(power&0x8000)!=0?physical:1-physical;
    int display=word(0),mode=display&7;
    int displayMode=(display>>16)&(engine==0?3:1);
    if((power&1)==0) { imageStore(outputImage,point,vec4(0,0,0,1)); return; }
    // Engine A's power bit controls register access, not the LCD output mux.
    // LCDC and FIFO bypass the BG/OBJ compositor, including forced blank.
    if(displayMode==0 || (engine==1&&(power&512)==0)) {
        float blank=(dimensions.startupBlankMask&(1<<physical))!=0?0.0:1.0;
        imageStore(outputImage,point,vec4(vec3(blank),1)); return;
    }
    if(displayMode==2||displayMode==3) {
        ivec3 result=rgb(halfAt(0x17e400+(y*256+x)*2));
        int master=h(0x6c),level=min(master&31,16),brightness=master>>14;
        if(brightness==1)result+=((ivec3(31)-result)*level)>>4;
        else if(brightness==2)result-=(result*level)>>4;
        imageStore(outputImage,point,vec4(vec3(result)/31.0,1));
        return;
    }
    ivec3 result=ivec3(31);
    if((display&128)==0) {
        int inputIndex=layerBase+((physical*192+y)*256+x)*2;
        uvec2 data=dimensions.scale==2?uvec2(state.words[inputIndex],state.words[inputIndex+1]):layers(x,y);
        result=composite(x,y,samplePoint,data);
    }
    else if((dimensions.startupBlankMask&(1<<physical))!=0) {
        imageStore(outputImage,point,vec4(0,0,0,1)); return;
    }
    // Both 2D display engines share the final composite.  Render Size
    // controls per-subpixel affine sampling and Vulkan target dimensions, not
    // a second bitmap-only filter that blurs software-rendered graphics.
    int master=h(0x6c),level=min(master&31,16),brightness=master>>14;
    if(brightness==1)result+=((ivec3(31)-result)*level)>>4;
    else if(brightness==2)result-=(result*level)>>4;
    imageStore(outputImage,point,vec4(vec3(result)/31.0,1));
}
#endif
""";
    }
}
