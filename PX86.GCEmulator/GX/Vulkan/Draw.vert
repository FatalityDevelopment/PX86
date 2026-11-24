#version 450
layout(set=0,binding=0,std430) readonly buffer Registers { uint regs[]; };
layout(location=0) out vec4 raster0;
layout(location=1) out vec4 raster1;
layout(location=2) out vec3 texCoords[8];

// FIFO records are captured by CP; indexed arrays are immutable snapshots of
// guest MAIN_RAM captured at the draw boundary. The shader fetches bytes and
// performs the actual per-vertex data access and format conversion.
layout(set=0,binding=2,std430) readonly buffer VertexData { uint fifoWords[]; };
layout(set=0,binding=3,std430) readonly buffer IndexedArrays { uint sourceWords[]; };

uint fifoByte(uint offset)
{
    uint position = uint(gl_VertexIndex) * 144u + offset;
    return (fifoWords[position >> 2u] >> ((position & 3u) * 8u)) & 255u;
}

uint vertexByte(uint address, bool indexed)
{
    if (!indexed) return fifoByte(address);
    if (address >= 0x01800000u) return 0u;
    uint word = sourceWords[address >> 2u];
    return (word >> (24u - (address & 3u) * 8u)) & 255u;
}

uint vertex16(uint offset, bool indexed)
{
    return (vertexByte(offset, indexed) << 8u) | vertexByte(offset + 1u, indexed);
}

uint vertex32(uint offset, bool indexed)
{
    return (vertex16(offset, indexed) << 16u) | vertex16(offset + 2u, indexed);
}

float vertexNumber(uint offset, uint format, bool indexed)
{
    if (format == 0u) return float(vertexByte(offset, indexed));
    if (format == 1u) return float(int(vertexByte(offset, indexed) << 24u) >> 24);
    if (format == 2u) return float(vertex16(offset, indexed));
    if (format == 3u) return float(int(vertex16(offset, indexed) << 16u) >> 16);
    return uintBitsToFloat(vertex32(offset, indexed));
}

