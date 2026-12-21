// Kelvin fragment ubershader body. The .frag files select a variant:
// KELVIN_SAMPLED_ONLY drops the software texture sampler (every fetching stage
// uses a decoded or attachment image), which cuts the register footprint of
// the pixel shader by about 40%. Depth is always exported: the attachment is
// also written by copies and compute resolves, and early depth testing then
// rejected whole hierarchical-Z tiles incorrectly (BIOS animation).
#include "Kelvin.glsl"
            layout(location=0) in vec4 primary;
            layout(location=1) in vec4 secondary;
            layout(location=2) in vec4 texCoord[4];
            layout(location=6) in float fog;
            layout(location=7) in vec4 backPrimary;
            layout(location=8) in vec4 backSecondary;
            layout(location=0) out vec4 color;
            layout(set=1,binding=0) uniform sampler2D enhancedColor[8];
            // Textures decoded for this batch (all levels, cube faces as layers);
            // the size is DecodedEntries (KelvinDecode.cs).
            layout(set=2,binding=0) uniform sampler2DArray decodedTexture[160];
            // Combiner register file. Selectors come from the draw's state and are
            // the same for every pixel, so a uniform switch picks a plain register:
            // no indexed array (indexed VGPRs / scratch on the host GPU). Combiners
            // write only registers 4, 5 and 8-13 (v0, v1, t0-t3, spare0, spare1);
            // 1-3 are the constants and fog, 14 and 15 belong to the final
            // combiner, and 0, 6 and 7 always read as zero.
            vec4 r1,r2,r3,r4,r5,r8,r9,r10,r11,r12,r13,r14,r15;
            vec4 R(uint i) {
                switch(i) {
                    case 1u: return r1;
                    case 2u: return r2;
                    case 3u: return r3;
                    case 4u: return r4;
                    case 5u: return r5;
                    case 8u: return r8;
                    case 9u: return r9;
                    case 10u: return r10;
                    case 11u: return r11;
                    case 12u: return r12;
                    case 13u: return r13;
                    case 14u: return r14;
                    case 15u: return r15;
                    default: return vec4(0);
                }
            }
            void W(uint i,vec4 v) {
                switch(i) {
                    case 4u: r4=v; break;
                    case 5u: r5=v; break;
                    case 8u: r8=v; break;
                    case 9u: r9=v; break;
                    case 10u: r10=v; break;
                    case 11u: r11=v; break;
                    case 12u: r12=v; break;
                    case 13u: r13=v; break;
                }
            }
