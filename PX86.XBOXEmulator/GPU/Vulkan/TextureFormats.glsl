            vec3 rgb565(uint p) { return vec3(float((p>>11u)&31u)/31.0,float((p>>5u)&63u)/63.0,float(p&31u)/31.0); }
            uint morton3(uvec3 p,uvec3 bits) {
                if(bits.z==0u) return morton(p.x,p.y,bits.x,bits.y);
                uint index=0u,bit=0u;
                for(uint i=0u;i<max(max(bits.x,bits.y),bits.z);i++) {
                    for(uint axis=0u;axis<3u;axis++) {
                        if(i<bits[axis]) { index|=((p[axis]>>i)&1u)<<bit; bit++; }
                    }
                }
                return index;
            }
            // Depth formats carry the guest Z value, not a normalized color.
            float depthValue(uint type,uint word) {
                if(type==0x2Au||type==0x2Eu) return float(word>>8u);
                if(type==0x2Bu||type==0x2Fu) return uintBitsToFloat((word>>8u)<<7u);
                if(type==0x2Du||type==0x31u) return word==0u?0.0:uintBitsToFloat(0x3C000000u+(word<<11u));
                return float(word);
            }
            float depthMaximum(uint type) {
                if(type==0x2Au||type==0x2Eu) return 16777215.0;
                if(type==0x2Bu||type==0x2Fu) return 1.0e30;
                if(type==0x2Du||type==0x31u) return 511.9375;
                return 65535.0;
            }
            bool isDepthTexture(uint type) { return type>=0x2Au&&type<=0x31u; }
            // NV2A shadow comparisons compare the stored depth against the reference.
            // SHADOWCTL ZFUNC uses the depth-test numbering (NEVER, LESS, EQUAL,
            // LEQUAL, GREATER, NOTEQUAL, GEQUAL, ALWAYS): stored texel OP reference.
            bool shadowCompare(uint op,float depth,float reference) {
                switch(op) {
                    case 0u: return false;
                    case 1u: return depth<reference;
                    case 2u: return depth==reference;
                    case 3u: return depth<=reference;
                    case 4u: return depth>reference;
                    case 5u: return depth!=reference;
                    case 6u: return depth>=reference;
                    default: return true;
                }
            }
            vec4 videoColor(uint y,uint u,uint v,float alpha) {
                vec3 rgb=vec3(1.16438356*(float(y)-16.0));
                rgb+=vec3(1.59602678*(float(v)-128.0),-0.39176229*(float(u)-128.0)-0.81296765*(float(v)-128.0),2.01723214*(float(u)-128.0));
                return vec4(clamp(rgb/255.0,0.0,1.0),alpha);
            }
            vec4 packedVideoTexel(uint type,uint p,uint parity) {
                if(type==0x34u) {
                    // A4/V6/YB6/A4/U6/YA6, little-endian pixel pair.
                    uint shift=parity*16u;
                    uint y=(p>>shift)&63u,u=(p>>6u)&63u,v=(p>>22u)&63u;
                    return videoColor((y<<2u)|(y>>4u),(u<<2u)|(u>>4u),(v<<2u)|(v>>4u),float((p>>(shift+12u))&15u)/15.0);
                }
                uvec4 b=uvec4(p&255u,(p>>8u)&255u,(p>>16u)&255u,p>>24u);
                return type==0x24u?videoColor(b[parity*2u],b.y,b.w,1.0):videoColor(b[parity*2u+1u],b.x,b.z,1.0);
            }
            // Y16 and YB16YA16 are filtered at their full 16-bit precision,
            // then routed to the combiner's 8-bit channels.
            vec4 textureChannels(uint type,vec4 value) {
                if(type==0x32u||type==0x35u) {
                    uint y=uint(floor(clamp(value.r,0.0,65535.0)+0.5));
                    return vec4(1.0,float(y>>8u)/255.0,float(y&255u)/255.0,1.0);
                }
                if(type==0x33u||type==0x36u) {
                    uint ya=uint(floor(clamp(value.r,0.0,65535.0)+0.5));
                    uint yb=uint(floor(clamp(value.g,0.0,65535.0)+0.5));
                    return vec4(uvec4(yb&255u,ya>>8u,ya&255u,yb>>8u))/255.0;
                }
                return value;
            }
            vec4 texel(uint entry,uint level,uint face,ivec3 pos) {
                uint w=d(entry+12u),h=d(entry+13u),z=d(entry+14u);
                uint pitch=d(entry+3u),type=d(entry+4u),bytes=d(entry+7u);
                uint address=d(entry)+face*d(entry+11u);
                for(uint l=0u;l<level;l++) {
                    address+=bytes>=8u?((w+3u)/4u)*((h+3u)/4u)*z*bytes:w*h*z*bytes;
                    w=max(1u,w/2u); h=max(1u,h/2u); z=max(1u,z/2u);
                }
                uvec3 p0=uvec3(pos);
                uint x=p0.x,y=p0.y;
                if(bytes>=8u) {
                    uint bw=(w+3u)/4u,block=address+(p0.z*bw*((h+3u)/4u)+(y/4u)*bw+x/4u)*bytes,sub=(y&3u)*4u+(x&3u);
                    uint co=block+(bytes==8u?0u:8u),c0=readValue(co,2u,false),c1=readValue(co+2u,2u,false);
                    uint selector=(readValue(co+4u,4u,false)>>(sub*2u))&3u;
                    vec4 a=vec4(rgb565(c0),1),b=vec4(rgb565(c1),1),p;
                    if(selector==0u) p=a;
                    else if(selector==1u) p=b;
                    else if(c0>c1||bytes!=8u) p=selector==2u?(2.0*a+b)/3.0:(a+2.0*b)/3.0;
                    else p=selector==2u?(a+b)/2.0:vec4(0);
                    if(type==0x0Eu) p.a=float((byteAt(block+sub/2u,false)>>((sub&1u)*4u))&15u)/15.0;
                    if(type==0x0Fu) {
                        uint al0=byteAt(block,false),al1=byteAt(block+1u,false),bit=sub*3u;
                        uint sel=(readValue(block+2u+bit/8u,(bit&7u)>5u?2u:1u,false)>>(bit&7u))&7u;
                        if(sel==0u) p.a=float(al0)/255.0;
                        else if(sel==1u) p.a=float(al1)/255.0;
                        else if(al0>al1) p.a=float((8u-sel)*al0+(sel-1u)*al1)/(7.0*255.0);
                        else if(sel<6u) p.a=float((6u-sel)*al0+(sel-1u)*al1)/(5.0*255.0);
                        else p.a=sel==6u?0.0:1.0;
                    }
                    return p;
                }
                if(type==0x24u||type==0x25u||type==0x34u) {
                    uint pair=readValue(address+y*pitch+(x>>1u)*4u,4u,false);
                    return packedVideoTexel(type,pair,x&1u);
                }
                uint offset=pitch!=0u?y*pitch+x*bytes:morton3(p0,uvec3(findMSB(w),findMSB(h),findMSB(z)))*bytes;
                uint p=readValue(address+offset,bytes,false);
                if(isDepthTexture(type)) return vec4(depthValue(type,p),0.0,0.0,1.0);
                switch(type) {
                    case 0x32u: case 0x35u: return vec4(float(p),0.0,0.0,1.0);
                    case 0x33u: case 0x36u: return vec4(float(p&65535u),float(p>>16u),0.0,1.0);
                    case 0u: case 0x13u: return vec4(vec3(float(p&255u)/255.0),1);
                    case 1u: case 0x1Bu: return vec4(float(p&255u)/255.0);
                    case 2u: case 3u: case 0x10u: case 0x1Cu:
                        return vec4(vec3((p>>10u)&31u,(p>>5u)&31u,p&31u)/31.0,(type==3u||type==0x1Cu)?1.0:float(p>>15u));
                    case 4u: case 0x1Du: return vec4(vec3((p>>8u)&15u,(p>>4u)&15u,p&15u)/15.0,float(p>>12u)/15.0);
                    case 5u: case 0x11u: return vec4(rgb565(p),1);
                    case 6u: case 0x12u: return argb(p);
                    case 7u: case 0x1Eu: return vec4(argb(p).rgb,1);
                    case 0x0Bu: return argb(readValue(d(entry+8u)+(p&(d(entry+9u)-1u))*4u,4u,false));
                    case 0x19u: case 0x1Fu: return vec4(1,1,1,float(p)/255.0);
                    case 0x1Au: case 0x20u: return vec4(vec3(float(p&255u)/255.0),float(p>>8u)/255.0);
                    case 0x16u: case 0x29u: return vec4(float(p>>8u)/255.0,0,float(p&255u)/255.0,1);
                    case 0x17u: case 0x28u: return vec4(0,float(p>>8u)/255.0,float(p&255u)/255.0,1);
                    case 0x27u: return vec4(float((p>>10u)&63u)/63.0,float((p>>5u)&31u)/31.0,float(p&31u)/31.0,1);
                    case 0x3Au: case 0x3Fu: return unpackUnorm4x8(p);
                    case 0x3Bu: case 0x40u: return unpackUnorm4x8(p).gbar;
                    case 0x3Cu: case 0x41u: return unpackUnorm4x8(p).abgr;
                    default: return vec4(0);
                }
            }