void main()
{
    float values[48];
    for (int i = 0; i < 48; i++) values[i] = 0.0;
    values[3] = float(regs[0x1182u]);
    for (uint i = 0u; i < 8u; i++) values[40u + i] = float(regs[0x1184u + i]);
    uint attributeCount = regs[0x1181u];
    for (uint attrIndex = 0u; attrIndex < attributeCount; attrIndex++)
    {
        uint descriptor = 0x1190u + attrIndex * 10u;
        uint fifoOffset = regs[descriptor];
        uint format = regs[descriptor + 1u];
        uint components = regs[descriptor + 2u];
        uint destinationIndex = regs[descriptor + 3u];
        float scale = uintBitsToFloat(regs[descriptor + 4u]);
        uint mode = regs[descriptor + 6u];
        bool indexed = mode != 1u;
        uint address = fifoOffset;
        if (indexed)
        {
            uint index = mode == 2u ? fifoByte(fifoOffset) :
                (fifoByte(fifoOffset) << 8u) | fifoByte(fifoOffset + 1u);
            address = regs[descriptor + 7u] + index * regs[descriptor + 8u] + regs[descriptor + 9u];
        }
        if (format < 8u)
        {
            uint width = format <= 1u ? 1u : format <= 3u ? 2u : 4u;
            for (uint component = 0u; component < components; component++)
                values[destinationIndex + component] = vertexNumber(address + component * width, format, indexed) * scale;
            if (destinationIndex == 3u || destinationIndex >= 40u) values[destinationIndex] = float(vertexByte(address, indexed) & 63u);
            continue;
        }
        uint red = 0u, green = 0u, blue = 0u, alpha = 255u;
        if (format == 8u)
        {
            uint packed = vertex16(address, indexed);
            red = (packed >> 11u) & 31u; green = (packed >> 5u) & 63u; blue = packed & 31u;
            red = (red << 3u) | (red >> 2u); green = (green << 2u) | (green >> 4u);
            blue = (blue << 3u) | (blue >> 2u);
        }
        else if (format == 11u)
        {
            uint packed = vertex16(address, indexed);
            red = (packed >> 12u) * 17u; green = ((packed >> 8u) & 15u) * 17u;
            blue = ((packed >> 4u) & 15u) * 17u; alpha = (packed & 15u) * 17u;
        }
        else if (format == 12u)
        {
            uint packed = (vertex16(address, indexed) << 8u) | vertexByte(address + 2u, indexed);
            red = packed >> 18u; green = (packed >> 12u) & 63u;
            blue = (packed >> 6u) & 63u; alpha = packed & 63u;
            red = (red << 2u) | (red >> 4u); green = (green << 2u) | (green >> 4u);
            blue = (blue << 2u) | (blue >> 4u); alpha = (alpha << 2u) | (alpha >> 4u);
        }
        else
        {
            red = vertexByte(address, indexed); green = vertexByte(address + 1u, indexed);
            blue = vertexByte(address + 2u, indexed);
            if (format == 13u) alpha = vertexByte(address + 3u, indexed);
        }
        values[destinationIndex] = float(red) / 255.0;
        values[destinationIndex + 1u] = float(green) / 255.0;
        values[destinationIndex + 2u] = float(blue) / 255.0;
        values[destinationIndex + 3u] = float(alpha) / 255.0;
    }
    vec4 position = vec4(values[0], values[1], values[2], values[3]);
    vec4 normal = vec4(values[4], values[5], values[6], values[7]);
    vec4 tangent = vec4(values[8], values[9], values[10], values[11]);
    vec4 binormal = vec4(values[12], values[13], values[14], values[15]);
    vec4 color0 = vec4(values[16], values[17], values[18], values[19]);
    vec4 color1 = vec4(values[20], values[21], values[22], values[23]);
    vec4 tex01 = vec4(values[24], values[25], values[26], values[27]);
    vec4 tex23 = vec4(values[28], values[29], values[30], values[31]);
    vec4 tex45 = vec4(values[32], values[33], values[34], values[35]);
    vec4 tex67 = vec4(values[36], values[37], values[38], values[39]);
    vec4 texMatrices0 = vec4(values[40], values[41], values[42], values[43]);
    vec4 texMatrices1 = vec4(values[44], values[45], values[46], values[47]);
    uint base = uint(position.w) * 4u;
    vec4 inputPosition = vec4(position.xyz, 1.0);
    vec3 world;
    for (uint row=0u; row<3u; row++)
    {
        uint offset = base + row * 4u;
        vec4 matrixRow = uintBitsToFloat(uvec4(regs[offset], regs[offset+1u], regs[offset+2u], regs[offset+3u]));
        world[row] = dot(inputPosition, matrixRow);
    }
    float p0 = uintBitsToFloat(regs[0x1020]);
    float p1 = uintBitsToFloat(regs[0x1021]);
    float p2 = uintBitsToFloat(regs[0x1022]);
    float p3 = uintBitsToFloat(regs[0x1023]);
    float p4 = uintBitsToFloat(regs[0x1024]);
    float p5 = uintBitsToFloat(regs[0x1025]);
    bool perspective = regs[0x1026] == 0u;
    vec4 clip = vec4(world.x*p0 + p1*(perspective ? world.z : 1.0),
                     world.y*p2 + p3*(perspective ? world.z : 1.0),
                     world.z*p4 + p5, perspective ? -world.z : 1.0);
    // The XF viewport includes the hardware's 342-pixel raster origin. Express
    // it in clip coordinates so Vulkan retains clipping and perspective interpolation.
    vec3 scale = uintBitsToFloat(uvec3(regs[0x101a], regs[0x101b], regs[0x101c]));
    vec3 offset = uintBitsToFloat(uvec3(regs[0x101d], regs[0x101e], regs[0x101f]));
    gl_Position = vec4((clip.x*scale.x + (offset.x-342.0)*clip.w) / 320.0 - clip.w,
                       (clip.y*scale.y + (offset.y-342.0)*clip.w) / 264.0 - clip.w,
                       (clip.z*scale.z + offset.z*clip.w) / 16777216.0, clip.w);
    gl_PointSize = 1.0;
    vec3 transformedNormal = vec3(0.0);
    uint normalBase = 0x400u + (uint(position.w)&31u)*3u;
    for (uint row=0u; row<3u; row++)
    {
        uint at = normalBase+row*3u;
        transformedNormal[row] = dot(normal.xyz, uintBitsToFloat(uvec3(regs[at],regs[at+1u],regs[at+2u])));
    }
    if (dot(transformedNormal,transformedNormal)>0.0) transformedNormal = normalize(transformedNormal);
    vec4 colors[2] = vec4[2](color0, color1);
    for (int channel=0; channel<2; channel++)
    {
        uint material = regs[0x100c+channel];
        vec4 constantColor = vec4(material>>24, material>>16 & 255u, material>>8 & 255u, material & 255u) / 255.0;
        vec4 result = vec4((regs[0x100e+channel] & 1u) != 0u ? colors[channel].rgb : constantColor.rgb,
                           (regs[0x1010+channel] & 1u) != 0u ? colors[channel].a : constantColor.a);
        uint ambient = regs[0x100a+channel];
        vec4 ambientColor = vec4(ambient>>24, ambient>>16&255u, ambient>>8&255u, ambient&255u)/255.0;
        for (int part=0; part<2; part++)
        {
            uint control = regs[0x100e+channel+part*2];
            if ((control&2u)==0u) continue;
            ivec4 accumulated = ivec4(round(((control&64u)!=0u ? colors[channel] : ambientColor)*255.0));
            uint lights = ((control>>2)&15u)|((control>>7)&240u);
            uint diffuse = (control>>7)&3u, attenuation = (control>>9)&3u;
            for (uint light=0u; light<8u; light++)
            {
                if ((lights&(1u<<light))==0u) continue;
                uint at = 0x600u+light*16u;
                uint packed = regs[at+3u];
                vec4 lightColor = vec4(packed>>24,packed>>16&255u,packed>>8&255u,packed&255u);
                vec3 location = uintBitsToFloat(uvec3(regs[at+10u],regs[at+11u],regs[at+12u]));
                vec3 delta = location-world;
                float distanceSquared = dot(delta,delta), distance = sqrt(distanceSquared);
                vec3 direction = distance>0.0 ? delta/distance : transformedNormal;
                float amount = 1.0;
                if (attenuation==1u || attenuation==3u)
                {
                    vec3 axis = uintBitsToFloat(uvec3(regs[at+13u],regs[at+14u],regs[at+15u]));
                    vec3 cosine = uintBitsToFloat(uvec3(regs[at+4u],regs[at+5u],regs[at+6u]));
                    vec3 falloff = uintBitsToFloat(uvec3(regs[at+7u],regs[at+8u],regs[at+9u]));
                    float angle = attenuation==3u ? max(0.0,dot(direction,axis)) :
                        (dot(transformedNormal,direction)>=0.0 ? max(0.0,dot(transformedNormal,axis)) : 0.0);
                    vec3 powers = vec3(1.0,angle,angle*angle);
                    if (attenuation==1u && diffuse!=0u && dot(falloff,falloff)>0.0) falloff = normalize(falloff);
                    float denominator = dot(falloff,attenuation==3u ? vec3(1.0,distance,distanceSquared) : powers);
                    amount = max(0.0,dot(cosine,powers))/denominator;
                }
                if (diffuse!=0u)
                {
                    float facing = dot(direction,transformedNormal);
                    amount *= diffuse==1u ? facing : max(0.0,facing);
                }
                accumulated += ivec4(round(lightColor*amount));
            }
            accumulated = clamp(accumulated,0,255);
            ivec4 materialBytes = ivec4(round(result*255.0));
            vec4 lit = vec4((materialBytes*(accumulated+(accumulated>>7)))>>8)/255.0;
            if (part==0) result.rgb = lit.rgb; else result.a = lit.a;
        }
        if (channel == 0) raster0 = result; else raster1 = result;
    }
    vec2 rawTex[8] = vec2[8](tex01.xy, tex01.zw, tex23.xy, tex23.zw, tex45.xy, tex45.zw, tex67.xy, tex67.zw);
    vec4 matrixIndices[2] = vec4[2](texMatrices0, texMatrices1);
    for (uint tex=0u; tex<8u; tex++)
    {
        texCoords[tex] = vec3(0.0, 0.0, 1.0);
        if (tex >= (regs[0x103f] & 15u)) continue;
        uint info = regs[0x1040u+tex];
        uint source = (info>>7)&31u, type = (info>>4)&7u;
        vec4 coord = vec4(0.0, 0.0, 1.0, 1.0);
        if (source==0u) coord.xyz = position.xyz;
        else if (source==1u) coord.xyz = normal.xyz;
        else if (source==3u) coord.xyz = tangent.xyz;
        else if (source==4u) coord.xyz = binormal.xyz;
        else if (source>=5u && source<=12u) coord.xy = rawTex[source-5u];
        if ((info&4u)==0u) coord.z = 1.0;
        for (uint component=0u; component<3u; component++)
            if (isnan(coord[component])) coord[component] = 1.0;
        vec3 transformed = vec3(0.0, 0.0, 1.0);
        if (type==2u) transformed.xy = raster0.xy;
        else if (type==3u) transformed.xy = raster1.xy;
        else if (type==1u)
        {
            uint light = (info>>15)&7u;
            uint lightBase = 0x600u + light*16u;
            vec3 lightPosition = uintBitsToFloat(uvec3(regs[lightBase+10u], regs[lightBase+11u], regs[lightBase+12u]));
            vec3 direction = normalize(lightPosition-world);
            vec3 t = vec3(0.0), b = vec3(0.0);
            uint normalBase = 0x400u + (uint(position.w)&31u)*3u;
            for (uint row=0u; row<3u; row++)
            {
                uint at = normalBase+row*3u;
                vec3 matrixRow = uintBitsToFloat(uvec3(regs[at], regs[at+1u], regs[at+2u]));
                t[row] = dot(tangent.xyz, matrixRow); b[row] = dot(binormal.xyz, matrixRow);
            }
            uint previous = (info>>12)&7u;
            transformed = texCoords[previous] + vec3(dot(direction,t), dot(direction,b), 0.0);
        }
        else
        {
            uint matrix = uint(matrixIndices[tex/4u][tex&3u])*4u;
            uint rows = (info&2u)!=0u ? 3u : 2u;
            for (uint row=0u; row<rows; row++)
            {
                uint at = matrix+row*4u;
                transformed[row] = dot(coord, uintBitsToFloat(uvec4(regs[at], regs[at+1u], regs[at+2u], regs[at+3u])));
            }
        }
        if ((regs[0x1012]&1u)!=0u)
        {
            uint post = regs[0x1050u+tex];
            if ((post&256u)!=0u && dot(transformed,transformed)>0.0) transformed = normalize(transformed);
            vec4 postInput = vec4(transformed,1.0);
            for (uint row=0u; row<3u; row++)
            {
                uint at = 0x500u + (((post&63u)+row)&63u)*4u;
                transformed[row] = dot(postInput, uintBitsToFloat(uvec4(regs[at], regs[at+1u], regs[at+2u], regs[at+3u])));
            }
        }
        if (type==0u && transformed.z==0.0) transformed.xy = clamp(transformed.xy*0.5,vec2(-1.0),vec2(1.0));
        texCoords[tex] = transformed;
    }
}
