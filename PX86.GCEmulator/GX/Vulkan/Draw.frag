#version 450
layout(set=0,binding=0,std430) readonly buffer Registers { uint regs[]; };
layout(set=0,binding=1) uniform sampler2D textures[8];
layout(location=0) in vec4 raster0;
layout(location=1) in vec4 raster1;
layout(location=2) in vec3 texCoords[8];
layout(location=0) out vec4 outputColor;


// Sampling is selected in the shader. No host-side per-vertex or per-pixel
// indirect-texture work is performed by CP or Gekko.
vec4 GXSample(uint map, vec2 uv)
{
    switch (map)
    {
        case 0u: return texture(textures[0], uv);
        case 1u: return texture(textures[1], uv);
        case 2u: return texture(textures[2], uv);
        case 3u: return texture(textures[3], uv);
        case 4u: return texture(textures[4], uv);
        case 5u: return texture(textures[5], uv);
        case 6u: return texture(textures[6], uv);
        default: return texture(textures[7], uv);
    }
}

vec2 GXTextureSize(uint map)
{
    uint bank = (map & 3u) + ((map >> 2u) * 32u);
    uint image = regs[0x1058u + 0x88u + bank];
    return vec2(float((image & 1023u) + 1u), float(((image >> 10u) & 1023u) + 1u));
}

vec2 GXTexel(uint coord)
{
    coord = min(coord, 7u);
    const uint bp = 0x1058u;
    vec3 generated = texCoords[coord];
    vec2 scale = vec2(float((regs[bp+0x30u+coord*2u] & 65535u) + 1u),
                      float((regs[bp+0x31u+coord*2u] & 65535u) + 1u));
    return generated.xy / (generated.z != 0.0 ? generated.z : 1.0) * scale;
}

int GXSign11(uint data)
{
    return int(data << 21u) >> 21;
}

int GXWrapCoord(int coordinate, uint mode)
{
    if (mode == 0u) return coordinate;
    if (mode >= 6u) return 0;
    return coordinate & ((256 << 7 >> int(mode - 1u)) - 1);
}

