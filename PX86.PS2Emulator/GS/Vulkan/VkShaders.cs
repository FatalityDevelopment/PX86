namespace PX86.PS2Emulator.GS.Vulkan
{
    internal static class VkShaders
    {
        // Phase 1 bring-up triangle: geometry generated from gl_VertexIndex, no
        // buffers/descriptors. Proves shaderc -> SPIR-V -> pipeline -> dynamic
        // rendering -> present end to end.
        public const string TestTriangleVert = @"#version 450
layout(location = 0) out vec3 vColor;
void main()
{
    const vec2 pos[3] = vec2[](vec2(0.0, -0.6), vec2(0.6, 0.6), vec2(-0.6, 0.6));
    const vec3 col[3] = vec3[](vec3(1.0, 0.2, 0.2), vec3(0.2, 1.0, 0.2), vec3(0.2, 0.2, 1.0));
    gl_Position = vec4(pos[gl_VertexIndex], 0.0, 1.0);
    vColor = col[gl_VertexIndex];
}";

        public const string TestTriangleFrag = @"#version 450
layout(location = 0) in vec3 vColor;
layout(location = 0) out vec4 oColor;
void main()
{
    oColor = vec4(vColor, 1.0);
}";


        public const string DrawConstantsGlsl = @"
#extension GL_EXT_control_flow_attributes : require
layout(std140, set = 0, binding = 0) uniform DrawConstants {
    vec4 u_rtScale;    // x=2/w, y=2/h, z=zScale(1/zmax), w=native pixel-center offset
    vec4 u_fogColor;   // rgb FOGCOL 0..1
    uvec4 u_test;      // x=ATE, y=ATST, z=AREF, w=AFAIL
    uvec4 u_misc;      // x=SCANMSK, y=FOG enable, z=AA1, w=primitive class
    uvec4 u_tex0;      // x=TBP0 (256B units), y=TBW (64px units), z=PSM, w=(width | height<<16)
    uvec4 u_tex1;      // x=TCC, y=TFX, z=CBP (256B units), w=CPSM
    uvec4 u_tex2;      // x=CSA, y=CSM, z=TEXCLUT CBW px, w=(COU px | COV<<16)
    uvec4 u_clamp;     // x=(WMS | WMT<<16), y=(MINU | MAXU<<16), z=(MINV | MAXV<<16), w=(texEn | useUV<<1 | linear<<2 | fromTarget<<3 ... | nativeIndexedSample<<8)
    uvec4 u_texa;      // x=TA0, y=TA1, z=AEM, w unused
    uvec4 u_rtTex;     // x=source width, y=height, z=TEX1.MMAG, w=TEX1.MMIN
    uvec4 u_mip0;       // TBP1, TBW1, TBP2, TBW2
    uvec4 u_mip1;       // TBP3, TBW3, TBP4, TBW4
    uvec4 u_mip2;       // TBP5, TBW5, TBP6, TBW6
    uvec4 u_lod;        // LCM, MXL, MTBA, (L | K12<<8)
    uvec4 u_texSource;  // x/y = target source offset, z = immutable CLUT snapshot uint offset
    uvec4 u_blend;     // GS ALPHA A, B, C, D
    uvec4 u_blend2;    // x=FIX, y=flags (readDst|PABE<<1|FBA<<2|COLCLAMP<<3|DATE<<4|DATM<<5|DITHER<<6|ABE<<7), z=partial FBMSK, w=frame PSM
    uvec4 u_dimx;      // x=DIMX lo32, y=DIMX hi32, zw=bound-target offset of a snapped sprite's corners
    uvec4 u_depth;     // x=ZPSM, y=fragment depth clamp, z=AA1 interior Z, w=shader write masks (bit 8 on; pass mask | AFAIL pass-2 mask << 4)
    vec4 u_resolution; // x=internal resolution scale (target images are their GS size times it), y=point/line centre shift, z=sprites snap to native pixels, w unused
    vec4 u_texRange;   // xy..zw: texel coordinates a rectangle's own GS pixels reach (centres of the outermost texels they read)
};
#define GS_SCALE u_resolution.x
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
// The texture image is a render target (image-sourced, not a decoded GS texture): only a
// target is held at the internal resolution; a decoded texture is at its own texel size.
#ifdef GS_TARGET
// Sprites with a clamped, bilinear render target into a 32 or 24-bit target, without fog, AA1 or SCANMSK.
#define GS_TEX_FLAGS ((u_clamp.w & 66u) | 9u)
#define GS_PRIM 3u
#define GS_TEX_SCALE GS_SCALE
#else
#define GS_TEX_FLAGS u_clamp.w
#define GS_PRIM u_misc.w
#define GS_TEX_SCALE (((u_clamp.w & 24u) == 8u) ? GS_SCALE : 1.0)
#endif
";

        public const string GsTextureFilterGlsl = @"
float GsRawLod(float q)
{
    uint lk = u_lod.w;
    float k = float(int(((lk >> 8) & 0xFFFu) << 20) >> 20) / 16.0;
    if (u_lod.x != 0u || (GS_TEX_FLAGS & 2u) != 0u)
        return k;
    return k - log2(max(abs(q), 1.17549435e-38)) * float(1u << (lk & 3u));
}

bool UseLinearFilter(float q)
{
#ifdef GS_TARGET
    return true;
#endif
    // MXL=0 ignores MMIN on the GS, even when the texture is minified.
    if (u_lod.y == 0u || GsRawLod(q) <= 0.0)
        return u_rtTex.z != 0u;
    uint mmin = u_rtTex.w;
    return mmin == 1u || mmin == 4u || mmin == 5u;
}

// Texel position of an ST coordinate: S/Q and T/Q in texels.
// A nearest read whose coordinate is the same all over the primitive picks one texel, and
// games compute S = position * Q with arithmetic that rounds toward zero: the exact quotient
// is then a hair below the texel edge, where the GS picks the texel before it, while a
// rounded division lands on the edge and picks the next one. Such a coordinate reaches here
// exactly as the game sent it, so its side of the edge n is decided from the exact sign of
// S * size - n * Q (Q split in two so that every product is exact).
vec2 StqTexel(vec3 stq, vec2 size)
{
    float q = stq.z == 0.0 ? 1.0 : stq.z;
    vec2 uv = stq.xy / q * size;
    if (all(equal(fwidth(stq), vec3(0.0))) && !UseLinearFilter(q))
    {
        vec2 n = round(uv);
        float qHigh = uintBitsToFloat(floatBitsToUint(q) & 0xFFFFF000u);
        precise vec2 high = stq.xy * size - n * qHigh;
        precise vec2 side = high - n * (q - qHigh);
        side *= sign(q);
        if (abs(uv.x - n.x) < 0.001) uv.x = side.x < 0.0 ? n.x - 0.03125 : n.x;
        if (abs(uv.y - n.y) < 0.001) uv.y = side.y < 0.0 ? n.y - 0.03125 : n.y;
    }
    return uv;
}

// CT16/CT16S render targets store bit 15 as 0/1 alpha. A 16-bit TEX0 read
// expands that bit with TEXA (TA0/TA1/AEM), including transparent black.
// Expand each texel BEFORE filtering: expanding a filtered bit-15 result would
// give different alpha values and break the GS's alpha-test/blending behavior.
vec4 ExpandResident16Texa(vec4 c)
{
    if ((GS_TEX_FLAGS & 512u) != 0u)
    {
        bool bit15 = c.a >= 0.5;
        bool rgbZero = all(lessThan(c.rgb, vec3(0.5 / 255.0)));
        uint a = bit15 ? u_texa.y : ((u_texa.z != 0u && rgbZero) ? 0u : u_texa.x);
        c.a = float(a) / 128.0;
    }
    return c;
}
";

        // Store native GS bytes, not an unclamped floating-point blend result.
        // Render targets are R8G8B8A8_UNORM holding every channel as byte / 255 (alpha
        // too: 0x80 is 128/255, 0xFF is 1.0). Shader-side colours keep the GS alpha domain
        // (0x80 == 1.0); the conversion happens only where a target is written or read.
        public const string GsDepthGlsl = @"
uint PackGs16(uvec4 c)
{
    return (c.r >> 3) | ((c.g >> 3) << 5) | ((c.b >> 3) << 10) | ((c.a & 128u) << 8);
}

// Second blend source (dual-source blending): the destination coefficient.
vec4 gsBlendSrc1 = vec4(0.0);
// The split lerp's pass (flags 0x1000): 1 or 2 (the draw's pass role >> 2), and whether
// this pixel takes no part in it.

// ditherPix: the image pixel (gl_FragCoord), not its GS pixel. The DIMX matrix tiles
// the picture in its own pixels: above scale 1 a GS pixel spans one or two image pixels
// at a fractional scale, and a matrix indexed by GS pixel became an irregular beat grid
// over every dithered 16-bit frame (grain worse than native). At scale 1 both are equal.
vec4 FinishGsPixel(vec4 c, vec4 dst, ivec2 ditherPix)
{
    ivec3 rgb = ivec3(floor(c.rgb * 255.0 + vec3(0.0001)));
    int alpha = clamp(int(floor(c.a * 128.0 + 0.0001)), 0, 255);

    // Fixed-function blending (flags 0x100): the GS equation (A - B) * C / 128 + D is
    // split into its Cs and Cd coefficients here, per pixel (PABE, As above 0x80 and every
    // A/B/D choice included), and the blender produces Cs*|sa| (+|-) Cd*|da| with
    // o.rgb = Cs*|sa| and src1 = |da|: the draw's blend op carries the signs, which the
    // renderer only picks when they cannot change across the draw -- and only where Cd's
    // coefficient is 0 or +-1. Cs's term is rounded here as the GS's shift rounds it (down,
    // so a subtracted one up): both terms are whole bytes and so is their sum. 0x200: the blend state's own factors do the equation, and the pixel
    // leaves as the plain source.
    if ((u_blend2.y & 0x100u) != 0u)
    {
        float sa = 1.0, da = 0.0;
        if ((u_blend2.y & 0x200u) == 0u && (u_blend2.y & 0x80u) != 0u &&
            !((u_blend2.y & 2u) != 0u && alpha < 128))
        {
            float k = u_blend.z == 0u ? float(alpha) / 128.0 :
                (u_blend.z == 1u ? 1.0 : float(u_blend2.x) / 128.0);
            sa = (u_blend.x == 0u ? k : 0.0) - (u_blend.y == 0u ? k : 0.0) + (u_blend.w == 0u ? 1.0 : 0.0);
            da = (u_blend.x == 1u ? k : 0.0) - (u_blend.y == 1u ? k : 0.0) + (u_blend.w == 1u ? 1.0 : 0.0);
        }
        if ((u_blend2.y & 4u) != 0u)
            alpha |= 128;
        da = abs(da);
        gsBlendSrc1 = vec4(da, da, da, 0.0);
        vec3 term = vec3(rgb) * abs(sa);
        term = sa < 0.0 ? ceil(term) : floor(term);
        return vec4(term * (1.0 / 255.0), float(alpha) / 255.0);
    }

    uvec4 old = uvec4(round(clamp(dst, vec4(0.0), vec4(1.0)) * 255.0));

    if ((u_blend2.y & 0x80u) != 0u && !((u_blend2.y & 2u) != 0u && alpha < 128))
    {
        ivec3 cd = ivec3(old.rgb);
        ivec3 a = u_blend.x == 0u ? rgb : (u_blend.x == 1u ? cd : ivec3(0));
        ivec3 b = u_blend.y == 0u ? rgb : (u_blend.y == 1u ? cd : ivec3(0));
        ivec3 d = u_blend.w == 0u ? rgb : (u_blend.w == 1u ? cd : ivec3(0));
        int factor = u_blend.z == 0u ? alpha :
            (u_blend.z == 1u ? ((u_blend2.w & 0xFu) == 0x01u ? 128 : int(old.a)) : int(u_blend2.x));
        // Signed shift preserves the GS rounding of negative products.
        rgb = (((a - b) * factor) >> 7) + d;
    }

#ifdef GS_TARGET
    const bool frame16 = false;
#else
    bool frame16 = (u_blend2.w & 0xFu) == 0x02u || (u_blend2.w & 0xFu) == 0x0Au;
#endif
    if (frame16 && (u_blend2.y & 0x40u) != 0u)
    {
        uint idx = uint(ditherPix.y & 3) * 4u + uint(ditherPix.x & 3);
        uint raw = idx < 8u ? (u_dimx.x >> (idx * 4u)) : (u_dimx.y >> ((idx - 8u) * 4u));
        int dm = int(raw & 7u);
        rgb += ivec3(dm >= 4 ? dm - 8 : dm);
    }
    rgb = (u_blend2.y & 8u) != 0u ? clamp(rgb, ivec3(0), ivec3(255)) : (rgb & ivec3(255));
    if ((u_blend2.y & 4u) != 0u)
        alpha |= 128;

    uvec4 stored = uvec4(rgb, alpha);
    if (frame16)
    {
        uint pixel = (PackGs16(stored) & ~u_blend2.z) | (PackGs16(old) & u_blend2.z);
        stored = uvec4((pixel & 31u) << 3, ((pixel >> 5) & 31u) << 3,
            ((pixel >> 10) & 31u) << 3, (pixel >> 8) & 128u);
    }
    else if (u_blend2.z != 0u)
    {
        uvec4 mask = (uvec4(u_blend2.z) >> uvec4(0, 8, 16, 24)) & uvec4(255u);
        stored = (stored & ~mask) | (old & mask);
    }
    return vec4(stored) / 255.0;
}

float GsDepthMaxF()
{
    if (u_depth.x == 0x31u) return 16777215.0;
    if (u_depth.x == 0x32u || u_depth.x == 0x3Au) return 65535.0;
    return 4294967295.0;
}
";

        public const string VramGlsl = @"
const uint kBlock32[32] = uint[32](
    0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
    8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31);

const uint kBlock16[32] = uint[32](
    0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
    16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31);

const uint kBlock16S[32] = uint[32](
    0,2,16,18, 1,3,17,19, 8,10,24,26, 9,11,25,27,
    4,6,20,22, 5,7,21,23, 12,14,28,30, 13,15,29,31);

const uint kColumn32[64] = uint[64](
    0,1,4,5,8,9,12,13, 2,3,6,7,10,11,14,15,
    16,17,20,21,24,25,28,29, 18,19,22,23,26,27,30,31,
    32,33,36,37,40,41,44,45, 34,35,38,39,42,43,46,47,
    48,49,52,53,56,57,60,61, 50,51,54,55,58,59,62,63);

const uint kColumn16[128] = uint[128](
    0,2,8,10,16,18,24,26,1,3,9,11,17,19,25,27,
    4,6,12,14,20,22,28,30,5,7,13,15,21,23,29,31,
    32,34,40,42,48,50,56,58,33,35,41,43,49,51,57,59,
    36,38,44,46,52,54,60,62,37,39,45,47,53,55,61,63,
    64,66,72,74,80,82,88,90,65,67,73,75,81,83,89,91,
    68,70,76,78,84,86,92,94,69,71,77,79,85,87,93,95,
    96,98,104,106,112,114,120,122,97,99,105,107,113,115,121,123,
    100,102,108,110,116,118,124,126,101,103,109,111,117,119,125,127);

const uint kColumn8[256] = uint[256](
    0,4,16,20,32,36,48,52,2,6,18,22,34,38,50,54,
    8,12,24,28,40,44,56,60,10,14,26,30,42,46,58,62,
    33,37,49,53,1,5,17,21,35,39,51,55,3,7,19,23,
    41,45,57,61,9,13,25,29,43,47,59,63,11,15,27,31,
    96,100,112,116,64,68,80,84,98,102,114,118,66,70,82,86,
    104,108,120,124,72,76,88,92,106,110,122,126,74,78,90,94,
    65,69,81,85,97,101,113,117,67,71,83,87,99,103,115,119,
    73,77,89,93,105,109,121,125,75,79,91,95,107,111,123,127,
    128,132,144,148,160,164,176,180,130,134,146,150,162,166,178,182,
    136,140,152,156,168,172,184,188,138,142,154,158,170,174,186,190,
    161,165,177,181,129,133,145,149,163,167,179,183,131,135,147,151,
    169,173,185,189,137,141,153,157,171,175,187,191,139,143,155,159,
    224,228,240,244,192,196,208,212,226,230,242,246,194,198,210,214,
    232,236,248,252,200,204,216,220,234,238,250,254,202,206,218,222,
    193,197,209,213,225,229,241,245,195,199,211,215,227,231,243,247,
    201,205,217,221,233,237,249,253,203,207,219,223,235,239,251,255);

const uint kColumn4[512] = uint[512](
    0,8,32,40,64,72,96,104,2,10,34,42,66,74,98,106,4,12,36,44,68,76,100,108,6,14,38,46,70,78,102,110,
    16,24,48,56,80,88,112,120,18,26,50,58,82,90,114,122,20,28,52,60,84,92,116,124,22,30,54,62,86,94,118,126,
    65,73,97,105,1,9,33,41,67,75,99,107,3,11,35,43,69,77,101,109,5,13,37,45,71,79,103,111,7,15,39,47,
    81,89,113,121,17,25,49,57,83,91,115,123,19,27,51,59,85,93,117,125,21,29,53,61,87,95,119,127,23,31,55,63,
    192,200,224,232,128,136,160,168,194,202,226,234,130,138,162,170,196,204,228,236,132,140,164,172,198,206,230,238,134,142,166,174,
    208,216,240,248,144,152,176,184,210,218,242,250,146,154,178,186,212,220,244,252,148,156,180,188,214,222,246,254,150,158,182,190,
    129,137,161,169,193,201,225,233,131,139,163,171,195,203,227,235,133,141,165,173,197,205,229,237,135,143,167,175,199,207,231,239,
    145,153,177,185,209,217,241,249,147,155,179,187,211,219,243,251,149,157,181,189,213,221,245,253,151,159,183,191,215,223,247,255,
    256,264,288,296,320,328,352,360,258,266,290,298,322,330,354,362,260,268,292,300,324,332,356,364,262,270,294,302,326,334,358,366,
    272,280,304,312,336,344,368,376,274,282,306,314,338,346,370,378,276,284,308,316,340,348,372,380,278,286,310,318,342,350,374,382,
    321,329,353,361,257,265,289,297,323,331,355,363,259,267,291,299,325,333,357,365,261,269,293,301,327,335,359,367,263,271,295,303,
    337,345,369,377,273,281,305,313,339,347,371,379,275,283,307,315,341,349,373,381,277,285,309,317,343,351,375,383,279,287,311,319,
    448,456,480,488,384,392,416,424,450,458,482,490,386,394,418,426,452,460,484,492,388,396,420,428,454,462,486,494,390,398,422,430,
    464,472,496,504,400,408,432,440,466,474,498,506,402,410,434,442,468,476,500,508,404,412,436,444,470,478,502,510,406,414,438,446,
    385,393,417,425,449,457,481,489,387,395,419,427,451,459,483,491,389,397,421,429,453,461,485,493,391,399,423,431,455,463,487,495,
    401,409,433,441,465,473,497,505,403,411,435,443,467,475,499,507,405,413,437,445,469,477,501,509,407,415,439,447,471,479,503,511);

uint PixelAddress32Ex(int ix, int iy, uint bp, uint bw, bool depth)
{
    uint x = uint(max(ix, 0)), y = uint(max(iy, 0));
    uint pageX = x / 64u, pageY = y / 32u, sx = x & 63u, sy = y & 31u;
    uint pageBase = (pageY * max(1u, bw) + pageX) * 2048u;
    uint block = kBlock32[((sy / 8u) & 3u) * 8u + ((sx / 8u) & 7u)];
    if (depth) block ^= 0x18u;
    uint column = kColumn32[(sy & 7u) * 8u + (sx & 7u)];
    return (bp * 64u) + pageBase + block * 64u + column;
}

uint PixelAddress16Ex(int ix, int iy, uint bp, uint bw, bool interleaved, bool depth)
{
    uint x = uint(max(ix, 0)), y = uint(max(iy, 0));
    uint pageX = x / 64u, pageY = y / 64u, sx = x & 63u, sy = y & 63u;
    uint pageBase = (pageY * max(1u, bw) + pageX) * 4096u;
    uint bi = ((sy / 8u) & 7u) * 4u + ((sx / 16u) & 3u);
    uint block = interleaved ? kBlock16S[bi] : kBlock16[bi];
    if (depth) block ^= 0x18u;
    uint column = kColumn16[(sy & 7u) * 16u + (sx & 15u)];
    return (bp * 128u) + pageBase + block * 128u + column;
}

uint PixelAddress8(int ix, int iy, uint bp, uint bw)
{
    uint x = uint(max(ix, 0)), y = uint(max(iy, 0));
    uint pageX = x / 128u, pageY = y / 64u, sx = x & 127u, sy = y & 63u;
    uint bwPages = max(1u, bw >> 1);
    uint pageBase = (pageY * bwPages + pageX) * 8192u;
    uint block = kBlock32[((sy / 16u) & 3u) * 8u + ((sx / 16u) & 7u)];
    uint column = kColumn8[(sy & 15u) * 16u + (sx & 15u)];
    return (bp * 256u) + pageBase + block * 256u + column;
}

uint PixelAddress4(int ix, int iy, uint bp, uint bw)
{
    uint x = uint(max(ix, 0)), y = uint(max(iy, 0));
    uint pageX = x / 128u, pageY = y / 128u, sx = x & 127u, sy = y & 127u;
    uint bwPages = max(1u, bw >> 1);
    uint pageBase = (pageY * bwPages + pageX) * 16384u;
    uint block = kBlock16[((sy / 16u) & 7u) * 4u + ((sx / 32u) & 3u)];
    uint column = kColumn4[(sy & 15u) * 32u + (sx & 31u)];
    return (bp * 512u) + pageBase + block * 512u + column;
}

uint VramLoad(uint wordAddr) { return g_vram[wordAddr & 0x000FFFFFu]; }

uint Read16(uint halfAddr)
{
    uint w = VramLoad(halfAddr >> 1);
    return (w >> ((halfAddr & 1u) * 16u)) & 0xFFFFu;
}

uint Read8(uint byteAddr)
{
    uint w = VramLoad(byteAddr >> 2);
    return (w >> ((byteAddr & 3u) * 8u)) & 0xFFu;
}

uint Read4(uint nibAddr)
{
    uint b = Read8(nibAddr >> 1);
    return (b >> ((nibAddr & 1u) * 4u)) & 0x0Fu;
}

// Reads one native pixel of any PSM at transfer coordinates (local-to-local reads).
uint LoadRawGsPixel(uint baseBytes, uint widthPixels, uint psm, uint x, uint y)
{
    uint bp = (baseBytes >> 8) & 0x3FFFu;
    uint bw = max(1u, widthPixels >> 6);
    if (psm == 0x00u || psm == 0x30u) return VramLoad(PixelAddress32Ex(int(x), int(y), bp, bw, psm == 0x30u));
    if (psm == 0x01u || psm == 0x31u) return VramLoad(PixelAddress32Ex(int(x), int(y), bp, bw, psm == 0x31u)) & 0x00FFFFFFu;
    if (psm == 0x02u || psm == 0x32u) return Read16(PixelAddress16Ex(int(x), int(y), bp, bw, false, psm == 0x32u));
    if (psm == 0x0Au || psm == 0x3Au) return Read16(PixelAddress16Ex(int(x), int(y), bp, bw, true, psm == 0x3Au));
    if (psm == 0x13u) return Read8(PixelAddress8(int(x), int(y), bp, bw));
    if (psm == 0x1Bu) return (VramLoad(PixelAddress32Ex(int(x), int(y), bp, bw, false)) >> 24) & 0xFFu;
    if (psm == 0x14u) return Read4(PixelAddress4(int(x), int(y), bp, bw));
    if (psm == 0x24u) return (VramLoad(PixelAddress32Ex(int(x), int(y), bp, bw, false)) >> 24) & 0x0Fu;
    if (psm == 0x2Cu) return (VramLoad(PixelAddress32Ex(int(x), int(y), bp, bw, false)) >> 28) & 0x0Fu;
    return 0u;
}";

        // Write-side helpers (compute shaders only; the SSBO must be declared without
        // readonly there). atomicCompSwap keeps packed sub-word writes lossless when
        // several invocations own one 32-bit word.
        public const string VramWriteGlsl = @"
// The width of one row of GS pages and the height of a page, in pixels. A pixel that far
// to the right of another and one page up has the same address.
void GsPageRow(uint widthPixels, uint psm, out uint pitch, out uint rows)
{
    uint bw = widthPixels >> 6;
    bool indexed = psm == 0x13u || psm == 0x14u;
    pitch = indexed ? max(1u, bw >> 1) * 128u : max(1u, bw) * 64u;
    rows = psm == 0x14u ? 128u : psm == 0x13u || (psm & 0x0Fu) == 0x02u || (psm & 0x0Fu) == 0x0Au ? 64u : 32u;
}

// Whether pixel (px, py) of a rectangle wider than its buffer is written again by a later
// pixel of the same rectangle (w wide, its writes ending before index end, row by row). The
// GS writes them in order, so the later one stays; invocations have no order, so the
// earlier one must not write at all.
bool GsWrittenAgain(uint widthPixels, uint psm, uint px, uint py, uint w, uint end)
{
    uint pitch, rows;
    GsPageRow(widthPixels, psm, pitch, rows);
    return px >= pitch && (py + rows) * w + (px - pitch) < end;
}
void VramStore(uint wordAddr, uint value) { g_vram[wordAddr & 0x000FFFFFu] = value; }

void VramStoreMasked(uint wordAddr, uint clearMask, uint valueBits)
{
    uint a = wordAddr & 0x000FFFFFu;
    uint oldValue;
    uint prevValue;
    do
    {
        oldValue = g_vram[a];
        uint newValue = (oldValue & clearMask) | valueBits;
        prevValue = atomicCompSwap(g_vram[a], oldValue, newValue);
    }
    while (prevValue != oldValue);
}

void VramStore16(uint halfAddr, uint value)
{
    uint shift = (halfAddr & 1u) * 16u;
    VramStoreMasked(halfAddr >> 1, ~(0xFFFFu << shift), (value & 0xFFFFu) << shift);
}

void VramStore8(uint byteAddr, uint value)
{
    uint shift = (byteAddr & 3u) * 8u;
    VramStoreMasked(byteAddr >> 2, ~(0xFFu << shift), (value & 0xFFu) << shift);
}

void VramStore4(uint nibAddr, uint value)
{
    uint byteAddr = nibAddr >> 1;
    uint shift = ((byteAddr & 3u) * 8u) + ((nibAddr & 1u) * 4u);
    VramStoreMasked(byteAddr >> 2, ~(0x0Fu << shift), (value & 0x0Fu) << shift);
}

void StoreGsPixel(uint baseBytes, uint widthPixels, uint psm, uint x, uint y, uint pixel)
{
    uint bp = (baseBytes >> 8) & 0x3FFFu;
    uint bw = max(1u, widthPixels >> 6);

    if (psm == 0x00u || psm == 0x30u)
    {
        VramStore(PixelAddress32Ex(int(x), int(y), bp, bw, psm == 0x30u), pixel);
    }
    else if (psm == 0x01u || psm == 0x31u)
    {
        uint addr = PixelAddress32Ex(int(x), int(y), bp, bw, psm == 0x31u);
        VramStoreMasked(addr, 0xFF000000u, pixel & 0x00FFFFFFu);
    }
    else if (psm == 0x02u || psm == 0x32u)
    {
        VramStore16(PixelAddress16Ex(int(x), int(y), bp, bw, false, psm == 0x32u), pixel);
    }
    else if (psm == 0x0Au || psm == 0x3Au)
    {
        VramStore16(PixelAddress16Ex(int(x), int(y), bp, bw, true, psm == 0x3Au), pixel);
    }
    else if (psm == 0x13u)
    {
        VramStore8(PixelAddress8(int(x), int(y), bp, bw), pixel);
    }
    else if (psm == 0x1Bu)
    {
        VramStoreMasked(PixelAddress32Ex(int(x), int(y), bp, bw, false), 0x00FFFFFFu, (pixel & 0xFFu) << 24);
    }
    else if (psm == 0x14u)
    {
        VramStore4(PixelAddress4(int(x), int(y), bp, bw), pixel);
    }
    else if (psm == 0x24u)
    {
        VramStoreMasked(PixelAddress32Ex(int(x), int(y), bp, bw, false), 0xF0FFFFFFu, (pixel & 0x0Fu) << 24);
    }
    else if (psm == 0x2Cu)
    {
        VramStoreMasked(PixelAddress32Ex(int(x), int(y), bp, bw, false), 0x0FFFFFFFu, (pixel & 0x0Fu) << 28);
    }
}";

        public const string FragmentDepthGlsl = @"
#ifdef GS_FRAGMENT_DEPTH_CLAMP
layout(location = 5) in float v_gsDepth;
#endif
void WriteGsDepth()
{
#ifdef GS_FRAGMENT_DEPTH_CLAMP
    // Clamp the interpolated GS Z, not the endpoints of its plane.
    // Z interpolates as an unsigned 32-bit GS value. A 16/24-bit ZBUF stores
    // only its low bits; clamping to 1.0 before the format conversion turns
    // valid wrapped values into a fully saturated depth surface instead.
    float raw = max(floor(v_gsDepth + 0.5), 0.0);
    if (u_depth.x == 0x31u)
        gl_FragDepth = mod(raw, 16777216.0) / 16777215.0;
    else if (u_depth.x == 0x32u || u_depth.x == 0x3Au)
        gl_FragDepth = mod(raw, 65536.0) / 65535.0;
    else
        gl_FragDepth = min(raw / 4294967295.0, 1.0);
#endif
}
";

        public const string TfxVert = @"#version 450
" + DrawConstantsGlsl + @"
layout(location = 0) in ivec2 a_xy;         // native GS 12.4 fixed-point target coordinates << 8; low byte: x = fog, y = AA1 corner 1..3
layout(location = 1) in uint a_z;           // raw GS Z
layout(location = 2) in uvec4 a_color;      // GS bytes: r,g,b,a (a: 0x80 = 1.0)
layout(location = 3) in vec3 a_stq;
layout(location = 4) in uvec2 a_uv_fixed;   // native GS 10.4 fixed-point texel coordinates

layout(location = 0) out vec4 v_color;
layout(location = 1) out float v_fog;
layout(location = 2) out vec3 v_stq;
layout(location = 3) out vec2 v_uv;
layout(location = 4) noperspective out vec3 v_bary;
layout(location = 5) out float v_gsDepth;
layout(location = 6) flat out uint v_alphaPass; // the draw's firstInstance: 0=single, 1=keep pass, 2=keep fail

void main()
{
    ivec2 a_pos_fixed = a_xy >> 8;
    vec2 a_pos = vec2(a_pos_fixed) * (1.0 / 16.0) + vec2(u_rtScale.w);
    // A point or line covers one GS pixel across: centred on its image pixels.
    if (u_misc.w <= 1u)
        a_pos += vec2(u_resolution.y);
    // A sprite above scale 1 covers exactly the GS pixels the GS covers (pixel x when
    // x + 0.05/16 is inside it): each corner moves to that edge, so neighbouring sprites
    // meet without a gap or an overlap at any scale. v_bary keeps the corner's GS
    // position for the fragment's texture mapping.
    else if (u_misc.w == 3u && u_resolution.z != 0.0)
        a_pos = ceil(vec2(a_pos_fixed) * (1.0 / 16.0) - vec2(0.003125)) + vec2(u_rtScale.w);
    vec2 a_uv = vec2(a_uv_fixed) * (1.0 / 16.0);
    // ZBUF.PSM determines the stored Z bit-width independently of FRAME.PSM.
    // XYZ2 can supply a full 32-bit Z even with a 16/24-bit ZBUF. Preserve
    // the unmasked value for interpolation in the fragment-depth path, but
    // map constant/in-range Z into Vulkan depth using its stored low bits.
    uint zMask = u_depth.x == 0x31u ? 0x00FFFFFFu :
        (u_depth.x == 0x32u || u_depth.x == 0x3Au ? 0x0000FFFFu : 0xFFFFFFFFu);
    v_gsDepth = float(a_z);
    float z = min(float(a_z & zMask) * u_rtScale.z, 1.0);
    gl_Position = vec4(a_pos.x * u_rtScale.x - 1.0, a_pos.y * u_rtScale.y - 1.0, z, 1.0);
#if GS_LARGE_POINTS
    gl_PointSize = GS_SCALE; // one GS pixel
#else
    gl_PointSize = 1.0;
#endif
    v_color = vec4(vec3(a_color.rgb) / 255.0, float(a_color.a) / 128.0);
    v_fog = float(a_xy.x & 0xFF) / 255.0;
    v_stq = a_stq;
    v_uv = a_uv;
    // A sprite's corner in bound-target pixels; an AA1 triangle's barycentric corner; any
    // other triangle's distance past a whole GS pixel (0 all over one on whole pixels).
    int corner = a_xy.y & 3;
    v_bary = u_misc.w == 3u ? vec3(vec2(a_pos_fixed) * (1.0 / 16.0) + vec2(u_dimx.zw), 0.0)
        : corner == 0 ? vec3(vec2(a_pos_fixed & 15), 0.0) : vec3(corner == 1, corner == 2, corner == 3);
    v_alphaPass = uint(gl_InstanceIndex);
}";

        // Specialized fast path for the common hardware-renderer case:
        // image-backed or untextured draws with no destination read. This mirrors the
        // corresponding branch of TfxFrag but omits raw GS-VRAM swizzle/CLUT code,
        // feedback sampling, DATE, software blending, and FBMSK.
        public const string TfxFragFast = @"#version 450
" + DrawConstantsGlsl + GsTextureFilterGlsl + GsDepthGlsl + FragmentDepthGlsl + @"
layout(set = 1, binding = 0) uniform sampler2D u_rtTexture;
vec4 SafeRtFetch(ivec2 p)
{
    ivec2 sz = textureSize(u_rtTexture, 0);
    if (sz.x <= 0 || sz.y <= 0)
        return vec4(0.0);
    // p is a GS texel of the image. A render target holds it GS_SCALE times larger; a
    // decoded texture holds it as it is.
    p = ivec2(floor((vec2(p) + 0.496875) * GS_TEX_SCALE + 0.5));
    vec4 c = texelFetch(u_rtTexture, clamp(p, ivec2(0), sz - ivec2(1)), 0);
    return ExpandResident16Texa(c);
}
layout(location = 0) in vec4 v_color;
layout(location = 1) in float v_fog;
layout(location = 2) in vec3 v_stq;
layout(location = 3) in vec2 v_uv;
layout(location = 4) noperspective in vec3 v_bary;
layout(location = 6) flat in uint v_alphaPass;
layout(location = 0) out vec4 o_color;
#ifdef GS_DUAL_SOURCE
layout(location = 0, index = 1) out vec4 o_color1;
#endif

int FastClampCoord(int c, int size, uint mode, uint minv, uint maxv)
{
    if (size <= 0) return 0;
    if (mode == 1u) return clamp(c, 0, size - 1);
    if (mode == 2u)
    {
        int lo = int(minv);
        int hi = max(lo, int(maxv));
        return clamp(c, lo, hi);
    }
    if (mode == 3u) return (c & int(minv)) | int(maxv);
    if ((size & (size - 1)) == 0) return c & (size - 1);
    int m = c % size;
    return m < 0 ? m + size : m;
}


// A render target sampled above scale 1, keeping what was drawn at the internal resolution.
// The GS's own sampling is evaluated at this pixel's native sample (its GS pixel's x +
// 0.05/16): the texel nearest picks, or bilinear's four texels and 4-bit weights. Each of
// those GS texels is then read at the image pixel as far inside it as this sample is from
// the native one (counted from its last image pixel where the texture runs backwards).
// So a filter keeps its GS footprint and weights (a blur spreads as far as on the GS), a
// 1:1 copy reads its own image pixels whatever sub-texel offset it carries, and wrap and
// clamp choose GS texels as the GS does. At scale 1 it is the GS sampling.
int HiResTexel(int px, int off, int size, uint mode, uint minv, uint maxv)
{
#ifndef GS_TARGET
    if (mode == 1u || mode == 2u)
#endif
    {
        // The image pixels of the first and last texel, the same for the whole draw.
        int firstTexel = mode == 1u ? 0 : int(minv);
        int lastTexel = mode == 1u ? size - 1 : max(firstTexel, int(maxv));
        int least = int(ceil((float(firstTexel + off) - 0.003125) * GS_SCALE));
        int most = max(least, int(ceil((float(lastTexel + off + 1) - 0.003125) * GS_SCALE)) - 1);
        return clamp(px, least, most);
    }
    int a = int(floor(float(px) / GS_SCALE + 0.003125));
    int q = a - off;
    int qc = FastClampCoord(q, size, mode, minv, maxv);
    if (qc == q)
        return px;
    int lo = int(ceil((float(qc + off) - 0.003125) * GS_SCALE));
    int hi = max(lo, int(ceil((float(qc + off + 1) - 0.003125) * GS_SCALE)) - 1);
    // Repeated: the same place in the texel.
    int first = int(ceil((float(a) - 0.003125) * GS_SCALE));
    return clamp(lo + (px - first), lo, hi);
}

vec4 HiResRtFetch(int x, int y)
{
    ivec2 sz = textureSize(u_rtTexture, 0);
    if (sz.x <= 0 || sz.y <= 0)
        return vec4(0.0);
    vec4 c = texelFetch(u_rtTexture, clamp(ivec2(x, y), ivec2(0), sz - ivec2(1)), 0);
    return ExpandResident16Texa(c);
}

// A sampled resident render target already contains physical enhanced-resolution
// pixels. Preserve its continuously interpolated UV coordinates throughout copy,
// resize, and post-processing draws. Reconstructing those UVs from the destination's
// *native GS pixel* makes a source-coordinate discontinuity every time the source
// moves by a non-integral number of GS texels (notably in successive BIOS image
// reduction passes). Sampling physical pixels directly avoids those seams.
//
// TEX0 samples a resident image in physical pixel space. A snapped 1:1 sprite
// interpolates UV=(physicalPixel+0.5)/GS_SCALE at each destination pixel centre;
// bilinear sampling must remove half a PHYSICAL pixel before fetching. Native
// texel-centre offsets must not be multiplied by the internal resolution scale.
vec4 HiResFilteredFetch(vec2 pixel, int ox, int oy, int texW, int texH,
    uint wms, uint wmt, uint minu, uint maxu, uint minv, uint maxv)
{
    // Bilinear: the texel and, where the position has a fraction, its right / lower neighbours.
    ivec2 p = ivec2(floor(pixel));
    vec2 f = fract(pixel);
    bool needX = f.x >= 0.00001, needY = f.y >= 0.00001;
    int x0 = HiResTexel(p.x, ox, texW, wms, minu, maxu);
    int y0 = HiResTexel(p.y, oy, texH, wmt, minv, maxv);
    int x1 = needX ? HiResTexel(p.x + 1, ox, texW, wms, minu, maxu) : x0;
    int y1 = needY ? HiResTexel(p.y + 1, oy, texH, wmt, minv, maxv) : y0;
    vec4 c00 = HiResRtFetch(x0, y0);
    if (!needX && !needY)
        return c00;
    vec4 c10 = HiResRtFetch(x1, y0), c01 = HiResRtFetch(x0, y1), c11 = HiResRtFetch(x1, y1);
    if (!needX) f.x = 0.0;
    if (!needY) f.y = 0.0;
    return mix(mix(c00, c10, f.x), mix(c01, c11, f.x), f.y);
}

// A resident Vulkan target is a physical high-resolution image. Its texels must
// not be grouped back into GS-sized blocks: doing that makes postprocessed 1:1
// copies lose their previously rendered detail (notably the BIOS background).
//
// The other case is real minification. When one destination image pixel covers
// multiple PHYSICAL source pixels, selecting one bilinear sample aliases that
// source. In particular, a 448-to-224 line conversion is a 2:1 minification even
// when both images are internally enhanced. Filter the source footprint in that
// case, without applying another native-texel filter on top of the image.
// Nearest above scale 1: the GS texel this pixel's native sample selects, read at the
// image pixel as far inside that texel as this pixel is inside its own GS pixel. A
// continuous physical mapping instead lets a GS pixel's far physical rows/columns read
// the next texel at a fractional scale -- across a strip or page boundary of a texture
// shuffle that is another pass's data (a shadow pass: dashes at 720p).
vec4 NearestTexelLocal(vec2 uvTexel, int ox, int oy, int texW, int texH,
    uint wms, uint wmt, uint minu, uint maxu, uint minv, uint maxv)
{
    vec2 gPhys = (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE + vec2(0.003125);
    vec2 gCell = floor(gPhys);
    vec2 d = (gCell + vec2(0.003125) - gPhys) * GS_SCALE;
    vec2 uvN = uvTexel + dFdx(uvTexel) * d.x + dFdy(uvTexel) * d.y;
    int tu = FastClampCoord(int(floor(uvN.x)), texW, wms, minu, maxu) + ox;
    int tv = FastClampCoord(int(floor(uvN.y)), texH, wmt, minv, maxv) + oy;
    // Nearest image pixel to the moved position. Counting from each GS pixel's first image
    // pixel instead is off by up to a whole one at a fractional scale (GS pixels are then not
    // all as wide), and an edge moved by a few GS pixels comes out ragged.
    ivec2 at = ivec2(floor(floor(gl_FragCoord.xy) + (vec2(tu, tv) - gCell) * GS_SCALE + vec2(0.5)));
    int lox = int(ceil((float(tu) - 0.003125) * GS_SCALE));
    int hix = max(lox, int(ceil((float(tu + 1) - 0.003125) * GS_SCALE)) - 1);
    int loy = int(ceil((float(tv) - 0.003125) * GS_SCALE));
    int hiy = max(loy, int(ceil((float(tv + 1) - 0.003125) * GS_SCALE)) - 1);
    // A coordinate that does not move reads one texel for the whole primitive, so its image
    // pixels must not show through as a pattern: along that axis take the texel's mean.
    bvec2 still = equal(fwidth(uvTexel), vec2(0.0));
    int reads = any(still) ? 4 : 1;
    vec4 sum = vec4(0.0);
    for (int i = 0; i < reads; i++)
    {
        int px = still.x ? lox + (hix - lox + 1) * ((i & 1) * 2 + 1) / 4 : clamp(at.x, lox, hix);
        int py = still.y ? loy + (hiy - loy + 1) * ((i >> 1) * 2 + 1) / 4 : clamp(at.y, loy, hiy);
        sum += HiResRtFetch(px, py);
    }
    return reads == 1 ? sum : sum * 0.25;
}

vec4 SampleTargetHiRes(vec2 uvTexel, int texW, int texH, bool linear)
{
    uint wms = u_clamp.x & 0xFFFFu, wmt = u_clamp.x >> 16;
    uint minu = u_clamp.y & 0xFFFFu, maxu = u_clamp.y >> 16;
    uint minv = u_clamp.z & 0xFFFFu, maxv = u_clamp.z >> 16;
    int ox = int(u_texSource.x), oy = int(u_texSource.y);
    // GS bilinear sampling is based on the source texel's half-texel center,
    // not half of one upscaled Vulkan pixel. Subtract that GS texel-center
    // origin before mapping the continuous UV into physical source pixels.
    // The 0.05/16 GS subpixel bias is already present in the interpolated UV;
    // keeping it in this origin aligns 1:1 copies and offset reduction passes.
    // Nearest selection uses the GS subpixel rule without the half texel.
    float sampleOrigin = linear ? 0.503125 : 0.003125;
    vec2 source = (uvTexel + vec2(ox, oy) - vec2(sampleOrigin)) * GS_SCALE;
#ifndef GS_TARGET
    if (!linear)
        return NearestTexelLocal(uvTexel, ox, oy, texW, texH, wms, wmt, minu, maxu, minv, maxv);
#endif

    vec2 dx = dFdx(source);
    vec2 dy = dFdy(source);
    // A 1:1 sprite reading half a texel off its own pixels averages each GS pixel with its
    // neighbour: a softening filter one pixel wide, not a move. Its neighbour here is the next
    // render pixel. Half a GS pixel is several render pixels, and blended with the picture it
    // came from it would double every edge.
    // One moved a pixel and a half or more over its own place is a tap of a wider blur: summed
    // with its neighbours it makes a smooth ramp only because the GS spreads each over a whole
    // texel. Sharp taps show as separate outlines around everything, so it keeps the GS filter.
    bool blurTap = false;
    if (GS_PRIM == 3u)
    {
        vec2 off = source / GS_SCALE - (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE;
        vec2 part = fract(off);
        bool halfX = abs(dx.x - 1.0) < 0.001 && abs(dx.y) < 0.001 && abs(part.x - 0.5) < 0.02;
        bool halfY = abs(dy.y - 1.0) < 0.001 && abs(dy.x) < 0.001 && abs(part.y - 0.5) < 0.02;
        blurTap = GS_SCALE > 1.0 && max(abs(off.x), abs(off.y)) < 4.0 &&
            ((halfX && abs(off.x) > 1.0) || (halfY && abs(off.y) > 1.0));
        // In an image far smaller than a frame the softening is the glow itself: the picture is
        // shrunk, softened over and over and stretched back. One render pixel at a time it hardly
        // softens, and the shrunken picture comes back as a ghost over the frame.
        blurTap = blurTap || (GS_SCALE > 1.0 && (halfX || halfY) && max(texW, texH) <= 128);
        if (halfX && !blurTap)
            source.x += 0.5 - part.x * GS_SCALE;
        if (halfY && !blurTap)
            source.y += 0.5 - part.y * GS_SCALE;
    }
    // A sprite stretching a small image to several times its size (the last step of a glow
    // or blur chain): the picture is what the GS interpolates between the image's texels, a
    // GS pixel apart. Interpolated between render pixels, the shrunken copy keeps the
    // detail its few texels cannot hold, and what is a soft glow on the GS lies over the
    // frame as a second, sharp picture. Each GS texel is the mean of the render pixels
    // around its sample point. (A step of nothing is one texel read as a flat colour.)
    if (blurTap || (GS_PRIM == 3u && GS_SCALE > 1.0 &&
        max(abs(dx.x), abs(dx.y)) < 0.34 && max(abs(dy.x), abs(dy.y)) < 0.34 &&
        max(abs(dx.x), abs(dx.y)) > 0.01 && max(abs(dy.x), abs(dy.y)) > 0.01))
    {
        vec2 texel = source / GS_SCALE;
        vec2 base = floor(texel);
        vec2 weight = floor((texel - base) * 16.0) / 16.0;
        // Columns and rows: corner 0 and 1 less a quarter texel, then plus a quarter.
        const vec4 parts = vec4(-0.25, 0.75, 0.25, 1.25);
        ivec4 px = ivec4(floor((base.x + parts) * GS_SCALE + vec4(0.5)));
        ivec4 py = ivec4(floor((base.y + parts) * GS_SCALE + vec4(0.5)));
        for (int i = 0; i < 4; i++)
        {
            px[i] = HiResTexel(px[i], ox, texW, wms, minu, maxu);
            py[i] = HiResTexel(py[i], oy, texH, wmt, minv, maxv);
        }
        vec4 smoothSum = vec4(0.0);
        [[unroll]] for (int i = 0; i < 16; i++)
        {
            float wx = (i & 1) != 0 ? weight.x : 1.0 - weight.x, wy = (i & 2) != 0 ? weight.y : 1.0 - weight.y;
            smoothSum += HiResRtFetch(px[(i & 1) | ((i >> 1) & 2)], py[((i >> 1) & 1) | ((i >> 2) & 2)]) * (wx * wy * 0.25);
        }
        return smoothSum;
    }
    // Each destination physical fragment advances by this many source-image
    // pixels along the X/Y texture axis. 1:1 copies have footprint (1,1).
    vec2 footprint = vec2(length(vec2(dx.x, dy.x)), length(vec2(dx.y, dy.y)));
    // The GS specifies the source position for each field. Keep that position:
    // shifting an individual resident-texture read by a whole native row
    // misaligns it with other passes drawing into the same target.
    vec2 reduction = max(footprint - vec2(1.0), vec2(0.0));

    // Minification is performed in physical image pixels. Do not recenter the
    // lookup on native GS texels: a 2:1 copy would then interpolate between
    // native pixel centres, discarding the enhanced subpixel positions drawn
    // into the source target. Preserve the continuous source coordinate and
    // filter only over the physical footprint of the destination fragment:
    // two symmetric samples in each truly minified axis (a 2:1 vertical reduction
    // combines physical source rows rather than skipping every second row), none
    // for a 1:1 copy. The samples go through one call site, summed in the order
    // centre - horiz - vert, - horiz + vert, + horiz - vert, + horiz + vert (pairs:
    // minus, plus), then scaled.
    vec2 radius = reduction * 0.5;
    vec2 horiz = vec2(radius.x, 0.0), vert = vec2(0.0, radius.y);
    int samples = reduction.x < 0.001 && reduction.y < 0.001 ? 1 :
        (radius.x < 0.001 || radius.y < 0.001 ? 2 : 4);
    vec2 pair = radius.x < 0.001 ? vert : horiz;
    vec4 sum = vec4(0.0);
    [[dont_unroll]] for (int i = 0; i < samples; i++)
    {
        vec2 at = samples == 1 ? source :
            (samples == 2 ? (i == 0 ? source - pair : source + pair) :
            ((i < 2 ? source - horiz : source + horiz) + ((i & 1) == 0 ? -vert : vert)));
        sum += HiResFilteredFetch(at, ox, oy, texW, texH, wms, wmt, minu, maxu, minv, maxv);
    }
    return samples == 1 ? sum : sum * (samples == 2 ? 0.5 : 0.25);
}

vec4 FastSampleImage(vec2 uvTexel, int texW, int texH, bool linear)
{
    if (GS_TEX_SCALE != 1.0)
        return SampleTargetHiRes(uvTexel, texW, texH, linear);
    uint wms = u_clamp.x & 0xFFFFu;
    uint wmt = u_clamp.x >> 16;
    if (!linear)
    {
        int su = FastClampCoord(int(floor(uvTexel.x)), texW, wms, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
        int sv = FastClampCoord(int(floor(uvTexel.y)), texH, wmt, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);
        return SafeRtFetch(ivec2(su, sv) + ivec2(u_texSource.xy));
    }

    vec2 fixed16 = uvTexel * 16.0 - vec2(8.0);
    int iu = int(floor(fixed16.x));
    int iv = int(floor(fixed16.y));
    int fu = iu & 15;
    int fv = iv & 15;
    int x0 = FastClampCoord(iu >> 4, texW, wms, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
    int y0 = FastClampCoord(iv >> 4, texH, wmt, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);
    int x1 = FastClampCoord((iu >> 4) + 1, texW, wms, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
    int y1 = FastClampCoord((iv >> 4) + 1, texH, wmt, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);
    vec4 c00 = SafeRtFetch(ivec2(x0, y0) + ivec2(u_texSource.xy));
    vec4 c10 = SafeRtFetch(ivec2(x1, y0) + ivec2(u_texSource.xy));
    vec4 c01 = SafeRtFetch(ivec2(x0, y1) + ivec2(u_texSource.xy));
    vec4 c11 = SafeRtFetch(ivec2(x1, y1) + ivec2(u_texSource.xy));
    float w00 = float((16 - fu) * (16 - fv)) / 256.0;
    float w10 = float(fu * (16 - fv)) / 256.0;
    float w01 = float((16 - fu) * fv) / 256.0;
    float w11 = float(fu * fv) / 256.0;
    return c00 * w00 + c10 * w10 + c01 * w01 + c11 * w11;
}

vec4 ApplyAa1Coverage(vec4 c)
{
    if (u_misc.z == 0u || GS_PRIM != 2u)
        return c;

    float edge = min(v_bary.x, min(v_bary.y, v_bary.z));
    float edgeWidth = max(fwidth(edge), 1e-6);
    float coverage = clamp(edge / edgeWidth + 0.5, 0.0, 1.0);
    uint alpha = uint(floor(clamp(c.a, 0.0, 2.0) * 128.0));
    bool abe = (u_blend2.y & 0x80u) != 0u;
    if (!abe || alpha == 0x80u)
        c.a = coverage;
    return c;
}

vec4 FastApplyTfx(vec4 vtx, vec4 tex)
{
    float af = floor(clamp(vtx.a * 128.0, 0.0, 255.0) + 0.0001);
    float at = floor(clamp(tex.a * 128.0, 0.0, 255.0) + 0.0001);
    vec3 vf = floor(clamp(vtx.rgb, 0.0, 1.0) * 255.0 + 0.0001);
    vec3 tf = floor(clamp(tex.rgb, 0.0, 1.0) * 255.0 + 0.0001);
    uint tfx = u_tex1.y;
    bool tcc = u_tex1.x != 0u;

    if (tfx == 1u)
        return vec4(tf / 255.0, (tcc ? at : af) / 128.0);

    vec3 mod255 = floor((tf * vf) / 128.0);
    if (tfx == 2u)
    {
        vec3 rgb255 = clamp(mod255 + vec3(af), 0.0, 255.0);
        float a = tcc ? min(255.0, at + af) : af;
        return vec4(rgb255 / 255.0, a / 128.0);
    }
    if (tfx == 3u)
        return vec4(clamp(mod255 + vec3(af), 0.0, 255.0) / 255.0, (tcc ? at : af) / 128.0);

    float ma = tcc ? min(255.0, floor((af * at) / 128.0)) : af;
    return vec4(clamp(mod255, 0.0, 255.0) / 255.0, ma / 128.0);
}

void main()
{
    vec4 c = v_color;
    WriteGsDepth();

#ifndef GS_TARGET
    if (u_misc.x >= 2u)
    {
        uint line = uint(GS_PIXEL_OF(gl_FragCoord.xy).y) & 1u;
        if ((u_misc.x == 2u && line == 0u) || (u_misc.x == 3u && line == 1u))
            discard;
    }
#endif

    if ((GS_TEX_FLAGS & 1u) != 0u)
    {
        vec2 uvTexel;
        if ((GS_TEX_FLAGS & 2u) != 0u)
            uvTexel = v_uv;
        else
            uvTexel = StqTexel(v_stq, vec2(u_tex0.w & 0xFFFFu, u_tex0.w >> 16));
        // Snapping a sprite's corners preserves GS coverage, but its texture must
        // still advance at every physical fragment. Quantizing texture coordinates
        // back to the native GS sample repeats one low-resolution texel across the
        // enlarged image, discarding the detail internal resolution is meant to keep.
        // Rebuild the continuous UV from the sprite's original (unsnapped) corners.
        if (u_resolution.z != 0.0 && GS_PRIM == 3u)
        {
            float bx = dFdx(v_bary.x), by = dFdy(v_bary.y);
            vec2 slope = vec2(bx != 0.0 ? dFdx(uvTexel.x) / bx : 0.0, by != 0.0 ? dFdy(uvTexel.y) / by : 0.0);
            vec2 g = (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE + vec2(0.003125);
            uvTexel += (g - v_bary.xy) * slope;
        }
        // Bit 256: an 8/4-bit texture whose pages hold a render target -- framebuffer
        // bytes read back as indices (channel extraction, palette color grading). Each
        // GS pixel reads the bytes at its own native sample; the texel pitch is not the
        // pixel pitch there (two T8 texels per CT32 pixel), so sampling every physical
        // fragment reads its neighbour's bytes -- another channel -- across part of the
        // pixel. Evaluate the GS's own sample point, as the GS does.
        // Also every point-sampled sprite mapping texels 1:1 onto GS pixels from a
        // native-resolution source (a decoded texture or GS VRAM, GS_TEX_SCALE 1): the GS
        // copies texel for pixel, and the source holds nothing finer, so each fragment
        // reads the texel the GS reads. Sampled at their own positions, the later fragments
        // of a GS pixel read the next texel -- a half-texel shift, and where a copy moves
        // columns (a half-block swap of 16-bit data) the first texel of another column
        // group: dashes at fractional scales. (A bilinear one keeps its interpolation
        // between native texels: snapping it shows the seams the filter hid.)
        // A rectangle drawn as two triangles is the same copy (text whose coordinates sit at
        // the texel centres showed a sliver of the font's next letter after each one). Only
        // with its corners on whole GS pixels: the sample point of a pixel that a corner cuts
        // lies outside the triangle, on a texel the GS never reads.
        vec2 oneDx = dFdx(uvTexel) * GS_SCALE, oneDy = dFdy(uvTexel) * GS_SCALE;
        bool oneToOne = GS_SCALE > 1.0 && (GS_PRIM == 3u || (GS_PRIM == 2u && v_bary == vec3(0.0))) && GS_TEX_SCALE == 1.0 && !UseLinearFilter(v_stq.z) &&
            abs(abs(oneDx.x) - 1.0) < 0.001 && abs(oneDx.y) < 0.001 &&
            abs(abs(oneDy.y) - 1.0) < 0.001 && abs(oneDy.x) < 0.001;
        if ((GS_TEX_FLAGS & 256u) != 0u || oneToOne)
        {
            // From this fragment to its GS pixel's sample point, n + 0.05/16. The vertex stage
            // puts GS position p at fragment coordinate (p - 0.05/16) * GS_SCALE + 0.5
            // (u_rtScale.w; GS_PIXEL_OF is the inverse), so that point is n * GS_SCALE + 0.5.
            // Any less falls in the texel before it wherever the texels meet the pixels.
            vec2 d = vec2(GS_PIXEL_OF(gl_FragCoord.xy)) * GS_SCALE + vec2(0.5) - gl_FragCoord.xy;
            uvTexel += dFdx(uvTexel) * d.x + dFdy(uvTexel) * d.y;
        }

        int texW = int(u_tex0.w & 0xFFFFu);
        int texH = int(u_tex0.w >> 16);
        vec4 tex;

        // Above scale 1 the fragments past a rectangle's last GS sample would blend in a texel
        // the GS never reads: the game may have left anything there.
        uvTexel = clamp(uvTexel, u_texRange.xy, u_texRange.zw);
        tex = FastSampleImage(uvTexel, texW, texH, UseLinearFilter(v_stq.z));

        // Alpha stored as byte / 255 (target or decoded texture) to the 0x80 = 1.0 domain,
        // unless it comes from TEXA (64: CT24; 512: CT16 bit 15, expanded per texel).
        if ((GS_TEX_FLAGS & 64u) != 0u)
        {
            bool rgbZero = all(equal(tex.rgb, vec3(0.0)));
            tex.a = (u_texa.z != 0u && rgbZero) ? 0.0 : float(u_texa.x) / 128.0;
        }
        else if ((GS_TEX_FLAGS & 512u) == 0u)
            tex.a *= (255.0 / 128.0);

        c = FastApplyTfx(v_color, tex);
    }

#ifndef GS_TARGET
    c = ApplyAa1Coverage(c);
#endif

    if (u_test.x != 0u)
    {
        uint a = uint(floor(clamp(c.a, 0.0, 2.0) * 128.0));
        uint aref = u_test.z;
        bool pass;
        switch (u_test.y)
        {
            case 0u: pass = false; break;
            case 1u: pass = true; break;
            case 2u: pass = a < aref; break;
            case 3u: pass = a <= aref; break;
            case 4u: pass = a == aref; break;
            case 5u: pass = a >= aref; break;
            case 6u: pass = a > aref; break;
            default: pass = a != aref; break;
        }
        uint mode = v_alphaPass & 3u;
        if (mode < 2u) { if (!pass) discard; }
        else { if (pass) discard; }
    }

#ifndef GS_TARGET
    if (u_misc.y != 0u)
        c.rgb = clamp(c.rgb * v_fog + u_fogColor.rgb * (1.0 - v_fog) + vec3(127.0 / (255.0 * 255.0)), 0.0, 1.0);
#endif

    o_color = FinishGsPixel(c, vec4(0.0), ivec2(gl_FragCoord.xy));
#ifdef GS_DUAL_SOURCE
    o_color1 = gsBlendSrc1;
#endif
}";

        public const string ClutAddressGlsl = @"
uint ClutReadEntry(uint idx, uint psm, uint cpsm, uint csa)
{
    bool indexed4 = (psm == 0x14u || psm == 0x24u || psm == 0x2Cu);
    bool clut16 = (cpsm == 0x02u || cpsm == 0x0Au);
    uint offset = (csa & (clut16 ? 0x1Fu : 0x0Fu)) << 4;
    if (indexed4)
        return offset + (idx & 0x0Fu);
    if (clut16)
        return offset + (idx & 0xFFu);
    // 32-bit I8 bank selection saturates at bank 15, independent of load mode.
    return min((idx & 0xF0u) + offset, 0xF0u) | (idx & 0x0Fu);
}
";

        public const string TfxFrag = @"#version 450
" + DrawConstantsGlsl + GsTextureFilterGlsl + GsDepthGlsl + FragmentDepthGlsl + @"
layout(std430, set = 0, binding = 1) readonly buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 2) readonly buffer ClutBuffer { uint g_clut[]; };
layout(set = 1, binding = 0) uniform sampler2D u_rtTexture; // live render-target source
vec4 SafeRtFetch(ivec2 p)
{
    ivec2 sz = textureSize(u_rtTexture, 0);
    if (sz.x <= 0 || sz.y <= 0)
        return vec4(0.0);
    // p is a GS texel of the image. A render target holds it GS_SCALE times larger; a
    // decoded texture holds it as it is.
    p = ivec2(floor((vec2(p) + 0.496875) * GS_TEX_SCALE + 0.5));
    vec4 c = texelFetch(u_rtTexture, clamp(p, ivec2(0), sz - ivec2(1)), 0);
    return ExpandResident16Texa(c);
}
#ifdef GS_INTERLOCK
// The bound target, read and written in the pixel-ordered critical section: fragments of
// overlapping primitives (and later draws) see each other's results in primitive order.
layout(set = 2, binding = 0, rgba8) uniform coherent image2D u_target;
// The batch-depth image (VkHardwareRenderer.EnsureBatchZImage): Z bits and batch number.
layout(set = 2, binding = 1, rg32ui) uniform coherent uimage2D u_batchZ;
#else
layout(set = 2, binding = 0) uniform sampler2D u_feedback;  // bound RT (DATE / software blend / FBMSK)
#endif
#ifdef GS_INTERLOCK
// Early tests: depth is tested (and written) before the shader, as no Z-writing draw that
// can discard writes its Z here (a split batch keeps it in u_batchZ, BatchDepthFrag).
layout(pixel_interlock_ordered) in;
layout(early_fragment_tests) in;
#endif
" + VramGlsl + ClutAddressGlsl + @"
layout(location = 0) in vec4 v_color;
layout(location = 1) in float v_fog;
layout(location = 2) in vec3 v_stq;
layout(location = 3) in vec2 v_uv;
layout(location = 4) noperspective in vec3 v_bary;
layout(location = 6) flat in uint v_alphaPass;

#ifdef GS_INTERLOCK
vec4 o_color;
#else
layout(location = 0) out vec4 o_color;
#endif
#if defined(GS_DUAL_SOURCE) && !defined(GS_INTERLOCK)
layout(location = 0, index = 1) out vec4 o_color1;
#endif

// GS native AABBGGRR -> float color with the 0x80 = 1.0 alpha domain.
vec4 NativeToFloat(uint c)
{
    return vec4(
        float(c & 0xFFu) / 255.0,
        float((c >> 8) & 0xFFu) / 255.0,
        float((c >> 16) & 0xFFu) / 255.0,
        clamp(float((c >> 24) & 0xFFu) / 128.0, 0.0, 255.0 / 128.0));
}

// TEXA expansion for 16-bit texels (5:5:5:1 -> 8:8:8 + TA0/TA1/AEM).
uint Expand16Native(uint p)
{
    uint a = ((p & 0x8000u) != 0u) ? u_texa.y : (((u_texa.z == 0u) || p != 0u) ? u_texa.x : 0u);
    uint r = (p & 0x1Fu) << 3;
    uint g = ((p >> 5) & 0x1Fu) << 3;
    uint b = ((p >> 10) & 0x1Fu) << 3;
    return r | (g << 8) | (b << 16) | (a << 24);
}

uint Expand24Native(uint p)
{
    uint a = ((u_texa.z == 0u) || ((p & 0x00FFFFFFu) != 0u)) ? u_texa.x : 0u;
    return (p & 0x00FFFFFFu) | (a << 24);
}

int ClampCoord(int c, int size, uint mode, uint minv, uint maxv)
{
    if (size <= 0) return 0;
    if (mode == 1u)                       // CLAMP
        return clamp(c, 0, size - 1);
    if (mode == 2u)                       // REGION_CLAMP
    {
        int lo = int(minv);
        int hi = max(lo, int(maxv));
        return clamp(c, lo, hi);
    }
    if (mode == 3u)                       // REGION_REPEAT
        return (c & int(minv)) | int(maxv);
    // REPEAT (mode 0): GS wraps a power-of-2 texture by bitmask (size is always 1<<TW).
    // This is well-defined for NEGATIVE coordinates (two's complement), unlike GLSL's
    // integer % which is UNDEFINED for negative operands -- V-flipped sprites (dialog/button
    // frames that send T in [-0.99,-0.01], so v maps to negative texels) hit
    // exactly that undefined path and collapsed to a single row = solid fill, no border.
    if ((size & (size - 1)) == 0)
        return c & (size - 1);
    int m = c % size;
    return m < 0 ? m + size : m;
}

uint ReadClut(uint idx)
{
    uint cpsm = u_tex1.w;
    bool clut16 = (cpsm == 0x02u || cpsm == 0x0Au);
    uint entry = ClutReadEntry(idx, u_tex0.z, cpsm, u_tex2.x);

    uint lo = g_clut[u_texSource.z + (entry & 0x3FFu)] & 0xFFFFu;
    if (clut16)
        return Expand16Native(lo);

    uint hi = g_clut[u_texSource.z + ((entry + 256u) & 0x3FFu)] & 0xFFFFu;
    uint p = lo | (hi << 16);
    // A PSMCT24 palette is read like PSMCT32: its entries keep their own alpha, TEXA is not used.
    return p;
}

uvec2 GetMipBaseWidth(uint level)
{
    if (level == 0u) return uvec2(u_tex0.x, u_tex0.y);
    if (level == 1u) return uvec2(u_mip0.x, u_mip0.y);
    if (level == 2u) return uvec2(u_mip0.z, u_mip0.w);
    if (level == 3u) return uvec2(u_mip1.x, u_mip1.y);
    if (level == 4u) return uvec2(u_mip1.z, u_mip1.w);
    if (level == 5u) return uvec2(u_mip2.x, u_mip2.y);
    return uvec2(u_mip2.z, u_mip2.w);
}

// An indexed texture whose GS pages a resident CT32 render target holds (u_texSource.w
// bit 31): its bytes come from that target image -- the inverse CT32 swizzle of the GS
// byte address (page -> block -> column -> word -> byte lane) -- not from GS VRAM, which
// the target has not been written back to. Bits 0-13 the target base in 256-byte
// blocks, 14-19 its pitch in pages, 20-26 its whole page rows. Every channel, alpha
// included, is stored as byte / 255.
uint TexRead8(uint byteAddr)
{
    uint ov = u_texSource.w;
    if ((ov & 0x80000000u) != 0u)
    {
        uint rel = (byteAddr & 0x3FFFFFu) - ((ov & 0x3FFFu) << 8);
        uint pitchPages = max(1u, (ov >> 14) & 0x3Fu);
        uint page = rel >> 13;
        if (page < pitchPages * ((ov >> 20) & 0x7Fu))
        {
            uint o = rel & 8191u;
            uint b = o >> 8;
            uint w = (o >> 2) & 15u;
            uint x = (page % pitchPages) * 64u + (((b & 1u) | ((b >> 1) & 2u) | ((b >> 2) & 4u)) << 3) +
                (((w >> 2) << 1) | (w & 1u));
            uint y = (page / pitchPages) * 32u + ((((b >> 1) & 1u) | ((b >> 2) & 2u)) << 3) +
                (((o >> 6) & 3u) << 1) + ((w >> 1) & 1u);
            // The image pixel as far inside that GS pixel as this fragment is inside its own:
            // a channel moved within its pixel (the usual case) keeps every enhanced pixel.
            ivec2 inside = ivec2(gl_FragCoord.xy) - GS_NATIVE_SAMPLE(GS_PIXEL_OF(gl_FragCoord.xy));
            ivec2 lo = GS_NATIVE_SAMPLE(vec2(x, y));
            ivec2 hi = max(lo, GS_NATIVE_SAMPLE(vec2(x + 1u, y + 1u)) - ivec2(1));
            vec4 c = texelFetch(u_rtTexture, clamp(lo + inside, lo, hi), 0);
            uint lane = byteAddr & 3u;
            float v = lane == 0u ? c.r : (lane == 1u ? c.g : (lane == 2u ? c.b : c.a));
            return min(255u, uint(round(clamp(v, 0.0, 1.0) * 255.0)));
        }
    }
    return Read8(byteAddr);
}

uint TexRead4(uint nibAddr)
{
    uint b = TexRead8(nibAddr >> 1);
    return (b >> ((nibAddr & 1u) * 4u)) & 0x0Fu;
}

vec4 SampleGsTextureLevel(vec2 uvTexel, uint level)
{
    uint shift = min(level, 6u);
    int texW = max(1, int(u_tex0.w & 0xFFFFu) >> int(shift));
    int texH = max(1, int(u_tex0.w >> 16) >> int(shift));
    uint minU = (u_clamp.y & 0xFFFFu) >> shift;
    uint maxU = (u_clamp.y >> 16) >> shift;
    uint minV = (u_clamp.z & 0xFFFFu) >> shift;
    uint maxV = (u_clamp.z >> 16) >> shift;
    int u = ClampCoord(int(floor(uvTexel.x)), texW, u_clamp.x & 0xFFFFu, minU, maxU);
    int v = ClampCoord(int(floor(uvTexel.y)), texH, u_clamp.x >> 16, minV, maxV);
    if ((GS_TEX_FLAGS & 128u) != 0u)
    {
        int offsetY = 0;
        for (uint i = 0u; i < shift; i++)
            offsetY += max(1, int(u_tex0.w >> 16) >> int(i));
        vec4 decoded = SafeRtFetch(ivec2(u, v + offsetY));
        decoded.a *= 255.0 / 128.0;
        return decoded;
    }
#ifdef GS_TARGET
    return vec4(0.0);
#else
    uvec2 baseWidth = GetMipBaseWidth(level);
    uint tbp = baseWidth.x;
    uint tbw = max(baseWidth.y, 1u);
    uint psm = u_tex0.z;
    uint p;
    if (psm == 0x13u)
        p = ReadClut(TexRead8(PixelAddress8(u, v, tbp, tbw)));
    else if (psm == 0x14u)
        p = ReadClut(TexRead4(PixelAddress4(u, v, tbp, tbw)));
    else if (psm == 0x1Bu)
        p = ReadClut((VramLoad(PixelAddress32Ex(u, v, tbp, tbw, false)) >> 24) & 0xFFu);
    else if (psm == 0x24u || psm == 0x2Cu)
    {
        uint word = VramLoad(PixelAddress32Ex(u, v, tbp, tbw, false));
        p = ReadClut((psm == 0x24u) ? ((word >> 24) & 0x0Fu) : ((word >> 28) & 0x0Fu));
    }
    else if (psm == 0x02u || psm == 0x0Au || psm == 0x32u || psm == 0x3Au)
    {
        uint raw = Read16(PixelAddress16Ex(u, v, tbp, tbw, psm == 0x0Au || psm == 0x3Au, psm >= 0x30u));
        p = Expand16Native(raw);
    }
    else if (psm == 0x01u)
        p = Expand24Native(VramLoad(PixelAddress32Ex(u, v, tbp, tbw, false)));
    else if (psm == 0x31u)
        p = Expand24Native(VramLoad(PixelAddress32Ex(u, v, tbp, tbw, true)));
    else if (psm == 0x30u)
        p = VramLoad(PixelAddress32Ex(u, v, tbp, tbw, true));
    else
        p = VramLoad(PixelAddress32Ex(u, v, tbp, tbw, false));
    return NativeToFloat(p);
#endif
}

// Every raw-VRAM (and decoded-mip) texel read goes through the ONE call to
// SampleGsTextureLevel below. That function carries the whole per-PSM swizzle, CLUT
// and expansion code; the old nearest / bilinear / mip helpers called it from ~25
// places, every one inlined by the driver, so each pipeline built from this shader
// took seconds to compile on any GPU. Taps: up to two mip levels, up to four GS
// bilinear taps per level (12.4 texel space, -8 half-texel offset, 4-bit weights),
// summed in the same order and with the same weights as before.
vec4 SampleGsTextureFiltered(vec2 uvTexel, float q, bool mipActive, bool linear)
{
    uint level0 = 0u;
    uint level1 = 0u;
    float lodFrac = 0.0;
    bool linearWithin = linear;
    bool twoLevels = false;
    float rawLod = mipActive ? GsRawLod(q) : 0.0;
    if (mipActive && rawLod > 0.0)
    {
        uint mmin = u_rtTex.w;
        float lod = clamp(rawLod, 0.0, float(min(u_lod.y, 6u)));
        // MMIN 2 and 4 read the one level nearest to LOD, 3 and 5 the two around it. A game
        // uploads only the levels its distance selects, so the level below holds other data.
        bool betweenLevels = mmin == 3u || mmin == 5u;
        level0 = uint(floor(betweenLevels ? lod : lod + 0.5));
        level1 = min(level0 + 1u, min(u_lod.y, 6u));
        linearWithin = mmin == 4u || mmin == 5u;
        twoLevels = betweenLevels && level1 != level0;
        lodFrac = fract(lod);
    }

    vec4 result = vec4(0.0);
    int levels = twoLevels ? 2 : 1;
    int taps = linearWithin ? 4 : 1;
    for (int l = 0; l < levels; l++)
    {
        uint level = l == 0 ? level0 : level1;
        vec2 uvLevel = uvTexel / exp2(float(level));
        float levelWeight = twoLevels ? (l == 0 ? 1.0 - lodFrac : lodFrac) : 1.0;
        ivec2 base;
        int fu = 0;
        int fv = 0;
        if (linearWithin)
        {
            vec2 fixed16 = uvLevel * 16.0 - vec2(8.0, 8.0);
            int iu = int(floor(fixed16.x));
            int iv = int(floor(fixed16.y));
            fu = iu & 15;
            fv = iv & 15;
            base = ivec2(iu >> 4, iv >> 4);
        }
        else
        {
            base = ivec2(floor(uvLevel));
        }
        for (int t = 0; t < taps; t++)
        {
            int dx = t & 1;
            int dy = t >> 1;
            float w = linearWithin
                ? float((dx != 0 ? fu : 16 - fu) * (dy != 0 ? fv : 16 - fv)) / 256.0
                : 1.0;
            result += SampleGsTextureLevel(vec2(base + ivec2(dx, dy)), level) * (w * levelWeight);
        }
    }
    return result;
}

vec4 DecodeLiveHighLane(vec4 source)
{
    // Resident target alpha is stored as byte / 255. Recover the complete physical
    // upper byte, then apply the TEX0 high-lane index selection and the normal GPU
    // CLUT path.
    uint upper = uint(round(clamp(source.a, 0.0, 1.0) * 255.0));
    uint psm = u_tex0.z;
    uint idx = psm == 0x1Bu ? upper :
               (psm == 0x24u ? (upper & 0x0Fu) : ((upper >> 4) & 0x0Fu));
    return NativeToFloat(ReadClut(idx));
}


// A render target sampled above scale 1, keeping what was drawn at the internal resolution.
// The GS's own sampling is evaluated at this pixel's native sample (its GS pixel's x +
// 0.05/16): the texel nearest picks, or bilinear's four texels and 4-bit weights. Each of
// those GS texels is then read at the image pixel as far inside it as this sample is from
// the native one (counted from its last image pixel where the texture runs backwards).
// So a filter keeps its GS footprint and weights (a blur spreads as far as on the GS), a
// 1:1 copy reads its own image pixels whatever sub-texel offset it carries, and wrap and
// clamp choose GS texels as the GS does. At scale 1 it is the GS sampling.
int HiResTexel(int px, int off, int size, uint mode, uint minv, uint maxv)
{
#ifndef GS_TARGET
    if (mode == 1u || mode == 2u)
#endif
    {
        // The image pixels of the first and last texel, the same for the whole draw.
        int firstTexel = mode == 1u ? 0 : int(minv);
        int lastTexel = mode == 1u ? size - 1 : max(firstTexel, int(maxv));
        int least = int(ceil((float(firstTexel + off) - 0.003125) * GS_SCALE));
        int most = max(least, int(ceil((float(lastTexel + off + 1) - 0.003125) * GS_SCALE)) - 1);
        return clamp(px, least, most);
    }
    int a = int(floor(float(px) / GS_SCALE + 0.003125));
    int q = a - off;
    int qc = ClampCoord(q, size, mode, minv, maxv);
    if (qc == q)
        return px;
    int lo = int(ceil((float(qc + off) - 0.003125) * GS_SCALE));
    int hi = max(lo, int(ceil((float(qc + off + 1) - 0.003125) * GS_SCALE)) - 1);
    // Repeated: the same place in the texel.
    int first = int(ceil((float(a) - 0.003125) * GS_SCALE));
    return clamp(lo + (px - first), lo, hi);
}

vec4 HiResRtFetch(int x, int y)
{
    ivec2 sz = textureSize(u_rtTexture, 0);
    if (sz.x <= 0 || sz.y <= 0)
        return vec4(0.0);
    vec4 c = texelFetch(u_rtTexture, clamp(ivec2(x, y), ivec2(0), sz - ivec2(1)), 0);
    // A palette index in the alpha byte: looked up per texel, before any filter, as the GS does.
    if ((GS_TEX_FLAGS & 32u) != 0u)
        return DecodeLiveHighLane(c);
    return ExpandResident16Texa(c);
}

// A sampled resident render target already contains physical enhanced-resolution
// pixels. Preserve its continuously interpolated UV coordinates throughout copy,
// resize, and post-processing draws. Reconstructing those UVs from the destination's
// *native GS pixel* makes a source-coordinate discontinuity every time the source
// moves by a non-integral number of GS texels (notably in successive BIOS image
// reduction passes). Sampling physical pixels directly avoids those seams.
//
// TEX0 samples a resident image in physical pixel space. A snapped 1:1 sprite
// interpolates UV=(physicalPixel+0.5)/GS_SCALE at each destination pixel centre;
// bilinear sampling must remove half a PHYSICAL pixel before fetching. Native
// texel-centre offsets must not be multiplied by the internal resolution scale.
vec4 HiResFilteredFetch(vec2 pixel, int ox, int oy, int texW, int texH,
    uint wms, uint wmt, uint minu, uint maxu, uint minv, uint maxv)
{
    // Bilinear: the texel and, where the position has a fraction, its right / lower neighbours.
    ivec2 p = ivec2(floor(pixel));
    vec2 f = fract(pixel);
    bool needX = f.x >= 0.00001, needY = f.y >= 0.00001;
    int x0 = HiResTexel(p.x, ox, texW, wms, minu, maxu);
    int y0 = HiResTexel(p.y, oy, texH, wmt, minv, maxv);
    int x1 = needX ? HiResTexel(p.x + 1, ox, texW, wms, minu, maxu) : x0;
    int y1 = needY ? HiResTexel(p.y + 1, oy, texH, wmt, minv, maxv) : y0;
    vec4 c00 = HiResRtFetch(x0, y0);
    if (!needX && !needY)
        return c00;
    vec4 c10 = HiResRtFetch(x1, y0), c01 = HiResRtFetch(x0, y1), c11 = HiResRtFetch(x1, y1);
    if (!needX) f.x = 0.0;
    if (!needY) f.y = 0.0;
    return mix(mix(c00, c10, f.x), mix(c01, c11, f.x), f.y);
}

// A resident Vulkan target is a physical high-resolution image. Its texels must
// not be grouped back into GS-sized blocks: doing that makes postprocessed 1:1
// copies lose their previously rendered detail (notably the BIOS background).
//
// The other case is real minification. When one destination image pixel covers
// multiple PHYSICAL source pixels, selecting one bilinear sample aliases that
// source. In particular, a 448-to-224 line conversion is a 2:1 minification even
// when both images are internally enhanced. Filter the source footprint in that
// case, without applying another native-texel filter on top of the image.
// Nearest above scale 1: the GS texel this pixel's native sample selects, read at the
// image pixel as far inside that texel as this pixel is inside its own GS pixel. A
// continuous physical mapping instead lets a GS pixel's far physical rows/columns read
// the next texel at a fractional scale -- across a strip or page boundary of a texture
// shuffle that is another pass's data (a shadow pass: dashes at 720p).
vec4 NearestTexelLocal(vec2 uvTexel, int ox, int oy, int texW, int texH,
    uint wms, uint wmt, uint minu, uint maxu, uint minv, uint maxv)
{
    vec2 gPhys = (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE + vec2(0.003125);
    vec2 gCell = floor(gPhys);
    vec2 d = (gCell + vec2(0.003125) - gPhys) * GS_SCALE;
    vec2 uvN = uvTexel + dFdx(uvTexel) * d.x + dFdy(uvTexel) * d.y;
    int tu = ClampCoord(int(floor(uvN.x)), texW, wms, minu, maxu) + ox;
    int tv = ClampCoord(int(floor(uvN.y)), texH, wmt, minv, maxv) + oy;
    // Nearest image pixel to the moved position. Counting from each GS pixel's first image
    // pixel instead is off by up to a whole one at a fractional scale (GS pixels are then not
    // all as wide), and an edge moved by a few GS pixels comes out ragged.
    ivec2 at = ivec2(floor(floor(gl_FragCoord.xy) + (vec2(tu, tv) - gCell) * GS_SCALE + vec2(0.5)));
    int lox = int(ceil((float(tu) - 0.003125) * GS_SCALE));
    int hix = max(lox, int(ceil((float(tu + 1) - 0.003125) * GS_SCALE)) - 1);
    int loy = int(ceil((float(tv) - 0.003125) * GS_SCALE));
    int hiy = max(loy, int(ceil((float(tv + 1) - 0.003125) * GS_SCALE)) - 1);
    // A coordinate that does not move reads one texel for the whole primitive, so its image
    // pixels must not show through as a pattern: along that axis take the texel's mean.
    bvec2 still = equal(fwidth(uvTexel), vec2(0.0));
    int reads = any(still) ? 4 : 1;
    vec4 sum = vec4(0.0);
    for (int i = 0; i < reads; i++)
    {
        int px = still.x ? lox + (hix - lox + 1) * ((i & 1) * 2 + 1) / 4 : clamp(at.x, lox, hix);
        int py = still.y ? loy + (hiy - loy + 1) * ((i >> 1) * 2 + 1) / 4 : clamp(at.y, loy, hiy);
        sum += HiResRtFetch(px, py);
    }
    return reads == 1 ? sum : sum * 0.25;
}

vec4 SampleTargetHiRes(vec2 uvTexel, int texW, int texH, bool linear)
{
    uint wms = u_clamp.x & 0xFFFFu, wmt = u_clamp.x >> 16;
    uint minu = u_clamp.y & 0xFFFFu, maxu = u_clamp.y >> 16;
    uint minv = u_clamp.z & 0xFFFFu, maxv = u_clamp.z >> 16;
    int ox = int(u_texSource.x), oy = int(u_texSource.y);
    // GS bilinear sampling is based on the source texel's half-texel center,
    // not half of one upscaled Vulkan pixel. Subtract that GS texel-center
    // origin before mapping the continuous UV into physical source pixels.
    // The 0.05/16 GS subpixel bias is already present in the interpolated UV;
    // keeping it in this origin aligns 1:1 copies and offset reduction passes.
    // Nearest selection uses the GS subpixel rule without the half texel.
    float sampleOrigin = linear ? 0.503125 : 0.003125;
    vec2 source = (uvTexel + vec2(ox, oy) - vec2(sampleOrigin)) * GS_SCALE;
#ifndef GS_TARGET
    if (!linear)
        return NearestTexelLocal(uvTexel, ox, oy, texW, texH, wms, wmt, minu, maxu, minv, maxv);
#endif

    vec2 dx = dFdx(source);
    vec2 dy = dFdy(source);
    // A 1:1 sprite reading half a texel off its own pixels averages each GS pixel with its
    // neighbour: a softening filter one pixel wide, not a move. Its neighbour here is the next
    // render pixel. Half a GS pixel is several render pixels, and blended with the picture it
    // came from it would double every edge.
    // One moved a pixel and a half or more over its own place is a tap of a wider blur: summed
    // with its neighbours it makes a smooth ramp only because the GS spreads each over a whole
    // texel. Sharp taps show as separate outlines around everything, so it keeps the GS filter.
    bool blurTap = false;
    if (GS_PRIM == 3u)
    {
        vec2 off = source / GS_SCALE - (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE;
        vec2 part = fract(off);
        bool halfX = abs(dx.x - 1.0) < 0.001 && abs(dx.y) < 0.001 && abs(part.x - 0.5) < 0.02;
        bool halfY = abs(dy.y - 1.0) < 0.001 && abs(dy.x) < 0.001 && abs(part.y - 0.5) < 0.02;
        blurTap = GS_SCALE > 1.0 && max(abs(off.x), abs(off.y)) < 4.0 &&
            ((halfX && abs(off.x) > 1.0) || (halfY && abs(off.y) > 1.0));
        // In an image far smaller than a frame the softening is the glow itself: the picture is
        // shrunk, softened over and over and stretched back. One render pixel at a time it hardly
        // softens, and the shrunken picture comes back as a ghost over the frame.
        blurTap = blurTap || (GS_SCALE > 1.0 && (halfX || halfY) && max(texW, texH) <= 128);
        if (halfX && !blurTap)
            source.x += 0.5 - part.x * GS_SCALE;
        if (halfY && !blurTap)
            source.y += 0.5 - part.y * GS_SCALE;
    }
    // A sprite stretching a small image to several times its size (the last step of a glow
    // or blur chain): the picture is what the GS interpolates between the image's texels, a
    // GS pixel apart. Interpolated between render pixels, the shrunken copy keeps the
    // detail its few texels cannot hold, and what is a soft glow on the GS lies over the
    // frame as a second, sharp picture. Each GS texel is the mean of the render pixels
    // around its sample point. (A step of nothing is one texel read as a flat colour.)
    if (blurTap || (GS_PRIM == 3u && GS_SCALE > 1.0 &&
        max(abs(dx.x), abs(dx.y)) < 0.34 && max(abs(dy.x), abs(dy.y)) < 0.34 &&
        max(abs(dx.x), abs(dx.y)) > 0.01 && max(abs(dy.x), abs(dy.y)) > 0.01))
    {
        vec2 texel = source / GS_SCALE;
        vec2 base = floor(texel);
        vec2 weight = floor((texel - base) * 16.0) / 16.0;
        // Columns and rows: corner 0 and 1 less a quarter texel, then plus a quarter.
        const vec4 parts = vec4(-0.25, 0.75, 0.25, 1.25);
        ivec4 px = ivec4(floor((base.x + parts) * GS_SCALE + vec4(0.5)));
        ivec4 py = ivec4(floor((base.y + parts) * GS_SCALE + vec4(0.5)));
        for (int i = 0; i < 4; i++)
        {
            px[i] = HiResTexel(px[i], ox, texW, wms, minu, maxu);
            py[i] = HiResTexel(py[i], oy, texH, wmt, minv, maxv);
        }
        vec4 smoothSum = vec4(0.0);
        [[unroll]] for (int i = 0; i < 16; i++)
        {
            float wx = (i & 1) != 0 ? weight.x : 1.0 - weight.x, wy = (i & 2) != 0 ? weight.y : 1.0 - weight.y;
            smoothSum += HiResRtFetch(px[(i & 1) | ((i >> 1) & 2)], py[((i >> 1) & 1) | ((i >> 2) & 2)]) * (wx * wy * 0.25);
        }
        return smoothSum;
    }
    // Each destination physical fragment advances by this many source-image
    // pixels along the X/Y texture axis. 1:1 copies have footprint (1,1).
    vec2 footprint = vec2(length(vec2(dx.x, dy.x)), length(vec2(dx.y, dy.y)));
    // The GS specifies the source position for each field. Keep that position:
    // shifting an individual resident-texture read by a whole native row
    // misaligns it with other passes drawing into the same target.
    vec2 reduction = max(footprint - vec2(1.0), vec2(0.0));

    // Minification is performed in physical image pixels. Do not recenter the
    // lookup on native GS texels: a 2:1 copy would then interpolate between
    // native pixel centres, discarding the enhanced subpixel positions drawn
    // into the source target. Preserve the continuous source coordinate and
    // filter only over the physical footprint of the destination fragment:
    // two symmetric samples in each truly minified axis (a 2:1 vertical reduction
    // combines physical source rows rather than skipping every second row), none
    // for a 1:1 copy. The samples go through one call site, summed in the order
    // centre - horiz - vert, - horiz + vert, + horiz - vert, + horiz + vert (pairs:
    // minus, plus), then scaled.
    vec2 radius = reduction * 0.5;
    vec2 horiz = vec2(radius.x, 0.0), vert = vec2(0.0, radius.y);
    int samples = reduction.x < 0.001 && reduction.y < 0.001 ? 1 :
        (radius.x < 0.001 || radius.y < 0.001 ? 2 : 4);
    vec2 pair = radius.x < 0.001 ? vert : horiz;
    vec4 sum = vec4(0.0);
    [[dont_unroll]] for (int i = 0; i < samples; i++)
    {
        vec2 at = samples == 1 ? source :
            (samples == 2 ? (i == 0 ? source - pair : source + pair) :
            ((i < 2 ? source - horiz : source + horiz) + ((i & 1) == 0 ? -vert : vert)));
        sum += HiResFilteredFetch(at, ox, oy, texW, texH, wms, wmt, minu, maxu, minv, maxv);
    }
    return samples == 1 ? sum : sum * (samples == 2 ? 0.5 : 0.25);
}

vec4 SampleDecodedGsTextureLinear(vec2 uvTexel, int texW, int texH)
{
    vec2 fixed16 = uvTexel * 16.0 - vec2(8.0, 8.0);
    int iu = int(floor(fixed16.x));
    int iv = int(floor(fixed16.y));
    int fu = iu & 15;
    int fv = iv & 15;

    uint wms = u_clamp.x & 0xFFFFu;
    uint wmt = u_clamp.x >> 16;

    int x0 = ClampCoord(iu >> 4, texW, wms, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
    int y0 = ClampCoord(iv >> 4, texH, wmt, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);
    int x1 = ClampCoord((iu >> 4) + 1, texW, wms, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
    int y1 = ClampCoord((iv >> 4) + 1, texH, wmt, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);

    vec4 c00 = SafeRtFetch(ivec2(x0, y0) + ivec2(u_texSource.xy));
    vec4 c10 = SafeRtFetch(ivec2(x1, y0) + ivec2(u_texSource.xy));
    vec4 c01 = SafeRtFetch(ivec2(x0, y1) + ivec2(u_texSource.xy));
    vec4 c11 = SafeRtFetch(ivec2(x1, y1) + ivec2(u_texSource.xy));

    float w00 = float((16 - fu) * (16 - fv)) / 256.0;
    float w10 = float(fu * (16 - fv)) / 256.0;
    float w01 = float((16 - fu) * fv) / 256.0;
    float w11 = float(fu * fv) / 256.0;
    return c00 * w00 + c10 * w10 + c01 * w01 + c11 * w11;
}


vec4 ApplyAa1Coverage(vec4 c)
{
    if (u_misc.z == 0u || GS_PRIM != 2u)
        return c;

    float edge = min(v_bary.x, min(v_bary.y, v_bary.z));
    float edgeWidth = max(fwidth(edge), 1e-6);
    float coverage = clamp(edge / edgeWidth + 0.5, 0.0, 1.0);
    uint alpha = uint(floor(clamp(c.a, 0.0, 2.0) * 128.0));
    bool abe = (u_blend2.y & 0x80u) != 0u;
    if (!abe || alpha == 0x80u)
        c.a = coverage;
    return c;
}

// TFX combine in 8-bit alpha units (MODULATE/DECAL/HIGHLIGHT/HIGHLIGHT2 + TCC).
vec4 ApplyGsTfx(vec4 vtx, vec4 tex)
{
    float af = floor(clamp(vtx.a * 128.0, 0.0, 255.0) + 0.0001);
    float at = floor(clamp(tex.a * 128.0, 0.0, 255.0) + 0.0001);
    vec3 vf = floor(clamp(vtx.rgb, 0.0, 1.0) * 255.0 + 0.0001);
    vec3 tf = floor(clamp(tex.rgb, 0.0, 1.0) * 255.0 + 0.0001);
    uint tfx = u_tex1.y;
    bool tcc = u_tex1.x != 0u;

    if (tfx == 1u) // DECAL
        return vec4(tf / 255.0, (tcc ? at : af) / 128.0);

    vec3 mod255 = floor((tf * vf) / 128.0);
    if (tfx == 2u) // HIGHLIGHT
    {
        vec3 rgb255 = clamp(mod255 + vec3(af), 0.0, 255.0);
        float a = tcc ? min(255.0, at + af) : af;
        return vec4(rgb255 / 255.0, a / 128.0);
    }
    if (tfx == 3u) // HIGHLIGHT2
    {
        vec3 rgb255 = clamp(mod255 + vec3(af), 0.0, 255.0);
        return vec4(rgb255 / 255.0, (tcc ? at : af) / 128.0);
    }

    // MODULATE uses GS integer-domain truncation before alpha test/blending.
    float ma = tcc ? min(255.0, floor((af * at) / 128.0)) : af;
    return vec4(clamp(mod255, 0.0, 255.0) / 255.0, ma / 128.0);
}

void main()
{
    vec4 c = v_color;
    // A 16-bit copy under a bit mask, nothing else (ShaderWriteMasks bit 17).
#ifdef GS_TARGET
    const bool bitCopy = false;
#else
    bool bitCopy = (u_depth.w & 0x20000u) != 0u;
#endif
    WriteGsDepth();

#ifndef GS_TARGET
    // SCANMSK: 2 = skip even lines, 3 = skip odd lines (interlaced field draws).
    if (u_misc.x >= 2u)
    {
        uint line = uint(GS_PIXEL_OF(gl_FragCoord.xy).y) & 1u;
        if ((u_misc.x == 2u && line == 0u) || (u_misc.x == 3u && line == 1u))
            discard;
    }
#endif

#ifdef GS_OWN_TEXEL
    // Every fragment samples the pixel it writes (batchOwnPixels): one read of the target
    // inside the critical section is both the texel and the destination.
    ivec2 pix = ivec2(gl_FragCoord.xy);
    bool keep = true;
    beginInvocationInterlockARB();
    vec4 dst = imageLoad(u_target, pix);
    c = ApplyGsTfx(v_color, vec4(dst.rgb, dst.a * (255.0 / 128.0)));
#else
#ifndef GS_TARGET
    if ((u_depth.w & 0x40000u) != 0u)
    {
        // The copy moves whole GS pixels, all by u_texRange.xy: NearestTexelLocal's image pixel,
        // without the coordinates it works out for each fragment.
        vec2 cell = floor((gl_FragCoord.xy - vec2(0.5)) / GS_SCALE + vec2(0.003125));
        vec2 texel = cell + u_texRange.xy;
        precise vec2 moved = fma(u_texRange.xy, vec2(GS_SCALE), floor(gl_FragCoord.xy)) + vec2(0.5);
        precise vec2 low = (texel - vec2(0.003125)) * GS_SCALE;
        precise vec2 high = (texel + vec2(1.0) - vec2(0.003125)) * GS_SCALE;
        ivec2 at = ivec2(floor(moved));
        ivec2 lo = ivec2(ceil(low));
        ivec2 hi = max(lo, ivec2(ceil(high)) - ivec2(1));
        ivec2 sz = textureSize(u_rtTexture, 0);
        c = ExpandResident16Texa(texelFetch(u_rtTexture, clamp(clamp(at, lo, hi), ivec2(0), sz - ivec2(1)), 0));
    }
    else
#endif
    if ((GS_TEX_FLAGS & 1u) != 0u) // textured
    {
        vec2 uvTexel;
        float textureQ = v_stq.z == 0.0 ? 1.0 : v_stq.z;
        if ((GS_TEX_FLAGS & 2u) != 0u) // FST: raw UV texels
            uvTexel = v_uv;
        else
            uvTexel = StqTexel(v_stq, vec2(u_tex0.w & 0xFFFFu, u_tex0.w >> 16));
        // Snapping a sprite's corners preserves GS coverage, but its texture must
        // still advance at every physical fragment. Quantizing texture coordinates
        // back to the native GS sample repeats one low-resolution texel across the
        // enlarged image, discarding the detail internal resolution is meant to keep.
        // Rebuild the continuous UV from the sprite's original (unsnapped) corners.
        if (u_resolution.z != 0.0 && GS_PRIM == 3u)
        {
            float bx = dFdx(v_bary.x), by = dFdy(v_bary.y);
            vec2 slope = vec2(bx != 0.0 ? dFdx(uvTexel.x) / bx : 0.0, by != 0.0 ? dFdy(uvTexel.y) / by : 0.0);
            vec2 g = (gl_FragCoord.xy - vec2(0.5)) / GS_SCALE + vec2(0.003125);
            uvTexel += (g - v_bary.xy) * slope;
        }
        // Bit 256: an 8/4-bit texture whose pages hold a render target -- framebuffer
        // bytes read back as indices (channel extraction, palette color grading). Each
        // GS pixel reads the bytes at its own native sample; the texel pitch is not the
        // pixel pitch there (two T8 texels per CT32 pixel), so sampling every physical
        // fragment reads its neighbour's bytes -- another channel -- across part of the
        // pixel. Evaluate the GS's own sample point, as the GS does.
        // Also every point-sampled sprite mapping texels 1:1 onto GS pixels from a
        // native-resolution source (a decoded texture or GS VRAM, GS_TEX_SCALE 1): the GS
        // copies texel for pixel, and the source holds nothing finer, so each fragment
        // reads the texel the GS reads. Sampled at their own positions, the later fragments
        // of a GS pixel read the next texel -- a half-texel shift, and where a copy moves
        // columns (a half-block swap of 16-bit data) the first texel of another column
        // group: dashes at fractional scales. (A bilinear one keeps its interpolation
        // between native texels: snapping it shows the seams the filter hid.)
        // A rectangle drawn as two triangles is the same copy (text whose coordinates sit at
        // the texel centres showed a sliver of the font's next letter after each one). Only
        // with its corners on whole GS pixels: the sample point of a pixel that a corner cuts
        // lies outside the triangle, on a texel the GS never reads.
        bool oneToOne = false;
        if (GS_SCALE > 1.0 && GS_TEX_SCALE == 1.0)
        {
            vec2 oneDx = dFdx(uvTexel) * GS_SCALE, oneDy = dFdy(uvTexel) * GS_SCALE;
            oneToOne = (GS_PRIM == 3u || (GS_PRIM == 2u && v_bary == vec3(0.0))) && !UseLinearFilter(textureQ) &&
                abs(abs(oneDx.x) - 1.0) < 0.001 && abs(oneDx.y) < 0.001 &&
                abs(abs(oneDy.y) - 1.0) < 0.001 && abs(oneDy.x) < 0.001;
        }
        if ((GS_TEX_FLAGS & 256u) != 0u || oneToOne)
        {
            // From this fragment to its GS pixel's sample point, n + 0.05/16. The vertex stage
            // puts GS position p at fragment coordinate (p - 0.05/16) * GS_SCALE + 0.5
            // (u_rtScale.w; GS_PIXEL_OF is the inverse), so that point is n * GS_SCALE + 0.5.
            // Any less falls in the texel before it wherever the texels meet the pixels.
            vec2 d = vec2(GS_PIXEL_OF(gl_FragCoord.xy)) * GS_SCALE + vec2(0.5) - gl_FragCoord.xy;
            uvTexel += dFdx(uvTexel) * d.x + dFdy(uvTexel) * d.y;
        }
        // Only the texels the rectangle's GS pixels read (as in the fast variant above).
        uvTexel = clamp(uvTexel, u_texRange.xy, u_texRange.zw);
        vec4 tex;
        bool decodedMip = (GS_TEX_FLAGS & 128u) != 0u;
        if (decodedMip || (GS_TEX_FLAGS & 8u) == 0u)
        {
            // Raw GS VRAM (or the decoded mip chain): the single filtered-read site.
            uint mmin = u_rtTex.w;
            bool mipActive = decodedMip || (u_lod.y != 0u && mmin >= 2u && mmin <= 5u);
            tex = SampleGsTextureFiltered(uvTexel, textureQ, mipActive,
                UseLinearFilter(textureQ));
        }
        else
        {
            // Image-sourced texture: a live render target or a cache-decoded GS texture
            // (bit 4), both RGBA8 holding alpha as byte / 255 -- rescaled below to
            // the 0x80 = 1.0 domain. Bits 32 (high-lane CLUT index), 64 (CT24: TEXA alpha)
            // and 512 (CT16 bit 15 through TEXA) build their alpha another way instead.
            int texW = int(u_tex0.w & 0xFFFFu);
            int texH = int(u_tex0.w >> 16);
            bool useLinear = !bitCopy && UseLinearFilter(textureQ);
            if (GS_TEX_SCALE != 1.0)
                tex = SampleTargetHiRes(uvTexel, texW, texH, useLinear);
            else if (useLinear)
            {
                // Decoded GS textures still use GS 12.4 bilinear coordinates and 4-bit
                // interpolation weights. Host sampler filtering does not reproduce this.
                tex = SampleDecodedGsTextureLinear(uvTexel, texW, texH);
            }
            else
            {
                int su = ClampCoord(int(floor(uvTexel.x)), texW, u_clamp.x & 0xFFFFu, u_clamp.y & 0xFFFFu, u_clamp.y >> 16);
                int sv = ClampCoord(int(floor(uvTexel.y)), texH, u_clamp.x >> 16, u_clamp.z & 0xFFFFu, u_clamp.z >> 16);
                ivec2 sourcePix = ivec2(su, sv) + ivec2(u_texSource.xy);
                tex = SafeRtFetch(sourcePix);
            }
            if ((GS_TEX_FLAGS & 32u) != 0u)
            {
                if (GS_TEX_SCALE == 1.0) // else looked up per texel (HiResRtFetch)
                    tex = DecodeLiveHighLane(tex);
            }
            else if ((GS_TEX_FLAGS & 64u) != 0u)
            {
                bool rgbZero = all(equal(tex.rgb, vec3(0.0)));
                tex.a = (u_texa.z != 0u && rgbZero) ? 0.0 : float(u_texa.x) / 128.0;
            }
            else if ((GS_TEX_FLAGS & 512u) == 0u)
                tex.a = tex.a * (255.0 / 128.0);
        }
        // DECAL with the texel's alpha is the texel.
        if (bitCopy)
            c = tex;
        else
            c = ApplyGsTfx(v_color, tex);
    }
#endif

#ifndef GS_TARGET
    c = ApplyAa1Coverage(c);
#endif

    bool afailFragment = false;
    // GS alpha test: integer compare of the 0..255 source alpha against AREF.
    // v_alphaPass selects the AFAIL two-pass role: 0 = single pass (AFAIL=KEEP
    // semantics), 1 = keep passing fragments, 2 = keep failing fragments (the
    // renderer restricts pass-2 writes per AFAIL via write masks/depth-write).
    if (u_test.x != 0u)
    {
        uint a = uint(floor(clamp(c.a, 0.0, 2.0) * 128.0));
        uint aref = u_test.z;
        bool pass;
        switch (u_test.y)
        {
            case 0u: pass = false; break;            // NEVER
            case 1u: pass = true; break;             // ALWAYS
            case 2u: pass = a < aref; break;         // LESS
            case 3u: pass = a <= aref; break;        // LEQUAL
            case 4u: pass = a == aref; break;        // EQUAL
            case 5u: pass = a >= aref; break;        // GEQUAL
            case 6u: pass = a > aref; break;         // GREATER
            default: pass = a != aref; break;        // NOTEQUAL
        }
        uint mode = v_alphaPass & 3u;
#ifdef GS_INTERLOCK
        // Both AFAIL outcomes in one draw: a failing fragment keeps the AFAIL write mask.
        if ((u_depth.w & 512u) != 0u)
            afailFragment = !pass;
        else
#endif
#ifdef GS_OWN_TEXEL
        keep = pass == (mode != 2u);
#else
        if (mode == 0u) { if (!pass) discard; }
        else if (mode == 1u) { if (!pass) discard; }
        else { if (pass) discard; }
#endif
    }

#ifndef GS_OWN_TEXEL
    ivec2 pix = ivec2(gl_FragCoord.xy);
#endif
    bool needDst = (u_blend2.y & 1u) != 0u;
#ifndef GS_OWN_TEXEL
    vec4 dst = vec4(0.0);
#endif
#ifdef GS_INTERLOCK
    // From here to the store, one fragment of this pixel at a time, in primitive order.
    // No discard inside: a rejected fragment only skips its store.
#ifndef GS_OWN_TEXEL
    beginInvocationInterlockARB();
    dst = imageLoad(u_target, pix);
    bool keep = true;
#endif
    // The Z that split batches wrote here and the depth buffer does not hold yet (tagged with
    // their number), tested as the GS tests it -- the fixed-function early test already passed
    // the Z from before them, which every Z they write can only advance from.
    bool batchZWrite = false;
    uint batchNumber = uint(u_resolution.w);
    if ((u_depth.w & 0x1000u) != 0u)
    {
        uvec2 zs = imageLoad(u_batchZ, pix).xy;
        if (zs.y == batchNumber)
        {
            float zc = uintBitsToFloat(zs.x);
            uint zop = (u_depth.w >> 10) & 3u;
            bool zpass = zop == 1u || (zop == 2u && gl_FragCoord.z >= zc) || (zop == 3u && gl_FragCoord.z > zc);
            if (!zpass)
                keep = false;
        }
        batchZWrite = (u_depth.w & (afailFragment ? 0x4000u : 0x2000u)) != 0u;
    }
#else
    if (needDst)
        dst = texelFetch(u_feedback, pix, 0);
#endif

    // DATE: destination alpha MSB gate (DATM selects which state passes).
    if ((u_blend2.y & 0x10u) != 0u)
    {
        uint da = uint(round(clamp(dst.a, 0.0, 1.0) * 255.0));
        bool msb = (da & 0x80u) != 0u;
        bool want = (u_blend2.y & 0x20u) != 0u;
        if (msb != want)
#ifdef GS_INTERLOCK
            keep = false;
#else
            discard;
#endif
    }

    // PS2 fog: Cv = (Cs*FOG + FOGCOL*(255-FOG) + 127) / 255, FOG per vertex.
#ifndef GS_TARGET
    if (u_misc.y != 0u)
        c.rgb = clamp(c.rgb * v_fog + u_fogColor.rgb * (1.0 - v_fog) + vec3(127.0 / (255.0 * 255.0)), 0.0, 1.0);
#endif

    if (bitCopy)
    {
        uint from = PackGs16(uvec4(floor(vec4(clamp(c.rgb, 0.0, 1.0) * 255.0, clamp(c.a * 128.0, 0.0, 255.0)) + 0.0001)));
        uint to = PackGs16(uvec4(round(clamp(dst, vec4(0.0), vec4(1.0)) * 255.0)));
        uint pixel = (from & ~u_blend2.z) | (to & u_blend2.z);
        o_color = vec4((uvec4(pixel, pixel >> 5, pixel >> 10, pixel >> 11) & uvec4(31u, 31u, 31u, 16u)) << 3) / 255.0;
    }
    else
        o_color = FinishGsPixel(c, dst, ivec2(gl_FragCoord.xy));
    // A destination-reading draw drawn with every channel enabled: the channels outside
    // this pass's write mask keep the destination as read.
#ifdef GS_INTERLOCK
    // The destination was read whatever the draw: the write mask always applies here.
    needDst = true;
#endif
    if ((u_depth.w & 256u) != 0u && needDst)
    {
        uint writeMask = ((v_alphaPass & 3u) == 2u || afailFragment) ? (u_depth.w >> 4) & 15u : u_depth.w & 15u;
        o_color = mix(dst, o_color, vec4(notEqual(uvec4(writeMask) & uvec4(1u, 2u, 4u, 8u), uvec4(0u))));
    }
#ifdef GS_INTERLOCK
    if (keep)
    {
        imageStore(u_target, pix, o_color);
        if (batchZWrite)
            imageStore(u_batchZ, pix, uvec4(floatBitsToUint(gl_FragCoord.z), batchNumber, 0u, 0u));
    }
    endInvocationInterlockARB();
#elif defined(GS_DUAL_SOURCE)
    o_color1 = gsBlendSrc1;
#endif
}";


        // The Z that split interlocked batches kept in the batch-depth image, written to the
        // depth buffer: one triangle over the pass, scissored to the batches' bounds. The batch
        // number arrives as the draw's first instance.
        public const string BatchDepthVert = @"#version 450
layout(location = 0) flat out uint v_number;
void main()
{
    v_number = uint(gl_InstanceIndex);
    gl_Position = vec4(gl_VertexIndex == 1 ? 3.0 : -1.0, gl_VertexIndex == 2 ? 3.0 : -1.0, 0.5, 1.0);
}";

        // Read inside the critical section: in the same pixel order as the interlocked draws
        // around it. With a draw outside that order between them, the ones after it were not
        // held behind the ones before it.
        public const string BatchDepthFrag = @"#version 450
#extension GL_ARB_fragment_shader_interlock : require
layout(pixel_interlock_ordered) in;
layout(set = 2, binding = 1, rg32ui) uniform coherent readonly uimage2D u_batchZ;
layout(location = 0) flat in uint v_number;
void main()
{
    beginInvocationInterlockARB();
    uvec2 zs = imageLoad(u_batchZ, ivec2(gl_FragCoord.xy)).xy;
    endInvocationInterlockARB();
    if (zs.y != v_number)
        discard;
    gl_FragDepth = uintBitsToFloat(zs.x);
}";

        // Host->local IMAGE transfer: one invocation per destination pixel; the raw
        // HWREG qword stream is unpacked per PSM exactly like the CPU/DX paths.
        public const string ImageTransferComp = @"#version 450
layout(local_size_x = 64) in;
layout(std430, set = 0, binding = 0) buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) readonly buffer DataBuffer { uint g_data[]; };
layout(push_constant) uniform TransferPush {
    uint p_dstBaseBytes;
    uint p_dstWidthPixels;
    uint p_dstPsm;
    uint p_dstX;
    uint p_dstY;
    uint p_width;
    uint p_height;
    uint p_qwordBase;   // index into g_data in qwords (2 uints each)
    uint p_pixelCount;
    uint p_pixelOffset;
    uint p_sourceBitOffset;
    uint p_bitsPerPixel;
};
" + VramGlsl + VramWriteGlsl + @"

uint QwordLo(uint q) { return g_data[(p_qwordBase + q) * 2u]; }
uint QwordHi(uint q) { return g_data[(p_qwordBase + q) * 2u + 1u]; }

uint LoadQwordBits(uint q, uint bitShift)
{
    uint lo = QwordLo(q);
    uint hi = QwordHi(q);
    if (bitShift == 0u) return lo;
    if (bitShift < 32u) return (lo >> bitShift) | (hi << (32u - bitShift));
    if (bitShift == 32u) return hi;
    return hi >> (bitShift - 32u);
}

uint LoadTransferPixel(uint psm, uint pixelIndex)
{
    if (psm == 0x00u || psm == 0x30u)
    {
        uint q = pixelIndex >> 1;
        return (pixelIndex & 1u) != 0u ? QwordHi(q) : QwordLo(q);
    }
    if (psm == 0x01u || psm == 0x31u) // 24-bit byte-packed
    {
        uint byteOffset = pixelIndex * 3u;
        uint q = byteOffset >> 3;
        uint bit = (byteOffset & 7u) * 8u;
        uint lo = LoadQwordBits(q, bit);
        if (bit > 40u)
            lo |= QwordLo(q + 1u) << (64u - bit);
        return lo & 0x00FFFFFFu;
    }
    if (psm == 0x02u || psm == 0x0Au || psm == 0x32u || psm == 0x3Au)
        return LoadQwordBits(pixelIndex >> 2, (pixelIndex & 3u) * 16u) & 0xFFFFu;
    if (psm == 0x13u || psm == 0x1Bu)
        return LoadQwordBits(pixelIndex >> 3, (pixelIndex & 7u) * 8u) & 0xFFu;
    if (psm == 0x14u || psm == 0x24u || psm == 0x2Cu)
        return LoadQwordBits(pixelIndex >> 4, (pixelIndex & 15u) * 4u) & 0x0Fu;
    return 0u;
}

void main()
{
    uint i = gl_GlobalInvocationID.x;
    if (i >= p_pixelCount)
        return;
    uint px = (p_pixelOffset + i) % p_width;
    uint py = (p_pixelOffset + i) / p_width;
    if (GsWrittenAgain(p_dstWidthPixels, p_dstPsm, px, py, p_width, p_pixelOffset + p_pixelCount))
        return;
    uint sourceBit = p_sourceBitOffset + i * p_bitsPerPixel;
    uint q = sourceBit >> 6;
    uint bit = sourceBit & 63u;
    uint pixel = LoadQwordBits(q, bit);
    if (bit + p_bitsPerPixel > 64u)
        pixel |= QwordLo(q + 1u) << (64u - bit);
    if (p_bitsPerPixel < 32u)
        pixel &= (1u << p_bitsPerPixel) - 1u;
    StoreGsPixel(p_dstBaseBytes, p_dstWidthPixels, p_dstPsm, p_dstX + px, p_dstY + py, pixel);
}";

        // Several IMAGE transfers in one dispatch: the commands of an upload run that write
        // disjoint GS blocks (no barrier owed between them), each a table entry in the
        // storage ring -- the 12 TransferPush words, then the entry's first workgroup.
        // Every workgroup belongs to one command (each starts on a workgroup), finds it,
        // and runs ImageTransferComp's body unchanged with that command's values.
        public const string ImageTransferMultiComp = @"#version 450
layout(local_size_x = 64) in;
layout(std430, set = 0, binding = 0) buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) readonly buffer DataBuffer { uint g_data[]; };
layout(push_constant) uniform TransferMultiPush {
    uint p_tableBase;   // index into g_data in uints
    uint p_count;
};
uint p_dstBaseBytes;
uint p_dstWidthPixels;
uint p_dstPsm;
uint p_dstX;
uint p_dstY;
uint p_width;
uint p_height;
uint p_qwordBase;
uint p_pixelCount;
uint p_pixelOffset;
uint p_sourceBitOffset;
uint p_bitsPerPixel;
" + VramGlsl + VramWriteGlsl + @"

uint QwordLo(uint q) { return g_data[(p_qwordBase + q) * 2u]; }
uint QwordHi(uint q) { return g_data[(p_qwordBase + q) * 2u + 1u]; }

uint LoadQwordBits(uint q, uint bitShift)
{
    uint lo = QwordLo(q);
    uint hi = QwordHi(q);
    if (bitShift == 0u) return lo;
    if (bitShift < 32u) return (lo >> bitShift) | (hi << (32u - bitShift));
    if (bitShift == 32u) return hi;
    return hi >> (bitShift - 32u);
}

void main()
{
    uint group = gl_WorkGroupID.x;
    uint k = 0u;
    while (k + 1u < p_count && g_data[p_tableBase + (k + 1u) * 13u + 12u] <= group)
        k++;
    uint e = p_tableBase + k * 13u;
    p_dstBaseBytes = g_data[e];
    p_dstWidthPixels = g_data[e + 1u];
    p_dstPsm = g_data[e + 2u];
    p_dstX = g_data[e + 3u];
    p_dstY = g_data[e + 4u];
    p_width = g_data[e + 5u];
    p_height = g_data[e + 6u];
    p_qwordBase = g_data[e + 7u];
    p_pixelCount = g_data[e + 8u];
    p_pixelOffset = g_data[e + 9u];
    p_sourceBitOffset = g_data[e + 10u];
    p_bitsPerPixel = g_data[e + 11u];
    uint i = (group - g_data[e + 12u]) * 64u + gl_LocalInvocationID.x;
    if (i >= p_pixelCount)
        return;
    uint px = (p_pixelOffset + i) % p_width;
    uint py = (p_pixelOffset + i) / p_width;
    if (GsWrittenAgain(p_dstWidthPixels, p_dstPsm, px, py, p_width, p_pixelOffset + p_pixelCount))
        return;
    uint sourceBit = p_sourceBitOffset + i * p_bitsPerPixel;
    uint q = sourceBit >> 6;
    uint bit = sourceBit & 63u;
    uint pixel = LoadQwordBits(q, bit);
    if (bit + p_bitsPerPixel > 64u)
        pixel |= QwordLo(q + 1u) << (64u - bit);
    if (p_bitsPerPixel < 32u)
        pixel &= (1u << p_bitsPerPixel) - 1u;
    StoreGsPixel(p_dstBaseBytes, p_dstWidthPixels, p_dstPsm, p_dstX + px, p_dstY + py, pixel);
}";

        // GS local->host (TRXDIR=1): the GS serializes the source rectangle into the FIFO as a
        // packed stream -- native PSM bit width, LSB-first within each 32-bit word, row-major
        // from (SSAX,SSAY) -- the exact mirror of the host->local IMAGE stream above. One
        // invocation per stream word gathers the 1..8 pixels whose bits land in it (24-bit
        // pixels straddle words). The stream buffer is host-visible; the EE DMA drains it.
        public const string ImageDownloadComp = @"#version 450
layout(local_size_x = 64) in;
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) writeonly buffer StreamBuffer { uint g_stream[]; };
layout(push_constant) uniform DownloadPush {
    uint p_srcBaseBytes;
    uint p_srcWidthPixels;
    uint p_srcPsm;
    uint p_srcX;
    uint p_srcY;
    uint p_width;
    uint p_pixelCount;
    uint p_wordCount;
    uint p_bitsPerPixel;
};
" + VramGlsl + @"

void main()
{
    uint w = gl_GlobalInvocationID.x;
    if (w >= p_wordCount)
        return;
    uint b = p_bitsPerPixel;
    uint bitStart = w * 32u;
    uint first = bitStart / b;
    uint last = (bitStart + 31u) / b;
    uint word = 0u;
    for (uint p = first; p <= last && p < p_pixelCount; p++)
    {
        uint px = (p_srcX + p % p_width) & 0x7FFu;
        uint py = (p_srcY + p / p_width) & 0x7FFu;
        uint v = LoadRawGsPixel(p_srcBaseBytes, p_srcWidthPixels, p_srcPsm, px, py);
        if (b < 32u)
            v &= (1u << b) - 1u;
        int shift = int(p * b) - int(bitStart);
        word |= shift >= 0 ? (v << uint(shift)) : (v >> uint(-shift));
    }
    g_stream[w] = word;
}";

        // Direct host->local IMAGE import into an exact resident color target.
        // The transfer qword stream is linear host data; do not round-trip the just-uploaded
        // frame through swizzled GS VRAM merely to reconstruct the same target.
        public const string RawImageImportFrag = @"#version 450
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) readonly buffer DataBuffer { uint g_data[]; };
layout(push_constant) uniform RawImageImportPush {
    uint p_dstX;
    uint p_dstY;
    uint p_width;
    uint p_height;
    uint p_psm;
    uint p_qwordBase;
    uint p_targetWidth;
    uint p_targetHeight;
    float p_scale;
};
#define GS_SCALE p_scale
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
layout(location = 0) out vec4 o_color;

uint QwordLo(uint q) { return g_data[(p_qwordBase + q) * 2u]; }
uint QwordHi(uint q) { return g_data[(p_qwordBase + q) * 2u + 1u]; }

uint LoadQwordBits(uint q, uint bitShift)
{
    uint lo = QwordLo(q);
    uint hi = QwordHi(q);
    if (bitShift == 0u) return lo;
    if (bitShift < 32u) return (lo >> bitShift) | (hi << (32u - bitShift));
    if (bitShift == 32u) return hi;
    return hi >> (bitShift - 32u);
}

uint LoadTransferPixel(uint psm, uint pixelIndex)
{
    if (psm == 0x00u || psm == 0x30u)
    {
        uint q = pixelIndex >> 1;
        return (pixelIndex & 1u) != 0u ? QwordHi(q) : QwordLo(q);
    }
    if (psm == 0x01u || psm == 0x31u)
    {
        uint byteOffset = pixelIndex * 3u;
        uint q = byteOffset >> 3;
        uint bit = (byteOffset & 7u) * 8u;
        uint lo = LoadQwordBits(q, bit);
        if (bit > 40u)
            lo |= QwordLo(q + 1u) << (64u - bit);
        return lo & 0x00FFFFFFu;
    }
    if (psm == 0x02u || psm == 0x0Au || psm == 0x32u || psm == 0x3Au)
        return LoadQwordBits(pixelIndex >> 2, (pixelIndex & 3u) * 16u) & 0xFFFFu;
    return 0u;
}

void main()
{
    ivec2 dst = GS_PIXEL_OF(gl_FragCoord.xy);
    int lx = dst.x - int(p_dstX);
    int ly = dst.y - int(p_dstY);
    if (lx < 0 || ly < 0 || uint(lx) >= p_width || uint(ly) >= p_height)
        discard;

    uint p = LoadTransferPixel(p_psm, uint(ly) * p_width + uint(lx));
    if ((p_psm & 0xFu) == 0x02u || (p_psm & 0xFu) == 0x0Au)
    {
        uint a = ((p & 0x8000u) != 0u) ? 0x80u : 0u;
        p = ((p & 0x1Fu) << 3) | (((p >> 5) & 0x1Fu) << 11) |
            (((p >> 10) & 0x1Fu) << 19) | (a << 24);
    }
    o_color = vec4(
        float(p & 0xFFu) / 255.0,
        float((p >> 8) & 0xFFu) / 255.0,
        float((p >> 16) & 0xFFu) / 255.0,
        float((p >> 24) & 0xFFu) / 255.0);
}";

        public const string RtResolveComp = @"#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, set = 0, binding = 0) buffer VramBuffer { uint g_vram[]; };
layout(set = 0, binding = 1) uniform sampler2D u_source;
layout(push_constant) uniform ResolvePush {
    uint p_baseBytes;
    uint p_widthPixels;
    uint p_psm;
    uint p_x;
    uint p_y;
    uint p_width;
    uint p_height;
    float p_scale;
    uint p_channels;
};
#define GS_SCALE p_scale
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
" + VramGlsl + VramWriteGlsl + @"

void main()
{
    uvec2 local = gl_GlobalInvocationID.xy;
    if (local.x >= p_width || local.y >= p_height ||
        GsWrittenAgain(p_widthPixels, p_psm, local.x, local.y, p_width, p_width * p_height))
        return;
    uvec2 xy = uvec2(p_x, p_y) + local;
    vec4 c = texelFetch(u_source, GS_NATIVE_SAMPLE(xy), 0);
    uint r = uint(round(clamp(c.r, 0.0, 1.0) * 255.0));
    uint g = uint(round(clamp(c.g, 0.0, 1.0) * 255.0));
    uint b = uint(round(clamp(c.b, 0.0, 1.0) * 255.0));
    uint a = uint(round(clamp(c.a, 0.0, 1.0) * 255.0));
    uint pixel;
    if ((p_psm & 0xFu) == 0x02u || (p_psm & 0xFu) == 0x0Au)
        pixel = (r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10) | ((a & 0x80u) << 8);
    else
        pixel = r | (g << 8) | (b << 16) | (a << 24);
    if (p_psm == 0x00u || p_psm == 0x01u)
    {
        uint lanes = p_channels & (p_psm == 0x01u ? 7u : 15u);
        uint mask = ((lanes & 1u) != 0u ? 0x000000FFu : 0u) |
                    ((lanes & 2u) != 0u ? 0x0000FF00u : 0u) |
                    ((lanes & 4u) != 0u ? 0x00FF0000u : 0u) |
                    ((lanes & 8u) != 0u ? 0xFF000000u : 0u);
        uint bp = (p_baseBytes >> 8) & 0x3FFFu;
        uint bw = max(1u, p_widthPixels >> 6);
        uint addr = PixelAddress32Ex(int(xy.x), int(xy.y), bp, bw, false);
        if (mask == 0xFFFFFFFFu)
            VramStore(addr, pixel);
        else if (mask != 0u)
            VramStoreMasked(addr, ~mask, pixel & mask);
        return;
    }
    StoreGsPixel(p_baseBytes, p_widthPixels, p_psm, xy.x, xy.y, pixel);
}";

        // Resolves a live Vulkan depth target back into the GS Z page layout.
        // This is demand-driven: fixed-function depth remains resident and fast until a
        // texture/local-memory consumer actually reads the overlapping GS pages.
        public const string DepthResolveComp = @"#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, set = 0, binding = 0) buffer VramBuffer { uint g_vram[]; };
layout(set = 0, binding = 1) uniform sampler2D u_source;
layout(push_constant) uniform ResolvePush {
    uint p_baseBytes;
    uint p_widthPixels;
    uint p_psm;
    uint p_x;
    uint p_y;
    uint p_width;
    uint p_height;
    float p_scale;
    uint p_channels;
};
#define GS_SCALE p_scale
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
" + VramGlsl + VramWriteGlsl + @"

uint QuantizeGsDepth(float z, uint psm)
{
    float zd = clamp(z, 0.0, 1.0);
    if (psm == 0x31u)
        return uint(round(zd * 16777215.0)) & 0x00FFFFFFu;
    if (psm == 0x32u || psm == 0x3Au)
        return uint(round(zd * 65535.0)) & 0x0000FFFFu;
    // D32_SFLOAT already carries the host representation of GS Z. Convert it back
    // to the full unsigned GS range on the demand-driven local-memory resolve path.
    return uint(round(zd * 4294967040.0));
}

void main()
{
    uvec2 local = gl_GlobalInvocationID.xy;
    if (local.x >= p_width || local.y >= p_height ||
        GsWrittenAgain(p_widthPixels, p_psm, local.x, local.y, p_width, p_width * p_height))
        return;

    uvec2 xy = uvec2(p_x, p_y) + local;
    float z = texelFetch(u_source, GS_NATIVE_SAMPLE(xy), 0).r;
    StoreGsPixel(p_baseBytes, p_widthPixels, p_psm, xy.x, xy.y, QuantizeGsDepth(z, p_psm));
}";

        public const string VramImportFrag = @"#version 450
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(push_constant) uniform ImportPush {
    uint p_baseBytes;
    uint p_widthPixels;
    uint p_psm;
    int p_sourceX;
    int p_sourceY;
    float p_scale;
};
#define GS_SCALE p_scale
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
layout(location = 0) out vec4 o_color;
" + VramGlsl + @"

void main()
{
    ivec2 dst = GS_PIXEL_OF(gl_FragCoord.xy);
    ivec2 src = dst + ivec2(p_sourceX, p_sourceY);
    uint sx = uint(max(src.x, 0));
    uint sy = uint(max(src.y, 0));
    // Import the containing framebuffer pixel, not a zero-extended transfer
    // value. Masked writes have already preserved the other lanes in VRAM.
    uint readPsm = p_psm == 0x01u || p_psm == 0x1Bu || p_psm == 0x24u || p_psm == 0x2Cu ? 0u :
        p_psm == 0x31u ? 0x30u : p_psm;
    uint p = LoadRawGsPixel(p_baseBytes, p_widthPixels, readPsm, sx, sy);
    if ((p_psm & 0xFu) == 0x02u || (p_psm & 0xFu) == 0x0Au)
    {
        uint a = ((p & 0x8000u) != 0u) ? 0x80u : 0u;
        p = ((p & 0x1Fu) << 3) | (((p >> 5) & 0x1Fu) << 11) | (((p >> 10) & 0x1Fu) << 19) | (a << 24);
    }
    o_color = vec4(
        float(p & 0xFFu) / 255.0,
        float((p >> 8) & 0xFFu) / 255.0,
        float((p >> 16) & 0xFFu) / 255.0,
        float((p >> 24) & 0xFFu) / 255.0);
}";

        // Imports GS local-memory Z into a resident depth attachment. The source PSM
        // remains the original writer's interpretation; physical block translation
        // supplies an independent source origin for color<->depth and pitch aliases.
        public const string VramDepthImportFrag = @"#version 450
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(push_constant) uniform ImportPush {
    uint p_baseBytes;
    uint p_widthPixels;
    uint p_psm;
    int p_sourceX;
    int p_sourceY;
    float p_scale;
};
#define GS_SCALE p_scale
// Image pixel px samples GS position px/GS_SCALE + 0.05/16 (at scale 1 the native sample
// point). GS_PIXEL_OF: the GS pixel an image pixel (its gl_FragCoord) belongs to.
// GS_NATIVE_SAMPLE: first physical fragment belonging to a GS pixel (x + 0.05/16).
// The same origin is used by GS_PIXEL_OF during rendering; using the midpoint here
// samples a different enhanced-resolution subpixel when resolving or reading bytes.
#define GS_PIXEL_OF(fc) ivec2(floor(((fc) - vec2(0.5)) / GS_SCALE + vec2(0.003125)))
#define GS_NATIVE_SAMPLE(p) ivec2(ceil((vec2(p) - vec2(0.003125)) * GS_SCALE))
" + VramGlsl + @"

void main()
{
    ivec2 dst = GS_PIXEL_OF(gl_FragCoord.xy);
    ivec2 src = dst + ivec2(p_sourceX, p_sourceY);
    uint sx = uint(max(src.x, 0));
    uint sy = uint(max(src.y, 0));
    uint p = LoadRawGsPixel(p_baseBytes, p_widthPixels, p_psm, sx, sy);

    float z;
    if (p_psm == 0x31u || p_psm == 0x01u)
        z = float(p & 0x00FFFFFFu) / 16777215.0;
    else if (p_psm == 0x32u || p_psm == 0x3Au || p_psm == 0x02u || p_psm == 0x0Au)
        z = float(p & 0x0000FFFFu) / 65535.0;
    else
        z = float(p) / 4294967040.0;

    gl_FragDepth = clamp(z, 0.0, 1.0);
}";

        // GS internal CLUT load. TEX0.CLD schedules this at register-write time.
        // The shader snapshots raw palette words into the internal 512-entry CLUT buffer;
        // TEXA expansion remains a sample-time operation for 16-bit palette formats.
        public const string ClutLoadComp = @"#version 450
layout(local_size_x = 64) in;
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) buffer ClutBuffer { uint g_clut[]; };
layout(push_constant) uniform ClutLoadPush {
    uint p_cbp;
    uint p_cpsm;
    uint p_psm;
    uint p_csa;
    uint p_csm;
    uint p_clutCbw;
    uint p_clutCouCov;
    uint p_count;
};
" + VramGlsl + @"

void StoreClut32(uint dst, uint value)
{
    g_clut[dst & 0x3FFu] = value & 0xFFFFu;
    g_clut[(dst + 256u) & 0x3FFu] = value >> 16;
}

void main()
{
    uint i = gl_GlobalInvocationID.x;
    if (i >= p_count)
        return;

    bool indexed4 = (p_psm == 0x14u || p_psm == 0x24u || p_psm == 0x2Cu);
    bool clut16 = (p_cpsm == 0x02u || p_cpsm == 0x0Au);
    bool clut32 = (p_cpsm == 0x00u || p_cpsm == 0x01u);
    if (!clut16 && !clut32)
        return;

    uint csaMask = clut16 ? 0x1Fu : 0x0Fu;
    uint csa = p_csa & csaMask;
    uint sourceEntry;
    uint dst;
    int x;
    int y;
    uint bw;

    if (p_csm == 0u)
    {
        if (indexed4)
        {
            // CSM1 I4: source starts at CBP; CSA selects the internal CLUT bank.
            sourceEntry = i;
            dst = (csa << 4) + i;
        }
        else if (clut32)
        {
            // CSM1 T32/I8 updates banks CSA..15. Only the VRAM source is permuted.
            uint internalEntry = (csa << 4) + i;
            sourceEntry =
                (internalEntry & 0xE7u) |
                ((internalEntry & 0x08u) << 1) |
                ((internalEntry & 0x10u) >> 1);
            dst = internalEntry;
        }
        else
        {
            // CSM1 T16/I8: source starts at CBP. Canonicalize the CSM1 permutation.
            sourceEntry =
                (i & 0xE7u) |
                ((i & 0x08u) << 1) |
                ((i & 0x10u) >> 1);
            dst = (csa << 4) + i;
        }

        uint width = indexed4 ? 8u : 16u;
        x = int(sourceEntry % width);
        y = int(sourceEntry / width);
        bw = 1u;
    }
    else
    {
        // CSM2 reads from TEXCLUT coordinates; CSA is destination/internal offset.
        sourceEntry = i;
        dst = (csa << 4) + i;
        uint width = p_clutCbw == 0u ? 256u : p_clutCbw;
        uint cou = p_clutCouCov & 0xFFFFu;
        uint cov = p_clutCouCov >> 16;
        x = int(cou + sourceEntry);
        y = int(cov);
        bw = max(1u, width >> 6);
    }

    if (clut16)
    {
        uint raw16 = Read16(PixelAddress16Ex(x, y, p_cbp, bw, p_cpsm == 0x0Au, false));
        g_clut[dst & 0x3FFu] = raw16;
    }
    else
    {
        uint raw32 = VramLoad(PixelAddress32Ex(x, y, p_cbp, bw, false));
        StoreClut32(dst, raw32);
    }
}
";

        public const string TextureDecodeComp = @"#version 450
layout(local_size_x = 8, local_size_y = 8) in;
layout(std430, set = 0, binding = 0) readonly buffer VramBuffer { uint g_vram[]; };
layout(rgba8, set = 0, binding = 1) uniform writeonly image2D o_decoded;
layout(std430, set = 0, binding = 2) readonly buffer ClutBuffer { uint g_clut[]; };
layout(push_constant) uniform DecodePush {
    uint p_tbp;
    uint p_tbw;
    uint p_psm;
    uint p_width;
    uint p_height;
    uint p_cbp;
    uint p_cpsm;
    uint p_csa;
    uint p_csm;
    uint p_clutCbw;
    uint p_clutCouCov;
    uint p_ta0;
    uint p_ta1;
    uint p_aem;
    uint p_destY;
    uint p_originX;  // decoded sub-rectangle origin; p_width/p_height are its size
    uint p_originY;
    uint p_destX;    // added to the texel X when storing (minus the image's window origin)
};
" + VramGlsl + ClutAddressGlsl + @"

uint DecodeExpand16(uint p)
{
    uint a = ((p & 0x8000u) != 0u) ? p_ta1 : (((p_aem == 0u) || p != 0u) ? p_ta0 : 0u);
    uint r = (p & 0x1Fu) << 3;
    uint g = ((p >> 5) & 0x1Fu) << 3;
    uint b = ((p >> 10) & 0x1Fu) << 3;
    return r | (g << 8) | (b << 16) | (a << 24);
}

uint DecodeExpand24(uint p)
{
    uint a = ((p_aem == 0u) || ((p & 0x00FFFFFFu) != 0u)) ? p_ta0 : 0u;
    return (p & 0x00FFFFFFu) | (a << 24);
}

uint DecodeReadClut(uint idx)
{
    bool clut16 = (p_cpsm == 0x02u || p_cpsm == 0x0Au);
    uint entry = ClutReadEntry(idx, p_psm, p_cpsm, p_csa);

    uint lo = g_clut[entry & 0x3FFu] & 0xFFFFu;
    if (clut16)
        return DecodeExpand16(lo);

    uint hi = g_clut[(entry + 256u) & 0x3FFu] & 0xFFFFu;
    uint p = lo | (hi << 16);
    // A PSMCT24 palette is read like PSMCT32: its entries keep their own alpha, TEXA is not used.
    return p;
}

void main()
{
    uvec2 xy = gl_GlobalInvocationID.xy;
    if (xy.x >= p_width || xy.y >= p_height)
        return;
    xy += uvec2(p_originX, p_originY);
    int u = int(xy.x);
    int v = int(xy.y);
    uint p;
    if (p_psm == 0x13u)
        p = DecodeReadClut(Read8(PixelAddress8(u, v, p_tbp, p_tbw)));
    else if (p_psm == 0x14u)
        p = DecodeReadClut(Read4(PixelAddress4(u, v, p_tbp, p_tbw)));
    else if (p_psm == 0x1Bu)
        p = DecodeReadClut((VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, false)) >> 24) & 0xFFu);
    else if (p_psm == 0x24u || p_psm == 0x2Cu)
    {
        uint word = VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, false));
        p = DecodeReadClut((p_psm == 0x24u) ? ((word >> 24) & 0x0Fu) : ((word >> 28) & 0x0Fu));
    }
    else if (p_psm == 0x02u || p_psm == 0x0Au)
        p = DecodeExpand16(Read16(PixelAddress16Ex(u, v, p_tbp, p_tbw, p_psm == 0x0Au, false)));
    else if (p_psm == 0x32u || p_psm == 0x3Au)
        p = DecodeExpand16(Read16(PixelAddress16Ex(u, v, p_tbp, p_tbw, p_psm == 0x3Au, true)));
    else if (p_psm == 0x01u)
        p = DecodeExpand24(VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, false)));
    else if (p_psm == 0x31u)
        p = DecodeExpand24(VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, true)));
    else if (p_psm == 0x30u)
        p = VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, true));
    else
        p = VramLoad(PixelAddress32Ex(u, v, p_tbp, p_tbw, false));

    vec4 c = vec4(
        float(p & 0xFFu) / 255.0,
        float((p >> 8) & 0xFFu) / 255.0,
        float((p >> 16) & 0xFFu) / 255.0,
        float((p >> 24) & 0xFFu) / 255.0);
    imageStore(o_decoded, ivec2(xy.x + p_destX, xy.y + p_destY), c);
}";

        // Local-to-local VRAM copy, two dispatches with a staging region so overlapping
        // source/destination cannot race (the GS reverse-direction flags exist for the
        // same reason on the serial path and become unnecessary here).
        public const string LocalToLocalComp = @"#version 450
