// Kelvin fragment ubershader body. The .frag files select a variant:
// KELVIN_SAMPLED_ONLY drops the software texture sampler (every fetching stage
// uses a decoded or attachment image), which cuts the register footprint of
// the pixel shader by about 40%. KelvinShaderVariant selects explicit depth
// export for imported depth attachments and draws that modify fragment depth.
// KELVIN_PLAIN keeps only what most draws use: 2D and cube textures without
// borders, comparisons, dependent fetches or guest memory taps.
#if !defined(KELVIN_NO_DEPTH_EXPORT)&&!defined(KELVIN_DEPTH_UNCHANGED)&&!defined(KELVIN_PLAIN)
#define KELVIN_VOLUMES
#endif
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
            // combiner, and 0 reads as zero.
            vec4 r3,r4,r5,r8,r9,r10,r11,r12,r13,r14,r15;
            uint constant0,constant1;
            vec4 R(uint i) {
                switch(i) {
                    case 1u: return argb(reg(constant0));
                    case 2u: return argb(reg(constant1));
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
            void writeColor(uint i,vec3 v) {
                switch(i) {
                    case 4u: r4.rgb=v; break;
                    case 5u: r5.rgb=v; break;
                    case 8u: r8.rgb=v; break;
                    case 9u: r9.rgb=v; break;
                    case 10u: r10.rgb=v; break;
                    case 11u: r11.rgb=v; break;
                    case 12u: r12.rgb=v; break;
                    case 13u: r13.rgb=v; break;
                }
            }
            void writeAlpha(uint i,float v) {
                switch(i) {
                    case 4u: r4.a=v; break;
                    case 5u: r5.a=v; break;
                    case 8u: r8.a=v; break;
                    case 9u: r9.a=v; break;
                    case 10u: r10.a=v; break;
                    case 11u: r11.a=v; break;
                    case 12u: r12.a=v; break;
                    case 13u: r13.a=v; break;
                }
            }
            vec4 textureRegister(uint stage) { return stage<2u?(stage==0u?r8:r9):(stage==2u?r10:r11); }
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
            // One level of a border-addressed or volume decoded texture: the
            // software sampler's taps, wrap and border rules, on decoded texels.
            vec4 decodedTap(uint index,uint stage,ivec2 c,int z,ivec2 size,uint mode,uint level) {
                int x=coord(c.x,size.x,mode&7u), y=coord(c.y,size.y,(mode>>8u)&7u);
                if(x<0||y<0||z<0) return borderTexel(d(284u+stage*16u+4u),reg(0x180Cu+stage*4u));
                return texelFetch(decodedTexture[index],ivec3(x,y,z),int(level));
            }
            vec4 decodedPlane(uint index,uint stage,vec2 p,int z,ivec2 size,uint level,bool linear,uint mode) {
                p=vec2(boundedTexelCoordinate(p.x,size.x,mode&7u),boundedTexelCoordinate(p.y,size.y,(mode>>8u)&7u));
                if(!linear) return decodedTap(index,stage,ivec2(floor(p)),z,size,mode,level);
                p-=0.5; ivec2 b=ivec2(floor(p)); vec2 f=fract(p);
                return mix(mix(decodedTap(index,stage,b,z,size,mode,level),decodedTap(index,stage,b+ivec2(1,0),z,size,mode,level),f.x),
                    mix(decodedTap(index,stage,b+ivec2(0,1),z,size,mode,level),decodedTap(index,stage,b+ivec2(1),z,size,mode,level),f.x),f.y);
            }
            vec4 decodedLevel(uint index,uint stage,vec3 p,ivec3 size,uint level,bool linear,uint mode) {
#ifndef KELVIN_VOLUMES
                return decodedPlane(index,stage,p.xy,0,size.xy,level,linear,mode);
#else
                bool volume=d(284u+stage*16u+10u)!=1u;
                uint modeZ=(mode>>16u)&7u;
                float z=0.0;
                if(volume) { z=boundedTexelCoordinate(p.z,size.z,modeZ); if(linear) z-=0.5; }
                int base=int(floor(z));
                vec4 planes[2];
                [[dont_unroll]] for(uint plane=0u;plane<(volume&&linear?2u:1u);++plane)
                    planes[plane]=decodedPlane(index,stage,p.xy,size.z==1?0:coord(base+int(plane),size.z,modeZ),size.xy,level,linear,mode);
                return volume&&linear?mix(planes[0],planes[1],fract(z)):planes[0];
#endif
            }
            // Face order is +X,-X,+Y,-Y,+Z,-Z. Project by the major axis.
            // A neighboring pixel can lie on another face, where s and t mean
            // something else: dx and dy become its step on this pixel's face.
            vec3 cubeCoordinate(vec3 v,inout vec3 dx,inout vec3 dy) {
                vec3 a=abs(v),sides;
                float face;
                if(a.x>=a.y&&a.x>=a.z) {
                    face=0.0; sides=vec3(-1,-1,1);
                    v=v.zyx; dx=dx.zyx; dy=dy.zyx;
                } else if(a.y>=a.z) {
                    face=2.0; sides=vec3(1,1,1);
                    v=v.xzy; dx=dx.xzy; dy=dy.xzy;
                } else { face=4.0; sides=vec3(1,-1,1); }
                if(v.z<0.0) {
                    face+=1.0;
                    sides*=face==3.0?vec3(1,-1,-1):vec3(-1,1,-1);
                }
                v*=sides; dx*=sides; dy*=sides;
                vec2 st=v.xy/max(v.z,1e-30);
                vec2 next=v.z+vec2(dx.z,dy.z)*(1.0-2.0*vec2(uvec2(gl_FragCoord.xy)&1u));
                next=0.5/max(next,vec2(1e-30));
                dx=vec3((dx.xy-st*dx.z)*next.x,0.0);
                dy=vec3((dy.xy-st*dy.z)*next.y,0.0);
                return vec3(st*0.5+0.5,face);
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
#ifndef KELVIN_PLAIN
                if((pc.enhancedIndex[stage]&0x10000u)!=0u) {
                    // The attachment covers texels [0,origin) of the texture. A
                    // sample whose taps all lie there uses it; any other one is
                    // filtered from guest memory, where every texel is current.
                    if(any(greaterThanEqual(max(a,b),origin))) return guestColor(stage,guestPosition,linear,mode);
                } else
#endif
                { a+=origin; b+=origin; }
                vec4 c=enhancedPoint(a,slot);
                if(!linear) return c;
                return mix(mix(c,enhancedPoint(ivec2(b.x,a.y),slot),f.x),
                    mix(enhancedPoint(ivec2(a.x,b.y),slot),enhancedPoint(b,slot),f.x),f.y);
            }
            vec4 textureSample(uint stage,vec3 uv,bool cubeMode) {
                uint e=284u+stage*16u,filterWord=reg(0x19F4u+stage*4u),control=reg(0x19CCu+stage*4u);
                uint face=0u;
                bool projected=cubeMode||d(e+11u)!=0u,rect=d(e+3u)!=0u;
                vec3 extent=rect?vec3(1.0):vec3(d(e+1u),d(e+2u),d(e+10u));
                vec3 p=projected?uv:uv*extent;
                if(!projected&&d(e+10u)==1u) p.z=0.0;
                vec3 dx=dFdx(p),dy=dFdy(p);
                if(projected) {
                    vec3 mapped=cubeCoordinate(uv,dx,dy);
                    if(d(e+11u)!=0u) face=uint(mapped.z);
                    uv=vec3(mapped.xy,0.0);
                    p=uv*extent; dx*=extent; dy*=extent;
                }
                float rho=max(length(dx),length(dy));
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
#ifndef KELVIN_PLAIN
                    uint addressMode=reg(0x19BCu+stage*4u);
                    if(
#ifdef KELVIN_VOLUMES
                        d(e+10u)!=1u||
#endif
                        d(e+11u)==0u&&((addressMode&7u)==4u||((addressMode>>8u)&7u)==4u)) {
                        ivec3 full=ivec3(d(e+1u),d(e+2u),d(e+10u));
                        vec4 borders[2];
                        [[dont_unroll]] for(uint i=0u;i<count;++i) {
                            ivec3 size=max(ivec3(1),full>>int(level+i));
                            borders[i]=decodedLevel(decoded-1u,stage,mipmapped?uv*vec3(size):p,size,level+i,linear,addressMode);
                        }
                        return count==1u?borders[0]:mix(borders[0],borders[1],fract(lod));
                    }
#endif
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
            // A stage that has not run yet reads as zero.
            vec4 stageSource(uint stage) {
                uint source=dotSource(stage);
                vec4 v=textureRegister(source);
                if(source>stage) v.a=0.0;
                return v;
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
                return dot(uv,dotVector(stageSource(stage),mapping));
            }
            vec3 reflectionDirection(vec3 normal,vec3 eye) {
                float squared=dot(normal,normal);
                return squared>0.0?normal*(2.0*dot(normal,eye)/squared)-eye:-eye;
            }
            // An input register through its mapping. The factors are powers of two,
            // so every mapping is one rounding, as written out case by case.
            vec4 mapInput(vec4 v,uint mapping) {
                if(mapping<6u) v=max(v,0);
                float factor=(mapping&6u)==2u?2.0:1.0;
                if((mapping&1u)!=0u) factor=-factor;
                float offset=mapping>=6u||mapping==0u?0.0:mapping==4u?-0.5:mapping==5u?0.5:mapping==2u?-1.0:1.0;
                return v*factor+offset;
            }
            vec3 inputColor(uint field) {
                vec4 v=R(field&15u);
                return mapInput(vec4((field&16u)!=0u?v.aaa:v.rgb,0),(field>>5u)&7u).rgb;
            }
            float inputAlpha(uint field) {
                vec4 v=R(field&15u);
                return mapInput(vec4((field&16u)!=0u?v.a:v.b),(field>>5u)&7u).x;
            }
            // Sums of separately rounded products.
            vec3 addColor(vec3 a,vec3 b) { precise vec3 v=a+b; return v; }
            float addAlpha(float a,float b) { precise float v=a+b; return v; }
            void stageConstants(uint op) {
                constant0=0x1880u+((op>>12u)&7u)*4u; constant1=0x18A0u+((op>>15u)&7u)*4u;
            }
            float outputFactor(uint scale) { return scale==2u||scale==3u?2.0:scale==4u?4.0:scale==6u?0.5:1.0; }
            vec3 outputColor(vec3 v,uint scale) {
                if((scale&1u)!=0u) v=addColor(v,vec3(-0.5));
                return clamp(v*outputFactor(scale),-1.0,1.0);
            }
            float outputAlpha(float v,uint scale) {
                if((scale&1u)!=0u) v=addAlpha(v,-0.5);
                return clamp(v*outputFactor(scale),-1.0,1.0);
            }
            // One step of the draw's combiner program (CombinerProgram.cs): both
            // halves read the registers before either stores.
            void combine(uint at) {
                uint inputs=draw.words[at],op=draw.words[at+1u],alphaInputs=draw.words[at+2u],alphaOp=draw.words[at+3u];
                bool mux=(((op|alphaOp)&0x4000000u)!=0u)?r12.a>=0.5:(uint(round(clamp(r12.a,0,1)*255.0))&1u)!=0u;
                vec3 ab=vec3(0),cd=vec3(0),sum=vec3(0);
                float alphaAB=0.0,alphaCD=0.0,alphaSum=0.0;
                if(op!=0u) {
                    stageConstants(op);
                    if((op&0x200000u)!=0u) {
                        ab=inputColor(inputs>>24u);
                        if((op&0x20000000u)==0u) {
                            vec3 b=inputColor(inputs>>16u);
                            ab=(op&0x800000u)!=0u?vec3(dot(ab,b)):ab*b;
                        }
                    }
                    if((op&0x400000u)!=0u) {
                        cd=inputColor(inputs>>8u);
                        if((op&0x40000000u)==0u) {
                            vec3 d0=inputColor(inputs);
                            cd=(op&0x1000000u)!=0u?vec3(dot(cd,d0)):cd*d0;
                        }
                    }
                    uint scale=(op>>18u)&7u;
                    if((op&0xF00u)!=0u) sum=outputColor((op&0x2000000u)!=0u?(mux?cd:ab):addColor(ab,cd),scale);
                    if((op&0xF0u)!=0u) ab=outputColor(ab,scale);
                    if((op&0xFu)!=0u) cd=outputColor(cd,scale);
                }
                if(alphaOp!=0u) {
                    stageConstants(alphaOp);
                    if((alphaOp&0x200000u)!=0u) {
                        alphaAB=inputAlpha(alphaInputs>>24u);
                        if((alphaOp&0x20000000u)==0u) alphaAB*=inputAlpha(alphaInputs>>16u);
                    }
                    if((alphaOp&0x400000u)!=0u) {
                        alphaCD=inputAlpha(alphaInputs>>8u);
                        if((alphaOp&0x40000000u)==0u) alphaCD*=inputAlpha(alphaInputs);
                    }
                    uint scale=(alphaOp>>18u)&7u;
                    if((alphaOp&0xF00u)!=0u) alphaSum=outputAlpha((alphaOp&0x2000000u)!=0u?(mux?alphaCD:alphaAB):addAlpha(alphaAB,alphaCD),scale);
                    if((alphaOp&0xF0u)!=0u) alphaAB=outputAlpha(alphaAB,scale);
                    if((alphaOp&0xFu)!=0u) alphaCD=outputAlpha(alphaCD,scale);
                }
                // In order: a later destination naming the same register wins.
                if((op&0xF0u)!=0u) {
                    writeColor((op>>4u)&15u,ab);
                    if((op&0x10000000u)!=0u) writeAlpha((op>>4u)&15u,ab.b);
                }
                if((op&0xFu)!=0u) {
                    writeColor(op&15u,cd);
                    if((op&0x8000000u)!=0u) writeAlpha(op&15u,cd.b);
                }
                if((op&0xF00u)!=0u) writeColor((op>>8u)&15u,sum);
                if((alphaOp&0xF0u)!=0u) writeAlpha((alphaOp>>4u)&15u,alphaAB);
                if((alphaOp&0xFu)!=0u) writeAlpha(alphaOp&15u,alphaCD);
                if((alphaOp&0xF00u)!=0u) writeAlpha((alphaOp>>8u)&15u,alphaSum);
            }
            bool compare(uint op,float a,float b) {
                switch(op) {
                    case 0u:return false; case 1u:return a<b; case 2u:return a==b; case 3u:return a<=b;
                    case 4u:return a>b; case 5u:return a!=b; case 6u:return a>=b; default:return true;
                }
            }
            void main() {
#if !defined(KELVIN_PLAIN)||!defined(KELVIN_NO_DEPTH_EXPORT)
                if(d(0u)>=5u && (reg(0x1990u)&16u)!=0u) {
                    vec2 rasterSize=vec2(pc.operation&65535u,pc.operation>>16u);
                    uvec2 nativePixel=pc.operation==4u?uvec2(gl_FragCoord.xy):uvec2(gl_FragCoord.xy*vec2(pc.width,pc.height)/rasterSize);
                    uvec2 p=(nativePixel+uvec2(pc.dst.x,pc.dst.y))/uvec2(d(14u),d(15u));
                    if((d(348u+(p.y&31u))&(1u<<(p.x&31u)))==0u) discard;
                }
#endif
                r12=r13=r14=r15=vec4(0);
                r8=r9=r10=r11=vec4(0,0,0,1);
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
#ifndef KELVIN_PLAIN
                float dots[4]=float[4](0.0,0.0,0.0,0.0);
#endif
                // Rolled: unrolling copies the whole sampler four times and the
                // combiner eight times, which costs the host driver seconds per
                // pipeline and gives no measurable speed.
                [[dont_unroll]] for(uint stage=0u;stage<4u&&(stages>>(stage*5u))!=0u;stage++) {
                    uint mode=(stages>>(stage*5u))&31u;
                    vec4 uv=texCoord[stage];
                    vec4 result=vec4(0,0,0,1);
#ifdef KELVIN_PLAIN
                    if(mode==4u) result=clamp(uv,0,1);
                    else if(mode!=0u && (reg(0x19CCu+stage*4u)&0x40000000u)!=0u) {
                        vec3 coords=mode==3u?uv.xyz:uv.xyz/uv.w;
                        if(mode==1u) coords.z=0.0;
                        result=textureSample(stage,coords,mode==3u);
#ifndef KELVIN_NO_DEPTH_EXPORT
                        if((reg(0x19CCu+stage*4u)&4u)!=0u&&result.a==0.0) discard;
#endif
                    }
#else
                    if(mode>=9u&&mode!=15u&&mode!=16u)
                        dots[stage]=stageDot(stage,uv.xyz);
                    if(mode==17u) {
                        result=vec4(0.0);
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
                        result=vec4(0.0);
                    } else if(mode==4u) result=clamp(uv,0,1);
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
                            vec4 source=stageSource(stage);
                            coords=vec3(mode==15u?source.ar:source.gb,0.0);
                        }
                        float luminance=1.0;
                        if(mode==6u||mode==7u) {
                            uint offset=(stage-1u)*4u;
                            vec4 bump=stageSource(stage);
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
                        result=sampled;
                        if((reg(0x19CCu+stage*4u)&4u)!=0u&&sampled.a==0.0) discard;
                    }
#endif
                    switch(stage) {
                        case 0u: r8=result; break;
                        case 1u: r9=result; break;
                        case 2u: r10=result; break;
                        default: r11=result; break;
                    }
                }
                r12.a=(stages&31u)==0u?1.0:r8.a;
                uint program=reg(0x1940u),count=program&255u;
                program>>=8u;
                [[dont_unroll]] for(uint i=0u;i<count;i++) combine(program+i*4u);
                constant0=0x19ACu; constant1=0x19B0u;
                uint cw0=reg(0x1944u),cw1=reg(0x1948u);
                // E*F (15) and V1+R0 (14) exist only for the final inputs A-D and G.
                if((cw1&8u)!=0u) {
                    uint e=cw1>>24u,f=(cw1>>16u)&255u;
                    vec4 ev=R(e&15u),fv=R(f&15u);
                    r15=mapInput((e&16u)!=0u?ev.aaaa:ev,e>>5u)*mapInput((f&16u)!=0u?fv.aaaa:fv,f>>5u);
                }
                if((cw1&16u)!=0u) {
                    r14=((cw1&64u)!=0u?1.0-r5:r5)+((cw1&32u)!=0u?1.0-r12:r12);
                    if((cw1&128u)!=0u) r14=clamp(r14,0,1);
                }
                vec3 c=(cw1&2u)!=0u?inputColor(cw0>>8u):vec3(0);
                if((cw1&1u)!=0u) {
                    vec3 a=inputColor(cw0>>24u),b=inputColor(cw0>>16u),d0=(cw1&4u)!=0u?inputColor(cw0):vec3(0);
                    c=a*b+(1.0-a)*c+d0;
                } else if((cw1&4u)!=0u) c+=inputColor(cw0);
                color=clamp(vec4(c,inputAlpha(cw1>>8u)),0,1);
                uint raster=reg(0x194Cu);
                if((raster&4096u)!=0u&&!compare((raster>>8u)&7u,round(color.a*255.0),float(raster&255u))) discard;
            }
