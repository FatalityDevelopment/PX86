            layout(set=0,binding=0,std430) readonly buffer GuestMemory { uint words[]; } guest;
            layout(set=0,binding=2,std430) readonly buffer DrawMemory { uint words[]; } draw;
            struct Surface { uint address; uint pitch; uint bytes; uint logWidth; uint logHeight; uint x; uint y; };
            layout(push_constant,std430) uniform Parameters {
                uint operation; uint width; uint height; uint mask; uint value; uint alpha;
                Surface src; Surface dst;
                uvec4 enhancedIndex; uvec4 enhancedOrigin; uvec4 enhancedExtent;
            } pc;
            uint d(uint index) { return draw.words[pc.mask+index]; }
            uint reg(uint address) {
                return address<0x1800u?d(148u+(address-0xFB4u)/4u):d(152u+(address-0x1800u)/4u);
            }
            vec4 vecAt(uint index) { return uintBitsToFloat(uvec4(d(index),d(index+1u),d(index+2u),d(index+3u))); }
            uint byteAt(uint address,bool inlineData) {
                uint word=inlineData?d(address>>2u):guest.words[address>>2u];
                return (word>>((address&3u)*8u))&255u;
            }
            uint readValue(uint address,uint bytes,bool inlineData) {
                uint at=address>>2u, shift=(address&3u)*8u;
                uint result=(inlineData?d(at):guest.words[at])>>shift;
                if(shift+bytes*8u>32u) {
                    uint upper=inlineData?d(at+1u):guest.words[at+1u];
                    result|=upper<<(32u-shift);
                }
                return result&(0xffffffffu>>((4u-bytes)*8u));
            }
            vec4 argb(uint word) { return unpackUnorm4x8(word).bgra; }
            // DXT volume textures store the depth slices of each 4x4 block
            // together. A 2D level or cube face has just one slice.
            uint dxtBlockIndex(uvec3 pos,uint width,uint depth) {
                uint blocksPerRow=(width+3u)/4u;
                return ((pos.y/4u)*blocksPerRow+pos.x/4u)*depth+pos.z;
            }
            uint spreadMorton(uint v) {
                v=(v|(v<<8u))&0x00ff00ffu;
                v=(v|(v<<4u))&0x0f0f0f0fu;
                v=(v|(v<<2u))&0x33333333u;
                return (v|(v<<1u))&0x55555555u;
            }
            uint morton(uint x,uint y,uint lx,uint ly) {
                uint sharedBits=min(lx,ly);
                if(lx<=16u&&ly<=16u) {
                    uint mask=(1u<<sharedBits)-1u;
                    uint index=spreadMorton(x&mask)|(spreadMorton(y&mask)<<1u);
                    if(sharedBits==16u) return index;
                    uint extra=((x&((1u<<lx)-1u))>>sharedBits)|((y&((1u<<ly)-1u))>>sharedBits);
                    return index|(extra<<(2u*sharedBits));
                }
                uint index=0u,bit=0u;
                [[dont_unroll]] for(uint i=0u;i<max(lx,ly);i++) {
                    if(i<lx) { index|=((x>>i)&1u)<<bit; bit++; }
                    if(i<ly) { index|=((y>>i)&1u)<<bit; bit++; }
                }
                return index;
            }
