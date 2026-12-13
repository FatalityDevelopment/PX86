layout(local_size_x=8,local_size_y=8,local_size_z=1) in;
layout(set=0,binding=0,std430) buffer GuestMemory { uint words[]; } guest;
layout(set=1,binding=0) uniform sampler2D depthImage;
#if Z24
layout(set=1,binding=1) uniform usampler2D stencilImage;
#endif
struct Surface { uint address; uint pitch; uint bytes; uint logWidth; uint logHeight; uint x; uint y; };
layout(push_constant,std430) uniform Parameters {
    uint operation; uint width; uint height; uint mask; uint value; uint alpha;
    Surface src; Surface dst;
} pc;
            uint spreadMorton(uint v) {
                v=(v|(v<<8u))&0x00ff00ffu;
                v=(v|(v<<4u))&0x0f0f0f0fu;
                v=(v|(v<<2u))&0x33333333u;
                return (v|(v<<1u))&0x55555555u;
            }
            uint swizzle(uint x,uint y,uint lx,uint ly) {
                uint sharedBits=min(lx,ly);
                if(lx<=16u&&ly<=16u) {
                    uint mask=(1u<<sharedBits)-1u;
                    uint index=spreadMorton(x&mask)|(spreadMorton(y&mask)<<1u);
                    if(sharedBits==16u) return index;
                    uint extra=((x&((1u<<lx)-1u))>>sharedBits)|((y&((1u<<ly)-1u))>>sharedBits);
                    return index|(extra<<(2u*sharedBits));
                }
                uint index=0u,bit=0u;
                for(uint i=0u;i<max(lx,ly);++i) {
                    if(i<lx) { index|=((x>>i)&1u)<<bit; ++bit; }
                    if(i<ly) { index|=((y>>i)&1u)<<bit; ++bit; }
                }
                return index;
            }
            uint addressOf(Surface s,uvec2 p) {
                p+=uvec2(s.x,s.y);
                return s.address+(s.pitch!=0u ? p.y*s.pitch+p.x*s.bytes : swizzle(p.x,p.y,s.logWidth,s.logHeight)*s.bytes);
            }
            uint pixelMask(uint bytes) { return bytes==4u ? 0xffffffffu : (1u<<(bytes*8u))-1u; }
            uint readPixel(Surface s,uvec2 p) {
                uint address=addressOf(s,p);
                return (guest.words[address>>2u]>>((address&3u)*8u))&pixelMask(s.bytes);
            }
            // Invert the validated surface layout to identify all active lanes
            // of a physical word, including words shared across pitched rows.
            uint compactMorton(uint v) {
                v&=0x55555555u;
                v=(v|(v>>1u))&0x33333333u;
                v=(v|(v>>2u))&0x0f0f0f0fu;
                v=(v|(v>>4u))&0x00ff00ffu;
                return (v|(v>>8u))&0x0000ffffu;
            }
            bool pixelAtAddress(Surface s,uint address,out uvec2 p) {
                if(address<s.address) return false;
                uint offset=address-s.address;
                if(offset%s.bytes!=0u) return false;
                uvec2 xy;
                if(s.pitch!=0u) xy=uvec2((offset%s.pitch)/s.bytes,offset/s.pitch);
                else {
                    uint index=offset/s.bytes;
                    if(index>=(1u<<(s.logWidth+s.logHeight))) return false;
                    uint sharedBits=min(s.logWidth,s.logHeight);
                    uint mask=(1u<<sharedBits)-1u;
                    xy=uvec2(compactMorton(index)&mask,compactMorton(index>>1u)&mask);
                    uint extra=(index>>(2u*sharedBits))<<sharedBits;
                    if(s.logWidth>s.logHeight) xy.x|=extra; else xy.y|=extra;
                }
                if(any(lessThan(xy,uvec2(s.x,s.y)))) return false;
                p=xy-uvec2(s.x,s.y);
                return p.x<pc.width&&p.y<pc.height;
            }
            uvec2 outputPixel(uvec2 p);
            void writeOutputWord(Surface s,uvec2 p) {
                uint address=addressOf(s,p),base=address&~3u,lane=address&3u;
                uint mask=0u,value=0u;
                if(s.bytes==4u) {
                    uvec2 v=outputPixel(p); mask=v.x; value=v.y&mask;
                } else {
                    // Only the lowest active lane writes. All other invocations
                    // return without touching RAM. No atomics or retry loops.
                    for(uint off=0u;off<lane;off+=s.bytes) {
                        uvec2 q;
                        if(pixelAtAddress(s,base+off,q)) return;
                    }
                    for(uint off=lane;off<4u;off+=s.bytes) {
                        uvec2 q=p;
                        if(off!=lane&&!pixelAtAddress(s,base+off,q)) continue;
                        uvec2 v=outputPixel(q);
                        uint bits=(v.x&pixelMask(s.bytes))<<(off*8u);
                        mask|=bits; value|=(v.y<<(off*8u))&bits;
                    }
                }
                if(mask!=0u) guest.words[base>>2u]=mask==0xffffffffu?value:(guest.words[base>>2u]&~mask)|value;
            }

uvec2 outputPixel(uvec2 p) {
    uvec2 size=uvec2(pc.dst.bytes,pc.dst.pitch);
    uvec2 full=uvec2(pc.dst.logWidth,pc.dst.logHeight);
    ivec2 at=ivec2(((p+uvec2(pc.dst.x,pc.dst.y))*size+size/2u)/full);
    uint value=0u,mask=0u;
#if Z24
    if(pc.operation!=0u) {
        value=uint(roundEven(clamp(texelFetch(depthImage,at,0).r,0.0,1.0)*16777215.0))<<8u;
        mask=0xffffff00u;
    }
    if(pc.mask!=0u) {
        value|=texelFetch(stencilImage,at,0).r&255u;
        mask|=pc.mask&255u;
    }
#else
    if(pc.operation!=0u) {
        value=uint(roundEven(clamp(texelFetch(depthImage,at,0).r,0.0,1.0)*65535.0));
        mask=65535u;
    }
#endif
    return uvec2(mask,value);
}

void main() {
    uvec2 p=gl_GlobalInvocationID.xy;
    if(p.x<pc.width&&p.y<pc.height) writeOutputWord(pc.src,p);
}
