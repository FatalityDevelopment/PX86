using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.GBAEmulator.HWController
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

        public static int CompilePPU(out byte[] spirv, out string error) =>
            CompileSource(PPUCompute, "gba_ppu.comp\0", out spirv, out error);

        public static int CompileEnhanced(out byte[] spirv, out string error) =>
            CompileSource(EnhancedCompute, "gba_enhanced.comp\0", out spirv, out error);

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

        // Edge-preserving reconstruction for bitmap and polygon-based GBA graphics.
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
    return imageLoad(sourceImage, clamp(point, ivec2(0),
        ivec2(dimensions.width - 1, dimensions.height - 1))).rgb;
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
layout(std430,binding=0) readonly buffer State {
    uint words[];
}
state;
layout(rgba8,binding=1) uniform writeonly image2D outputImage;
layout(push_constant) uniform Dimensions {
    int width;
    int height;
    int scale;
}
dimensions;
int row;
int b(int offset) {
    int a=row*100480+offset;
    return int((state.words[a>>2]>>((a&3)*8))&255u);
}
int h(int a) {
    return b(a)|(b(a+1)<<8);
}
int sh(int a) {
    return (h(a)<<16)>>16;
}
int word(int a) {
    return h(a)|(h(a+2)<<16);
}
int vr(int a) {
    a&=131071;
    if(a>=98304)a-=32768;
    return b(2176+a);
}
int vh(int a) {
    return vr(a)|(vr(a+1)<<8);
}
int pal(int index) {
    return h(128+(index&511)*2);
}
ivec3 rgb(int color) {
    return ivec3(color&31,(color>>5)&31,(color>>10)&31);
}
bool inside(int position,int limits) {
    int lo=limits>>8,hi=limits&255;
    return lo<=hi ? position>=lo&&position<hi : position>=lo||position<hi;
}
const ivec2 sizes[12]=ivec2[12](ivec2(8,8),ivec2(16,16),ivec2(32,32),ivec2(64,64),ivec2(16,8),ivec2(32,8),ivec2(32,16),ivec2(64,32),ivec2(8,16),ivec2(8,32),ivec2(16,32),ivec2(32,64));
int background(int layer,int x,int y,int mode,vec2 samplePoint) {
    int control=h(8+layer*2),sx=x,sy=y;
    int mosaic=h(0x4c);
    if((control&64)!=0) {
        sx-=sx%((mosaic&15)+1);
        sy-=sy%(((mosaic>>4)&15)+1);
    }
    if(mode==2 && layer<2) return -1;
    bool affine=(mode==1&&layer==2)||(mode==2);
    if(mode>=3) {
        if(layer!=2)return -1;
        affine=true;
    }
    if(affine) {
        if((control&64)!=0)samplePoint=vec2(sx,sy);
        int matrix=0x20+(layer-2)*16;
        int delta=y-sy;
        int rx=word(0x60+(layer-2)*4)-sh(matrix+2)*delta;
        int ry=word(0x68+(layer-2)*4)-sh(matrix+6)*delta;
        int ax,ay;
        if(dimensions.scale==1) {
            ax=(rx+sh(matrix)*sx)>>8;
            ay=(ry+sh(matrix+4)*sx)>>8;
        }
        else {
            // Keep the exact native scanline reference, but evaluate the affine
            // transform at the destination pixel's fractional GBA position.
            float subLine=(control&64)!=0?0.0:samplePoint.y-float(y);
            float u=float(rx)+float(sh(matrix))*samplePoint.x+float(sh(matrix+2))*subLine;
            float v=float(ry)+float(sh(matrix+4))*samplePoint.x+float(sh(matrix+6))*subLine;
            // The native GBA pixels sample at integer centers.  At a larger
            // internal resolution choose the nearest source texel for each
            // subpixel of every affine BG (modes 1-5), not only bitmap BG2.
            // Pixel boundaries then remain aligned with native rendering.
            ax=int(floor(u/256.0+0.5));
            ay=int(floor(v/256.0+0.5));
        }
        if(mode>=3) {
            int width=mode==5?160:240,height=mode==5?128:160;
            if(ax<0||ay<0||ax>=width||ay>=height)return -1;
            int page=(h(0)&16)!=0&&mode!=3?0xa000:0;
            if(mode==4) {
                int color=vr(page+ay*240+ax);
                return color==0?-1:pal(color);
            }
            return vh(page+(ay*width+ax)*2);
        }
        int size=128<<((control>>14)&3);
        if((control&8192)!=0) {
            ax&=size-1;
            ay&=size-1;
        }
        else if(ax<0||ay<0||ax>=size||ay>=size)return -1;
        int tile=vr(((control>>8)&31)*2048+(ay>>3)*(size>>3)+(ax>>3));
        int color=vr(((control>>2)&3)*16384+tile*64+(ay&7)*8+(ax&7));
        return color==0?-1:pal(color);
    }
    if(mode==1&&layer==3||mode==2)return -1;
    sx=(sx+h(0x10+layer*4))&511;
    sy=(sy+h(0x12+layer*4))&511;
    int size=control>>14, wide=size&1,tall=(size>>1)&1;
    if(wide==0)sx&=255;
    if(tall==0)sy&=255;
    int block=(sx>>8)+(sy>>8)*(wide+1);
    int entry=vh(((control>>8)&31)*2048+block*2048+((sy&255)>>3)*64+((sx&255)>>3)*2);
    int tx=sx&7,ty=sy&7;
    if((entry&1024)!=0)tx=7-tx;
    if((entry&2048)!=0)ty=7-ty;
    bool eight=(control&128)!=0;
    int address=((control>>2)&3)*16384+(entry&1023)*(eight?64:32)+ty*(eight?8:4)+(eight?tx:tx>>1);
    int color=vr(address);
    if(!eight)color=(color>>((tx&1)*4))&15;
    return color==0?-1:pal(color+(eight?0:(entry>>12)*16));
}
void objects(int x,int y,vec2 samplePoint,out int color,out int priority,out bool semi,out bool window) {
    color=-1;
    priority=4;
    semi=false;
    window=false;
    int display=h(0),mode=display&7,budget=(display&32)!=0?954:1210;
    for(int i=0;i<128;i++) {
        int a=1152+i*8,at0=h(a),at1=h(a+2),at2=h(a+4);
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
        if(available<=0)break;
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
            int matrix=1152+((at1>>9)&31)*32;
            if(dimensions.scale==1 || (at0&4096)!=0) {
                int xx=px-box.x/2,yy=py-box.y/2;
                tx=((sh(matrix+6)*xx+sh(matrix+14)*yy)>>8)+size.x/2;
                ty=((sh(matrix+22)*xx+sh(matrix+30)*yy)>>8)+size.y/2;
            }
            else {
                vec2 subpixel=vec2(px,py)+samplePoint-vec2(x,y)-vec2(box)/2.0;
                // Match native sprite texel centers while allowing affine
                // rotation and scale to expose coverage at subpixel edges.
                tx=int(floor(dot(vec2(sh(matrix+6),sh(matrix+14)),subpixel)/256.0+0.5))+size.x/2;
                ty=int(floor(dot(vec2(sh(matrix+22),sh(matrix+30)),subpixel)/256.0+0.5))+size.y/2;
            }
        }
        else {
            if((at1&4096)!=0)tx=size.x-1-tx;
            if((at1&8192)!=0)ty=size.y-1-ty;
        }
        if(tx<0||ty<0||tx>=size.x||ty>=size.y)continue;
        bool eight=(at0&8192)!=0;
        int tile=at2&1023;
        if(eight)tile&=1022;
        int stride=(display&64)!=0?(size.x>>3)*(eight?2:1):32;
        tile=(tile+(ty>>3)*stride+(tx>>3)*(eight?2:1))&1023;
        if(mode>=3&&tile<512)continue;
        int packed=vr(65536+tile*32+(ty&7)*(eight?8:4)+(eight?(tx&7):(tx&7)>>1));
        int index=eight?packed:(packed>>((tx&1)*4))&15;
        if(index==0)continue;
        int objMode=(at0>>10)&3;
        if(objMode==2) {
            window=true;
            continue;
        }
        if(objMode==3)continue;
        int p=(at2>>10)&3;
        if(priority==4) {
            color=pal(256+index+(eight?0:(at2>>12)*16));
            priority=p;
            semi=objMode==1;
        }
    }
}
// VRAM bitmap modes already contain the game's final pixels.  Their colors
// must use the normal GBA layer, priority and blending path; they cannot be
// reconstructed into higher-resolution polygon geometry here.
void main() {
    ivec2 point=ivec2(gl_GlobalInvocationID.xy);
    if(point.x>=dimensions.width||point.y>=dimensions.height)return;
    int x=point.x/dimensions.scale,y=point.y/dimensions.scale;
    row=y;
    vec2 samplePoint=(vec2(point)+vec2(0.5))/float(dimensions.scale)-vec2(0.5);
    int display=h(0),mode=display&7;
    if((display&128)!=0) {
        imageStore(outputImage,point,vec4(1));
        return;
    }
    int objColor=-1,objPriority=4;
    bool semi=false,objWindow=false;
    if((display&4096)!=0)objects(x,y,samplePoint,objColor,objPriority,semi,objWindow);
    int mask=63;
    if((display&0xe000)!=0) {
        mask=h(0x4a)&63;
        if((display&0x8000)!=0&&objWindow)mask=(h(0x4a)>>8)&63;
        if((display&0x4000)!=0&&inside(x,h(0x42))&&inside(y,h(0x46)))mask=(h(0x48)>>8)&63;
        if((display&0x2000)!=0&&inside(x,h(0x40))&&inside(y,h(0x44)))mask=h(0x48)&63;
    }
    int colors[6],keys[6];
    for(int i=0;i<4;i++) {
        colors[i]=-1;
        keys[i]=99;
        if((display&(256<<i))!=0&&(mask&(1<<i))!=0) {
            colors[i]=background(i,x,y,mode,samplePoint);
            keys[i]=(h(8+i*2)&3)*8+i+1;
        }
    }
    colors[4]=(mask&16)!=0?objColor:-1;
    keys[4]=objPriority*8;
    colors[5]=pal(0);
    keys[5]=98;
    int first=5,second=5;
    for(int i=0;i<5;i++)if(colors[i]>=0&&keys[i]<keys[first])first=i;
    for(int i=0;i<6;i++)if(i!=first&&colors[i]>=0&&keys[i]<keys[second])second=i;
    ivec3 result=rgb(colors[first]);
    int blend=h(0x50),effect=(blend>>6)&3;
    bool effects=(mask&32)!=0,alpha=first==4&&semi&&effects;
    if(effects&&((blend&(1<<first))!=0||alpha)) {
        if((effect==1||alpha)&&(blend&(256<<second))!=0) {
            int a=min(h(0x52)&31,16),b=min((h(0x52)>>8)&31,16);
            result=min(ivec3(31),(result*a+rgb(colors[second])*b)>>4);
        }
        else if(!alpha&&effect==2)result+=((ivec3(31)-result)*min(h(0x54)&31,16))>>4;
        else if(!alpha&&effect==3)result-=(result*min(h(0x54)&31,16))>>4;
    }
    // All GBA display modes share the same final PPU composite.  Render Size
    // controls per-subpixel affine sampling and Vulkan target dimensions, not
    // a second bitmap-only filter that blurs software-rendered graphics.
    imageStore(outputImage,point,vec4(vec3(result)/31.0,1));
}
""";
    }
}