layout(local_size_x = 64) in;
layout(std430, set = 0, binding = 0) buffer VramBuffer { uint g_vram[]; };
layout(std430, set = 0, binding = 1) buffer DataBuffer { uint g_data[]; };
layout(push_constant) uniform CopyPush {
    uint p_srcBaseBytes;
    uint p_srcWidthPixels;
    uint p_srcPsm;
    uint p_srcX;
    uint p_srcY;
    uint p_dstBaseBytes;
    uint p_dstWidthPixels;
    uint p_dstPsm;
    uint p_dstX;
    uint p_dstY;
    uint p_width;
    uint p_height;
    uint p_stagingBase;  // uint index into g_data
    uint p_pass;         // 0 = read source into staging, 1 = write staging to dest
    uint p_dirXReverse;
    uint p_dirYReverse;
};
" + VramGlsl + VramWriteGlsl + @"

void main()
{
    uint i = gl_GlobalInvocationID.x;
    if (i >= p_width * p_height)
        return;
    uint px = i % p_width;
    uint py = i / p_width;
    if (p_dirXReverse != 0u)
        px = p_width - 1u - px;
    if (p_dirYReverse != 0u)
        py = p_height - 1u - py;
    if (p_pass == 0u)
        g_data[p_stagingBase + i] = LoadRawGsPixel(p_srcBaseBytes, p_srcWidthPixels, p_srcPsm, p_srcX + px, p_srcY + py);
    else
    {
        // Of two pixels of this copy with one address the later one stays (GsWrittenAgain):
        // the rows run upwards when p_dirYReverse is set.
        uint pitch, rows;
        GsPageRow(p_dstWidthPixels, p_dstPsm, pitch, rows);
        if (p_dirYReverse == 0u ? px >= pitch && py + rows < p_height : px + pitch < p_width && py >= rows)
            return;
        StoreGsPixel(p_dstBaseBytes, p_dstWidthPixels, p_dstPsm, p_dstX + px, p_dstY + py, g_data[p_stagingBase + i]);
    }
}";

        // Copies a resident GS color page between views of the same physical GS memory.
        // The two Vulkan images can have different GS pitches and fractional host scales.
        public const string GpuPageCopyFrag = @"#version 450
