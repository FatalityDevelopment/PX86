using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.SNESEmulator.HWController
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
                "snes_ppu.comp\0"u8.ToArray(), "main\0"u8.ToArray(), options);
            int code = -2;
            if (result != IntPtr.Zero)
            {
                if (status(result) == 0)
                {
                    int size = checked((int)length(result));
                    if (size >= 4 && (size & 3) == 0)
                    {
                        spirv = new byte[size];
                        Marshal.Copy(bytes(result), spirv, 0, size);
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

        // Every invocation builds one pixel from packed byte-addressed PPU storage.
        // All tile decoding, OAM lookup, priority and palette work executes on the GPU.
        private const string PPUCompute = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
layout(std430, set=0, binding=0) readonly buffer Memory { uint words[]; } memory;
layout(set=0, binding=1, rgba8) uniform writeonly image2D frame;
layout(push_constant) uniform Size { int width; int height; } outputSize;

const uint VRAM=0u, CGRAM=65536u, OAM=66048u, REGS=66592u, SCROLL=66644u, MODE7=66660u, FIXED=66672u, LINECOLOR=66684u, LINEBG=67640u, LINEWINDOW=72420u, LINEEXTRA=76244u;
uint stateBase=0u;
int displayField;
uint rd(uint a) { a+=stateBase; return (memory.words[a>>2u] >> ((a&3u)*8u)) & 255u; }
uint word(uint a) { return rd(a) | (rd(a+1u)<<8u); }
uint memoryRow;
uint lineMemory() { return 81980u+memoryRow*66592u; }
uint vr(int a) { return rd(lineMemory()+uint(a&65535)); }
uint cg(int a) { return rd(lineMemory()+65536u+uint(a&511)); }
uint obj(int a) { return rd(lineMemory()+66048u+uint(a)); }
uint reg(int a) { return rd(REGS+uint(a)); }
int scanlineReg(int y,int offset) { return int(rd(LINEBG+uint(y*20+offset))); }
int scroll(int layer,int axis,int y) { return int(word(LINEBG+uint(y*20+4+layer*4+axis*2))); }
int lineWindow(int y,int offset) { return int(rd(LINEWINDOW+uint(y*16+offset))); }
int lineColorReg(int y,int offset) { return int(rd(LINECOLOR+uint(y*4+offset))); }
int lineExtra(int y,int offset) { return int(rd(LINEEXTRA+uint(y*24+offset))); }
int lineWord(int y,int offset) { return lineExtra(y,offset)|(lineExtra(y,offset+1)<<8); }
int bgReg(int y,int regNumber) { return (regNumber>=7 && regNumber<=12)?lineExtra(y,regNumber-7):int(reg(regNumber)); }
int sign13(int value) { value&=8191; return (value^4096)-4096; }
int sign16(int value) { return (value^32768)-32768; }
int mode7Clip(int value) { return (value&8192)!=0 ? value|~1023 : value&1023; }
int directColor(int pixel,int tileAttribute) {
    int r=((pixel&7)<<2)|((tileAttribute&1)<<1);
    int g=(((pixel>>3)&7)<<2)|(tileAttribute&2);
    int b=(((pixel>>6)&3)<<3)|((tileAttribute&4)<<0);
    return (r&31)|((g&31)<<5)|((b&31)<<10);
}
int pixelColor(int palette) { return palette>=256 ? palette-256 : int(cg(palette*2)|(cg(palette*2+1)<<8u)); }

// A true window result masks out that layer's pixel. Color windows
// use the same combination logic, independently of TM/TMW/TS/TSW.
bool windowMask(int layer,int x,int y) {
    int selector;
    int logic;
    if(layer<4) {
        selector=(lineWindow(y,2+(layer>>1))>>((layer&1)*4))&15;
        logic=(lineWindow(y,9)>>(layer*2))&3;
    } else {
        selector=(lineWindow(y,4)>>((layer-4)*4))&15;
        logic=(lineWindow(y,10)>>((layer-4)*2))&3;
    }

    bool w1=(selector&2)!=0;
    bool w2=(selector&8)!=0;
    if(!w1 && !w2) return false;

    bool a=x>=lineWindow(y,5) && x<=lineWindow(y,6) && lineWindow(y,5)<=lineWindow(y,6);
    bool b=x>=lineWindow(y,7) && x<=lineWindow(y,8) && lineWindow(y,7)<=lineWindow(y,8);
    if((selector&1)!=0) a=!a;
    if((selector&4)!=0) b=!b;
    if(!w1) return b;
    if(!w2) return a;
    if(logic==0) return a||b;
    if(logic==1) return a&&b;
    if(logic==2) return a!=b;
    return a==b;
}

bool layerVisible(int layer,int x,int y,int enabled,bool subScreen) {
    if((enabled&(1<<layer))==0) return false;
    int masked=subScreen?lineWindow(y,12):lineWindow(y,11);
    return (masked&(1<<layer))==0 || !windowMask(layer,x,y);
}

bool regionSelected(int mode,bool inside) {
    return mode==3 || (mode==1 && !inside) || (mode==2 && inside);
}

int tilePixel(int start,int px,int py,int depth) {
    int result=0;
    for(int plane=0;plane<depth;plane+=2) {
        int row=start+plane*8+py*2;
        result|=int((vr(row) >> (7-px))&1u)<<plane;
        result|=int((vr(row+1) >> (7-px))&1u)<<(plane+1);
    }
    return result;
}

int bgPriority(int mode,int layer,bool high,int y) {
    if(mode==0) {
        if(layer==0) return high?11:8;
        if(layer==1) return high?10:7;
        if(layer==2) return high?5:2;
        return high?4:1;
    }
    if(mode==1) {
        if(layer==0) return high?11:8;
        if(layer==1) return high?10:7;
        return high ? ((scanlineReg(y,0)&8)!=0?13:5) : 2;
    }
    if(layer==0) return high?11:5;
    return high?8:2;
}

int bgMapEntry(int layer,int x,int y,int line) {
    int settings=bgReg(line,7+layer);
    bool large=(scanlineReg(line,0)&(16<<layer))!=0;
    int bgMode=scanlineReg(line,0)&7;
    // Mode 6 fetches BG3's offset map in 16-pixel-wide columns,
    // even when its BG tile-size bit selects the 8x8 setting.
    int tileWidth=bgMode==6?16:(large?16:8);
    int tileHeight=large?16:8;
    int width=(settings&1)!=0?64:32;
    int height=(settings&2)!=0?64:32;
    int tx=(x&(width*tileWidth-1))/tileWidth;
    int ty=(y&(height*tileHeight-1))/tileHeight;
    int block=(tx>>5)+(ty>>5)*((settings&1)!=0?2:1);
    int address=(((settings&0xFC)<<9)+block*2048+((ty&31)*32+(tx&31))*2)&65535;
    return int(vr(address)|(vr(address+1)<<8u));
}

void background(int mode,int layer,int x,int physicalX,int y,int enabled,bool subScreen,inout int priority,inout int palette,inout int source) {
    if(!layerVisible(layer,x,y,enabled,subScreen)) return;
    int depth = mode==0 ? 2 : (mode==1 && layer==2 ? 2 : ((mode==3 || mode==4) && layer==0 ? 8 : 4));
    if((mode==4 || mode==5) && layer==1) depth=2;
    if(mode==5 || mode==6) depth=layer==0?4:2;
    if(mode==1 && layer>=3) return;
    if(mode==2 && layer>=2) return;
    if(mode==3 && layer>=2) return;
    if(mode==4 && layer>=2) return;
    if(mode==5 && layer>=2) return;
    if(mode==6 && layer>=1) return;
    int settings=bgReg(y,7+layer);
    int mapBase=(settings&0xFC)<<9;
    int mapWidth=((settings&1)!=0)?64:32;
    int mapHeight=((settings&2)!=0)?64:32;
    int names=bgReg(y,11+(layer>>1));
    int tileBase=((names>>((layer&1)*4))&15)<<13;
    bool highResolution=mode==5 || mode==6;
    bool largeTiles=(scanlineReg(y,0)&(16<<layer))!=0;
    int tileWidth=highResolution?16:(largeTiles?16:8);
    int tileHeight=largeTiles?16:8;
    int sampleX=highResolution?physicalX:x;
    int sampleY=y+1;
    int mosaic=lineWindow(y,1);
    if((mosaic&(1<<layer))!=0) {
        int step=(mosaic>>4)+1;
        sampleX-=sampleX%step;
        sampleY-=y%step;
    }
    if(highResolution && (scanlineReg(y,3)&1)!=0)
        sampleY=sampleY*2+(((mosaic&(1<<layer))==0)?displayField:0);
    int hscroll=scroll(layer,0,y);
    int vscroll=scroll(layer,1,y);
    int xx=sampleX+(highResolution?hscroll*2:hscroll);
    int yy=sampleY+vscroll;

    // Offset-per-tile begins after the first partially visible 8-dot BG tile,
    // not necessarily at screen X=8 when fine horizontal scrolling is active.
    int offsetUnit=highResolution?16:8;
    int baseScroll=highResolution?hscroll*2:hscroll;
    if((mode==2||mode==4||mode==6) && (xx/offsetUnit)!=(baseScroll/offsetUnit)) {
        int valid=layer==0?0x2000:0x4000;
        int offsetX=((sampleX-offsetUnit)&~(offsetUnit-1))+
            ((scroll(2,0,y)*(highResolution?2:1))&~(offsetUnit-1))+(xx&(offsetUnit-1));
        int offsetY=scroll(2,1,y);
        int hword=bgMapEntry(2,offsetX,offsetY,y);
        int vword=mode==4?hword:bgMapEntry(2,offsetX,offsetY+8,y);
        if(mode==4) {
            if((hword&0x8000)!=0) hword=0;
            else vword=0;
        }
        if((hword&valid)!=0)
            xx=(sampleX&~(offsetUnit-1))+(xx&(offsetUnit-1))+
                ((hword&0x3F8)*(highResolution?2:1));
        if((vword&valid)!=0)
            yy=sampleY+(vword&0x3FF);
    }

    xx&=mapWidth*tileWidth-1;
    yy&=mapHeight*tileHeight-1;
    int tx=xx/tileWidth;
    int ty=yy/tileHeight;
    int block=(tx>>5)+(ty>>5)*((settings&1)!=0?2:1);
    int addr=(mapBase+block*2048+((ty&31)*32+(tx&31))*2)&65535;
    int entry=int(vr(addr)|(vr(addr+1)<<8u));
    int importance=bgPriority(mode,layer,(entry&0x2000)!=0,y);
    if(importance<priority) return;
    int px=xx%tileWidth;
    int py=yy%tileHeight;
    if((entry&0x4000)!=0) px=tileWidth-1-px;
    if((entry&0x8000)!=0) py=tileHeight-1-py;

    // Modes 5/6 use a 16-dot-wide character composed of two successive
    // 8x8 tiles. The left/right character is selected by bit 3, not bit 0.
    // Background tile numbers advance into the next row when the low nibble
    // overflows. Unlike OBJ tile numbers, BG 16x16 tiles do not nibble-wrap.
    int tile=((entry&1023)+(px>>3)+((py>>3)<<4))&1023;
    int color=tilePixel(tileBase+tile*depth*8,px&7,py&7,depth);
    if(color==0) return;
    int tilePalette=(entry>>10)&7;
    // Eight-bit background pixels select CGRAM directly. Tilemap palette
    // bits only contribute to hardware direct-color mode.
    palette=depth==8?color:tilePalette*(1<<depth)+color;
    if(depth==8 && layer==0 && (mode==3 || mode==4) && (lineColorReg(y,0)&1)!=0)
        palette=256+directColor(color,tilePalette);
    if(mode==0) palette+=layer*32;
    priority=importance;
    source=1<<layer;
}

const int smallW[8]=int[8](8,8,8,16,16,32,16,16);
const int smallH[8]=int[8](8,8,8,16,16,32,32,32);
const int largeW[8]=int[8](16,32,64,32,64,64,32,32);
const int largeH[8]=int[8](16,32,64,32,64,64,64,32);

void sprites(int x,int y,int enabled,bool subScreen,inout int priority,inout int palette,inout int source) {
    if(!layerVisible(4,x,y,enabled,subScreen)) return;
    int setting=lineWindow(y,13);
    int size=(setting>>5)&7;
    int base=(setting&7)<<14;
    int gap=(((setting>>3)&3)+1)<<13;
    int firstSprite=(lineWindow(y,15)&128)!=0 ? lineWindow(y,14)&127 : 0;
    int selected[32];
    int rangeCount=0;
    bool objectInterlace=(scanlineReg(y,3)&2)!=0;

    // The range evaluator walks in priority order and retains only 32 objects.
    for(int order=0;order<128;order++) {
        int i=(firstSprite+order)&127;
        int addr=i*4;
        int high=(int(obj(512+(i>>2)))>>((i&3)*2))&3;
        int sx=int(obj(addr))+((high&1)<<8);
        if(sx>=256) sx-=512;
        int sy=int(obj(addr+1));
        bool large=(high&2)!=0;
        int w=large?largeW[size]:smallW[size];
        int h=large?largeH[size]:smallH[size];
        int yy=(y-sy)&255;
        if(objectInterlace) yy=yy*2+displayField;
        if(yy>=h || (sx<=-w || sx>=256) && sx!=-256) continue;
        if(rangeCount>=32) break;
        selected[rangeCount++]=i;
    }

    int tilesUsed=0;
    int spriteColor=0;
    int spritePriority=0;
    // Time evaluation runs in reverse priority order, with 34 8x8 slivers.
    for(int order=rangeCount-1;order>=0;order--) {
        int i=selected[order];
        int addr=i*4;
        int flags=int(obj(addr+3));
        int high=(int(obj(512+(i>>2)))>>((i&3)*2))&3;
        int sx=int(obj(addr))+((high&1)<<8);
        if(sx>=256) sx-=512;
        int sy=int(obj(addr+1));
        bool large=(high&2)!=0;
        int w=large?largeW[size]:smallW[size];
        int h=large?largeH[size]:smallH[size];
        int yy=(y-sy)&255;
        if(objectInterlace) yy=yy*2+displayField;
        if((flags&128)!=0) {
            // Rectangular OBJs flip within each square-sized half rather than
            // swapping the upper and lower halves.
            if(w<h) yy=(yy&~(w-1))|(w-1-(yy&(w-1)));
            else yy=h-yy-1;
        }

        for(int sliver=0;sliver<w/8;sliver++) {
            int tileX=sx+sliver*8;
            if((tileX<=-8 || tileX>=256) && sx!=-256) continue;
            if(tilesUsed>=34) break;
            tilesUsed++;

            int xx=x-tileX;
            if(xx<0||xx>=8) continue;
            int sourceX=sliver*8+xx;
            if((flags&64)!=0) sourceX=w-sourceX-1;
            int tile=int(obj(addr+2));
            tile=((tile&240)+(((tile&15)+(sourceX>>3))&15)+((yy>>3)<<4))&255;
            int address=base+((flags&1)!=0?gap:0)+tile*32;
            int color=tilePixel(address,sourceX&7,yy&7,4);
            if(color==0) continue;
            spriteColor=128+(((flags>>1)&7)<<4)+color;
            spritePriority=3+((flags>>4)&3)*3;
        }
    }
    if(spriteColor!=0 && spritePriority>=priority) {
        priority=spritePriority;
        palette=spriteColor;
        source=spriteColor>=192 ? 16 : 0;
    }
}

void mode7(int layer,int x,int y,int enabled,bool subScreen,inout int priority,inout int palette,inout int source) {
    if(!layerVisible(layer,x,y,enabled,subScreen)) return;
    if(layer==1 && (lineExtra(y,23)&0x40)==0) return;
    int settings=lineExtra(y,22);
    int screenY=y;
    int mosaic=lineWindow(screenY,1);
    int mosaicSize=(mosaic>>4)+1;
    if((mosaic&(1<<layer))!=0) x-=x%mosaicSize;
    y++;
    if((mosaic&1)!=0) y-=screenY%mosaicSize;
    if((settings&1)!=0) x=255-x;
    if((settings&2)!=0) y=255-y;
    int a=sign16(lineWord(screenY,6));
    int b=sign16(lineWord(screenY,8));
    int c=sign16(lineWord(screenY,10));
    int d=sign16(lineWord(screenY,12));
    int centerX=sign13(lineWord(screenY,14));
    int centerY=sign13(lineWord(screenY,16));
    int hoff=sign13(lineWord(screenY,18));
    int voff=sign13(lineWord(screenY,20));
    int horizontal=mode7Clip(hoff-centerX);
    int vertical=mode7Clip(voff-centerY);
    int originX=(a*horizontal&~63)+(b*vertical&~63)+(b*y&~63)+(centerX<<8);
    int originY=(c*horizontal&~63)+(d*vertical&~63)+(d*y&~63)+(centerY<<8);
    int xx=(originX+a*x)>>8;
    int yy=(originY+c*x)>>8;
    bool outside=xx<0||yy<0||xx>1023||yy>1023;
    bool fillCharacterZero=outside && (settings&0x80)!=0;
    if(fillCharacterZero && (settings&0x40)==0) return;
    xx&=1023; yy&=1023;
    int tile=fillCharacterZero?0:int(vr((((yy>>3)*128+(xx>>3))*2)&65535));
    int color=int(vr((tile*128+(yy&7)*16+(xx&7)*2+1)&65535));
    if(color==0) return;
    if(layer==1) {
        palette=color&127;
        if(palette==0) return;
        int importance=(color&128)!=0?8:2;
        if(importance<priority) return;
        priority=importance;
        source=2;
    } else {
        if(5<priority) return;
        palette=(lineColorReg(screenY,0)&1)!=0?256+directColor(color,0):color;
        priority=5;
        source=1;
    }
}

void drawScreen(int mode,int x,int physicalX,int y,int enabled,bool subScreen,inout int priority,inout int palette,inout int source) {
    if(mode<=6) {
        for(int layer=3;layer>=0;layer--)
            background(mode,layer,x,physicalX,y,enabled,subScreen,priority,palette,source);
    } else if(mode==7) {
        mode7(1,x,y,enabled,subScreen,priority,palette,source);
        mode7(0,x,y,enabled,subScreen,priority,palette,source);
    }
    sprites(x,y,enabled,subScreen,priority,palette,source);
}

void main() {
    ivec2 pt=ivec2(gl_GlobalInvocationID.xy);
    if(pt.x>=outputSize.width || pt.y>=outputSize.height) return;

    uint fields=memory.words[7998734u];
    displayField=(fields&1u)!=0u ? pt.y&1 : int((fields>>1u)&1u);
    stateBase=(fields&1u)!=0u ? uint(displayField)*15997468u : 0u;
    bool overscan=(reg(51)&4u)!=0u;
    int contentY=(pt.y>>1)-(overscan?0:7);
    memoryRow=uint(clamp(contentY,0,238));
    bool outside=contentY<0 || contentY>=(overscan?239:224);
    int display=outside?0:lineWindow(contentY,0);
    int brightness=display&15;
    bool blank=outside || (display&128)!=0 || brightness==0;

    int palette=0;
    int priority=0;
    int source=32;
    int mode=0;
    int mainMask=0;
    int subMask=0;
    if(!blank) {
        mode=scanlineReg(contentY,0)&7;
        mainMask=scanlineReg(contentY,1);
        subMask=scanlineReg(contentY,2);
        bool hiRes=mode==5 || mode==6 || (scanlineReg(contentY,3)&8)!=0;
        bool subDisplay=hiRes && (pt.x&1)==0;
        drawScreen(mode,pt.x>>1,pt.x,contentY,subDisplay?subMask:mainMask,subDisplay,priority,palette,source);
    }

    int rgb=blank?0:pixelColor(palette);
    if(!blank) {
        uint lineBase=LINECOLOR+uint(contentY)*4u;
        int control=int(rd(lineBase));
        int mathFlags=int(rd(lineBase+1u));
        bool colorWindow=windowMask(5,pt.x>>1,contentY);
        bool clip=regionSelected((control>>6)&3,colorWindow);
        bool preventMath=regionSelected((control>>4)&3,colorWindow);

        // The color window clips the main pixel BEFORE color arithmetic.
        if(clip) rgb=0;

        bool hiRes=mode==5 || mode==6 || (scanlineReg(contentY,3)&8)!=0;
        if(!preventMath && !(hiRes && (pt.x&1)==0) && (mathFlags&source)!=0) {
            int otherColor=int(word(lineBase+2u));
            bool subOpaque=false;
            if((control&2)!=0) {
                int subPriority=0;
                int subPalette=0;
                int subSource=32;
                drawScreen(mode,pt.x>>1,pt.x,contentY,subMask,true,subPriority,subPalette,subSource);
                if(subPriority!=0) {
                    otherColor=pixelColor(subPalette);
                    subOpaque=true;
                }
            }

            ivec3 primary=ivec3(rgb&31,(rgb>>5)&31,(rgb>>10)&31);
            ivec3 second=ivec3(otherColor&31,(otherColor>>5)&31,(otherColor>>10)&31);
            ivec3 mixed=(mathFlags&128)!=0 ? primary-second : primary+second;
            bool halveColor=(mathFlags&64)!=0 && !clip && ((control&2)==0 || subOpaque);
            if(halveColor) mixed/=2;
            mixed=clamp(mixed,ivec3(0),ivec3(31));
            rgb=mixed.x|(mixed.y<<5)|(mixed.z<<10);
        }
    }

    float light=float(brightness)/15.0;
    vec3 color=vec3(float(rgb&31),float((rgb>>5)&31),float((rgb>>10)&31))/31.0*light;
    imageStore(frame,pt,vec4(color.r,color.g,color.b,1.0));
}
""";
    }
}
