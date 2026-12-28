#version 450
#extension GL_GOOGLE_include_directive : require
#extension GL_EXT_control_flow_attributes : require
#include "Kelvin.glsl"
            layout(location=0) out vec4 primary;
            layout(location=1) out vec4 secondary;
            layout(location=2) out vec4 texCoord[4];
            layout(location=6) out float fog;
            layout(location=7) out vec4 backPrimary;
            layout(location=8) out vec4 backSecondary;
            // Vertex program register files. Every selector is the same for all
            // vertices of a draw, so a uniform switch picks a plain register; an
            // indexed array would live in scratch memory. Outputs 1, 2 and 6 are not
            // consumed by the pixel stage and are not kept.
            vec4 v0,v1,v2,v3,v4,v5,v6,v7,v8,v9,v10,v11,v12,v13,v14,v15;
            vec4 r0,r1,r2,r3,r4,r5,r6,r7,r8,r9,r10,r11,r12;
            vec4 o0,o3,o4,o5,o7,o8,o9,o10,o11,o12;
            vec4 V(uint i) {
                switch(i) {
                    case 0u: return v0;
                    case 1u: return v1;
                    case 2u: return v2;
                    case 3u: return v3;
                    case 4u: return v4;
                    case 5u: return v5;
                    case 6u: return v6;
                    case 7u: return v7;
                    case 8u: return v8;
                    case 9u: return v9;
                    case 10u: return v10;
                    case 11u: return v11;
                    case 12u: return v12;
                    case 13u: return v13;
                    case 14u: return v14;
                    default: return v15;
                }
            }
            vec4 RT(uint i) {
                switch(i) {
                    case 0u: return r0;
                    case 1u: return r1;
                    case 2u: return r2;
                    case 3u: return r3;
                    case 4u: return r4;
                    case 5u: return r5;
                    case 6u: return r6;
                    case 7u: return r7;
                    case 8u: return r8;
                    case 9u: return r9;
                    case 10u: return r10;
                    case 11u: return r11;
                    default: return r12;
                }
            }
            bvec4 writeMask(uint mask) { return notEqual(uvec4(mask)&uvec4(8u,4u,2u,1u),uvec4(0u)); }
            void WR(uint i,vec4 value,uint mask) {
                bvec4 m=writeMask(mask);
                switch(i) {
                    case 0u: r0=mix(r0,value,m); break;
                    case 1u: r1=mix(r1,value,m); break;
                    case 2u: r2=mix(r2,value,m); break;
                    case 3u: r3=mix(r3,value,m); break;
                    case 4u: r4=mix(r4,value,m); break;
                    case 5u: r5=mix(r5,value,m); break;
                    case 6u: r6=mix(r6,value,m); break;
                    case 7u: r7=mix(r7,value,m); break;
                    case 8u: r8=mix(r8,value,m); break;
                    case 9u: r9=mix(r9,value,m); break;
                    case 10u: r10=mix(r10,value,m); break;
                    case 11u: r11=mix(r11,value,m); break;
                }
            }
            void WO(uint i,vec4 value,uint mask) {
                bvec4 m=writeMask(mask);
                switch(i) {
                    case 0u: o0=mix(o0,value,m); break;
                    case 3u: o3=mix(o3,value,m); break;
                    case 4u: o4=mix(o4,value,m); break;
                    case 5u: o5=mix(o5,value,m); break;
                    case 7u: o7=mix(o7,value,m); break;
                    case 8u: o8=mix(o8,value,m); break;
                    case 9u: o9=mix(o9,value,m); break;
                    case 10u: o10=mix(o10,value,m); break;
                    case 11u: o11=mix(o11,value,m); break;
                    case 12u: o12=mix(o12,value,m); break;
                }
            }