layout(set = 0, binding = 0) uniform sampler2D u_source;
layout(push_constant) uniform CopyPush {
    vec4 p_origin; // destination GS xy, source GS xy
    vec4 p_image;  // internal scale, source image physical width/height
};
layout(location = 0) out vec4 o_color;
void main()
{
    // Each GS page starts on a separately rounded host-pixel boundary.
    // Translating by (sourceGS - destGS) * scale alone can miss the first
    // physical texel of a page when that scale is fractional (e.g. 720p).
    // Map the complete page spans, keeping their endpoints exact.
    vec2 pageSize = vec2(64.0, 32.0);
    vec2 epsilon = vec2(0.05 / 16.0);
    vec2 destStart = ceil((p_origin.xy - epsilon) * p_image.x);
    vec2 destEnd = ceil((p_origin.xy + pageSize - epsilon) * p_image.x);
    vec2 sourceStart = ceil((p_origin.zw - epsilon) * p_image.x);
    vec2 sourceEnd = ceil((p_origin.zw + pageSize - epsilon) * p_image.x);
    vec2 u = (gl_FragCoord.xy - destStart) / max(destEnd - destStart, vec2(1.0));
    ivec2 pixel = ivec2(floor(sourceStart + u * (sourceEnd - sourceStart)));
    pixel = clamp(pixel, ivec2(sourceStart), ivec2(sourceEnd) - ivec2(1));
    pixel = clamp(pixel, ivec2(0), ivec2(p_image.yz) - ivec2(1));
    o_color = texelFetch(u_source, pixel, 0);
}";

        // A resident Z image as the colour image a Z-format texture read samples, pixel for
        // pixel at the internal resolution (p_image.w = the Z format). The bytes are the ones
        // DepthResolveComp stores, laid out as a colour target of that format holds them.
        public const string DepthToColorFrag = @"#version 450
