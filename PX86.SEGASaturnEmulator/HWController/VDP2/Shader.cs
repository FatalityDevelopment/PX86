namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class VDP2
    {
        // DRAW: the VDP1 commands. LAYERS: the backgrounds, once per native dot. COMPOSE: those and the
        // enhanced sprites for every output pixel. None of them: a native frame in one step.
        public static string ShaderOf(string step) => "#version 450\n#define " + step + "\n" + Shader;

        public const string Shader = """
layout(local_size_x=16, local_size_y=16) in;
#if defined(DRAW)
layout(std430, binding=0) buffer Memory { uint words[]; } mem;
#else
layout(std430, binding=0) readonly buffer Memory { uint words[]; } mem;
layout(rgba8, binding=1) uniform writeonly image2D target;
#endif
#if defined(DRAW) || defined(LAYERS)
layout(std430, binding=2) buffer ScaledFramebuffer { uint words[]; } scaled;
#else
layout(std430, binding=2) readonly buffer ScaledFramebuffer { uint words[]; } scaled;
#endif
layout(push_constant) uniform Scanout { uint width; uint height; uint reserved; uint numerator; uint denominator; uint outWidth; uint outHeight; } size;
uint planeStride(){return (size.numerator+size.denominator-1u)/size.denominator;}
uvec2 gridEnd(uvec2 p){return (p*size.numerator+size.denominator-1u)/size.denominator;}
uvec2 nativePoint(uvec2 p){return p*size.denominator/size.numerator;}
uint b(uint a) { return (mem.words[a>>2] >> ((a&3u)*8u)) & 255u; }
uint w(uint a) { return (b(a)<<8)|b(a+1u); }
uint reg(uint a) { return w(0x81000u+a); }
uint vram8(uint a) { return b(a&0x7ffffu); }
uint vram16(uint a) { return (vram8(a)<<8)|vram8(a+1u); }
vec3 rgb555(uint c) { return vec3(c&31u,(c>>5)&31u,(c>>10)&31u)/31.0; }
vec3 palette(uint index) {
    uint mode=(reg(0x0eu)>>12)&3u;
    if (mode==2u) {
        uint a=0x80000u+((index&1023u)*4u);
        return vec3(b(a+3u),b(a+2u),b(a+1u))/255.0;
    }
    return rgb555(w(0x80000u+((index&(mode==0u?1023u:2047u))*2u)));
}
// Alpha carries internal dot metadata, not host opacity. Zero is transparent.
vec4 indexedDot(uint index,uint code){
    uint mode=(reg(0x0eu)>>12u)&3u;
    uint address=0x80000u+(mode==2u?(index&1023u)*4u:(index&(mode==0u?1023u:2047u))*2u);
    uint flags=1u|((code&15u)<<1u)|((b(address)&128u)!=0u?64u:0u);
    return vec4(palette(index),float(flags));
}
vec4 characterCC(vec4 dot,bool special){
    if(dot.a!=0.0&&special)dot.a=float(uint(dot.a)|32u);
    return dot;
}
vec4 dotColor(uint base, uint dot, uint depth, uint pal, uint bank, bool opaque) {
    uint c;
    if (depth==0u) {
        c=vram8(base+(dot>>1)); c=(c>>((1u-(dot&1u))*4u))&15u;
        if (c==0u&&!opaque) return vec4(0);
        return indexedDot(bank+pal*16u+c,c);
    }
    if (depth==1u) {
        c=vram8(base+dot); if(c==0u&&!opaque) return vec4(0);
        return indexedDot(bank+(pal&0x70u)*16u+c,c);
    }
    if (depth==2u) {
        c=vram16(base+dot*2u)&2047u; if(c==0u&&!opaque) return vec4(0);
        return indexedDot(bank+c,c);
    }
    if (depth==3u) {
        c=vram16(base+dot*2u); if((c&0x8000u)==0u&&!opaque) return vec4(0);
        return vec4(rgb555(c),65);
    }
    uint a=base+dot*4u;
    if ((vram8(a)&0x80u)==0u&&!opaque) return vec4(0);
    return vec4(vec3(vram8(a+3u),vram8(a+2u),vram8(a+1u))/255.0,65);
}
vec4 patternPixel(uint data,uint secondWord,uint entry,uint pnc,uint cell,uint depth,uint sx,uint sy,uint bank,bool opaque) {
    uint character,pal;
    bool fx=false,fy=false;
    if(entry==4u) {
        character=secondWord&32767u;pal=data&127u;
        fx=(data&0x4000u)!=0u;fy=(data&0x8000u)!=0u;
    } else {
        bool aux=(pnc&0x4000u)!=0u;
        if(cell==8u)character=aux?((pnc&28u)<<10)|(data&4095u):((pnc&31u)<<10)|(data&1023u);
        else character=aux?((pnc&16u)<<10)|((data&4095u)<<2)|(pnc&3u):((pnc&28u)<<10)|((data&1023u)<<2)|(pnc&3u);
        if(!aux) {fx=(data&0x400u)!=0u;fy=(data&0x800u)!=0u;}
        pal=depth==0u?((pnc&0xe0u)>>1)|((data>>12)&15u):((data>>8)&0x70u);
    }
    uint x=sx%cell,y=sy%cell;
    if(fx)x=cell-1u-x;if(fy)y=cell-1u-y;
    uint bytesPerCell=depth==0u?32u:(depth==1u?64u:(depth==4u?256u:128u));
    uint tile=(x>>3u)+(y>>3u)*(cell>>3u);
    return characterCC(dotColor(character*32u+tile*bytesPerCell,(y&7u)*8u+(x&7u),depth,pal,bank,opaque),entry==4u?(data&0x1000u)!=0u:(pnc&0x100u)!=0u);
}
// Entries of the vertical cell scroll table read for each column: stride, then the last one
// read for background n. Each access the bank's cycle pattern gives steps through the table.
uvec2 cellScrollSteps(uint n,uint table,uint control){
    uint ram=reg(0x0eu),bank=table>>17u;
    if((ram&(bank<2u?0x100u:0x200u))==0u)bank&=2u;
    uint pattern=(reg(0x10u+bank*4u)<<16u)|reg(0x12u+bank*4u);
    uint count=0u,last=0u;
    bool found=false;
    for(uint slot=0u;slot<8u;slot++){
        uint access=(pattern>>(28u-slot*4u))&15u;
        if((access&14u)!=12u||(control&(1u<<((access&1u)*8u)))==0u)continue;
        if((access&1u)==n){last=count;found=true;}
        count++;
    }
    bool both=(control&0x101u)==0x101u;
    return found?uvec2(count,last):both?uvec2(2u,n):uvec2(1u,0u);
}
vec4 normalBG(uint n,uvec2 p) {
    uint ctrl=n<2u?(reg(0x28u)>>(8u*n))&255u:(reg(0x2au)>>(4u*(n-2u)))&15u;
    uint depth=n<2u?(ctrl>>4)&(n==0u?7u:3u):(ctrl>>1)&1u;
    if (depth>4u) return vec4(0);
    bool bitmap=n<2u&&(ctrl&2u)!=0u;
    uint bank=((reg(0xe4u)>>(n*4u))&7u)*256u;
    bool opaque=(reg(0x20u)&(0x100u<<n))!=0u;
    uint sx,sy;
    if(n<2u) {
        uint r=0x70u+0x10u*n;
        float zx=float(((reg(r+8u)&7u)<<16)|reg(r+10u))/65536.0;
        float zy=float(((reg(r+12u)&7u)<<16)|reg(r+14u))/65536.0;
        if(zx==0.0)zx=1.0; if(zy==0.0)zy=1.0;
        uint scrollControl=reg(0x9au);
        uint sc=(scrollControl>>(n*8u))&63u;
        float ox=float(reg(r)&2047u)+float(reg(r+2u)&0xff00u)/65536.0;
        float oy=float(reg(r+4u)&2047u)+float(reg(r+6u)&0xff00u)/65536.0;
        float row=float(p.y)*zy;
        if((sc&14u)!=0u){
            uint interval=1u<<((sc>>4u)&3u);
            if((reg(0u)&0xc0u)==0x80u)interval*=2u;
            uint tableReg=0xa0u+n*4u;
            uint table=(((reg(tableReg)&7u)<<16u)|(reg(tableReg+2u)&0xfffeu))*2u;
            uint stride=uint(bitCount(sc&14u))*4u;
            uint at=table+(p.y/interval)*stride;
            if((sc&2u)!=0u){
                ox+=float(vram16(at)&2047u)+float(vram16(at+2u)&0xff00u)/65536.0;
                at+=4u;
            }
            if((sc&4u)!=0u){
                // Vertical line scroll defines the relative source row at the
                // start of this interval; intervening lines advance by ZMY.
                row=float(vram16(at)&2047u)+float(vram16(at+2u)&0xff00u)/65536.0+
                    float(p.y%interval)*zy;
                at+=4u;
            }
            if((sc&8u)!=0u)
                zx=float(vram16(at)&7u)+float(vram16(at+2u)&0xff00u)/65536.0;
        }
        if((sc&1u)!=0u){
            uint table=(((reg(0x9cu)&7u)<<16u)|(reg(0x9eu)&0xfffeu))*2u;
            uvec2 steps=cellScrollSteps(n,table,scrollControl);
            uint at=table+((p.x/8u)*steps.x+steps.y)*4u;
            oy+=float(vram16(at)&2047u)+float(vram16(at+2u)&0xff00u)/65536.0;
        }
        sx=uint(float(p.x)*zx+ox);
        sy=uint(row+oy);
    } else {
        uint r=0x90u+(n-2u)*4u;
        sx=p.x+(reg(r)&2047u); sy=p.y+(reg(r+2u)&2047u);
    }
    uint mapOffset=(reg(0x3cu)>>(4u*n))&7u;
    if(bitmap) {
        uint dim=(ctrl>>2)&3u;
        uint width=(dim&2u)!=0u?1024u:512u;
        uint height=(dim&1u)!=0u?512u:256u;
        uint pal=((reg(0x2cu)>>(n*8u))&7u)*16u;
        return characterCC(dotColor(mapOffset*0x20000u,(sy&(height-1u))*width+(sx&(width-1u)),depth,pal,bank,opaque),(reg(0x2cu)&(0x10u<<(n*8u)))!=0u);
    }
    uint pnc=reg(0x30u+n*2u);
    uint cell=(ctrl&1u)!=0u?16u:8u;
    uint entry=(pnc&0x8000u)!=0u?2u:4u;
    uint dim=(reg(0x3au)>>(n*2u))&3u;
    uint pagesX=(dim==0u?1u:2u),pagesY=(dim==3u?2u:1u);
    uint planeW=pagesX*512u,planeH=pagesY*512u;
    sx%=planeW*2u;sy%=planeH*2u;
    uint plane=(sx/planeW)+2u*(sy/planeH);
    sx%=planeW;sy%=planeH;
    uint map=(reg(0x40u+n*4u+(plane>>1)*2u)>>((plane&1u)*8u))&63u;
    map|=mapOffset<<6u;
    uint cellsPerPage=512u/cell;
    uint pageBytes=cellsPerPage*cellsPerPage*entry;
    uint base=(map&~(pagesX*pagesY-1u))*pageBytes;
    uint page=(sx>>9u)+(sy>>9u)*pagesX;
    uint name=base+page*pageBytes+(((sy&511u)/cell)*cellsPerPage+((sx&511u)/cell))*entry;
    return patternPixel(vram16(name),vram16(name+2u),entry,pnc,cell,depth,sx,sy,bank,opaque);
}

uint vram32(uint a){return (vram16(a)<<16u)|vram16(a+2u);}
int signedField(uint v,uint bits){return int(v<<(32u-bits))>>int(32u-bits);}
float fixedField(uint a,uint bits){return float(signedField(vram32(a)&0xffffffc0u,bits))/65536.0;}
float pointField(uint a){return float(signedField(vram16(a),14u));}
// Return false for a coefficient with its transparent/select bit asserted.
bool rotationPosition(uint parameter,uvec2 p,out vec2 source) {
    uint table=(((reg(0xbcu)&7u)<<16u)|(reg(0xbeu)&0xfffeu))*2u;
    table=(table&~0x80u)|(parameter<<7u);
    vec3 st=vec3(fixedField(table,29u),fixedField(table+4u,29u),fixedField(table+8u,29u));
    vec2 dline=vec2(fixedField(table+12u,19u),fixedField(table+16u,19u));
    vec2 ddot=vec2(fixedField(table+20u,19u),fixedField(table+24u,19u));
    vec3 a=vec3(fixedField(table+28u,20u),fixedField(table+32u,20u),fixedField(table+36u,20u));
    vec3 bvec=vec3(fixedField(table+40u,20u),fixedField(table+44u,20u),fixedField(table+48u,20u));
    vec3 pivot=vec3(pointField(table+52u),pointField(table+54u),pointField(table+56u));
    vec3 center=vec3(pointField(table+60u),pointField(table+62u),pointField(table+64u));
    vec2 move=vec2(fixedField(table+68u,30u),fixedField(table+72u,30u));
    vec2 k=vec2(float(signedField(vram32(table+76u),24u)),float(signedField(vram32(table+80u),24u)))/65536.0;
    vec3 rel=st-pivot;
    rel.xy+=dline*float(p.y)+ddot*float(p.x);
    vec2 origin=vec2(dot(a,pivot-center),dot(bvec,pivot-center))+center.xy+move;
    uint kt=(reg(0xb4u)>>(parameter*8u))&255u;
    if((kt&1u)!=0u){
        float start=float(vram32(table+84u)&0xffffffc0u)/65536.0;
        float deltaY=fixedField(table+88u,26u),deltaX=fixedField(table+92u,26u);
        int index=int(floor(start+deltaY*float(p.y)+deltaX*float(p.x)));
        uint offset=(reg(0xb6u)>>(parameter*8u))&7u;
        bool compact=(kt&2u)!=0u;
        uint addr=(uint(index)+offset*65536u)*(compact?2u:4u);
        bool cram=(reg(0x0eu)&0x8000u)!=0u;
        uint value=compact?(cram?w(0x80800u+(addr&0x7feu)):vram16(addr)):
            (cram?((w(0x80800u+(addr&0x7fcu))<<16u)|w(0x80802u+(addr&0x7fcu))):vram32(addr));
        if((value&(compact?0x8000u:0x80000000u))!=0u)return false;
        float coeff=compact?float(signedField(value,15u))/1024.0:float(signedField(value,24u))/65536.0;
        uint mode=(kt>>2u)&3u;
        if(mode==0u)k=vec2(coeff);
        else if(mode==1u)k.x=coeff;
        else if(mode==2u)k.y=coeff;
        else origin.x=coeff*256.0;
    }
    source=vec2(dot(a,rel),dot(bvec,rel))*k+origin;
    return true;
}
vec4 rotationMap(uint parameter,bool second,vec2 source){
    uint ctrl=second?(reg(0x28u)&255u):(reg(0x2au)>>8u);
    uint depth=(ctrl>>4u)&7u;
    if(depth>4u)return vec4(0);
    uint bank=((second?reg(0xe4u):reg(0xe6u))&7u)*256u;
    bool opaque=(reg(0x20u)&(second?0x100u:0x1000u))!=0u;
    uint mapOffset=(reg(0x3eu)>>(parameter*4u))&7u;
    ivec2 xy=ivec2(floor(source));
    uint sx=uint(xy.x),sy=uint(xy.y);
    if((ctrl&2u)!=0u){
        uint height=(ctrl&4u)!=0u?512u:256u;
        uint pal=((second?reg(0x2cu):reg(0x2eu))&7u)*16u;
        uint over=(reg(0x3au)>>(10u+parameter*4u))&3u;
        if(over>=2u&&(xy.x<0||xy.y<0||xy.x>=512||xy.y>=int(height)))return vec4(0);
        return characterCC(dotColor(mapOffset*0x20000u,(sy&(height-1u))*512u+(sx&511u),depth,pal,bank,opaque),(reg(second?0x2cu:0x2eu)&0x10u)!=0u);
    }
    uint pnc=reg(second?0x30u:0x38u),cell=(ctrl&1u)!=0u?16u:8u;
    uint entry=(pnc&0x8000u)!=0u?2u:4u;
    uint planeControl=(reg(0x3au)>>(8u+parameter*4u))&15u;
    uint dim=planeControl&3u,over=planeControl>>2u;
    uint pagesX=(dim==0u?1u:2u),pagesY=(dim==3u?2u:1u);
    uint planeW=pagesX*512u,planeH=pagesY*512u;
    bool outside=xy.x<0||xy.y<0||xy.x>=int(planeW*4u)||xy.y>=int(planeH*4u);
    if(over==3u&&(xy.x<0||xy.y<0||xy.x>=512||xy.y>=512))return vec4(0);
    if(outside&&over==2u)return vec4(0);
    if(outside&&over==1u)return patternPixel(reg(0xb8u+parameter*2u),0u,2u,pnc,cell,depth,sx,sy,bank,opaque);
    sx%=planeW*4u;sy%=planeH*4u;
    uint plane=sx/planeW+4u*(sy/planeH);
    sx%=planeW;sy%=planeH;
    uint map=(reg(0x50u+parameter*16u+(plane>>1u)*2u)>>((plane&1u)*8u))&63u;
    map|=mapOffset<<6u;
    uint cellsPerPage=512u/cell,pageBytes=cellsPerPage*cellsPerPage*entry;
    uint base=(map&~(pagesX*pagesY-1u))*pageBytes;
    uint page=(sx>>9u)+(sy>>9u)*pagesX;
    uint name=base+page*pageBytes+(((sy&511u)/cell)*cellsPerPage+((sx&511u)/cell))*entry;
    return patternPixel(vram16(name),vram16(name+2u),entry,pnc,cell,depth,sx,sy,bank,opaque);
}
// Window coordinates are display counters, never scrolled texture coordinates.
bool normalWindowInside(uint n,uvec2 p){
    uint r=0xc0u+n*8u;
    uint tv=reg(0u),mode=tv&7u;
    bool dense=(tv&0xc0u)==0xc0u;
    uint y=dense?p.y>>1u:p.y;
    uint top=reg(r+2u)&511u,bottom=reg(r+6u)&511u;
    if(dense){
        if(bottom>=508u)return false;
        top>>=1u;bottom>>=1u;
    }
    if(y<top||y>bottom)return false;
    uint left=reg(r)&1023u,right=reg(r+4u)&1023u;
    if(left>right)return false;
    uint lr=0xd8u+n*4u,upper=reg(lr);
    if((upper&0x8000u)!=0u){
        uint table=(((upper&7u)<<16u)|(reg(lr+2u)&0xfffeu))*2u;
        uint at=table+p.y*4u;
        left=vram16(at)&1023u;right=vram16(at+2u)&1023u;
    }
    if(mode<2u){left>>=1u;right>>=1u;}
    return left<=right&&p.x>=left&&p.x<=right;
}
// Effective window area: transparency masks and color-calculation inhibit
// use the same logic; rotation selection uses it to choose parameter B.
bool windowArea(uint control,bvec2 normalInside,bool spriteInside,bool spriteEnabled){
    bool andMode=(control&128u)!=0u;
    bool result=andMode;
    for(uint i=0u;i<3u;i++){
        uint bits=(control>>(i*2u))&3u;
        if((bits&2u)==0u||(i==2u&&!spriteEnabled))continue;
        bool inside=i==2u?spriteInside:normalInside[i];
        bool hit=inside!=((bits&1u)!=0u);
        result=andMode?(result&&hit):(result||hit);
    }
    return result;
}
vec4 rotationBG(bool second,uvec2 p,bvec2 normalInside){
    uint mode=reg(0xb0u)&3u,parameter=(second||mode==1u)?1u:0u;
    if(!second&&mode==3u){
        parameter=windowArea(reg(0xd6u)&0x8fu,normalInside,false,false)?1u:0u;
    }
    vec2 source;
    bool valid=rotationPosition(parameter,p,source);
    if(!valid&&!second&&mode==2u){parameter=1u;valid=rotationPosition(parameter,p,source);}
    if(!valid)return vec4(0);
    return rotationMap(parameter,second,source);
}
""" + "\n" + VDP1.Shader + "\n" + """
#if !defined(DRAW)
const uint VDP1DISPLAY=0x181200u;
// VDP2 interprets the sprite word rather than flattening VDP1 to host RGB.
// Palette/priority decoding follows the 16 sprite-type layouts.
uint spriteWordAt(uvec2 p,uvec2 outputPixel){
    uint base=mem.words[VDP1DISPLAY>>2],width=mem.words[(VDP1DISPLAY>>2)+1u];
    uint height=mem.words[(VDP1DISPLAY>>2)+2u],bytes=mem.words[(VDP1DISPLAY>>2)+3u];
    if(width==0u||height==0u||bytes==0u)return 0u;
    if(size.width>=640u&&width==512u){outputPixel.x/=2u;p=nativePoint(outputPixel);}
    if(p.x>=width||p.y>=height)return 0u;
    uint address=base+(p.y*width+p.x)*bytes;
    uint c;
    if(size.numerator!=size.denominator){
        uvec2 sub=outputPixel-gridEnd(p);
        address=enhancedAddress(address,sub.y*planeStride()+sub.x);
        c=bytes==1u?enhancedByte(address):(enhancedByte(address)<<8)|enhancedByte(address+1u);
    }else c=bytes==1u?b(address):w(address);
    return c;
}
// layer: CLOFEN/CLOFSL bit of the source screen (NBG0-3/RBG1=0-3, RBG0=4, back=5, sprite=6).
struct ScreenDot { vec3 color; uint priority; uint ratio; bool calculate; bool shadow; uint layer; };
void insertDot(inout ScreenDot top,inout ScreenDot second,ScreenDot dot){
    if(dot.priority>=top.priority){second=top;top=dot;}
    else if(dot.priority>=second.priority)second=dot;
}
uint scrollRatio(uint n){return (reg(0x108u+(n>>1u)*2u)>>((n&1u)*8u))&31u;}
bool scrollCalc(uint n,uint flags){
    if((reg(0xecu)&(1u<<n))==0u)return false;
    uint mode=(reg(0xeeu)>>(n*2u))&3u;
    if(mode==0u)return true;
    if(mode==3u)return (flags&64u)!=0u;
    if((flags&32u)==0u)return false;
    if(mode==1u)return true;
    uint codes=reg(0x26u)>>(((reg(0x24u)>>n)&1u)*8u);
    return (codes&(1u<<((flags>>2u)&7u)))!=0u;
}
ScreenDot spritePixel(uint c){
    ScreenDot empty=ScreenDot(vec3(0),0u,0u,false,false,6u);
    uint bytes=mem.words[(VDP1DISPLAY>>2)+3u];
    if(c==0u)return empty;
    uint spctl=reg(0xe0u),type=spctl&15u;
    bool rgb=bytes==2u&&(spctl&0x20u)!=0u&&(c&0x8000u)!=0u;
    const uint priorityShift[16]=uint[16](14u,13u,14u,13u,13u,12u,12u,12u,7u,7u,6u,0u,7u,7u,6u,0u);
    const uint priorityMask[16]=uint[16](3u,7u,1u,3u,3u,7u,7u,7u,1u,1u,3u,0u,1u,1u,3u,0u);
    const uint colorMask[16]=uint[16](2047u,2047u,2047u,2047u,1023u,2047u,1023u,511u,127u,63u,63u,63u,255u,255u,255u,255u);
    const uint calcShift[16]=uint[16](11u,11u,11u,11u,10u,11u,10u,9u,0u,6u,0u,6u,0u,6u,0u,6u);
    const uint calcMask[16]=uint[16](7u,3u,7u,3u,7u,1u,3u,7u,0u,1u,0u,3u,0u,1u,0u,3u);
    uint selector=rgb?0u:(c>>priorityShift[type])&priorityMask[type];
    uint priority=(reg(0xf0u+(selector>>1u)*2u)>>((selector&1u)*8u))&7u;
    if(priority==0u)return empty;
    uint code=c&colorMask[type];
    if(!rgb&&code==0u)return empty;
    bool shadow=!rgb&&code==colorMask[type]-1u&&reg(0xe2u)!=0u;
    vec3 color=rgb?rgb555(c):palette(code+((reg(0xe6u)>>4)&7u)*256u);
    uint condition=(spctl>>12u)&3u,threshold=(spctl>>8u)&7u;
    bool blend=condition==0u?priority<=threshold:(condition==1u?priority==threshold:(condition==2u?priority>=threshold:(c&0x8000u)!=0u));
    uint ratioIndex=rgb?0u:(c>>calcShift[type])&calcMask[type];
    uint ratio=(reg(0x100u+(ratioIndex>>1u)*2u)>>((ratioIndex&1u)*8u))&31u;
    return ScreenDot(color,priority,ratio,blend&&(reg(0xecu)&0x40u)!=0u,shadow,6u);
}

bool screenOn(){return (reg(0u)&0x8000u)!=0u;}
bool spriteWindowUsed(){
    uint spctl=reg(0xe0u),type=spctl&15u;
    return (spctl&0x30u)==0x10u&&type>=2u&&type<=7u&&mem.words[(VDP1DISPLAY>>2)+3u]==2u;
}
// Everything below the sprites at one display dot, for one state of the sprite window.
struct Screens { ScreenDot top; ScreenDot under; bool colorWindow; bool spriteHidden; };
Screens screensAt(uvec2 p,bool spriteInside,bool spriteEnabled){
    uint upper=reg(0xacu);
    uint address=((upper&7u)<<16)|reg(0xaeu);
    if ((upper&0x8000u)!=0u) address+=p.y;
    bvec2 normalInside=bvec2(normalWindowInside(0u,p),normalWindowInside(1u,p));
    ScreenDot top=ScreenDot(rgb555(vram16(address*2u)),0u,(reg(0x10eu)>>8u)&31u,false,false,5u);
    ScreenDot under=top;
    uint bgon=reg(0x20u);
    for(int i=3;i>=0;i--) {
        uint n=uint(i);
        uint priority=(reg(0xf8u+(n>>1u)*2u)>>((n&1u)*8u))&7u;
        if(priority==0u||priority<under.priority||(bgon&(1u<<n))==0u||(n==0u&&(bgon&0x20u)!=0u))continue;
        uint control=(reg(0xd0u+(n>>1u)*2u)>>((n&1u)*8u))&255u;
        if(windowArea(control,normalInside,spriteInside,spriteEnabled))continue;
        vec4 dot=normalBG(n,p);
        if(dot.a!=0.0)insertDot(top,under,ScreenDot(dot.rgb,priority,scrollRatio(n),scrollCalc(n,uint(dot.a)),false,n));
    }
    for(int i=1;i>=0;i--){
        bool second=i==1;
        uint priority=reg(second?0xf8u:0xfcu)&7u;
        if((bgon&(second?0x20u:0x10u))==0u||priority==0u||priority<under.priority)continue;
        uint control=reg(second?0xd0u:0xd4u)&255u;
        if(windowArea(control,normalInside,spriteInside,spriteEnabled))continue;
        vec4 dot=rotationBG(second,p,normalInside);
        uint n=second?0u:4u;
        if(dot.a!=0.0)insertDot(top,under,ScreenDot(dot.rgb,priority,scrollRatio(n),scrollCalc(n,uint(dot.a)),false,n));
    }
    return Screens(top,under,windowArea(reg(0xd6u)>>8u,normalInside,spriteInside,spriteEnabled),
        windowArea(reg(0xd4u)>>8u,normalInside,spriteInside,spriteEnabled));
}
vec3 finalDot(Screens s,uint spriteWordValue){
    ScreenDot top=s.top,under=s.under;
    if(!s.spriteHidden){
        ScreenDot sprite=spritePixel(spriteWordValue);
        if(sprite.priority!=0u&&(!sprite.shadow||sprite.priority>=top.priority))insertDot(top,under,sprite);
    }
    vec3 color=top.color;
    if(top.shadow)color=under.color*0.5;
    else if(top.calculate&&!s.colorWindow){
        uint cc=reg(0xecu);
        if((cc&0x100u)!=0u)color=min(top.color+under.color,vec3(1));
        else {
            uint ratio=(cc&0x200u)!=0u?under.ratio:top.ratio;
            color=mix(top.color,under.color,float(ratio+1u)/32.0);
        }
    }
    // Color offset: signed 9-bit per-channel add on the final dot of the
    // top screen, selected by CLOFEN and routed to set A or B by CLOFSL.
    if(((reg(0x110u)>>top.layer)&1u)!=0u){
        uint set=0x114u+((reg(0x112u)>>top.layer)&1u)*6u;
        ivec3 o=ivec3(int(reg(set)<<23)>>23,int(reg(set+2u)<<23)>>23,int(reg(set+4u)<<23)>>23);
        ivec3 c8=ivec3(color*255.0+0.5)+o;
        color=vec3(clamp(c8,ivec3(0),ivec3(255)))/255.0;
    }
    return color;
}
// A dot between the two steps: its color as the 5 or 8 bit values it came from, then the rest.
uvec2 packDot(ScreenDot dot){
    uvec3 five=uvec3(round(dot.color*31.0));
    bool small=all(equal(vec3(five)/31.0,dot.color));
    uvec3 c=small?five:uvec3(round(dot.color*255.0));
    return uvec2(c.x|(c.y<<8u)|(c.z<<16u)|(small?0x1000000u:0u),
        dot.priority|(dot.ratio<<3u)|(dot.calculate?256u:0u)|(dot.layer<<9u));
}
ScreenDot unpackDot(uvec2 v){
    vec3 c=vec3(v.x&255u,(v.x>>8u)&255u,(v.x>>16u)&255u)/((v.x&0x1000000u)!=0u?31.0:255.0);
    return ScreenDot(c,v.y&7u,(v.y>>3u)&31u,(v.y&256u)!=0u,false,v.y>>9u);
}
uvec2 displayPoint(uvec2 spritePoint,uint field){
    return (field&3u)==3u?uvec2(spritePoint.x,spritePoint.y*2u+((field>>2)&1u)):spritePoint;
}
#endif
#if defined(DRAW)
void main() { drawDevice(); }
#elif defined(LAYERS)
void main() {
    uvec2 spritePoint=gl_GlobalInvocationID.xy;
    uint field=mem.words[(VDP1DISPLAY>>2)+4u];
    if (spritePoint.x>=size.width || spritePoint.y>=((field&8u)!=0u?size.height/2u:size.height) || !screenOn()) return;
    bool spriteEnabled=spriteWindowUsed();
    uint at=size.reserved+(spritePoint.y*size.width+spritePoint.x)*8u;
    for(uint inside=0u;inside<(spriteEnabled?2u:1u);inside++){
        Screens s=screensAt(displayPoint(spritePoint,field),inside!=0u,spriteEnabled);
        uvec2 top=packDot(s.top),under=packDot(s.under);
        scaled.words[at+inside*4u]=top.x;
        scaled.words[at+inside*4u+1u]=top.y|(s.colorWindow?0x10000u:0u)|(s.spriteHidden?0x20000u:0u);
        scaled.words[at+inside*4u+2u]=under.x;
        scaled.words[at+inside*4u+3u]=under.y;
    }
}
#else
void main() {
    uvec2 outputPixel=gl_GlobalInvocationID.xy;
    if (outputPixel.x>=size.outWidth || outputPixel.y>=size.outHeight) return;
    uint field=mem.words[(VDP1DISPLAY>>2)+4u];
    uint fieldHeight=(field&8u)!=0u?size.height/2u:size.height;
    // Present the current field at full display height (bob). Sample native and
    // enhanced VDP1 storage in physical framebuffer coordinates; background
    // scroll and rotation coordinates follow the independent VDP2 LSMD mode.
    uvec2 gridSize=gridEnd(uvec2(size.width,fieldHeight));
    uvec2 outSize=uvec2(size.outWidth,size.outHeight);
    uvec2 gridPixel=all(equal(gridSize,outSize))?outputPixel:outputPixel*gridSize/outSize;
    uvec2 spritePoint=nativePoint(gridPixel);
    if (spritePoint.x>=size.width || spritePoint.y>=fieldHeight) return;
    vec3 color=vec3(0);
    if (screenOn()) {
        uint spriteWordValue=spriteWordAt(spritePoint,gridPixel);
        bool spriteEnabled=spriteWindowUsed();
        bool spriteInside=spriteEnabled&&(spriteWordValue&0x8000u)!=0u;
#if defined(COMPOSE)
        uint at=size.reserved+(spritePoint.y*size.width+spritePoint.x)*8u+(spriteInside?4u:0u);
        uvec2 top=uvec2(scaled.words[at],scaled.words[at+1u]),under=uvec2(scaled.words[at+2u],scaled.words[at+3u]);
        Screens s=Screens(unpackDot(uvec2(top.x,top.y&0xffffu)),unpackDot(under),(top.y&0x10000u)!=0u,(top.y&0x20000u)!=0u);
#else
        Screens s=screensAt(displayPoint(spritePoint,field),spriteInside,spriteEnabled);
#endif
        color=finalDot(s,spriteWordValue);
    }
    imageStore(target,ivec2(outputPixel),vec4(color,1));
}
#endif
""";
    }
}