int a0=0;
            uint vertexIndex(uint i) {
                uint kind=d(0u),n=d(2u);
                if(kind==3u) return i==n?0u:i;
                if(kind==8u) {
                    const uint indices[6]=uint[6](0,1,2,0,2,3);
                    return (i/6u)*4u+indices[i%6u];
                }
                if(kind==9u) {
                    const uint indices[6]=uint[6](0,1,3,0,3,2);
                    return (i/6u)*2u+indices[i%6u];
                }
                return i;
            }
            uint readAttribute(uint address,uint bytes,bool inlineData) {
                // Inline offsets are relative to this draw. Staged DMA offsets
                // are absolute in the device-local draw buffer; the high bit
                // is a host tag, not a guest address. Preserve unaligned reads.
                if(inlineData||(address&0x80000000u)==0u) return readValue(address,bytes,inlineData);
                uint at=(address&0x7fffffffu)>>2u,shift=(address&3u)*8u;
                uint result=draw.words[at]>>shift;
                if(shift+bytes*8u>32u) result|=draw.words[at+1u]<<(32u-shift);
                return result&(0xffffffffu>>((4u-bytes)*8u));
            }
            vec4 fetchAttribute(uint slot,uint vertex) {
                if(d(1u)==2u) return vecAt(d(146u)+vertex*64u+slot*4u);
                uint entry=16u+slot*4u,format=d(entry),count=(format>>4u)&15u,type=format&15u;
                if(count==0u) return vecAt(80u+slot*4u);
                bool inl=d(1u)==1u;
                uint address=inl?(d(146u)+vertex*d(3u)+d(entry+3u))*4u:
                    d(entry+1u)+(d(d(146u)+vertex)-d(8u))*d(entry+2u);
                vec4 result=vec4(0,0,0,1);
                if(type==6u) {
                    int packedValue=int(readAttribute(address,4u,inl));
                    return vec4(max(-1.0,float(bitfieldExtract(packedValue,0,11))/1023.0),
                        max(-1.0,float(bitfieldExtract(packedValue,11,11))/1023.0),
                        max(-1.0,float(bitfieldExtract(packedValue,22,10))/511.0),1.0);
                }
                uint bytes=type==2u?4u:(type==1u||type==5u?2u:1u);
                for(uint j=0u;j<count&&j<4u;j++) {
                    uint word=readAttribute(address+j*bytes,bytes,inl);
                    if(type==2u) result[j]=uintBitsToFloat(word);
                    else if(type==1u) result[j]=(2.0*float(bitfieldExtract(int(word),0,16))+1.0)/65535.0;
                    else if(type==5u) result[j]=float(bitfieldExtract(int(word),0,16));
                    else result[j]=float(word)/255.0;
                }
                return type==0u?result.bgra:result;
            }
            vec4 constantAt(int i) {
                uint at=d(144u)+uint(clamp(i,0,191))*4u;
                return uintBitsToFloat(uvec4(draw.words[at],draw.words[at+1u],draw.words[at+2u],draw.words[at+3u]));
            }
            vec4 operand(uint mux,uint rr,uint vi,int ci,uint swizzle,bool negate) {
                vec4 value=vec4(0);
                if(mux==1u) value=RT(rr);
                else if(mux==2u) value=V(vi);
                else if(mux==3u) value=constantAt(ci);
                value=vec4(value[(swizzle>>6u)&3u],value[(swizzle>>4u)&3u],value[(swizzle>>2u)&3u],value[swizzle&3u]);
                return negate?-value:value;
            }
            vec4 macResult(uint op,vec4 a,vec4 b,vec4 c) {
                switch(op) {
                    case 1u: return a;
                    case 2u: return a*b;
                    case 3u: return a+c;
                    case 4u: return a*b+c;
                    case 5u: return vec4(dot(a.xyz,b.xyz));
                    case 6u: return vec4(dot(a.xyz,b.xyz)+b.w);
                    case 7u: return vec4(dot(a,b));
                    case 8u: return vec4(1,a.y*b.y,a.z,b.w);
                    case 9u: return min(a,b);
                    case 10u: return max(a,b);
                    case 11u: return vec4(lessThan(a,b));
                    case 12u: return vec4(greaterThanEqual(a,b));
                    case 13u: return vec4(floor(a.x));
                    default: return vec4(0);
                }
            }
            float boundedW(float value) {
                return (floatBitsToUint(value)&0x80000000u)!=0u?
                    -clamp(abs(value),5.42101086e-20,1.84467441e19):clamp(value,5.42101086e-20,1.84467441e19);
            }
            vec4 iluResult(uint op,vec4 c) {
                float x=c.x;
                switch(op) {
                    case 1u: return c;
                    case 2u: return vec4(1.0/x);
                    case 3u: return vec4(1.0/boundedW(x)); // zero gives the largest value, with its sign
                    case 4u: return vec4(inversesqrt(abs(x)));
                    case 5u: return vec4(exp2(floor(x)),fract(x),exp2(x),1);
                    case 6u: { float l=log2(abs(x)); return vec4(floor(l),abs(x)/exp2(floor(l)),l,1); }
                    case 7u: return vec4(1,max(c.x,0.0),c.x>0.0?pow(max(c.y,0.0),clamp(c.w,-128.0,128.0)):0.0,1);
                    default: return vec4(0);
                }
            }
            void program() {
                for(uint ip=d(7u);ip<136u;ip++) {
                    uint p=d(145u)+ip*4u,w1=draw.words[p+1u],w2=draw.words[p+2u],w3=draw.words[p+3u];
                    uint mac=(w1>>21u)&15u,ilu=(w1>>25u)&7u,vi=(w1>>9u)&15u;
                    int ci=int((w1>>13u)&255u)+(((w3&2u)!=0u)?a0:0);
                    vec4 a=operand((w2>>26u)&3u,w2>>28u,vi,ci,w1&255u,(w1&256u)!=0u);
                    vec4 b=operand((w2>>11u)&3u,(w2>>13u)&15u,vi,ci,(w2>>17u)&255u,(w2&0x02000000u)!=0u);
                    vec4 c=operand((w3>>28u)&3u,((w2&3u)<<2u)|(w3>>30u),vi,ci,(w2>>2u)&255u,(w2&1024u)!=0u);
                    // Paired MAC and ILU read old registers, then commit both results.
                    vec4 m=macResult(mac,a,b,c),l=iluResult(ilu,c);
                    uint rr=(w3>>20u)&15u,om=(w3>>12u)&15u,oi=(w3>>3u)&255u;
                    if(mac==13u) a0=int(m.x);
                    else if(mac!=0u && rr<12u && !(ilu!=0u&&rr==1u)) WR(rr,m,(w3>>24u)&15u);
                    if(ilu!=0u) {
                        uint dst=mac!=0u?1u:rr;
                        if(dst<12u) WR(dst,l,(w3>>16u)&15u);
                    }
                    if((w3&2048u)!=0u && oi<13u && om!=0u) {
                        WO(oi,(w3&4u)!=0u?l:m,om);
                        if(oi==0u) r12=o0;
                    }
                    if((w3&1u)!=0u) break;
                }
            }
            vec4 transformVector(vec4 value,int base) {
                return vec4(dot(value,constantAt(base)),dot(value,constantAt(base+1)),
                    dot(value,constantAt(base+2)),dot(value,constantAt(base+3)));
            }
            vec3 normalized(vec3 value) {
                float lengthSquared=dot(value,value);
                return lengthSquared>0.0?value*inversesqrt(lengthSquared):vec3(0);
            }
            vec3 lightVec(uint base,uint i) {
                uint p=base+i*3u;
                return uintBitsToFloat(uvec3(d(p),d(p+1u),d(p+2u)));
            }
            vec4 materialVertex(uint source) {
                return source==1u?v3:source==2u?v4:vec4(1);
            }
            float lightCurve(float x,vec3 k,float limit) {
                if(x<=-k.x) return 0.0;
                float den=k.y*x+k.z;
                return den>0.0?clamp((x+k.x)/den,0.0,limit):den==0.0?limit:0.0;
            }
            void lightFace(bool back,vec3 normal,vec4 eye,uint xf,uint control,out vec4 diffuse,out vec4 specular) {
                uint shift=back?6u:25u;
                uint es=(control>>shift)&3u,asrc=(control>>(shift-2u))&3u;
                uint ds=(control>>(shift-4u))&3u,ss=(control>>(shift-6u))&3u;
                vec4 material=vecAt(384u+(back?20u:19u)*4u);
                vec3 ambient=vecAt(384u+(back?18u:17u)*4u).rgb;
                if(es!=0u&&asrc!=0u) ambient=materialVertex(es).rgb+materialVertex(asrc).rgb*material.rgb;
                else if(es!=0u||asrc!=0u) ambient+=materialVertex(es!=0u?es:asrc).rgb*material.rgb;
                diffuse=vec4(ambient,ds==0u?material.a:materialVertex(ds).a);
                specular=vec4(0,0,0,v4.a);
                vec3 position=eye.xyz/boundedW(eye.w);
                bool localEye=(control&(1u<<18u))!=0u;
                vec4 eyePosition=constantAt(0x38);
                vec3 toEye=localEye?normalized(eyePosition.xyz/boundedW(eyePosition.w)-position):vec3(0);
                vec3 specK=lightVec(852u+(back?6u:0u),0u);
                for(uint i=0u;i<8u;i++) {
                    uint type=(xf>>(i*2u))&3u;
                    if(type==0u) continue;
                    vec3 direction,halfVector;
                    float attenuation=1.0;
                    if(type==1u) {
                        direction=normalized(lightVec(724u,i));
                        halfVector=localEye?normalized(direction+toEye):lightVec(700u,i);
                    } else {
                        vec3 delta=lightVec(804u,i)-position;
                        float distance=length(delta);
                        if(distance>uintBitsToFloat(d(692u+i))) continue;
                        direction=normalized(delta);
                        float den=dot(lightVec(828u,i),vec3(1,distance,distance*distance));
                        if(den<=0.0) continue;
                        attenuation=1.0/den;
                        halfVector=normalized(direction+toEye);
                        if(type==3u) {
                            vec4 spot=vecAt(772u+i*4u);
                            float cone=dot(spot.xyz,direction)+spot.w;
                            if(cone<=0.0) continue;
                            if(cone<1.0) attenuation*=lightCurve(cone,lightVec(748u,i),1.0);
                        }
                    }
                    float lambert=max(dot(normal,direction),0.0);
                    uint p=488u+(6u*i+(back?3u:0u))*4u;
                    diffuse.rgb+=attenuation*(materialVertex(asrc).rgb*vecAt(p).rgb+
                        lambert*materialVertex(ds).rgb*vecAt(p+4u).rgb);
                    if(lambert>0.0&&(control&(1u<<27u))!=0u) {
                        float shine=lightCurve(max(dot(normal,halfVector),0.0),specK,10000.0);
                        specular.rgb+=attenuation*shine*materialVertex(ss).rgb*vecAt(p+8u).rgb;
                    }
                }
            }
            void fixedFunction() {
                uint xf=reg(0xFB4u),lighting=reg(0xFB8u);
                uint skin=(xf>>26u)&7u;
                vec4 eye=vec4(0);
                vec3 normal=vec3(0);
                uint matrices=min(4u,1u+(skin+1u)/2u);
                float remainder=1.0;
                for(uint m=0u;m<matrices;m++) {
                    float weight=1.0;
                    if(skin!=0u) {
                        weight=((skin&1u)!=0u&&m+1u==matrices)?remainder:v1[m];
                        remainder-=weight;
                    }
                    eye+=weight*transformVector(v0,8+int(m)*8);
                    normal+=weight*transformVector(vec4(v2.xyz,0),12+int(m)*8).xyz;
                }
                if((lighting&0x10000u)!=0u) normal=normalized(normal);
                vec3 incident=(xf&0x100000u)!=0u?vec3(0,0,1):normalized(eye.xyz);
                vec3 reflection=reflect(incident,normal);
                vec3 sphere=reflection+vec3(0,0,1);
                float sphereLength=length(sphere);
                vec2 sphereUV=sphereLength>0.0?reflection.xy/(2.0*sphereLength)+0.5:vec2(0.5);
                o0=transformVector(skin==0u?v0:eye,0);
                o3=v3; o4=v4;
                o7=(lighting&(1u<<29u))!=0u?vec4(0,0,0,1):v7;
                o8=(lighting&(1u<<29u))!=0u?vec4(0,0,0,1):v8;
                bool lit=(lighting&(1u<<31u))!=0u,twoSided=(lighting&(1u<<29u))!=0u;
                if(lit) {
                    lightFace(false,normal,eye,xf,lighting,o3,o4);
                    if(twoSided) lightFace(true,-normal,eye,xf,lighting,o7,o8);
                }
                if((lighting&(1u<<27u))==0u) { o4=vec4(0,0,0,1); o8=vec4(0,0,0,1); }
                else {
                    if((lighting&(1u<<30u))==0u) {
                        if(lit) { o3.rgb+=o4.rgb; if(twoSided) o7.rgb+=o8.rgb; }
                        o4=v4;
                    if(!twoSided) o8=v8; else if(lit) o8=v4;
                    }
                    if((lighting&(1u<<17u))!=0u) { o4.a=1.0; o8.a=1.0; }
                }
                uint fogMode=(xf>>22u)&7u;
                float planar=dot(vec4(eye.xyz,1),constantAt(0x39));
                o5.x=fogMode==0u?v4.a:fogMode==1u?length(eye.xyz):
                    fogMode==2u?planar:fogMode==3u?abs(planar):v5.x;
                for(uint i=0u;i<4u;i++) {
                    vec4 uv=V(9u+i);
                    uint modes=reg(i<2u?0xFC0u:0xFBCu)>>(4u+(i&1u)*16u);
                    for(uint c=0u;c<4u;c++) {
                        uint mode=(modes>>(c*3u))&7u;
                        if(mode==1u) uv[c]=dot(eye,constantAt(0x40+int(i)*8+int(c)));
                        else if(mode==2u) uv[c]=dot(v0,constantAt(0x40+int(i)*8+int(c)));
                        else if(mode==3u&&c<2u) uv[c]=sphereUV[c];
                        else if(mode==4u&&c<3u) uv[c]=normal[c];
                        else if(mode==5u&&c<3u) uv[c]=reflection[c];
                    }
                    if(d(380u+i)!=0u) uv=transformVector(uv,0x44+int(i)*8);
                    WO(9u+i,uv,15u);
                }
            }
            float fogFactor(float distance) {
                uint control=reg(0x1958u);
                if((control&0x100u)==0u) return 1.0;
                uint mode=(control>>16u)&7u;
                float a=uintBitsToFloat(reg(0x1984u)), b=uintBitsToFloat(reg(0x1988u));
                float factor;
                if(mode==0u||mode==4u) factor=a+distance*b-1.0;
                else if(mode==1u||mode==5u) factor=a+exp2(distance*b*16.0)-1.5;
                else factor=a+exp2(-distance*distance*b*b*32.0)-1.5;
                if(mode>=4u) factor=abs(factor);
                return isnan(factor)?0.0:clamp(factor,0,1);
            }
            void main() {
                uint index=vertexIndex(uint(gl_VertexIndex));
                v0=fetchAttribute(0u,index); v1=fetchAttribute(1u,index); v2=fetchAttribute(2u,index); v3=fetchAttribute(3u,index);
            v4=fetchAttribute(4u,index); v5=fetchAttribute(5u,index); v6=fetchAttribute(6u,index); v7=fetchAttribute(7u,index);
            v8=fetchAttribute(8u,index); v9=fetchAttribute(9u,index); v10=fetchAttribute(10u,index); v11=fetchAttribute(11u,index);
            v12=fetchAttribute(12u,index); v13=fetchAttribute(13u,index); v14=fetchAttribute(14u,index); v15=fetchAttribute(15u,index);
            r0=r1=r2=r3=r4=r5=r6=r7=r8=r9=r10=r11=r12=vec4(0);
            o0=o3=o4=o5=o7=o8=o9=o10=o11=o12=vec4(0,0,0,1);
            bool programmable=d(6u)==2u;
                if(programmable) program();
                else fixedFunction();
                vec4 p=o0;
                p.w=boundedW(p.w);
                vec2 screen=programmable?p.xy:p.xy/p.w+constantAt(0x3B).xy;
                screen=trunc(screen*16.0)/16.0;
                float zMax=d(5u)==1u?65535.0:16777215.0;
                vec2 sampleScale=vec2(d(14u),d(15u));
                vec2 samplePosition=screen*sampleScale-vec2(pc.dst.x,pc.dst.y);
                float z=programmable?p.z*p.w:p.z;
                // Division rounds: depth at the far limit must not end up beyond it and be clipped.
                float depth=z/zMax;
                if(z<=zMax*p.w) depth=min(depth,p.w);
                gl_Position=vec4((2.0*samplePosition/vec2(pc.width,pc.height)-1.0)*p.w,depth,p.w);
                gl_PointSize=1.0;
                primary=clamp(o3,0,1); secondary=clamp(o4,0,1);
                backPrimary=clamp(o7,0,1); backSecondary=clamp(o8,0,1);
                texCoord[0]=o9; texCoord[1]=o10; texCoord[2]=o11; texCoord[3]=o12;
                fog=fogFactor(o5.x);
            }
