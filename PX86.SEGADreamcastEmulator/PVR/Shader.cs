using PX86.SEGADreamcastEmulator.HWController;
namespace PX86.SEGADreamcastEmulator.PVR
{
    public sealed partial class PVR
    {
        // Framebuffer scanout. Texture memory is held in its 64-bit layout; the
        // framebuffer read addresses are 32-bit-path addresses.
        public const string Shader = """
#version 450
layout(local_size_x=16, local_size_y=16) in;
layout(std430, binding=0) readonly buffer Memory { uint words[]; } mem;
layout(rgba8, binding=1) uniform writeonly image2D target;
layout(push_constant) uniform Scanout { uint width; uint height; uint reserved; } size;
uint reg(uint a) { return mem.words[(0x800000u+a)>>2]; }
uint b(uint a) {
    a &= 0x7fffffu;
    uint o = ((a>>20)&4u) | ((a&0x3ffffcu)<<1) | (a&3u);
    return (mem.words[o>>2] >> ((o&3u)*8u)) & 255u;
}
void main() {
    uvec2 p=gl_GlobalInvocationID.xy;
    if(p.x>=size.width || p.y>=size.height) return;
    uint ctrl=reg(0x44u), dimensions=reg(0x5cu), spg=reg(0xd0u), vo=reg(0xe8u), border=reg(0x40u);
    vec3 rgb=vec3((border>>16)&255u,(border>>8)&255u,border&255u)/255.0;
    if((ctrl&1u)!=0u && (vo&8u)==0u) {
        uint format=(ctrl>>2)&3u, concat=(ctrl>>4)&7u;
        uint bytesPerPixel=format==2u?3u:(format==3u?4u:2u);
        uint pitch=((dimensions&0x3ffu)+1u)*4u + (((dimensions>>20)&0x3ffu)-1u)*4u;
        uint x=(vo&0x100u)!=0u ? p.x>>1 : p.x;
        uint y=p.y, start=reg(0x50u);
        if((spg&0x10u)!=0u) { if((y&1u)!=0u) start=reg(0x54u); y>>=1; }
        else if((ctrl&2u)!=0u) y>>=1;
        uint a=start+y*pitch+x*bytesPerPixel;
        if(format==0u) {
            uint c=b(a)|(b(a+1u)<<8);
            rgb=vec3((((c>>10)&31u)<<3)|concat,(((c>>5)&31u)<<3)|concat,((c&31u)<<3)|concat)/255.0;
        } else if(format==1u) {
            uint c=b(a)|(b(a+1u)<<8);
            rgb=vec3((((c>>11)&31u)<<3)|concat,(((c>>5)&63u)<<2)|(concat&3u),((c&31u)<<3)|concat)/255.0;
        } else rgb=vec3(b(a+2u),b(a+1u),b(a))/255.0;
    }
    imageStore(target,ivec2(p),vec4(rgb,1));
}
""";
    }
}