layout(set = 0, binding = 0) uniform sampler2D u_source;
layout(push_constant) uniform CopyPush {
    vec4 p_origin;
    vec4 p_image;
};
layout(location = 0) out vec4 o_color;
void main()
{
    float z = clamp(texelFetch(u_source, ivec2(gl_FragCoord.xy), 0).r, 0.0, 1.0);
    uint psm = uint(p_image.w + 0.5);
    uint p;
    if (psm == 0x32u || psm == 0x3Au)
    {
        uint h = uint(round(z * 65535.0)) & 0xFFFFu;
        p = ((h & 31u) << 3) | (((h >> 5) & 31u) << 11) | (((h >> 10) & 31u) << 19) | ((h & 0x8000u) << 16);
    }
    else if (psm == 0x31u)
        p = uint(round(z * 16777215.0)) & 0x00FFFFFFu;
    else
        p = uint(round(z * 4294967040.0));
    o_color = vec4(uvec4(p, p >> 8, p >> 16, p >> 24) & uvec4(255u)) / 255.0;
}";

        // The reverse: a colour target drawn in a Z format, over the pages of the Z image of
        // that format, base and pitch, becomes that image's depth at the internal resolution.
        // Values convert as VramDepthImportFrag converts the same bytes from GS memory.
        public const string ColorToDepthFrag = @"#version 450
