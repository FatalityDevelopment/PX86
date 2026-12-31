namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed partial class VDP1
    {
        public const string Shader = """
// VDP1 drawing dispatches and VDP2 sprite scanout share the same device-local
// storage. Command packets never contain rendered pixels.
const uint VDP1VRAM=0x81200u;
const uint VDP1FB=0x101200u;
const uint VDP1PLANE=0x80000u;
uint enhancedAddress(uint nativeAddress,uint plane){return plane*VDP1PLANE+nativeAddress-VDP1FB;}
uint enhancedByte(uint a){return (scaled.words[a>>2]>>((a&3u)*8u))&255u;}
#if defined(DRAW)
uint packet(uint index) { return mem.words[size.reserved+index]; }
uint spriteByte(uint address) { return b(VDP1VRAM+(address&0x7ffffu)); }
uint spriteWord(uint address) { return (spriteByte(address)<<8)|spriteByte(address+1u); }
ivec3 components(uint c) { return ivec3(int(c&31u),int((c>>5)&31u),int((c>>10)&31u)); }
uint packColor(ivec3 c,uint source) {
    uvec3 v=uvec3(clamp(c,ivec3(0),ivec3(31)));
    // Color calculation changes the three five-bit fields, not the source RGB tag.
    return (source&0x8000u)|v.x|(v.y<<5)|(v.z<<10);
}
uint textureCode(uint base,uint dot,uint mode) {
    if(mode<2u) return (spriteByte(base+(dot>>1))>>((1u-(dot&1u))*4u))&15u;
    if(mode<5u) return spriteByte(base+dot);
    return spriteWord(base+dot*2u);
}
// End codes among the texels from first up to last, counted a word at a time. Two are enough.
uint endCodes(uint base,uint first,uint last,uint mode) {
    uint bits=mode<2u?4u:(mode<5u?8u:16u),perWord=32u/bits,count=0u;
    for(uint dot=first&~(perWord-1u);dot<last&&count<2u;dot+=perWord) {
        uint v=mem.words[(VDP1VRAM+((base+dot*bits/8u)&0x7fffcu))>>2];
        v=(v>>24)|((v>>8)&0xff00u)|((v<<8)&0xff0000u)|(v<<24);
        if(mode>=5u)v^=0x80008000u;
        v&=v>>1; v&=v>>2;
        if(bits>=8u)v&=v>>4;
        if(bits==16u)v&=v>>8;
        v&=bits==4u?0x11111111u:(bits==8u?0x01010101u:0x00010001u);
        if(dot<first)v&=0xffffffffu>>((first-dot)*bits);
        if(last-dot<perWord)v&=~(0xffffffffu>>((last-dot)*bits));
        count+=uint(bitCount(v));
    }
    return count;
}
vec2 vertex(uint n) {return vec2(int(packet(16u+n*2u)),int(packet(17u+n*2u)));}
float cross2(vec2 a,vec2 b0){return a.x*b0.y-a.y*b0.x;}
// VDP1 fills every native pixel whose center lies on or inside the edges, so
// a native pixel covers its whole square. At enhanced resolution a sample hits
// when the triangle overlaps the native pixel square around it (radius = 0.5):
// the three edge tests are widened by the square's support along each edge
// normal, plus the bounding-box axes (exact triangle/square separating axes).
bool weights(vec2 p,vec2 a,vec2 b0,vec2 c,float radius,out vec3 f) {
    float d=cross2(b0-a,c-a);
    if(abs(d)<0.0001){f=vec3(0);return false;}
    float y=cross2(p-a,c-a)/d,z=cross2(b0-a,p-a)/d;
    f=vec3(1.0-y-z,y,z);
    if(radius==0.0) return all(greaterThanEqual(f,vec3(-0.00001)));
    vec2 gy=vec2(c.y-a.y,a.x-c.x)/d,gz=vec2(a.y-b0.y,b0.x-a.x)/d,gx=-(gy+gz);
    vec3 slack=radius*vec3(abs(gx.x)+abs(gx.y),abs(gy.x)+abs(gy.y),abs(gz.x)+abs(gz.y));
    if(any(lessThan(f,-slack-vec3(0.00001))))return false;
    vec2 lo=min(min(a,b0),c)-radius,hi=max(max(a,b0),c)+radius;
    if(any(lessThan(p,lo))||any(greaterThan(p,hi)))return false;
    // Attribute the sample to the nearest interior point for texture/shading.
    f=max(f,vec3(0));f/=f.x+f.y+f.z;
    return true;
}
bool lineHit(vec2 p,vec2 a,vec2 b0,out float t) {
    vec2 delta=b0-a;
    if(abs(delta.x)>=abs(delta.y)) {
        t=delta.x==0.0?0.0:(p.x-a.x)/delta.x;
        return t>=0.0&&t<=1.0&&p.y==round(a.y+t*delta.y)&&
            (delta.x!=0.0||p.x==a.x);
    }
    t=(p.y-a.y)/delta.y;
    return t>=0.0&&t<=1.0&&p.x==round(a.x+t*delta.x);
}
bool primitiveHit(vec2 p,uint type,float radius,out vec2 uv,out vec4 shade) {
    vec2 a=vertex(0u),b0=vertex(1u),c=vertex(2u),d=vertex(3u);
    uv=vec2(0);shade=vec4(1,0,0,0);
    if(type<=1u) {
        vec2 extent=c-a;
        uv=vec2(extent.x==0.0?0.0:(p.x-a.x)/extent.x,extent.y==0.0?0.0:(p.y-a.y)/extent.y);
        if(any(lessThan(uv,vec2(0)))||any(greaterThan(uv,vec2(1)))) return false;
        shade=vec4((1.0-uv.x)*(1.0-uv.y),uv.x*(1.0-uv.y),uv.x*uv.y,(1.0-uv.x)*uv.y);
        return true;
    }
    if(type==5u||type==6u){
        float t;
        if(lineHit(p,a,b0,t)){shade=vec4(1.0-t,t,0,0);return true;}
        if(type==6u)return false;
        if(lineHit(p,b0,c,t)){shade=vec4(0,1.0-t,t,0);return true;}
        if(lineHit(p,c,d,t)){shade=vec4(0,0,1.0-t,t);return true;}
        if(lineHit(p,d,a,t)){shade=vec4(t,0,0,1.0-t);return true;}
        return false;
    }
    vec3 f;
    // Exact interior first, so samples inside either triangle keep their own
    // interpolation; only edge-square coverage falls back to the widened test.
    for(int pass=0;pass<2;pass++){
        float r=pass==0?0.0:radius;
        if(pass==1&&radius==0.0)break;
        if(weights(p,a,b0,c,r,f)){uv=vec2(f.y+f.z,f.z);shade=vec4(f,0);return true;}
        if(weights(p,a,c,d,r,f)){uv=vec2(f.y,f.y+f.z);shade=vec4(f.x,0,f.y,f.z);return true;}
    }
    // Zero-area quads occur in clipped geometry. Draw their remaining edge.
    if(abs(cross2(b0-a,c-a))+abs(cross2(c-a,d-a))<0.0001){
        float t;if(lineHit(p,a,c,t)){uv=vec2(t);shade=vec4(1.0-t,0,t,0);return true;}
    }
    return false;
}
uint calculatePixel(uint color,uint old,uint mode,vec4 shade) {
    if((mode&0x8000u)!=0u)return old|0x8000u;
    uint op=mode&7u;
    if(op==0u)return color;
    if(op==1u)return (old&0x8000u)!=0u?packColor(components(old)/2,old):old;
    if(op>=4u){
        uint address=packet(15u);
        vec3 g=vec3(0);
        for(uint i=0u;i<4u;i++) g+=vec3(components(spriteWord(address+i*2u)))*shade[i];
        color=packColor(components(color)+ivec3(round(g))-ivec3(16),color);
    }
    if(op==2u||op==6u)return packColor(components(color)/2,color);
    if((op==3u||op==7u)&&(old&0x8000u)!=0u)
        return packColor((components(color)+components(old))/2,color);
    return color;
}
void drawDevice(){
    uint kind=packet(0u);
    if(kind==2u){
        uint i=gl_GlobalInvocationID.x*16u+gl_LocalInvocationID.y;
        if(i>=packet(1u))return;
        uint at=2u+i*3u,index=packet(at),value=packet(at+1u),mask=packet(at+2u);
        mem.words[index]=(mem.words[index]&~mask)|(value&mask);
        if(size.numerator!=size.denominator && index*4u>=VDP1FB && index*4u<VDP1FB+VDP1PLANE){
            for(uint plane=0u;plane<planeStride()*planeStride();plane++){
                uint enhanced=enhancedAddress(index*4u,plane)>>2;
                scaled.words[enhanced]=(scaled.words[enhanced]&~mask)|(value&mask);
            }
        }
        return;
    }
    bool enhanced=size.numerator!=size.denominator;
    uvec2 outputPixel=gl_GlobalInvocationID.xy+gridEnd(uvec2(packet(4u),packet(5u)));
    ivec2 p=ivec2(nativePoint(outputPixel));
    uvec2 sub=outputPixel-gridEnd(uvec2(p));
    if(p.x>int(packet(6u))||p.y>int(packet(7u)))return;
    uint bytes=packet(3u),address=packet(1u)+(uint(p.y)*packet(2u)+uint(p.x))*bytes;
    if(enhanced)address=enhancedAddress(address,sub.y*planeStride()+sub.x);
    uint index=address>>2,shift=(address&3u)*8u;
    uint mask=(bytes==1u?255u:65535u)<<shift;
    uint color=packet(11u),mode=packet(9u);
    vec4 shade=vec4(1,0,0,0);
    if(kind==3u){
        if(bytes==1u)color=(color>>((1u-(uint(p.x)&1u))*8u))&255u;
    }else{
        bool doubleDensity=(packet(28u)&8u)!=0u;
        uint parity=(packet(28u)>>2)&1u;
        // Address calculation above used physical rows. Rasterization, mesh,
        // clipping and interpolation use the selected logical field lines.
        if(doubleDensity)p.y=p.y*2+int(parity);
        if((mode&0x100u)!=0u&&((p.x^p.y)&1)!=0)return;
        if((mode&0x600u)==0x600u&&p.x>=int(packet(24u))&&p.x<=int(packet(26u))&&p.y>=int(packet(25u))&&p.y<=int(packet(27u)))return;
        uint type=packet(8u);
        vec2 uv;
        vec2 samplePoint=vec2(p);
        float radius=0.0;
        if(enhanced && type<=4u){
            samplePoint=(vec2(outputPixel)+0.5)*float(size.denominator)/float(size.numerator)-0.5;
            if(doubleDensity)samplePoint.y=samplePoint.y*2.0+float(parity);
            if(type<=1u) samplePoint=clamp(samplePoint,min(vertex(0u),vertex(2u)),max(vertex(0u),vertex(2u)));
            if(type>=2u && abs(cross2(vertex(1u)-vertex(0u),vertex(2u)-vertex(0u)))+
               abs(cross2(vertex(2u)-vertex(0u),vertex(3u)-vertex(0u)))<0.0001)samplePoint=vec2(p);
            else if(type>=2u)radius=0.5;
        }
        if(!primitiveHit(samplePoint,type,radius,uv,shade))return;
        if(type<4u){
            uint tw=packet(13u),th=packet(14u),ctrl=packet(10u),cm=(mode>>3)&7u,base=packet(12u);
            uint x=uint(round(clamp(uv.x,0.0,1.0)*float(tw-1u))),y=uint(round(clamp(uv.y,0.0,1.0)*float(th-1u)));
            bool reverse=(ctrl&0x10u)!=0u;
            if(reverse)x=tw-1u-x;
            if((ctrl&0x20u)!=0u)y=th-1u-y;
            uint code=textureCode(base,y*tw+x,cm);
            // HSS disables source end-code processing, independently of ECD.
            if((mode&0x1080u)==0u){
                uint endCode=cm<2u?15u:(cm<5u?255u:0x7fffu);
                if(code==endCode)return;
                uint row=y*tw;
                if(endCodes(base,row+(reverse?x+1u:0u),row+(reverse?tw:x),cm)>=2u)return;
            }
            if(cm==5u){if((code&0x8000u)==0u&&(mode&0x40u)==0u)return;color=code;}
            else{
                uint dotMask=cm<2u?15u:(cm==2u?63u:(cm==3u?127u:255u));
                code&=dotMask;
                if(code==0u&&(mode&0x40u)==0u)return;
                color=cm==1u?spriteWord(color*8u+code*2u):(color&~dotMask)|code;
            }
        }
    }
    // Neighboring invocations share a packed framebuffer word. Compare/exchange
    // preserves both byte lanes without a storage-buffer data race.
    uint oldWord=enhanced?atomicOr(scaled.words[index],0u):atomicOr(mem.words[index],0u);
    for(;;){
        uint old=(oldWord&mask)>>shift;
        if(bytes==2u)old=((old>>8)|(old<<8))&65535u;
        uint value=kind==3u||bytes==1u?color:calculatePixel(color,old,mode,shade);
        if(bytes==2u)value=((value>>8)|(value<<8))&65535u;
        uint next=(oldWord&~mask)|((value<<shift)&mask);
        uint previous=enhanced?atomicCompSwap(scaled.words[index],oldWord,next):atomicCompSwap(mem.words[index],oldWord,next);
        if(previous==oldWord)break;
        oldWord=previous;
    }
}
#endif
""";
    }
}