void main()
{
    const uint bp = 0x1058u;
    const uint tev = bp + 256u;
    ivec4 registers[4];
    ivec4 konst[4];
    for (int i=0; i<8; i++)
    {
        int ra = int(regs[tev+uint(i)*2u]);
        int bg = int(regs[tev+uint(i)*2u+1u]);
        ivec4 value = ivec4((ra<<21)>>21, (bg<<9)>>21, (bg<<21)>>21, (ra<<9)>>21);
        if (i<4) registers[i]=value; else konst[i-4]=value;
    }
    uint colorDest=0u, alphaDest=0u;
    uint stages = ((regs[bp] >> 10) & 15u) + 1u;
    uint indCount = min((regs[bp] >> 16u) & 7u, 4u);
    ivec3 indirectColors[4];
    bool indirectValid[4] = bool[4](false, false, false, false);
    ivec2 previousTexel = ivec2(0);
    int bumpAlpha = 0;
    for (uint stage=0u; stage<stages; stage++)
    {
        uint color = regs[bp+0xc0u+stage*2u], alpha = regs[bp+0xc1u+stage*2u];
        uint order = regs[bp+0x28u+stage/2u] >> ((stage&1u)*12u);
        uint raster = (order>>7)&7u;
        // Every TEV stage begins with its generated texture coordinates in
        // GX 7-fractional-bit fixed point. Indirect stages can accumulate the
        // preceding stage's modified coordinates.
        uint coord = (order >> 3u) & 7u;
        uint generators = regs[0x103fu] & 15u; // XF texgen count
        if (coord >= generators) coord = 0u;
        ivec2 baseTexel = ivec2(round(GXTexel(coord) * 128.0));
        uint indCommand = regs[bp + 0x10u + stage];
        uint indIndex = indCommand & 3u;
        uint matrixIndex = (indCommand >> 9u) & 3u;
        uint bumpSelector = (indCommand >> 7u) & 3u;
        ivec2 offsetTexel = ivec2(0);
        if (indIndex < indCount && (matrixIndex != 0u || bumpSelector != 0u))
        {
            if (!indirectValid[indIndex])
            {
                uint orderInd = regs[bp + 0x27u] >> (indIndex * 6u);
                uint indMap = orderInd & 7u;
                uint indCoord = (orderInd >> 3u) & 7u;
                if (indCoord >= generators) indCoord = 0u;
                uint scaleWord = regs[bp + 0x25u + indIndex / 2u];
                uint shift = (indIndex & 1u) * 8u;
                uint shiftS = min((scaleWord >> shift) & 15u, 8u);
                uint shiftT = min((scaleWord >> (shift + 4u)) & 15u, 8u);
                vec2 indTexel = GXTexel(indCoord) / vec2(float(1u << shiftS), float(1u << shiftT));
                vec4 sampleInd = GXSample(indMap, indTexel / GXTextureSize(indMap));
                // GX indirect samples feed TEV as A, B, G (not RGB).
                indirectColors[indIndex] = ivec3(round(sampleInd.abg * 255.0));
                indirectValid[indIndex] = true;
            }
            uint fmt = (indCommand >> 2u) & 3u;
            int shiftFmt = fmt == 0u ? 0 : fmt == 1u ? 3 : fmt == 2u ? 4 : 5;
            ivec3 sampleValues = indirectColors[indIndex] >> shiftFmt;
            uint bias = (indCommand >> 4u) & 7u;
            int biasValue = fmt == 0u ? -128 : 1;
            if ((bias & 1u) != 0u) sampleValues.x += biasValue;
            if ((bias & 2u) != 0u) sampleValues.y += biasValue;
            if ((bias & 4u) != 0u) sampleValues.z += biasValue;
            if (bumpSelector != 0u)
            {
                int rawBump = indirectColors[indIndex][bumpSelector-1u];
                bumpAlpha = (rawBump << (fmt == 0u ? 0 : fmt == 1u ? 5 : fmt == 2u ? 4 : 3)) & 248;
            }
            if (matrixIndex != 0u)
            {
                uint m = bp + 0x06u + (matrixIndex - 1u) * 3u;
                uint ma = regs[m], mb = regs[m+1u], mc = regs[m+2u];
                int exponent = int(((ma >> 22u) & 3u) | (((mb >> 22u) & 3u) << 2u) | (((mc >> 22u) & 1u) << 4u));
                uint matrixKind = (indCommand >> 11u) & 3u;
                if (matrixKind == 0u)
                {
                    offsetTexel = ivec2(
                        GXSign11(ma & 2047u) * sampleValues.x + GXSign11(mb & 2047u) * sampleValues.y + GXSign11(mc & 2047u) * sampleValues.z,
                        GXSign11((ma >> 11u) & 2047u) * sampleValues.x + GXSign11((mb >> 11u) & 2047u) * sampleValues.y + GXSign11((mc >> 11u) & 2047u) * sampleValues.z) >> 3;
                }
                else if (matrixKind == 1u) offsetTexel = (baseTexel * sampleValues.x) >> 8;
                else if (matrixKind == 2u) offsetTexel = (baseTexel * sampleValues.y) >> 8;
                int shiftMatrix = 17 - exponent;
                if (shiftMatrix >= 0) offsetTexel >>= min(shiftMatrix, 31);
                else offsetTexel <<= min(-shiftMatrix, 31);
            }
        }
        uint wrapS = (indCommand >> 13u) & 7u;
        uint wrapT = (indCommand >> 16u) & 7u;
        ivec2 wrapped = ivec2(GXWrapCoord(baseTexel.x, wrapS), GXWrapCoord(baseTexel.y, wrapT));
        if ((indCommand & (1u << 20u)) != 0u) previousTexel += wrapped + offsetTexel;
        else previousTexel = wrapped + offsetTexel;
        previousTexel = (previousTexel << 8) >> 8;
        ivec4 ras = raster < 2u ? ivec4(round(clamp(raster==0u ? raster0 : raster1, 0.0, 1.0)*255.0)) :
            raster == 5u ? ivec4(bumpAlpha) : raster == 6u ? ivec4(bumpAlpha | (bumpAlpha >> 5)) : ivec4(0);
        uint swap = alpha & 3u;
        uint rg = regs[bp+0xf6u+swap*2u], ba = regs[bp+0xf7u+swap*2u];
        ras = ivec4(ras[rg&3u], ras[(rg>>2)&3u], ras[ba&3u], ras[(ba>>2)&3u]);
        uint selection = regs[bp+0xf6u+stage/2u] >> (4u+(stage&1u)*10u);
        uint kc = selection&31u, ka = (selection>>5)&31u;
        ivec3 kcolor = ivec3(0);
        int kalpha = 0;
        if (kc<8u) kcolor = ivec3(kc==0u ? 255 : (8-int(kc))*32);
        else if (kc>=12u && kc<16u) kcolor = konst[kc-12u].rgb;
        else if (kc>=16u) kcolor = ivec3(konst[kc&3u][(kc-16u)/4u]);
        if (ka<8u) kalpha = ka==0u ? 255 : (8-int(ka))*32;
        else if (ka>=16u) kalpha = konst[ka&3u][(ka-16u)/4u];

        ivec4 textureColor = ivec4(255);
        if ((order&64u)!=0u)
        {
            uint map = order & 7u;
            vec2 uv = vec2(previousTexel) / (128.0 * GXTextureSize(map));
            vec4 sampled = GXSample(map, uv);
            textureColor = ivec4(round(sampled*255.0));
            uint tswap = (alpha>>2)&3u;
            uint trg = regs[bp+0xf6u+tswap*2u], tba = regs[bp+0xf7u+tswap*2u];
            textureColor = ivec4(textureColor[trg&3u],textureColor[(trg>>2)&3u],textureColor[tba&3u],textureColor[(tba>>2)&3u]);
        }
        ivec3 colors[16] = ivec3[16](registers[0].rgb, registers[0].aaa,
            registers[1].rgb, registers[1].aaa, registers[2].rgb, registers[2].aaa,
            registers[3].rgb, registers[3].aaa, textureColor.rgb, textureColor.aaa,
            ras.rgb, ras.aaa, ivec3(255), ivec3(128), kcolor, ivec3(0));
        int alphas[8] = int[8](registers[0].a, registers[1].a, registers[2].a,
            registers[3].a, textureColor.a, ras.a, kalpha, 0);
        ivec3 a = colors[(color>>12)&15u]&255;
        ivec3 b = colors[(color>>8)&15u]&255;
        ivec3 c = colors[(color>>4)&15u]&255;
        ivec3 d = colors[color&15u];
        ivec3 rgb;
        if (((color>>16)&3u) == 3u)
        {
            uint mode = (color>>20)&3u;
            bool comparisonEqual = (color&0x40000u)!=0u;
            bvec3 pass;
            if (mode == 3u) pass = comparisonEqual ? equal(a,b) : greaterThan(a,b);
            else
            {
                int av = a.r + (mode>=1u ? a.g<<8 : 0) + (mode==2u ? a.b<<16 : 0);
                int bv = b.r + (mode>=1u ? b.g<<8 : 0) + (mode==2u ? b.b<<16 : 0);
                pass = bvec3(comparisonEqual ? av==bv : av>bv);
            }
            rgb = d + ivec3(pass.x ? c.x : 0, pass.y ? c.y : 0, pass.z ? c.z : 0);
        }
        else
        {
            c += c>>7;
            ivec3 blend = (a<<8) + (b-a)*c;
            uint bias = (color>>16)&3u, shift = (color>>20)&3u;
            bool subtract = (color&0x40000u)!=0u;
            rgb = d + (bias==1u ? 128 : bias==2u ? -128 : 0);
            if (shift<3u) { rgb <<= shift; blend <<= shift; blend += subtract ? 127 : 128; }
            rgb += subtract ? -(blend>>8) : blend>>8;
            if (shift==3u) rgb >>= 1;
        }
        int aa = alphas[(alpha>>13)&7u]&255, ab = alphas[(alpha>>10)&7u]&255;
        int ac = alphas[(alpha>>7)&7u]&255, ad = alphas[(alpha>>4)&7u];
        int resultAlpha;
        if (((alpha>>16)&3u)==3u)
        {
            uint mode = (alpha>>20)&3u;
            int av = mode==3u ? aa : a.r + (mode>=1u ? a.g<<8 : 0) + (mode==2u ? a.b<<16 : 0);
            int bv = mode==3u ? ab : b.r + (mode>=1u ? b.g<<8 : 0) + (mode==2u ? b.b<<16 : 0);
            resultAlpha = ad + (((alpha&0x40000u)!=0u ? av==bv : av>bv) ? ac : 0);
        }
        else
        {
            ac += ac>>7;
            int blend = (aa<<8)+(ab-aa)*ac;
            uint bias=(alpha>>16)&3u, shift=(alpha>>20)&3u;
            bool subtract = (alpha&0x40000u)!=0u;
            resultAlpha = ad+(bias==1u ? 128 : bias==2u ? -128 : 0);
            if (shift<3u) { resultAlpha <<= shift; blend <<= shift; blend += subtract ? 127 : 128; }
            resultAlpha += subtract ? -(blend>>8) : blend>>8;
            if (shift==3u) resultAlpha >>= 1;
        }
        colorDest=(color>>22)&3u; alphaDest=(alpha>>22)&3u;
        registers[colorDest].rgb = (color&0x80000u)!=0u ? clamp(rgb,0,255) : clamp(rgb,-1024,1023);
        registers[alphaDest].a = (alpha&0x80000u)!=0u ? clamp(resultAlpha,0,255) : clamp(resultAlpha,-1024,1023);
    }
    ivec4 result = ivec4(registers[colorDest].rgb, registers[alphaDest].a)&255;
    uint test = regs[bp+0xf3u];
    bool pass[2];
    for (uint i=0u; i<2u; i++)
    {
        int reference = int((test>>(i*8u))&255u);
        uint compare = (test>>(16u+i*3u))&7u;
        switch (compare)
        {
            case 0u: pass[i]=false; break;
            case 1u: pass[i]=result.a<reference; break;
            case 2u: pass[i]=result.a==reference; break;
            case 3u: pass[i]=result.a<=reference; break;
            case 4u: pass[i]=result.a>reference; break;
            case 5u: pass[i]=result.a!=reference; break;
            case 6u: pass[i]=result.a>=reference; break;
            default: pass[i]=true; break;
        }
    }
    uint combine = (test>>22)&3u;
    bool visible = combine==0u ? pass[0]&&pass[1] : combine==1u ? pass[0]||pass[1] : combine==2u ? pass[0]!=pass[1] : pass[0]==pass[1];
    if (!visible) discard;
    uint fogControl = regs[bp+0xf1u], fogType = fogControl>>21;
    if (fogType!=0u)
    {
        float fa = uintBitsToFloat((regs[bp+0xeeu]&0xfffffu)<<12);
        float fc = uintBitsToFloat((fogControl&0xfffffu)<<12);
        uint z = uint(clamp(gl_FragCoord.z*16777216.0,0.0,16777215.0));
        float eye = (fogControl&0x100000u)!=0u ? fa*float(z)/16777216.0 :
            fa*16777216.0/float(int(regs[bp+0xefu])-int(z>>min(regs[bp+0xf0u],31u)));
        uint fogRange = regs[bp+0xe8u];
        if ((fogRange & 0x400u) != 0u)
        {
            // Flipper stores ten unsigned 12-bit K coefficients in BP E9-ED.
            // They adjust eye-space depth across the native horizontal EFB.
            float position = clamp(abs(gl_FragCoord.x - float(fogRange & 1023u)) / 32.0, 0.0, 9.0);
            uint k0Index = uint(position);
            uint k1Index = min(k0Index + 1u, 9u);
            uint pair0 = regs[bp+0xe9u+k0Index/2u];
            uint pair1 = regs[bp+0xe9u+k1Index/2u];
            uint k0 = (pair0 >> ((k0Index & 1u)*12u)) & 4095u;
            uint k1 = (pair1 >> ((k1Index & 1u)*12u)) & 4095u;
            eye *= mix(float(k0), float(k1), fract(position)) / 256.0;
        }
        float fog = clamp(eye-fc,0.0,1.0);
        switch (fogType)
        {
            case 4u: fog = 1.0-exp2(-8.0*fog); break;
            case 5u: fog = 1.0-exp2(-8.0*fog*fog); break;
            case 6u: fog = exp2(-8.0*(1.0-fog)); break;
            case 7u: fog = exp2(-8.0*(1.0-fog)*(1.0-fog)); break;
        }
        int weight = int(round(fog*256.0));
        uint packed = regs[bp+0xf2u];
        ivec3 fogColor = ivec3(packed>>16&255u,packed>>8&255u,packed&255u);
        result.rgb = (result.rgb*(256-weight)+fogColor*weight)>>8;
    }
    if ((regs[bp+0x42u]&256u)!=0u) result.a=int(regs[bp+0x42u]&255u);
    outputColor = vec4(result)/255.0;
}