layout(set = 0, binding = 0) uniform sampler2D u_source;
layout(push_constant) uniform CopyPush {
    vec4 p_origin;
    vec4 p_image;
};
void main()
{
    uvec4 c = uvec4(round(texelFetch(u_source, ivec2(gl_FragCoord.xy), 0) * 255.0));
    uint psm = uint(p_image.w + 0.5);
    float z;
    if (psm == 0x32u || psm == 0x3Au)
        z = float((c.r >> 3) | ((c.g >> 3) << 5) | ((c.b >> 3) << 10) | ((c.a & 128u) << 8)) / 65535.0;
    else if (psm == 0x31u)
        z = float(c.r | (c.g << 8) | (c.b << 16)) / 16777215.0;
    else
        z = float(c.r | (c.g << 8) | (c.b << 16) | (c.a << 24)) / 4294967040.0;
    gl_FragDepth = clamp(z, 0.0, 1.0);
}";

        // GPU conversion between the CT32 and CT16/CT16S views of the same GS pages at
        // the internal resolution (the native-VRAM round trip it replaces lost every
        // enhanced pixel). One destination page per draw. p_image.w = mode:
        //   0/1: CT32 destination from a CT16/CT16S source (both halfwords of each pixel)
        //   2/3: CT16/CT16S destination from a CT32 source (one halfword of each pixel)
        // Each destination fragment reads the source fragment at the same position inside
        // the corresponding GS pixel, so sub-pixel detail moves with its GS pixel.
        // Target encoding: CT32 r,g,b,a = byte/255; CT16 5-bit fields << 3 over 255 and
        // bit 15 as alpha 0x80 (128/255).
        public static string ViewConvertFrag => @"#version 450