#include "KelvinTexel.glsl"
            int coord(int p,int size,uint mode) {
                if(mode==1u) {
                    if((size&(size-1))==0) return p&(size-1);
                    return p>=0?p%size:size-1-(-(p+1)%size);
                }
                if(mode==2u) {
                    int period=2*size;
                    int v;
                    if((size&(size-1))==0) v=p&(period-1);
                    else v=p>=0?p%period:period-1-(-(p+1)%period);
                    return v<size?v:period-1-v;
                }
                if(mode==4u&&(p<0||p>=size)) return -1;
                return clamp(p,0,size-1);
            }
            // The value of a tap outside a border-addressed texture.
            vec4 borderTexel(uint type,uint word) {
                if(isDepthTexture(type)) return vec4(depthValue(type,(type==0x2Cu||type==0x2Du||type==0x30u||type==0x31u)?word&65535u:word),0.0,0.0,1.0);
                if(type==0x32u||type==0x35u) return vec4(float(word&65535u),0.0,0.0,1.0);
                if(type==0x33u||type==0x36u) return vec4(float(word&65535u),float(word>>16u),0.0,1.0);
                return argb(word);
            }
            // Projective division and interpolants can yield NaN, infinity,
            // or values outside the signed integer texel domain. Float-to-int
            // conversion is undefined there. Reduce only out-of-domain values;
            // ordinary coordinates retain their original precision and phase.
            float boundedTexelCoordinate(float p,int size,uint mode) {
                const float limit=1073741824.0;
                if(abs(p)<limit) return p;
                if(isnan(p)) return 0.0;
                if(mode==1u||mode==2u) {
                    if(isinf(p)) return 0.0;
                    uint period=uint(mode==1u?size:2*size);
                    // At this magnitude every finite float is an integer.
                    // Reduce its exact significand and exponent; float mod
                    // loses the remainder for very large non-power-of-two sizes.
                    uint bits=floatBitsToUint(abs(p));
                    uint shift=((bits>>23u)&255u)-150u;
                    uint r=((bits&0x7fffffu)|0x800000u)%period;
                    // The largest finite float requires at most 13 iterations.
                    // period <= 131070, so the intermediate fits in uint.
                    [[dont_unroll]] for(uint i=0u;i<13u&&shift!=0u;i++) {
                        uint n=min(shift,8u);
                        r=(r<<n)%period;
                        shift-=n;
                    }
                    if(p<0.0&&r!=0u) r=period-r;
                    return float(r);
                }
                return p<0.0?-limit:limit;
            }
            // One level of a border-addressed decoded texture: the software
            // sampler's taps, wrap and border rules, on decoded texels.
            vec4 decodedTap(uint index,uint stage,ivec2 c,ivec2 size,uint mode,uint level) {
                int x=coord(c.x,size.x,mode&7u), y=coord(c.y,size.y,(mode>>8u)&7u);
                if(x<0||y<0) return borderTexel(d(284u+stage*16u+4u),reg(0x180Cu+stage*4u));
                return texelFetch(decodedTexture[index],ivec3(x,y,0),int(level));
            }
            vec4 decodedBorder(uint index,uint stage,vec2 p,ivec2 size,uint level,bool linear,uint mode) {
                p=vec2(boundedTexelCoordinate(p.x,size.x,mode&7u),boundedTexelCoordinate(p.y,size.y,(mode>>8u)&7u));
                if(!linear) return decodedTap(index,stage,ivec2(floor(p)),size,mode,level);
                p-=0.5; ivec2 b=ivec2(floor(p)); vec2 f=fract(p);
                return mix(mix(decodedTap(index,stage,b,size,mode,level),decodedTap(index,stage,b+ivec2(1,0),size,mode,level),f.x),
                    mix(decodedTap(index,stage,b+ivec2(0,1),size,mode,level),decodedTap(index,stage,b+ivec2(1),size,mode,level),f.x),f.y);
            }
            // Face order is +X,-X,+Y,-Y,+Z,-Z. Project by the major axis.
            vec3 cubeCoordinate(vec3 v) {
                vec3 a=abs(v);
                vec2 st;
                float axis,face;
                if(a.x>=a.y&&a.x>=a.z) {
                    axis=a.x; face=v.x>=0.0?0.0:1.0;
                    st=vec2(v.x>=0.0?-v.z:v.z,-v.y);
                } else if(a.y>=a.z) {
                    axis=a.y; face=v.y>=0.0?2.0:3.0;
                    st=vec2(v.x,v.y>=0.0?v.z:-v.z);
                } else {
                    axis=a.z; face=v.z>=0.0?4.0:5.0;
                    st=vec2(v.z>=0.0?v.x:-v.x,-v.y);
                }
                return vec3(st/max(axis,1e-30)*0.5+0.5,face);
            }
            vec4 samplePoint(TextureLevelState t,ivec3 p) {
                ivec3 size=t.logicalSize;
                if(t.cube) p=clamp(p,ivec3(0),size-1);
                else {
                    for(int i=0;i<3;i++) {
                        if(i==2&&size.z==1) { p.z=0; continue; }
                        if(t.border&&(t.addressMode[i]==4u||t.addressMode[i]==5u)) {
                            int physical=int(t.physicalSize[i]);
                            p[i]=clamp(p[i],-t.origin[i],physical-t.origin[i]-1);
                        } else {
                            p[i]=coord(p[i],size[i],t.addressMode[i]);
                            if(p[i]<0) return borderTexel(t.type,t.borderWord);
                        }
                    }
                }
                return texelPrepared(t,p+t.origin);
            }
            vec4 texturePlane(TextureLevelState t,vec2 p,int z,bool linear) {
                if(linear) p-=0.5;
                ivec2 base=ivec2(floor(p)); vec2 f=fract(p);
                vec4 taps[4];
                [[dont_unroll]] for(uint tap=0u;tap<(linear?4u:1u);++tap) {
                    ivec2 offset=ivec2(int(tap&1u),int(tap>>1u));
                    taps[tap]=samplePoint(t,ivec3(base+offset,z));
                }
                if(!linear) return taps[0];
                return mix(mix(taps[0],taps[1],f.x),mix(taps[2],taps[3],f.x),f.y);
            }
            vec4 textureLevel(uint stage,uint level,uint face,vec3 p,bool linear) {
                TextureLevelState t=prepareTextureLevel(284u+stage*16u,level,face);
                uvec3 mode=t.cube?uvec3(3u):t.addressMode;
                p=vec3(boundedTexelCoordinate(p.x,t.logicalSize.x,mode.x),
                    boundedTexelCoordinate(p.y,t.logicalSize.y,mode.y),
                    boundedTexelCoordinate(p.z,t.logicalSize.z,mode.z));
                bool volume=d(284u+stage*16u+10u)!=1u;
                float z=volume?(linear?p.z-0.5:p.z):0.0;
                int base=int(floor(z));
                vec4 planes[2];
                [[dont_unroll]] for(uint plane=0u;plane<(volume&&linear?2u:1u);++plane)
                    planes[plane]=texturePlane(t,p.xy,base+int(plane),linear);
                if(!volume||!linear) return planes[0];
                return mix(planes[0],planes[1],fract(z));
            }
            // An attachment texel; p is already wrapped and offset to the target.
            vec4 enhancedPoint(ivec2 p,uint slot) {
                vec4 c=texelFetch(enhancedColor[(slot&15u)-1u],p,0);
                uint alpha=slot>>4u;
                if(alpha==3u) c.rgb=round(clamp(c.rgb,0.0,1.0)*vec3(31,63,31))/vec3(31,63,31);
                if(alpha!=0u) c.a=alpha==1u?0.0:1.0;
                return c;
            }
            // The guest texels of an attachment-served texture (RGB565 or 32-bit
            // color, one level, no border color), at native size.
            vec4 guestColorPoint(uint stage,ivec2 p,ivec2 size,uint mode) {
                uint e=284u+stage*16u,type=d(e+4u),pitch=d(e+3u),bytes=d(e+7u);
                p=ivec2(coord(p.x,size.x,mode&7u),coord(p.y,size.y,(mode>>8u)&7u));
                uint at=pitch!=0u?uint(p.y)*pitch+uint(p.x)*bytes:
                    morton(uint(p.x),uint(p.y),uint(findMSB(size.x)),uint(findMSB(size.y)))*bytes;
                uint word=textureRead(d(e)+at,bytes);
                if(bytes==2u) return vec4(rgb565(word),1.0);
                vec4 c=argb(word);
                if(type==0x07u||type==0x1Eu) c.a=1.0;
                return c;
            }
            vec4 guestColor(uint stage,vec2 p,bool linear,uint mode) {
                ivec2 size=ivec2(d(284u+stage*16u+1u),d(284u+stage*16u+2u));
                p=vec2(boundedTexelCoordinate(p.x,size.x,mode&7u),boundedTexelCoordinate(p.y,size.y,(mode>>8u)&7u));
                if(linear) p-=0.5;
                ivec2 base=ivec2(floor(p)); vec2 f=linear?fract(p):vec2(0.0);
                vec4 result=vec4(0.0);
                [[dont_unroll]] for(uint tap=0u;tap<(linear?4u:1u);++tap) {
                    ivec2 offset=ivec2(int(tap&1u),int(tap>>1u));
                    vec2 w=mix(1.0-f,f,vec2(offset));
                    result+=w.x*w.y*guestColorPoint(stage,base+offset,size,mode);
                }
                return result;
            }
            vec4 enhancedTexture(uint stage,vec2 p,bool linear) {
                uint e=284u+stage*16u,slot=pc.enhancedIndex[stage]&255u;
                uint extentBits=pc.enhancedExtent[stage],start=pc.enhancedOrigin[stage];
                ivec2 size=ivec2(extentBits&65535u,extentBits>>16u),origin=ivec2(start&65535u,start>>16u);
                vec2 guestPosition=p;
                p*=vec2(size)/vec2(d(e+1u),d(e+2u));
                uint mode=reg(0x19BCu+stage*4u);
                p=vec2(boundedTexelCoordinate(p.x,size.x,mode&7u),
                    boundedTexelCoordinate(p.y,size.y,(mode>>8u)&7u));
                if(linear) p-=0.5;
                ivec2 a=ivec2(floor(p)),b=a+(linear?1:0); vec2 f=fract(p);
                // Wrap each column and row once; the taps combine them.
                a=ivec2(coord(a.x,size.x,mode&7u),coord(a.y,size.y,(mode>>8u)&7u));
                b=ivec2(coord(b.x,size.x,mode&7u),coord(b.y,size.y,(mode>>8u)&7u));
                if((pc.enhancedIndex[stage]&0x10000u)!=0u) {
                    // The attachment covers texels [0,origin) of the texture. A
                    // sample whose taps all lie there uses it; any other one is
                    // filtered from guest memory, where every texel is current.
                    if(any(greaterThanEqual(max(a,b),origin))) return guestColor(stage,guestPosition,linear,mode);
                } else { a+=origin; b+=origin; }
                vec4 c=enhancedPoint(a,slot);
                if(!linear) return c;
                return mix(mix(c,enhancedPoint(ivec2(b.x,a.y),slot),f.x),
                    mix(enhancedPoint(ivec2(a.x,b.y),slot),enhancedPoint(b,slot),f.x),f.y);
            }
            vec4 textureSample(uint stage,vec3 uv,bool cubeMode) {
                uint e=284u+stage*16u,filterWord=reg(0x19F4u+stage*4u),control=reg(0x19CCu+stage*4u);
                uint face=0u;
                if(cubeMode||d(e+11u)!=0u) {
                    vec3 mapped=cubeCoordinate(uv);
                    if(d(e+11u)!=0u) face=uint(mapped.z);
                    uv=vec3(mapped.xy,0.0);
                }
                bool rect=d(e+3u)!=0u;
                vec3 p=rect?uv:uv*vec3(d(e+1u),d(e+2u),d(e+10u));
                if(d(e+10u)==1u) p.z=0.0;
                float rho=max(length(dFdx(p)),length(dFdy(p)));
                float lod=log2(max(rho,0.00001))+float(bitfieldExtract(int(filterWord),0,13))/256.0;
                // NaN has no ordered LOD; select the base level rather than
                // converting an indeterminate value to an unsigned mip index.
                if(isnan(lod)) lod=0.0;
                uint levels=clamp(d(e+6u),1u,15u);
                uint minFilter=(filterWord>>16u)&63u,magFilter=(filterWord>>24u)&15u;
                if(pc.operation!=4u&&(pc.enhancedIndex[stage]&255u)!=0u&&!cubeMode) return enhancedTexture(stage,p.xy,lod>0.0?minFilter==2u:magFilter==2u);
                bool mipmapped=!rect&&levels>1u&&minFilter>=3u;
                bool trilinear=false,linear=lod>0.0?minFilter==2u:magFilter==2u;
                uint level=0u, count=1u;
                if(mipmapped) {
                    float maxLod=min(float((control>>6u)&4095u)/256.0,float(levels-1u));
                    float minLod=min(float((control>>18u)&4095u)/256.0,maxLod);
                    lod=clamp(clamp(lod,minLod,maxLod),0.0,float(levels-1u));
                    trilinear=minFilter==5u||minFilter==6u;
                    linear=minFilter==4u||minFilter==6u;
                    level=min(uint(trilinear?floor(lod):round(lod)),levels-1u);
                    count=trilinear&&level+1u<levels?2u:1u;
                }
                // A texture decoded for this batch is filtered by the sampler
                // chosen from the same filter and address registers; the NV2A
                // level of detail above selects the level (a non-mipmapped
                // stage binds the base level only, so it only picks min/mag).
                uint decoded=(pc.enhancedIndex[stage]>>8u)&255u;
                if(decoded!=0u) {
                    uint addressMode=reg(0x19BCu+stage*4u);
                    if(d(e+11u)==0u&&((addressMode&7u)==4u||((addressMode>>8u)&7u)==4u)) {
                        ivec2 full=ivec2(d(e+1u),d(e+2u));
                        vec4 borders[2];
                        [[dont_unroll]] for(uint i=0u;i<count;++i) {
                            ivec2 size=max(ivec2(1),full>>int(level+i));
                            borders[i]=decodedBorder(decoded-1u,stage,mipmapped?uv.xy*vec2(size):p.xy,size,level+i,linear,addressMode);
                        }
                        return count==1u?borders[0]:mix(borders[0],borders[1],fract(lod));
                    }
                    vec2 st=rect?uv.xy/vec2(d(e+1u),d(e+2u)):uv.xy;
                    return textureLod(decodedTexture[decoded-1u],vec3(st,float(face)),lod);
                }
#ifdef KELVIN_SAMPLED_ONLY
                return vec4(0); // never selected for a draw with a software-sampled stage
#else
                vec4 samples[2];
                [[dont_unroll]] for(uint i=0u;i<count;++i) {
                    uint at=level+i;
                    vec3 scale=vec3(max(1u,d(e+1u)>>at),max(1u,d(e+2u)>>at),max(1u,d(e+10u)>>at));
                    samples[i]=textureLevel(stage,at,face,mipmapped?uv*scale:p,linear);
                }
                return count==1u?samples[0]:mix(samples[0],samples[1],fract(lod));
#endif
            }
            // Dot texture operations use a separate scalar intermediate, not the combiner RGBA.
            uint dotSource(uint stage) {
                return stage==1u?0u:((reg(0x1998u)>>(16u+(stage-2u)*4u))&3u);
            }
            vec3 dotVector(vec4 value,uint mapping) {
                if(mapping==0u) return value.rgb;
                vec3 bytes=value.rgb*255.0;
                if(mapping==1u) return (bytes-128.0)/127.0;
                vec3 signedBytes=bytes-256.0*step(vec3(128.0),bytes);
                if(mapping==2u) return (signedBytes+0.5)/127.5;
                if(mapping==3u) return signedBytes/127.0;
                uvec4 bytes4=uvec4(floor(clamp(value,0.0,1.0)*255.0+0.5));
                vec2 hilo=vec2((bytes4.a<<8u)|bytes4.r,(bytes4.g<<8u)|bytes4.b);
                if(mapping==4u) return vec3(hilo/65535.0,1.0);
                vec2 xy;
                if(mapping==5u) xy=(hilo-32768.0)/32767.0;
                else {
                    xy=hilo-65536.0*step(vec2(32768.0),hilo);
                    xy=mapping==6u?(xy+0.5)/32767.5:xy/32767.0;
                }
                return vec3(xy,sqrt(max(0.0,1.0-dot(xy,xy))));
            }
            float stageDot(uint stage,vec3 uv) {
                uint mapping=(reg(0x1998u)>>((stage-1u)*4u))&15u;
                return dot(uv,dotVector(R(8u+dotSource(stage)),mapping));
            }
            vec3 reflectionDirection(vec3 normal,vec3 eye) {
                float squared=dot(normal,normal);
                return squared>0.0?normal*(2.0*dot(normal,eye)/squared)-eye:-eye;
            }
            vec4 inputValue(uint field,bool alpha) {
                vec4 v=R(field&15u);
                if((field&16u)!=0u) v=vec4(v.a);
                else if(alpha) v=vec4(v.b);
                switch(field>>5u) {
                    case 0u: return max(v,0);
                    case 1u: return 1.0-max(v,0);
                    case 2u: return 2.0*max(v,0)-1.0;
                    case 3u: return 1.0-2.0*max(v,0);
                    case 4u: return max(v,0)-0.5;
                    case 5u: return 0.5-max(v,0);
                    case 6u: return v;
                    default: return -v;
                }
            }
            vec4 scaleOutput(vec4 v,uint flags) {
                uint op=(flags>>15u)&7u;
                if((op&1u)!=0u) v-=0.5;
                if(op==2u||op==3u) v*=2.0;
                if(op==4u) v*=4.0;
                if(op==6u) v*=0.5;
                return clamp(v,-1,1);
            }
            // An input that reads a zero register (0, 6, 7) unmapped or signed-identity.
            bool zeroInput(uint field) {
                uint r=field&15u,mapping=field>>5u;
                return (r==0u||r==6u||r==7u)&&(mapping==0u||mapping==6u);
            }
            // A product is formed only if a destination or the sum uses it, and
            // is zero without selecting inputs if one factor is a zero input
            // (every combiner input is finite, so the product is +-0).
            void combine(uint inputWord,uint outputWord,bool alpha,bool mux, out vec4 ab,out vec4 cd,out vec4 sum) {
                uint abDest=(outputWord>>4u)&15u,cdDest=outputWord&15u,sumDest=(outputWord>>8u)&15u;
                uint fa=inputWord>>24u,fb=(inputWord>>16u)&255u,fc=(inputWord>>8u)&255u,fd=inputWord&255u;
                ab=vec4(0); cd=vec4(0);
                if((abDest!=0u||sumDest!=0u)&&!zeroInput(fa)&&!zeroInput(fb)) {
                    vec4 a=inputValue(fa,alpha),b=inputValue(fb,alpha);
                    ab=!alpha&&(outputWord&8192u)!=0u?vec4(dot(a.rgb,b.rgb)):a*b;
                }
                if((cdDest!=0u||sumDest!=0u)&&!zeroInput(fc)&&!zeroInput(fd)) {
                    vec4 c=inputValue(fc,alpha),d0=inputValue(fd,alpha);
                    cd=!alpha&&(outputWord&4096u)!=0u?vec4(dot(c.rgb,d0.rgb)):c*d0;
                }
                sum=(outputWord&16384u)!=0u?(mux?cd:ab):ab+cd;
                ab=scaleOutput(ab,outputWord); cd=scaleOutput(cd,outputWord); sum=scaleOutput(sum,outputWord);
            }
            void combStore(uint flags,vec4 a,vec4 b,vec4 sum,bool alpha) {
                uint ab=(flags>>4u)&15u,cd=flags&15u,s=(flags>>8u)&15u;
                // In order: a later destination naming the same register wins.
                if(alpha) {
                    if(ab!=0u) W(ab,vec4(R(ab).rgb,a.a));
                    if(cd!=0u) W(cd,vec4(R(cd).rgb,b.a));
                    if(s!=0u) W(s,vec4(R(s).rgb,sum.a));
                } else {
                    if(ab!=0u) W(ab,vec4(a.rgb,(flags&(1u<<19u))!=0u?a.b:R(ab).a));
                    if(cd!=0u) W(cd,vec4(b.rgb,(flags&(1u<<18u))!=0u?b.b:R(cd).a));
                    if(s!=0u) W(s,vec4(sum.rgb,R(s).a));
                }
            }
            bool compare(uint op,float a,float b) {
                switch(op) {
                    case 0u:return false; case 1u:return a<b; case 2u:return a==b; case 3u:return a<=b;
                    case 4u:return a>b; case 5u:return a!=b; case 6u:return a>=b; default:return true;
                }
            }
            void main() {
                if(d(0u)>=5u && (reg(0x1990u)&16u)!=0u) {
                    vec2 rasterSize=vec2(pc.operation&65535u,pc.operation>>16u);
                    uvec2 nativePixel=pc.operation==4u?uvec2(gl_FragCoord.xy):uvec2(gl_FragCoord.xy*vec2(pc.width,pc.height)/rasterSize);
                    uvec2 p=(nativePixel+uvec2(pc.dst.x,pc.dst.y))/uvec2(d(14u),d(15u));
                    if((d(348u+(p.y&31u))&(1u<<(p.x&31u)))==0u) discard;
                }
                r1=r2=r3=r4=r5=r8=r9=r10=r11=r12=r13=r14=r15=vec4(0);
                bool twoSide=(reg(0x1990u)&(1u<<24u))!=0u;
                r4=twoSide&&!gl_FrontFacing?backPrimary:primary;
                r5=twoSide&&!gl_FrontFacing?backSecondary:secondary;
                r3=argb(reg(0x1980u));
                r3.a=clamp(fog,0,1);
                uint stages=reg(0x199Cu);
#if defined(KELVIN_DEPTH_UNCHANGED)
                // A draw that may discard: rasterized depth, declared unchanged,
                // so the host GPU can still reject conservatively before shading.
                gl_FragDepth=gl_FragCoord.z;
#elif !defined(KELVIN_NO_DEPTH_EXPORT)
                gl_FragDepth=gl_FragCoord.z;
                if(d(147u)!=0u) {
                    // Polygon offset: factor*max|dz/dpixel| + bias, in depth
                    // buffer units, slope per native (not scaled) pixel.
                    uint raster=reg(0x1990u), primitive=d(0u);
                    uint mode=primitive>=5u?((gl_FrontFacing?raster:raster>>2u)&3u):primitive==1u?1u:2u;
                    if((raster&(mode==0u?0x100u:mode==2u?0x80u:0x40u))!=0u) {
                        vec2 offset=unpackHalf2x16(d(147u));
                        vec2 perNative=pc.operation==4u?vec2(1.0):vec2(pc.operation&65535u,pc.operation>>16u)/vec2(pc.width,pc.height);
                        vec2 slope=abs(vec2(dFdx(gl_FragCoord.z),dFdy(gl_FragCoord.z)))*perNative;
                        float zMax=d(5u)==1u?65535.0:16777215.0;
                        gl_FragDepth=clamp(gl_FragCoord.z+offset.x*max(slope.x,slope.y)+offset.y/zMax,0.0,1.0);
                    }
                }
#endif
                float dots[4]=float[4](0.0,0.0,0.0,0.0);
                // Rolled: unrolling copies the whole sampler four times and the
                // combiner eight times, which costs the host driver seconds per
                // pipeline and gives no measurable speed.
                [[dont_unroll]] for(uint stage=0u;stage<4u;stage++) {
                    uint mode=(stages>>(stage*5u))&31u;
                    vec4 uv=texCoord[stage];
                    W(8u+stage,vec4(R(8u+stage).rgb,1.0));
                    if(mode==9u||mode==10u||mode==11u||mode==12u||mode==13u||mode==14u||mode==17u)
                        dots[stage]=stageDot(stage,uv.xyz);
                    if(mode==17u) {
                        W(8u+stage,vec4(0.0));
                    } else if(mode==10u) {
                        // DOT_ZW has no texture fetch. The two dot products are
                        // window-space Z/W; the texture combiner input is zero.
                        float z=dots[stage-1u], w=dots[stage];
                        if(w==0.0) discard;
                        float depth=z/w;
                        if(isnan(depth)||depth<0.0||depth>1.0) discard;
#if !defined(KELVIN_NO_DEPTH_EXPORT) && !defined(KELVIN_DEPTH_UNCHANGED)
                        gl_FragDepth=depth;
#endif
                        W(8u+stage,vec4(0.0));
                    } else if(mode==4u) W(8u+stage,clamp(uv,0,1));
                    else if(mode==5u) {
                        uint clip=reg(0x1994u)>>(stage*4u);
                        for(uint component=0u;component<4u;component++) {
                            if((clip&(1u<<component))!=0u?uv[component]>=0.0:uv[component]<0.0) discard;
                        }
                    } else if(mode!=0u && (reg(0x19CCu+stage*4u)&0x40000000u)!=0u) {
                        vec3 coords=mode==3u?uv.xyz:uv.xyz/uv.w;
                        if(mode==1u) coords.z=0.0;
                        bool cubeMode=mode==3u||mode==11u||mode==12u||mode==14u;
                        if(mode==9u||mode==11u||mode==12u||mode==13u||mode==14u) {
                            if(mode==9u) coords=vec3(dots[stage-1u],dots[stage],0.0);
                            else if(mode==11u) {
                                // The diffuse cube map needs the following reflection stage's dot.
                                dots[3]=stageDot(3u,texCoord[3].xyz);
                                coords=vec3(dots[1],dots[2],dots[3]);
                            } else {
                                coords=vec3(dots[1],dots[2],dots[3]);
                                if(mode==12u) coords=reflectionDirection(coords,vec3(texCoord[1].w,texCoord[2].w,texCoord[3].w));
                            }
                        }
                        if(mode==15u||mode==16u) {
                            uint prev=stage==1u?0u:((reg(0x1998u)>>(16u+(stage-2u)*4u))&3u);
                            coords=vec3(mode==15u?R(8u+prev).ar:R(8u+prev).gb,0.0);
                        }
                        float luminance=1.0;
                        if(mode==6u||mode==7u) {
                            uint prev=stage==1u?0u:((reg(0x1998u)>>(16u+(stage-2u)*4u))&3u);
                            uint offset=(stage-1u)*4u;
                            vec4 bump=R(8u+prev);
                            vec2 delta=bump.bg;
                            delta=mix(delta*255.0/128.0,(delta*255.0-256.0)/128.0,greaterThanEqual(delta,vec2(128.0/255.0)));
                            mat2 matrix=mat2(uintBitsToFloat(reg(0x181Cu+offset)),uintBitsToFloat(reg(0x1840u+offset)),
                                uintBitsToFloat(reg(0x1828u+offset)),uintBitsToFloat(reg(0x1834u+offset)));
                            coords=vec3(uv.xy+matrix*delta,uv.z);
                            if(mode==7u) luminance=clamp(bump.r*uintBitsToFloat(reg(0x1858u+offset))+uintBitsToFloat(reg(0x184Cu+offset)),0.0,1.0);
                        }
                        uint type=d(288u+stage*16u);
                        vec4 sampled=textureSample(stage,coords,cubeMode);
                        if(isDepthTexture(type)) {
                            float reference=mode==2u?clamp(coords.z,0.0,depthMaximum(type)):0.0;
                            sampled=vec4(shadowCompare(reg(0x19A4u)&7u,sampled.r,reference)?1.0:0.0);
                        } else sampled=textureChannels(type,sampled);
                        sampled.rgb*=luminance;
                        W(8u+stage,sampled);
                        if((reg(0x19CCu+stage*4u)&4u)!=0u&&sampled.a==0.0) discard;
                    }
                }
                uint control=reg(0x1940u),count=min(control&255u,8u);
                r12.a=(stages&31u)==0u?1.0:r8.a;
                [[dont_unroll]] for(uint i=0u;i<count;i++) {
                    r1=argb(reg(0x1880u+((control&0xF000u)!=0u?i:0u)*4u));
                    r2=argb(reg(0x18A0u+((control&0xFFFF0000u)!=0u?i:0u)*4u));
                    bool mux=(control&0xF00u)!=0u?r12.a>=0.5:(uint(round(clamp(r12.a,0,1)*255.0))&1u)!=0u;
                    uint rgb=reg(0x1920u+i*4u),alpha=reg(0x18E0u+i*4u);
                    vec4 a,b,s,aa,bb,ss;
                    combine(reg(0x1900u+i*4u),rgb,false,mux,a,b,s);
                    combine(reg(0x18C0u+i*4u),alpha,true,mux,aa,bb,ss);
                    combStore(rgb,a,b,s,false); combStore(alpha,aa,bb,ss,true);
                }
                uint cw0=reg(0x1944u),cw1=reg(0x1948u);
                // A disabled final combiner leaves the last general stage's R0 intact.
                if((cw0|cw1)==0u) color=clamp(r12,0,1);
                else {
                    r1=argb(reg(0x19ACu)); r2=argb(reg(0x19B0u));
                    // E*F (15) and V1+R0 (14) exist only for the final inputs
                    // A-D and G; E and F themselves see them still zero.
                    uint used=(1u<<((cw0>>24u)&15u))|(1u<<((cw0>>16u)&15u))|(1u<<((cw0>>8u)&15u))|(1u<<(cw0&15u))|(1u<<((cw1>>8u)&15u));
                    if((used&0x8000u)!=0u) {
                        vec4 e=inputValue(cw1>>24u,false),f=inputValue((cw1>>16u)&255u,false);
                        r15=e*f;
                    }
                    if((used&0x4000u)!=0u) {
                        r14=((cw1&64u)!=0u?1.0-r5:r5)+((cw1&32u)!=0u?1.0-r12:r12);
                        if((cw1&128u)!=0u) r14=clamp(r14,0,1);
                    }
                    vec4 a=inputValue(cw0>>24u,false),b=inputValue((cw0>>16u)&255u,false),
                        c=inputValue((cw0>>8u)&255u,false),d0=inputValue(cw0&255u,false);
                    color=clamp(vec4((a*b+(1.0-a)*c+d0).rgb,inputValue((cw1>>8u)&255u,true).a),0,1);
                }
                uint raster=reg(0x194Cu);
                if((raster&4096u)!=0u&&!compare((raster>>8u)&7u,round(color.a*255.0),float(raster&255u))) discard;
            }
