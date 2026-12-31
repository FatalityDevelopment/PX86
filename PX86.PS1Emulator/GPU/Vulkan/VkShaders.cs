namespace PX86.PS1Emulator.GPU.Vulkan
{
    internal static class VkShaders
    {
        // One lane transfers a packed pair of native 16-bit pixels. The upload
        // lane also updates the disjoint enhanced cells when scaling is enabled.
        internal const string ImageTransfer = """
#version 450
layout(local_size_x=64) in;
layout(std430, binding=0) buffer Vram { uint vram[]; };
layout(std430, binding=1) readonly buffer Transfer { uint transfer[]; };
layout(std430, binding=2) writeonly buffer Readback { uint readback[]; };
layout(std430, binding=5) buffer ScaledVram { uint scaledVram[]; };
struct Draw {
    uint kind, flags, mode, window;
    int left, top, width, height;
    int x0, y0, x1, y1, x2, y2;
    uint c0, c1, c2, uv0, uv1, uv2, clut, page;
    uint source, destination, transferWidth, transferHeight;
    uint displayFlags, count, start, unused;
};
layout(push_constant) uniform Command { Draw p; int scaleN; int scaleD; };
ivec2 xy(uint c) { return ivec2(c&1023u,(c>>16)&511u); }
ivec2 cell(ivec2 base, uint index) {
    return (base+ivec2(index%p.transferWidth,index/p.transferWidth))&ivec2(1023,511);
}
uint address(ivec2 q) { return uint(q.x+q.y*1024); }
ivec2 gridStart(ivec2 q) { return (q*scaleN+scaleD-1)/scaleD; }
void uploadPixel(ivec2 q,uint value) {
    uint a=address(q);
    uint c=(value&65535u)|((p.mode&2048u)<<4);
    bool checkMask=(p.mode&4096u)!=0u;
    if(!checkMask || (vram[a]&32768u)==0u) vram[a]=c;
    if(scaleN==scaleD) return;
    ivec2 first=gridStart(q), last=gridStart(q+1);
    int pitch=gridStart(ivec2(1024,512)).x;
    for(int y=first.y;y<last.y;++y) {
        for(int x=first.x;x<last.x;++x) {
            uint sa=uint(y*pitch+x);
            if(!checkMask || (scaledVram[sa]&32768u)==0u) scaledVram[sa]=c;
        }
    }
}
void main() {
    uint word=gl_GlobalInvocationID.x;
    uint index=word*2u;
    if(p.kind==7u) {
        uint total=p.transferWidth*p.transferHeight;
        if(index>=total) return;
        ivec2 base=xy(p.source);
        uint lo=vram[address(cell(base,index))]&65535u;
        uint hi=0u;
        if(index+1u<total) hi=vram[address(cell(base,index+1u))]&65535u;
        readback[word]=lo|(hi<<16);
    } else {
        if(index>=p.count) return;
        uint value=transfer[word];
        ivec2 base=xy(p.destination);
        uploadPixel(cell(base,p.start+index),value);
        if(index+1u<p.count) uploadPixel(cell(base,p.start+index+1u),value>>16);
    }
}
""";

        // One invocation owns one destination pixel. Storage words contain the
        // native 15-bit RGB and mask bit; extra bits are never guest-visible.
        private const string RasterSource = """
#version 450
layout(local_size_x=8, local_size_y=8) in;
layout(std430, binding=0) buffer Vram { uint vram[]; };
layout(std430, binding=1) buffer Transfer { uint transfer[]; };
layout(rgba8, binding=3) uniform image2D scanout;
struct Draw {
    uint kind, flags, mode, window;
    int left, top, width, height;
    int x0, y0, x1, y1, x2, y2;
    uint c0, c1, c2, uv0, uv1, uv2, clut, page;
    uint source, destination, transferWidth, transferHeight;
    uint displayFlags, count, start, unused;
};
layout(push_constant) uniform Command { Draw command; int scaleN; int scaleD; };
layout(std430, binding=4) readonly buffer DrawList { uvec2 bounds[1024]; Draw commands[]; };
layout(std430, binding=5) buffer ScaledVram { uint scaledVram[]; };
layout(std430, binding=6) buffer ScaledTransfer { uint scaledTransfer[]; };
layout(rgba8, binding=7) uniform readonly image2D previousScanout;
layout(std430, binding=8) buffer FrameDifference { uint frameDifference; };
shared uint changedTile;
Draw p;
bool highPass;
vec2 subPixel, textureSub;
uint highPixel;
shared uint tileMask[64];

uint address(ivec2 q) { return uint(q.x & 1023) + uint(q.y & 511)*1024u; }
// A single global sampling lattice: no rounded integer multiplier per native cell.
ivec2 gridStart(ivec2 q) { return (q*scaleN+scaleD-1)/scaleD; }
ivec2 nativeCell(ivec2 g) { return g*scaleD/scaleN; }
vec2 cellFraction(ivec2 g) { return vec2((g*scaleD)%scaleN)/float(scaleN); }
uint gridAddress(ivec2 g) { return uint(g.y*gridStart(ivec2(1024,512)).x+g.x); }
ivec2 wrappedCell(ivec2 q) { return q&ivec2(1023,511); }
uint highAddress(ivec2 q, vec2 fraction) {
    q=wrappedCell(q);
    ivec2 first=gridStart(q), last=gridStart(q+1)-1;
    ivec2 g=ivec2(floor((vec2(q)+fraction)*float(scaleN)/float(scaleD)+0.5));
    return gridAddress(clamp(g,first,last));
}
uint pack15(ivec3 c) { return uint(c.r | (c.g<<5) | (c.b<<10)); }
ivec3 unpack15(uint c) { return ivec3(c&31u,(c>>5)&31u,(c>>10)&31u); }
ivec3 rgb(uint c) { return ivec3(c&255u,(c>>8)&255u,(c>>16)&255u); }
ivec2 uv(uint c) { return ivec2(c&255u,(c>>8)&255u); }
ivec2 xy(uint c) { return ivec2(c&1023u,(c>>16)&511u); }
uint texWord(ivec2 q) {
    return (p.flags & 16u)!=0u ? transfer[address(q)] : vram[address(q)];
}
uint texel(ivec2 t) {
    ivec2 mask=ivec2(p.window&31u,(p.window>>5)&31u)*8;
    ivec2 off=ivec2((p.window>>10)&31u,(p.window>>15)&31u)*8;
    t=((t&255)&~mask)|(off&mask);
    ivec2 base=ivec2(int(p.page&15u)*64,int((p.page>>4)&1u)*256);
    uint depth=(p.page>>7)&3u;
    if(depth>=2u) {
        if(highPass) {
            uint a=highAddress(base+t,textureSub);
            return ((p.flags&16u)!=0u ? scaledTransfer[a] : scaledVram[a])&65535u;
        }
        return texWord(base+t)&65535u;
    }
    uint idx;
    if(depth==0u) idx=(texWord(base+ivec2(t.x>>2,t.y))>>((t.x&3)*4))&15u;
    else idx=(texWord(base+ivec2(t.x>>1,t.y))>>((t.x&1)*8))&255u;
    return texWord(ivec2(int(p.clut&63u)*16+int(idx),int((p.clut>>6)&511u)))&65535u;
}
const int dither[16]=int[16](-4,0,-3,1,2,-2,3,-1,-3,1,-4,0,3,-1,2,-2);
// The rasterizer protects the VRAM row parity being scanned at the time of
// the write. The command clock range comes from GPU.Advance; distributing it
// over raster rows approximates row timing without CPU pixel processing.
bool fieldProtected(int y, int row, int rows) {
    if ((p.mode & 0x480400u) != 0x480000u) return false;
    uint parity = p.mode >> 31;
    if (p.count != 0u) {
        uint lineClocks = p.displayFlags >> 20;
        uint vStart = p.displayFlags & 1023u;
        uint vEnd = (p.displayFlags >> 10) & 1023u;
        uint frameLines = p.unused & 1023u;
        uint field = (p.unused >> 10) & 1u;
        uint displayY = (p.unused >> 11) & 1u;
        uint rasterClock = p.start + (p.count * uint(2 * row + 1)) / uint(2 * rows);
        uint line = rasterClock / lineClocks;
        if (line >= frameLines) {
            line -= frameLines;
            field ^= 1u;
        }
        parity = 0u;
        if (line >= vStart && line < vEnd) parity = displayY ^ field ^ 1u;
    }
    return uint(y & 1) == parity;
}
bool shade(ivec2 q, ivec3 c, ivec2 t, int row, int rows, inout uint value) {
    if (fieldProtected(q.y, row, rows)) return false;
    if((p.mode&4096u)!=0u && (value&32768u)!=0u) return false;
    uint tex=0u;
    bool textured=(p.flags&1u)!=0u;
    if(textured) {
        tex=texel(t);
        if(tex==0u) return false;
        if((p.flags&2u)!=0u) c=unpack15(tex)*8;
        else c=min(ivec3(255),(unpack15(tex)*c)>>4);
    }
    if((p.mode&512u)!=0u && (p.flags&8u)!=0u && (!textured || (p.flags&2u)==0u))
        c+=ivec3(dither[(q.y&3)*4+(q.x&3)]);
    c=clamp(c,ivec3(0),ivec3(255))>>3;
    if((p.flags&4u)!=0u && (!textured || (tex&32768u)!=0u)) {
        ivec3 b=unpack15(value);
        switch((p.page>>5)&3u) {
            case 0u: c=(b>>1)+(c>>1); break;
            case 1u: c=min(ivec3(31),b+c); break;
            case 2u: c=max(ivec3(0),b-c); break;
            case 3u: c=min(ivec3(31),b+(c>>2)); break;
        }
    }
    value=pack15(c)|(tex&32768u)|((p.mode&2048u)<<4);
    return true;
}
void drawPixel(ivec2 q, ivec3 c, ivec2 t, int row, int rows) {
    uint a=highPass ? highPixel : address(q);
    uint value=highPass ? scaledVram[a] : vram[a];
    if(!shade(q,c,t,row,rows,value)) return;
    if(highPass) scaledVram[a]=value; else vram[a]=value;
}
void writeTransfer(ivec2 q,uint c) {
    uint a=address(q);
    if((p.mode&4096u)!=0u && (vram[a]&32768u)!=0u) return;
    vram[a]=(c&65535u)|((p.mode&2048u)<<4);
}
int edge(ivec2 a,ivec2 b,ivec2 q) { ivec2 d=b-a,r=q-a; return d.x*r.y-d.y*r.x; }
bool topLeft(ivec2 a,ivec2 b) { ivec2 d=b-a; return d.y<0 || (d.y==0 && d.x>0); }
bool inside(int e,ivec2 a,ivec2 b,int signValue) { return e*signValue>0 || (e==0 && (signValue>0?topLeft(a,b):topLeft(b,a))); }
uint displayByte(int x,int y) { uint w=vram[address(ivec2(x>>1,y))]; return (w>>((x&1)*8))&255u; }
// Scanout is a host presentation operation only. 24-bit pixels are always
// fetched from packed native VRAM; 15-bit pixels can use the enhanced surface.
ivec3 scanoutSample(ivec2 pos) {
    ivec2 base=xy(p.source);
    if((p.displayFlags&0x200000u)!=0u) {
        int x=base.x*2+pos.x*3, y=base.y+pos.y;
        return ivec3(displayByte(x,y),displayByte(x+1,y),displayByte(x+2,y));
    }
    uint a=highPass ? scaledVram[highAddress(base+pos,subPixel)] : vram[address(base+pos)];
    ivec3 c=unpack15(a);
    return (c<<3)|(c>>2);
}
ivec3 scanoutColor(ivec2 pos) {
    if((p.displayFlags&0x800000u)!=0u) return ivec3(0);
    // In 480-line interlace, consecutive VRAM rows belong to different
    // display fields. Reconstruct the missing rows from the active field
    // only (spatial/bob deinterlacing), not from the other field's time.
    // Start is the displayed field's parity relative to DisplayStart.Y.
    if((p.displayFlags&0x480000u)!=0x480000u || p.height<2)
        return scanoutSample(pos);
    int parity=int(p.start&1u);
    if((pos.y&1)==parity) return scanoutSample(pos);
    int last=p.height-1;
    last-=((last&1)^parity);
    int before=clamp(pos.y-1,parity,last);
    int after=clamp(pos.y+1,parity,last);
    return (scanoutSample(ivec2(pos.x,before))+scanoutSample(ivec2(pos.x,after))+1)>>1;
}
// Affine UV slopes are quantized before stepping, not after interpolation.
// The half-texel bias is applied at the anchor, then the integer UV is sampled.
// Choose the leftmost vertex as anchor. Keep the fixed-point sum unsigned so
// a steep slope can wrap without relying on signed overflow semantics.
ivec2 polygonUV(ivec2 a, ivec2 b, ivec2 c, ivec2 q, int area) {
    ivec2 t0=uv(p.uv0), t1=uv(p.uv1), t2=uv(p.uv2);
    ivec2 ab=b-a, ac=c-a;
    ivec2 dt1=t1-t0, dt2=t2-t0;
    ivec2 dx=((dt1*ac.y-dt2*ab.y)*4096)/area;
    ivec2 dy=((dt2*ab.x-dt1*ac.x)*4096)/area;
    ivec2 anchor=a, t=t0;
    if (b.x<=a.x && b.x<c.x) { anchor=b; t=t1; }
    else if (c.x<a.x || (b.x<=a.x && c.x<=b.x)) { anchor=c; t=t2; }
    ivec2 offset=q-anchor;
    uvec2 fixedUV=uvec2(t*4096+2048)+uvec2(dx)*uint(offset.x)+uvec2(dy)*uint(offset.y);
    return ivec2((fixedUV>>12)&255u);
}
// What a triangle needs once it covers the pixel.
void loadAttributes();
bool cover(ivec2 q, out ivec3 color, out ivec2 t) {
    if(p.kind==1u) {
        loadAttributes();
        ivec2 delta=q-ivec2(p.x0,p.y0);
        if((p.flags&32u)!=0u) delta.x=-delta.x;
        if((p.flags&64u)!=0u) delta.y=-delta.y;
        color=rgb(p.c0);
        t=uv(p.uv0)+delta;
        return true;
    }
    // Triangle, affine Gouraud and texture interpolation
    ivec2 a=ivec2(p.x0,p.y0), b=ivec2(p.x1,p.y1), c=ivec2(p.x2,p.y2);
    int area=edge(a,b,c);
    if(area==0) return false;
    int s=area>0?1:-1;
    int ea=edge(b,c,q), eb=edge(c,a,q), ec=edge(a,b,q);
    if(!inside(ea,b,c,s)||!inside(eb,c,a,s)||!inside(ec,a,b,s)) return false;
    loadAttributes();
    // The PS1 attributes are affine integers. Avoid floating-point
    // normalization turning exact integer texel coordinates into N-1.
    color=(rgb(p.c0)*ea+rgb(p.c1)*eb+rgb(p.c2)*ec)/area;
    t=ivec2(0);
    if ((p.flags&1u)!=0u) t=polygonUV(a,b,c,q,area);
    return true;
}
void raster(ivec2 local) {
    if(local.x>=p.width || local.y>=p.height) return;
    ivec2 q=local+ivec2(p.left,p.top);
    uint i=uint(local.y*p.width+local.x);
    switch(p.kind) {
        case 0u:
        case 1u: {
            ivec3 color;
            ivec2 t;
            if(cover(q,color,t)) drawPixel(q,color,t,local.y,p.height);
            break;
        }
        case 2u: { // Line: one invocation per major-axis step
            ivec2 a=ivec2(p.x0,p.y0), b=ivec2(p.x1,p.y1);
            float f=float(local.x)/float(max(1,p.x2));
            q=ivec2(round(mix(vec2(a),vec2(b),f)));
            if(q.x<p.left || q.y<p.top || q.x>p.y2 || q.y>int(p.source)) return;
            drawPixel(q,ivec3(mix(vec3(rgb(p.c0)),vec3(rgb(p.c1)),f)),ivec2(0),local.x,p.width);
            break;
        }
        case 3u: {
            ivec2 dst=xy(p.destination)+local;
            if (fieldProtected(dst.y,local.y,p.height)) return;
            vram[address(dst)]=pack15(rgb(p.c0)>>3);
            break;
        }
        case 5u: { // Snapshot source region before overlapping copy
            transfer[i]=vram[address(xy(p.source)+local)];
            break;
        }
        case 6u: writeTransfer(xy(p.destination)+local,transfer[i]); break;
        case 8u: { // Native scanout (15-bit or packed 24-bit)
            ivec2 pos=local;
            if((p.flags&512u)!=0u) {
                if(local.y>=int(p.count)) return;
                pos.y+=p.top;
            }
            ivec3 color=scanoutColor(pos);
            imageStore(scanout,pos,vec4(vec3(color)/255.0,1.0));
            break;
        }
    }
}
void highWrite(uint a,uint value) {
    if((p.mode&4096u)!=0u && (scaledVram[a]&32768u)!=0u) return;
    scaledVram[a]=(value&65535u)|((p.mode&2048u)<<4);
}
// Consistent edge evaluation for shared edges even when the coordinates are
// fractional. Both triangles use the same canonical endpoints.
float highEdge(ivec2 a,ivec2 b,ivec2 g) {
    bool reverse=a.x>b.x || (a.x==b.x && a.y>b.y);
    ivec2 first=reverse?b:a, last=reverse?a:b;
    vec2 d=vec2(last-first), r=vec2(g*scaleD-first*scaleN);
    precise float e=d.x*r.y-d.y*r.x;
    return reverse?-e:e;
}
bool insideHigh(float e,ivec2 a,ivec2 b,int signValue) {
    return e*float(signValue)>0.0 || (e==0.0 && (signValue>0?topLeft(a,b):topLeft(b,a)));
}
bool coverHigh(ivec2 g, out ivec3 color, out ivec2 t) {
    if(p.kind==1u) {
        loadAttributes();
        ivec2 delta=nativeCell(g)-ivec2(p.x0,p.y0);
        textureSub=subPixel;
        if((p.flags&32u)!=0u) { delta.x=-delta.x; textureSub.x=1.0-textureSub.x; }
        if((p.flags&64u)!=0u) { delta.y=-delta.y; textureSub.y=1.0-textureSub.y; }
        color=rgb(p.c0);
        t=uv(p.uv0)+delta;
        return true;
    }
    ivec2 a=ivec2(p.x0,p.y0), b=ivec2(p.x1,p.y1), c=ivec2(p.x2,p.y2);
    int area=edge(a,b,c);
    if(area==0) return false;
    int signValue=area>0?1:-1;
    float ea=highEdge(b,c,g), eb=highEdge(c,a,g), ec=highEdge(a,b,g);
    if(!insideHigh(ea,b,c,signValue)||!insideHigh(eb,c,a,signValue)||!insideHigh(ec,a,b,signValue)) return false;
    loadAttributes();
    textureSub=subPixel;
    vec3 w=vec3(ea,eb,ec)/(float(area)*float(scaleN));
    // Difference form preserves constant attributes exactly, even at
    // fractional sample positions (no 247.999 -> 247 color loss).
    color=ivec3(vec3(rgb(p.c0))+vec3(rgb(p.c1)-rgb(p.c0))*w.y+vec3(rgb(p.c2)-rgb(p.c0))*w.z);
    t=ivec2(0);
    if ((p.flags&1u)!=0u) {
        // Evaluate the enhanced sample inside the actual triangle.
        // The native fixed-point anchor/slope stepping can extrapolate
        // outside its UV range at fractional edge samples. In particular
        // a negative coordinate wraps to texel 255 in the texture page.
        ivec2 t0=uv(p.uv0), t1=uv(p.uv1), t2=uv(p.uv2);
        precise vec2 sourceUV=vec2(t0)+vec2(t1-t0)*w.y+vec2(t2-t0)*w.z;
        sourceUV=clamp(sourceUV,vec2(min(t0,min(t1,t2))),vec2(max(t0,max(t1,t2))));
        if (((p.page>>7)&3u)>=2u) {
            // Keep the continuous enhanced lattice for render-to-texture.
            textureSub=fract(sourceUV);
            t=ivec2(floor(sourceUV));
        } else {
            // Indexed textures contain native texels, not enhanced
            // color samples. The native bias is half a texel at a pixel's
            // corner, so each enhanced sample is taken from its centre,
            // half a pixel back: the samples of one native pixel surround
            // the native coordinate, and a polygon's last ones stay inside
            // its texture instead of reading the texel past its edge.
            float back=(float(scaleD)/float(2*scaleN)-0.5)/float(area);
            vec2 shift=vec2((a.x-c.x)-(a.y-c.y),(b.x-a.x)-(b.y-a.y))*back;
            precise vec2 centreUV=vec2(t0)+vec2(t1-t0)*(w.y+shift.x)+vec2(t2-t0)*(w.z+shift.y);
            centreUV=clamp(centreUV,vec2(min(t0,min(t1,t2))),vec2(max(t0,max(t1,t2))));
            t=ivec2(floor(centreUV+0.5));
        }
    }
    return true;
}
void rasterHigh(ivec2 local) {
    if(p.kind==0u || p.kind==1u) {
        ivec2 first=gridStart(ivec2(p.left,p.top));
        ivec2 extent=gridStart(ivec2(p.left+p.width,p.top+p.height))-first;
        if(any(greaterThanEqual(local,extent))) return;
        ivec2 g=first+local, q=nativeCell(g);
        subPixel=cellFraction(g);
        highPixel=gridAddress(g);
        ivec3 color;
        ivec2 t;
        if(coverHigh(g,color,t)) drawPixel(q,color,t,q.y-p.top,p.height);
        return;
    }
    if(p.kind==8u) {
        ivec2 pos=local;
        ivec2 gridExtent=gridStart(ivec2(p.width,p.height));
        bool standard=p.transferWidth!=0u && p.transferHeight!=0u;
        ivec2 outputExtent=standard?ivec2(p.transferWidth,p.transferHeight):gridExtent;
        ivec2 extent=outputExtent;
        if((p.flags&512u)!=0u) {
            int first=standard?(p.top*outputExtent.y+p.height-1)/p.height:gridStart(ivec2(0,p.top)).y;
            int last=standard?((p.top+int(p.count))*outputExtent.y+p.height-1)/p.height:gridStart(ivec2(0,p.top+int(p.count))).y;
            extent.y=last-first;
            pos.y+=first;
        }
        if(any(greaterThanEqual(local,extent))) return;
        // Map output pixels to the existing VRAM lattice. A narrow/short
        // display crop cannot change allocations or guest VRAM addressing.
        ivec2 g=standard?pos*gridExtent/outputExtent:pos;
        ivec2 cell=nativeCell(g);
        subPixel=cellFraction(g);
        imageStore(scanout,pos,vec4(vec3(scanoutColor(cell))/255.0,1.0));
        return;
    }
    // Transfers use one invocation per native word/pixel. Its scaled samples
    // occupy a disjoint interval of the global lattice, including wrapped VRAM.
    if(local.x>=p.width || local.y>=p.height) return;
    uint i=uint(local.y*p.width+local.x);
    ivec2 q=local, source=ivec2(0);
    switch(p.kind) {
        case 2u: {
            float f=float(local.x)/float(max(1,p.x2));
            q=ivec2(round(mix(vec2(p.x0,p.y0),vec2(p.x1,p.y1),f)));
            if(q.x<p.left || q.y<p.top || q.x>p.y2 || q.y>int(p.source)) return;
            break;
        }
        case 3u: q=xy(p.destination)+local; if(fieldProtected(q.y,local.y,p.height)) return; break;
        case 5u: q=xy(p.source)+local; break;
        case 6u: q=xy(p.destination)+local; source=xy(p.source)+local; break;
        case 11u: break;
        default: return;
    }
    q=wrappedCell(q);
    ivec2 first=gridStart(q), last=gridStart(q+1);
    for(int y=first.y;y<last.y;y++) for(int x=first.x;x<last.x;x++) {
        ivec2 g=ivec2(x,y);
        highPixel=gridAddress(g);
        subPixel=cellFraction(g); textureSub=subPixel;
        switch(p.kind) {
            case 2u: {
                float f=float(local.x)/float(max(1,p.x2));
                drawPixel(q,ivec3(mix(vec3(rgb(p.c0)),vec3(rgb(p.c1)),f)),ivec2(0),local.x,p.width);
                break;
            }
            case 3u: scaledVram[highPixel]=pack15(rgb(p.c0)>>3); break;
            case 5u: scaledTransfer[highPixel]=scaledVram[highPixel]; break;
            case 6u: highWrite(highPixel,scaledTransfer[highAddress(source,subPixel)]); break;
            case 11u: scaledVram[highPixel]=vram[address(q)]; break;
        }
    }
}
""";

        // Apart, because some drivers lose the device when these barriers share a shader with other work.
        internal const string Raster = RasterSource + "\n" + """
void loadAttributes() { }
void main() {
    p=command;
    highPass=(p.kind&0x80000000u)!=0u;
    p.kind&=0x7fffffffu;
    ivec2 local=ivec2(gl_GlobalInvocationID.xy);
    if(highPass) rasterHigh(local); else raster(local);
}
""";

        internal const string RasterBatch = RasterSource + "\n" + """
// Bit 31 of the lower right corner: the draw needs the pixel below it.
shared uint tileOrdered[64];
uint current;
void loadAttributes() {
    p.c0=commands[current].c0; p.c1=commands[current].c1; p.c2=commands[current].c2;
    p.uv0=commands[current].uv0; p.uv1=commands[current].uv1; p.uv2=commands[current].uv2;
    p.clut=commands[current].clut; p.page=commands[current].page; p.window=commands[current].window;
}
bool surface(uint index,ivec2 g,ivec2 q,inout uint value) {
    uvec2 b=bounds[index];
    ivec2 first=ivec2(b.x&65535u,b.x>>16), last=ivec2(b.y&65535u,(b.y>>16)&32767u);
    if(any(lessThan(q,first)) || any(greaterThanEqual(q,last))) return false;
    current=index;
    p.kind=commands[index].kind; p.flags=commands[index].flags&~16u; p.mode=commands[index].mode;
    p.left=first.x; p.top=first.y; p.width=last.x-first.x; p.height=last.y-first.y;
    p.x0=commands[index].x0; p.y0=commands[index].y0;
    if(p.kind==0u) {
        p.x1=commands[index].x1; p.y1=commands[index].y1;
        p.x2=commands[index].x2; p.y2=commands[index].y2;
    }
    if((p.mode&0x480400u)==0x480000u) {
        p.count=commands[index].count; p.displayFlags=commands[index].displayFlags;
        p.start=commands[index].start; p.unused=commands[index].unused;
    }
    ivec3 color;
    ivec2 t;
    if(!(highPass ? coverHigh(g,color,t) : cover(q,color,t))) return false;
    return shade(q,color,t,q.y-p.top,p.height,value);
}
void main() {
    p=command;
    highPass=(p.kind&0x80000000u)!=0u;
    ivec2 local=ivec2(gl_GlobalInvocationID.xy);
    ivec2 origin=ivec2(p.left,p.top);
    ivec2 extent=ivec2(p.width,p.height);
    if(highPass) { extent=gridStart(origin+extent)-gridStart(origin); origin=gridStart(origin); }
    ivec2 tile=ivec2(gl_WorkGroupID.xy)*8+origin;
    ivec2 tileFirst=tile, tileLast=tile+7;
    if(highPass) { tileFirst=nativeCell(tileFirst); tileLast=nativeCell(tileLast); }
    uint lane=gl_LocalInvocationIndex;
    uint list=p.start, count=p.count;
    // Each lane reads eight contiguous draws of the list for its tile.
    uint mask=0u, ordered=0u;
    uint firstCommand=lane*8u;
    for (uint bit=0u; bit<8u && firstCommand+bit<count; ++bit) {
        uvec2 b=bounds[list+firstCommand+bit];
        if (int(b.x&65535u)<=tileLast.x && int(b.x>>16)<=tileLast.y &&
            int(b.y&65535u)>tileFirst.x && int((b.y>>16)&32767u)>tileFirst.y) {
            mask |= 1u<<bit;
            ordered |= (b.y>>31)<<bit;
        }
    }
    tileMask[lane]=mask;
    tileOrdered[lane]=ordered;
    barrier();
    if (any(greaterThanEqual(local,extent))) return;
    ivec2 g=local+origin, q=g;
    if(highPass) {
        q=nativeCell(g);
        subPixel=cellFraction(g); textureSub=subPixel;
        highPixel=gridAddress(g);
    }
    uint a=highPass ? highPixel : address(q);
    uint value=0u;
    // The last solid draw hides all before it. Only what needs the pixel below follows on top.
    int solid=-1;
    int slots=int((count+7u)/8u);
    for (int slot=slots-1; slot>=0 && solid<0; --slot) {
        uint bits=tileMask[slot]&~tileOrdered[slot];
        while (bits!=0u) {
            int bit=findMSB(bits);
            bits^=1u<<uint(bit);
            if(surface(list+uint(slot*8+bit),g,q,value)) { solid=slot*8+bit; break; }
        }
    }
    bool written=solid>=0;
    if(!written) value=highPass ? scaledVram[a] : vram[a];
    for (int slot=max(solid,0)/8; slot<slots; ++slot) {
        uint bits=tileOrdered[slot];
        while (bits!=0u) {
            int bit=findLSB(bits);
            bits&=bits-1u;
            if(slot*8+bit>solid && surface(list+uint(slot*8+bit),g,q,value)) written=true;
        }
    }
    if(!written) return;
    if(highPass) scaledVram[a]=value; else vram[a]=value;
}
""";

        internal const string Compare = RasterSource + "\n" + """
void loadAttributes() { }
void main() {
    p=command;
    // Compare only the actual presented extent, not offscreen VRAM. Each
    // 8x8 workgroup checks a 32x32 tile and contributes at most one global atomic.
    if (gl_LocalInvocationIndex == 0u) changedTile=0u;
    barrier();
    ivec2 origin=ivec2(gl_WorkGroupID.xy)*32+ivec2(gl_LocalInvocationID.xy);
    bool changed=false;
    for (int y=0; y<32 && !changed; y+=8) {
        for (int x=0; x<32; x+=8) {
            ivec2 pos=origin+ivec2(x,y);
            if (pos.x<p.width && pos.y<p.height &&
                any(notEqual(imageLoad(scanout,pos),imageLoad(previousScanout,pos)))) {
                changed=true;
                break;
            }
        }
    }
    if (changed) atomicOr(changedTile,1u);
    barrier();
    if (gl_LocalInvocationIndex == 0u && changedTile!=0u) atomicOr(frameDifference,1u);
}
""";
    }
}