layout(set = 0, binding = 0) uniform sampler2D u_source;
layout(push_constant) uniform CopyPush {
    vec4 p_origin; // destination page GS xy, source page GS xy
    vec4 p_image;  // internal scale, source physical width/height, mode
};
layout(location = 0) out vec4 o_color;
" + GSVram.ViewConvertGlslTables() + @"
const float EPS = 0.003125;
ivec2 SourcePixel(vec2 sourceGs, vec2 frac, float s)
{
    // The source fragment at the same position inside its GS pixel, kept inside it.
    float lo0 = ceil((sourceGs.x - EPS) * s), hi0 = ceil((sourceGs.x + 1.0 - EPS) * s) - 1.0;
    float lo1 = ceil((sourceGs.y - EPS) * s), hi1 = ceil((sourceGs.y + 1.0 - EPS) * s) - 1.0;
    vec2 p = floor((sourceGs + frac - vec2(EPS)) * s + vec2(0.5));
    p = clamp(p, vec2(lo0, lo1), vec2(max(lo0, hi0), max(lo1, hi1)));
    return clamp(ivec2(p), ivec2(0), ivec2(p_image.yz) - ivec2(1));
}
uint Halfword(vec4 c)
{
    uint r = uint(round(clamp(c.r, 0.0, 1.0) * 255.0));
    uint g = uint(round(clamp(c.g, 0.0, 1.0) * 255.0));
    uint b = uint(round(clamp(c.b, 0.0, 1.0) * 255.0));
    uint a = uint(round(clamp(c.a, 0.0, 1.0) * 255.0));
    return (r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10) | ((a & 0x80u) << 8);
}
void main()
{
    float s = p_image.x;
    uint mode = uint(p_image.w + 0.5);
    vec2 q = (gl_FragCoord.xy - vec2(0.5)) / s + vec2(EPS);
    vec2 gpx = floor(q);
    vec2 frac = q - gpx;
    ivec2 local = ivec2(gpx - p_origin.xy);
    if (mode <= 1u)
    {
        int X = local.x, Y = local.y;
        if (X < 0 || Y < 0 || X >= 64 || Y >= 32) discard;
        uint w = B32[(Y >> 3) * 8 + (X >> 3)] * 64u + C32[(Y & 7) * 8 + (X & 7)];
        uint half16[2];
        for (int h = 0; h < 2; h++)
        {
            uint hw = w * 2u + uint(h);
            uint bl = mode == 1u ? IB16S[hw >> 7] : IB16[hw >> 7];
            uint co = IC16[hw & 127u];
            vec2 src = p_origin.zw + vec2(float((bl & 255u) * 16u + (co & 255u)), float((bl >> 8) * 8u + (co >> 8)));
            half16[h] = Halfword(texelFetch(u_source, SourcePixel(src, frac, s), 0));
        }
        o_color = vec4(float(half16[0] & 0xFFu) / 255.0, float(half16[0] >> 8) / 255.0,
                       float(half16[1] & 0xFFu) / 255.0, float(half16[1] >> 8) / 255.0);
    }
    else
    {
        int x = local.x, y = local.y;
        if (x < 0 || y < 0 || x >= 64 || y >= 64) discard;
        uint bi = mode == 3u ? B16S[(y >> 3) * 4 + (x >> 4)] : B16[(y >> 3) * 4 + (x >> 4)];
        uint hw = bi * 128u + C16[(y & 7) * 16 + (x & 15)];
        uint w = hw >> 1;
        uint bl = IB32[w >> 6];
        uint co = IC32[w & 63u];
        vec2 src = p_origin.zw + vec2(float((bl & 255u) * 8u + (co & 255u)), float((bl >> 8) * 8u + (co >> 8)));
        vec4 c = texelFetch(u_source, SourcePixel(src, frac, s), 0);
        uint r = uint(round(clamp(c.r, 0.0, 1.0) * 255.0));
        uint g = uint(round(clamp(c.g, 0.0, 1.0) * 255.0));
        uint b = uint(round(clamp(c.b, 0.0, 1.0) * 255.0));
        uint a = uint(round(clamp(c.a, 0.0, 1.0) * 255.0));
        uint v = (hw & 1u) != 0u ? (b | (a << 8)) : (r | (g << 8));
        o_color = vec4(float((v & 31u) << 3) / 255.0, float(((v >> 5) & 31u) << 3) / 255.0,
                       float(((v >> 10) & 31u) << 3) / 255.0, (v & 0x8000u) != 0u ? 128.0 / 255.0 : 0.0);
    }
}";

        public const string PresentVert = @"#version 450
layout(location = 0) out vec2 v_uv;
void main()
{
    // Fullscreen triangle.
    vec2 uv = vec2((gl_VertexIndex << 1) & 2, gl_VertexIndex & 2);
    v_uv = uv;
    gl_Position = vec4(uv * 2.0 - 1.0, 0.0, 1.0);
}";

        public const string PresentMergeFrag = @"#version 450
layout(set = 0, binding = 0) uniform sampler2D u_circuit1;
layout(set = 0, binding = 1) uniform sampler2D u_circuit2;
layout(std430, set = 0, binding = 3) readonly buffer OverlayTextBuffer { uint g_overlay_text[]; };
layout(push_constant) uniform PresentPush {
    vec4 u_rect1;    // normalized source rect x0,y0,w,h
    vec4 u_rect2;
    vec4 u_bg;       // BGCOLOR rgb + ALP/255 in w
    uvec4 u_mode;    // x=circuit1 mode (0 off, 1 target), y=circuit2 mode, z=SLBG, w=MMOD
    uvec4 u_vram1;   // x=DISPFB base bytes, y=width pixels (DBW*64), z=PSM
    uvec4 u_vram2;
    uvec4 u_overlay;  // x=viewport, y=VBS/FPS x10, z=EE/IOP current x10, w=flags + frame
    uvec4 u_overlay2; // x=EE/IOP max x10, y=recomp, z=VIF/GIF bytes, w=OD1/OD2
    uvec4 u_overlay3; // x=text base uint index, y=columns, z=rows
    vec4 u_output1;
    vec4 u_output2;
    vec4 u_picture;   // aspect-correct picture rect in window pixels: x,y,w,h
};
layout(location = 0) in vec2 v_uv;
layout(location = 0) out vec4 o_color;
uvec3 Glyph(uint c)
{
    // 8x12 DejaVu Sans Mono raster, generated once at build time.
    if (c == 32u) return uvec3(0x00000000u, 0x00000000u, 0x00000000u);
    if (c == 33u) return uvec3(0x10101000u, 0x00101010u, 0x00000010u);
    if (c == 34u) return uvec3(0x28282800u, 0x00000000u, 0x00000000u);
    if (c == 35u) return uvec3(0xFE2C1400u, 0x50FC2828u, 0x00000050u);
    if (c == 36u) return uvec3(0x503C1000u, 0x141C3850u, 0x00101078u);
    if (c == 37u) return uvec3(0x64906000u, 0x165C2018u, 0x0000001Cu);
    if (c == 38u) return uvec3(0x60603800u, 0xCC8CD660u, 0x0000007Cu);
    if (c == 39u) return uvec3(0x10101000u, 0x00000000u, 0x00000000u);
    if (c == 40u) return uvec3(0x30101018u, 0x10302020u, 0x00001810u);
    if (c == 41u) return uvec3(0x10103020u, 0x10101010u, 0x00002030u);
    if (c == 42u) return uvec3(0x38541000u, 0x00105438u, 0x00000000u);
    if (c == 43u) return uvec3(0x10000000u, 0x1010FC10u, 0x00000000u);
    if (c == 44u) return uvec3(0x00000000u, 0x10000000u, 0x00002030u);
    if (c == 45u) return uvec3(0x00000000u, 0x00003800u, 0x00000000u);
    if (c == 46u) return uvec3(0x00000000u, 0x30000000u, 0x00000030u);
    if (c == 47u) return uvec3(0x18080C00u, 0x20201010u, 0x00004040u);
    if (c == 48u) return uvec3(0x446C3800u, 0x6C445444u, 0x00000038u);
    if (c == 49u) return uvec3(0x10107000u, 0x10101010u, 0x0000007Cu);
    if (c == 50u) return uvec3(0x0C4C7800u, 0x60301808u, 0x0000007Cu);
    if (c == 51u) return uvec3(0x0C4C3800u, 0x4C040C38u, 0x00000078u);
    if (c == 52u) return uvec3(0x28181800u, 0x08FC4848u, 0x00000008u);
    if (c == 53u) return uvec3(0x40407800u, 0x0C0C0C78u, 0x00000078u);
    if (c == 54u) return uvec3(0x40603800u, 0x4C444C78u, 0x00000038u);
    if (c == 55u) return uvec3(0x080C7C00u, 0x30101018u, 0x00000020u);
    if (c == 56u) return uvec3(0x4C4C7800u, 0x4C444C38u, 0x00000078u);
    if (c == 57u) return uvec3(0x444C7800u, 0x080C7C4Cu, 0x00000078u);
    if (c == 58u) return uvec3(0x30000000u, 0x30000030u, 0x00000030u);
    if (c == 59u) return uvec3(0x30000000u, 0x10000030u, 0x00002030u);
    if (c == 60u) return uvec3(0x0C000000u, 0x0C38C038u, 0x00000000u);
    if (c == 61u) return uvec3(0x00000000u, 0x00FC00FCu, 0x00000000u);
    if (c == 62u) return uvec3(0xC0000000u, 0xC0380C38u, 0x00000000u);
    if (c == 63u) return uvec3(0x080C7800u, 0x00101018u, 0x00000030u);
    if (c == 64u) return uvec3(0xC4643800u, 0x9CA4A49Cu, 0x003C60C0u);
    if (c == 65u) return uvec3(0x28383000u, 0x447C4868u, 0x000000C4u);
    if (c == 66u) return uvec3(0x4C4C7800u, 0x44444C78u, 0x00000078u);
    if (c == 67u) return uvec3(0x40643800u, 0x64404040u, 0x00000038u);
    if (c == 68u) return uvec3(0x4C4C7800u, 0x4C4C4444u, 0x00000078u);
    if (c == 69u) return uvec3(0x40407C00u, 0x4040407Cu, 0x0000007Cu);
    if (c == 70u) return uvec3(0x40407C00u, 0x4040407Cu, 0x00000040u);
    if (c == 71u) return uvec3(0x40643800u, 0x6444CCC0u, 0x0000003Cu);
    if (c == 72u) return uvec3(0x44444400u, 0x4444447Cu, 0x00000044u);
    if (c == 73u) return uvec3(0x10107C00u, 0x10101010u, 0x0000007Cu);
    if (c == 74u) return uvec3(0x08083800u, 0x08080808u, 0x00000070u);
    if (c == 75u) return uvec3(0x50484400u, 0x4C485070u, 0x00000044u);
    if (c == 76u) return uvec3(0x40404000u, 0x40404040u, 0x0000007Cu);
    if (c == 77u) return uvec3(0xECECCC00u, 0xC4C4D4F4u, 0x000000C4u);
    if (c == 78u) return uvec3(0x64644400u, 0x4C5C5454u, 0x0000004Cu);
    if (c == 79u) return uvec3(0x444C3800u, 0x4C444444u, 0x00000038u);
    if (c == 80u) return uvec3(0x444C7800u, 0x4040784Cu, 0x00000040u);
    if (c == 81u) return uvec3(0x444C3800u, 0x4C444444u, 0x00000838u);
    if (c == 82u) return uvec3(0x4C4C7800u, 0x4448784Cu, 0x00000044u);
    if (c == 83u) return uvec3(0x40403800u, 0x4C041C70u, 0x00000078u);
    if (c == 84u) return uvec3(0x1010FE00u, 0x10101010u, 0x00000010u);
    if (c == 85u) return uvec3(0x44444400u, 0x4C444444u, 0x00000038u);
    if (c == 86u) return uvec3(0x4C44C400u, 0x38282848u, 0x00000030u);
    if (c == 87u) return uvec3(0x94868600u, 0x6C6C7CF4u, 0x0000004Cu);
    if (c == 88u) return uvec3(0x386C4400u, 0x4C283830u, 0x000000C4u);
    if (c == 89u) return uvec3(0x284CC400u, 0x10101030u, 0x00000010u);
    if (c == 90u) return uvec3(0x080C7C00u, 0x40203010u, 0x0000007Cu);
    if (c == 91u) return uvec3(0x30303038u, 0x30303030u, 0x00003830u);
    if (c == 92u) return uvec3(0x20404000u, 0x18101020u, 0x00000C08u);
    if (c == 93u) return uvec3(0x10101030u, 0x10101010u, 0x00003010u);
    if (c == 94u) return uvec3(0x44683000u, 0x00000000u, 0x00000000u);
    if (c == 95u) return uvec3(0x00000000u, 0x00000000u, 0xFE000000u);
    if (c == 96u) return uvec3(0x00001020u, 0x00000000u, 0x00000000u);
    if (c == 97u) return uvec3(0x78000000u, 0x4C447C0Cu, 0x0000007Cu);
    if (c == 98u) return uvec3(0x78404040u, 0x6C44446Cu, 0x00000078u);
    if (c == 99u) return uvec3(0x3C000000u, 0x60404060u, 0x0000003Cu);
    if (c == 100u) return uvec3(0x3C0C0C0Cu, 0x4C4C4C4Cu, 0x0000003Cu);
    if (c == 101u) return uvec3(0x38000000u, 0x40407C44u, 0x0000003Cu);
    if (c == 102u) return uvec3(0x7C10101Cu, 0x10101010u, 0x00000010u);
    if (c == 103u) return uvec3(0x3C000000u, 0x4C4C4C4Cu, 0x00780C3Cu);
    if (c == 104u) return uvec3(0x78404040u, 0x4444446Cu, 0x00000044u);
    if (c == 105u) return uvec3(0x70000010u, 0x10101010u, 0x0000007Cu);
    if (c == 106u) return uvec3(0x70000010u, 0x10101010u, 0x00701010u);
    if (c == 107u) return uvec3(0x4C404040u, 0x48787058u, 0x00000044u);
    if (c == 108u) return uvec3(0x30303070u, 0x30303030u, 0x0000001Cu);
    if (c == 109u) return uvec3(0xFC000000u, 0xD4D4D4D4u, 0x000000D4u);
    if (c == 110u) return uvec3(0x78000000u, 0x4444446Cu, 0x00000044u);
    if (c == 111u) return uvec3(0x38000000u, 0x4C44444Cu, 0x00000038u);
    if (c == 112u) return uvec3(0x78000000u, 0x6C44446Cu, 0x00404078u);
    if (c == 113u) return uvec3(0x3C000000u, 0x4C4C4C4Cu, 0x0004043Cu);
    if (c == 114u) return uvec3(0x3C000000u, 0x20202030u, 0x00000020u);
    if (c == 115u) return uvec3(0x38000000u, 0x0C187040u, 0x00000078u);
    if (c == 116u) return uvec3(0x7C202000u, 0x30202020u, 0x0000001Cu);
    if (c == 117u) return uvec3(0x44000000u, 0x4C4C4444u, 0x0000003Cu);
    if (c == 118u) return uvec3(0x44000000u, 0x3828684Cu, 0x00000030u);
    if (c == 119u) return uvec3(0x86000000u, 0x6C74D484u, 0x00000068u);
    if (c == 120u) return uvec3(0x4C000000u, 0x68303028u, 0x00000044u);
    if (c == 121u) return uvec3(0x44000000u, 0x3028684Cu, 0x00603010u);
    if (c == 122u) return uvec3(0x7C000000u, 0x60301008u, 0x0000007Cu);
    if (c == 123u) return uvec3(0x1010101Cu, 0x10103060u, 0x00001C10u);
    if (c == 124u) return uvec3(0x10101010u, 0x10101010u, 0x00101010u);
    if (c == 125u) return uvec3(0x10103060u, 0x1010101Cu, 0x00006030u);
    if (c == 126u) return uvec3(0x00000000u, 0x001C7400u, 0x00000000u);
    return uvec3(0u);
}

uvec2 HudGlyph(uint c)
{
    switch (c)
    {
        case 32u: return uvec2(0u);
        case 45u: return uvec2(0xF8000u, 0x0000u);
        case 46u: return uvec2(0x00000u, 0x3180u);
        case 47u: return uvec2(0x20841u, 0x4108u);
        case 48u: return uvec2(0xACE2Eu, 0x3A39u);
        case 49u: return uvec2(0x21184u, 0x3884u);
        case 50u: return uvec2(0x1062Eu, 0x7D04u);
        case 51u: return uvec2(0x7043Eu, 0x7821u);
        case 52u: return uvec2(0x928C2u, 0x085Fu);
        case 53u: return uvec2(0x0FA1Fu, 0x3A21u);
        case 54u: return uvec2(0xF4106u, 0x3A31u);
        case 55u: return uvec2(0x2083Fu, 0x2108u);
        case 56u: return uvec2(0x7462Eu, 0x3A31u);
        case 57u: return uvec2(0x7C62Eu, 0x7041u);
        case 58u: return uvec2(0x01080u, 0x0084u);
        case 65u: return uvec2(0xFC62Eu, 0x4631u);
        case 66u: return uvec2(0xF463Eu, 0x7A31u);
        case 67u: return uvec2(0x8422Eu, 0x3A30u);
        case 68u: return uvec2(0x8C63Eu, 0x7A31u);
        case 69u: return uvec2(0xF421Fu, 0x7E10u);
        case 70u: return uvec2(0xF421Fu, 0x4210u);
        case 71u: return uvec2(0xBC22Eu, 0x3E31u);
        case 72u: return uvec2(0xFC631u, 0x4631u);
        case 73u: return uvec2(0x2108Eu, 0x3884u);
        case 74u: return uvec2(0x10847u, 0x3242u);
        case 75u: return uvec2(0xC5251u, 0x4654u);
        case 76u: return uvec2(0x84210u, 0x7E10u);
        case 77u: return uvec2(0xAD771u, 0x4631u);
        case 78u: return uvec2(0x9D731u, 0x4631u);
        case 79u: return uvec2(0x8C62Eu, 0x3A31u);
        case 80u: return uvec2(0xF463Eu, 0x4210u);
        case 81u: return uvec2(0x8C62Eu, 0x3655u);
        case 82u: return uvec2(0xF463Eu, 0x4654u);
        case 83u: return uvec2(0x7420Fu, 0x7821u);
        case 84u: return uvec2(0x2109Fu, 0x1084u);
        case 85u: return uvec2(0x8C631u, 0x3A31u);
        case 86u: return uvec2(0x8C631u, 0x1151u);
        case 87u: return uvec2(0xAC631u, 0x4775u);
        case 88u: return uvec2(0x22A31u, 0x462Au);
        case 89u: return uvec2(0x22A31u, 0x1084u);
        case 90u: return uvec2(0x2083Fu, 0x7E08u);
        default: return uvec2(0u);
    }
}

bool GlyphPixel(uvec2 g, int x, int y)
{
    if (x < 0 || x >= 5 || y < 0 || y >= 7) return false;
    uint pack = y < 4 ? g.x : g.y;
    uint row = (pack >> uint((y < 4 ? y : y - 4) * 5)) & 0x1Fu;
    return ((row >> uint(4 - x)) & 1u) != 0u;
}

uint DecimalChar(uint value10, uint pos)
{
    uint whole = value10 / 10u;
    if (pos == 0u) return whole >= 100u ? 48u + ((whole / 100u) % 10u) : 32u;
    if (pos == 1u) return whole >= 10u ? 48u + ((whole / 10u) % 10u) : 32u;
    if (pos == 2u) return 48u + (whole % 10u);
    if (pos == 3u) return 46u;
    return 48u + (value10 % 10u);
}

uint UIntChar(uint value, uint pos, uint width)
{
    uint divisor = 1u;
    for (uint i = pos + 1u; i < width; i++) divisor *= 10u;
    if (value < divisor && pos + 1u < width) return 32u;
    return 48u + ((value / divisor) % 10u);
}

uint StatusChar(bool running, uint pos)
{
    if (running) {
        const uint r[7] = uint[7](82u,85u,78u,78u,73u,78u,71u);
        return pos < 7u ? r[pos] : 32u;
    }
    const uint p[6] = uint[6](80u,65u,82u,75u,69u,68u);
    return pos < 6u ? p[pos] : 32u;
}

uint OverlayChar(uint line, uint col)
{
    uint cols = max(u_overlay3.y, 1u);
    uint rows = max(u_overlay3.z, 1u);
    if (line >= rows || col >= cols) return 32u;
    return g_overlay_text[u_overlay3.x + line * cols + col] & 0xFFu;
}

vec4 ApplyOverlay(vec4 base)
{
    if ((u_overlay.w & 1u) == 0u) return base;

    float viewW = float(u_overlay.x & 0xFFFFu);
    float viewH = float(u_overlay.x >> 16);
    // In this Vulkan presentation pass gl_FragCoord is already top-left
    // window space. Do not apply an OpenGL-style Y inversion.
    vec2 p = gl_FragCoord.xy;

    // Keep the shader font on integer pixel boundaries. Fractional scaling makes
    // bitmap rows land unevenly and visually squashes/deforms the overlay text.
    float scale = 1.0;
    if (viewH >= 900.0 && viewW >= 1200.0) scale = 2.0;
    if (viewH >= 1800.0 && viewW >= 2400.0) scale = 3.0;
    float ox = 12.0;
    float oy = 12.0;
    float cellW = 7.0 * scale;
    float lineH = 10.0 * scale;
    uint textCols = max(u_overlay3.y, 1u);
    uint textRows = max(u_overlay3.z, 1u);
    float panelW = float(textCols) * cellW + 16.0;
    float panelH = float(textRows) * lineH + 14.0;

    bool inPanel = p.x >= ox - 8.0 && p.x < ox - 8.0 + panelW &&
                   p.y >= oy - 7.0 && p.y < oy - 7.0 + panelH;
    if (!inPanel) return base;

    bool border = p.x < ox - 6.0 || p.x >= ox - 8.0 + panelW - 2.0 ||
                  p.y < oy - 5.0 || p.y >= oy - 7.0 + panelH - 2.0;
    vec3 panelRgb = border ? vec3(0.28, 0.38, 0.50) : vec3(0.018, 0.022, 0.030);
    float panelAlpha = border ? 0.88 : 0.76;
    vec4 outColor = vec4(mix(base.rgb, panelRgb, panelAlpha), 1.0);

    if (p.x < ox || p.y < oy) return outColor;
    uint col = uint((p.x - ox) / cellW);
    uint line = uint((p.y - oy) / lineH);
    if (line >= textRows || col >= textCols) return outColor;

    vec2 q = vec2(mod(p.x - ox, cellW), mod(p.y - oy, lineH));
    vec2 gp = floor(q / scale) - vec2(1.0, 1.0);
    uint c = OverlayChar(line, col);

    // Crisp terminal-style glyphs: one solid pixel cell with a one-pixel shadow.
    int gx = int(floor(gp.x));
    int gy = int(floor(gp.y));
    uvec2 glyph = HudGlyph(c);
    bool ink = GlyphPixel(glyph, gx, gy);
    bool shadow = GlyphPixel(glyph, gx - 1, gy - 1) ||
                  GlyphPixel(glyph, gx - 1, gy) ||
                  GlyphPixel(glyph, gx, gy - 1);

    if (!ink && !shadow) return outColor;
    vec3 rgb = outColor.rgb;
    if (shadow && !ink)
        rgb = mix(rgb, vec3(0.0), 0.88);
    if (ink)
    {
        vec3 textRgb = (line == 0u || line == 3u) ? vec3(0.52, 0.82, 1.0) : vec3(0.96, 0.97, 0.99);
        rgb = textRgb;
    }
    return vec4(rgb, 1.0);
}

vec4 SampleCircuit(uint mode, vec4 rect, uvec4 vramInfo, int which, vec2 coord)
{
    bool fieldMode = vramInfo.w != 0u;

    ivec2 size = which == 0 ? textureSize(u_circuit1, 0) : textureSize(u_circuit2, 0);
    vec2 uv = rect.xy + coord * rect.zw;
    if (fieldMode)
    {
        float rows = max(1.0, rect.w * float(size.y));
        float row = floor(coord.y * rows);
        uv.y = rect.y + (row + 0.5) / float(size.y);
    }
    return which == 0 ? texture(u_circuit1, uv) : texture(u_circuit2, uv);
}

void main()
{
    // Map the window pixel into the centered picture rect; outside it is the
    // letterbox/pillarbox bar.
    vec2 pv = (gl_FragCoord.xy - u_picture.xy) / max(u_picture.zw, vec2(1.0));
    if (any(lessThan(pv, vec2(0))) || any(greaterThanEqual(pv, vec2(1))))
    {
        o_color = ApplyOverlay(vec4(0.0, 0.0, 0.0, 1.0));
        return;
    }
    vec3 lower = u_bg.rgb;
    vec2 coord1 = (pv - u_output1.xy) / max(u_output1.zw, vec2(0.000001));
    vec2 coord2 = (pv - u_output2.xy) / max(u_output2.zw, vec2(0.000001));
    bool enabled1 = u_mode.x != 0u && all(greaterThanEqual(coord1, vec2(0))) && all(lessThan(coord1, vec2(1)));
    bool enabled2 = u_mode.y != 0u && all(greaterThanEqual(coord2, vec2(0))) && all(lessThan(coord2, vec2(1)));
    if (enabled2 && u_mode.z == 0u)
        lower = SampleCircuit(1u, u_rect2, u_vram2, 1, coord2).rgb;

    vec4 baseColor;
    if (!enabled1)
    {
        baseColor = vec4(lower, 1.0);
    }
    else
    {
        vec4 c1 = SampleCircuit(1u, u_rect1, u_vram1, 0, coord1);
        // MMOD selects the blend alpha: ALP constant or circuit 1 alpha (0x80 = 1.0; the
        // target stores it as byte / 255).
        float alpha = u_mode.w != 0u ? u_bg.w : clamp(c1.a * (255.0 / 128.0), 0.0, 1.0);
        vec3 merged = (u_mode.y != 0u || u_mode.z != 0u) ? mix(lower, c1.rgb, alpha) : c1.rgb;
        baseColor = vec4(merged, 1.0);
    }
    o_color = ApplyOverlay(baseColor);
}";
    }
}
