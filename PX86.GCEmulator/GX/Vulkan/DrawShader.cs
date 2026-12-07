using System.Runtime.InteropServices;
using System.Text;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Shader compilation happens during Vulkan initialization, never during
        // FIFO decoding, draw recording, CPU execution, or GPU submission.
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CompilerInit();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void CompilerRelease(nint compiler);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint OptionsInit();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void OptionsRelease(nint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetTarget(nint options, int target, uint version);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void SetOptimization(nint options, int level);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint CompileSpv(nint compiler, byte[] source, nuint size, int kind, byte[] name, byte[] entry, nint options);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int ResultStatus(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ResultError(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nuint ResultLength(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint ResultBytes(nint result);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void ResultRelease(nint result);

        private int CompileDrawShader(int stage, out byte[] spirv)
        {
            spirv = Array.Empty<byte>();
            nint library = 0;
            string sdk = Environment.GetEnvironmentVariable("VULKAN_SDK") ?? "";
            string[] paths =
            {
                Path.Combine(AppContext.BaseDirectory, "shaderc_shared.dll"),
                Path.Combine(AppContext.BaseDirectory, "runtimes", "win-x64", "native", "shaderc_shared.dll"),
                Path.Combine(sdk, "Bin", "shaderc_shared.dll"),
                "shaderc_shared"
            };
            foreach (string path in paths)
                if (NativeLibrary.TryLoad(path, out library)) break;
            if (library == 0)
            {
                ErrorContext = "GameCube GX shaders require shaderc_shared.dll in the application or Vulkan SDK path.";
                return -2;
            }
            nint compiler = 0, options = 0, result = 0;
            CompilerRelease? releaseCompiler = null;
            OptionsRelease? releaseOptions = null;
            ResultRelease? releaseResult = null;
            try
            {
                T Export<T>(string name) where T : Delegate =>
                    Marshal.GetDelegateForFunctionPointer<T>(NativeLibrary.GetExport(library, name));
                CompilerInit initialize = Export<CompilerInit>("shaderc_compiler_initialize");
                releaseCompiler = Export<CompilerRelease>("shaderc_compiler_release");
                OptionsInit initializeOptions = Export<OptionsInit>("shaderc_compile_options_initialize");
                releaseOptions = Export<OptionsRelease>("shaderc_compile_options_release");
                SetTarget setTarget = Export<SetTarget>("shaderc_compile_options_set_target_env");
                SetOptimization setOptimization = Export<SetOptimization>("shaderc_compile_options_set_optimization_level");
                CompileSpv compile = Export<CompileSpv>("shaderc_compile_into_spv");
                ResultStatus status = Export<ResultStatus>("shaderc_result_get_compilation_status");
                ResultError error = Export<ResultError>("shaderc_result_get_error_message");
                ResultLength length = Export<ResultLength>("shaderc_result_get_length");
                ResultBytes bytes = Export<ResultBytes>("shaderc_result_get_bytes");
                releaseResult = Export<ResultRelease>("shaderc_result_release");
                compiler = initialize();
                options = initializeOptions();
                if (compiler == 0 || options == 0)
                {
                    ErrorContext = "GX shaderc compiler initialization failed.";
                    return -2;
                }
                setTarget(options, 0, (1u << 22) | (3u << 12)); // Vulkan 1.3
                setOptimization(options, 2);
                byte[] source = Encoding.UTF8.GetBytes(stage == 0 ? DrawVertexSource : DrawFragmentSource);
                result = compile(compiler, source, (nuint)source.Length, stage,
                    stage == 0 ? "Draw.vert\0"u8.ToArray() : "Draw.frag\0"u8.ToArray(), "main\0"u8.ToArray(), options);
                if (result == 0 || status(result) != 0)
                {
                    ErrorContext = result == 0 ? "GX shaderc returned no shader." :
                        "GX shader compilation: " + Marshal.PtrToStringUTF8(error(result));
                    return -2;
                }
                nuint size = length(result);
                if (size < (nuint)4 || size > (nuint)int.MaxValue || (size & (nuint)3) != 0)
                {
                    ErrorContext = "GX shader compilation returned invalid SPIR-V.";
                    return -2;
                }
                spirv = new byte[(int)size];
                Marshal.Copy(bytes(result), spirv, 0, spirv.Length);
                return 0;
            }
            catch (Exception exception)
            {
                ErrorContext = "GX shader compilation: " + exception.Message;
                return -2;
            }
            finally
            {
                if (result != 0) releaseResult?.Invoke(result);
                if (options != 0) releaseOptions?.Invoke(options);
                if (compiler != 0) releaseCompiler?.Invoke(compiler);
                NativeLibrary.Free(library);
            }
        }

        // Kept in C# so source-only PX86 builds do not need a project-file
        // resource change or an externally generated SPIR-V replacement.
        private const string DrawVertexSource = """
        #version 450
        layout(set=0,binding=0,std430) readonly buffer Registers { uint regs[]; };
        // Each draw's register snapshot is its state slot of the batch's state
        // buffer: firstInstance = slot << 2 (expanded lines/points: the push
        // constant). 0x1280 words = GCVulkan.DrawStateBytes / 4.
        layout(push_constant) uniform DrawPush { uint expandSlot; } drawPush;
        layout(location=10) flat out uint stateSlot;
        uint stateBase;
        layout(location=0) out vec4 raster0;
        layout(location=1) out vec4 raster1;
        layout(location=2) out vec3 texCoords[8];
        
        // FIFO records are captured by CP; indexed arrays are immutable snapshots of
        // guest MAIN_RAM captured at the draw boundary. The shader fetches bytes and
        // performs the actual per-vertex data access and format conversion.
        layout(set=0,binding=2,std430) readonly buffer VertexData { uint fifoWords[]; };
        layout(set=0,binding=3,std430) readonly buffer IndexedArrays { uint sourceWords[]; };
        layout(set=0,binding=4,std430) readonly buffer IndexedPages { uint pageWords[]; };
        
        // Decoded attributes. Each FIFO descriptor writes its complete vector
        // once; fixed components keep numeric conversion and destination
        // writes in registers without a per-component dispatch loop.
        vec4 V0, V1, V2, V3, V4, V5, V6, V7, V8, V9, V10, V11;
        vec2 rawTexture(uint index)
        {
            switch (index)
            {
                case 0u: return V6.xy;
                case 1u: return V6.zw;
                case 2u: return V7.xy;
                case 3u: return V7.zw;
                case 4u: return V8.xy;
                case 5u: return V8.zw;
                case 6u: return V9.xy;
                default: return V9.zw;
            }
        }
        vec3 previousCoordinate(uint index)
        {
            switch (index)
            {
                case 0u: return texCoords[0];
                case 1u: return texCoords[1];
                case 2u: return texCoords[2];
                case 3u: return texCoords[3];
                case 4u: return texCoords[4];
                case 5u: return texCoords[5];
                case 6u: return texCoords[6];
                default: return texCoords[7];
            }
        }

        // FIFO record of the vertex being decoded (gl_VertexIndex, except for
        // expanded lines/points; see main).
        uint vertexRecord;
        uint fifoByte(uint offset)
        {
            uint position = vertexRecord * regs[stateBase + (0x1183u)] + offset;
            return (fifoWords[position >> 2u] >> ((position & 3u) * 8u)) & 255u;
        }
        
        // Each state slot selects an immutable root. Its 96 entries address
        // 64-page leaves; leaf entries address source words in this batch.
        uint vertexByte(uint address, bool indexed)
        {
            if (!indexed) return fifoByte(address);
            if (address >= 0x01800000u) return 0u;
            uint word = sourceWords[
                pageWords[pageWords[regs[stateBase + (0x1180u)] + (address >> 18u)] + ((address >> 12u) & 63u)] +
                ((address & 4095u) >> 2u)];
            return (word >> (24u - (address & 3u) * 8u)) & 255u;
        }
        
        uint vertex16(uint offset, bool indexed)
        {
            // MAIN_RAM words already carry guest byte order. FIFO capture is
            // a byte stream in host words. Load each containing word once;
            // only a value crossing a word boundary needs a second load.
            if (indexed)
            {
                uint word = offset < 0x01800000u ? sourceWords[
                    pageWords[pageWords[regs[stateBase + (0x1180u)] + (offset >> 18u)] + ((offset >> 12u) & 63u)] +
                    ((offset & 4095u) >> 2u)] : 0u;
                uint lane = offset & 3u;
                if (lane != 3u) return (word >> (16u - lane * 8u)) & 65535u;
                uint next = offset + 1u;
                uint following = next < 0x01800000u ? sourceWords[
                    pageWords[pageWords[regs[stateBase + (0x1180u)] + (next >> 18u)] + ((next >> 12u) & 63u)] +
                    ((next & 4095u) >> 2u)] : 0u;
                return ((word & 255u) << 8u) | (following >> 24u);
            }
            uint position = vertexRecord * regs[stateBase + (0x1183u)] + offset;
            uint lane = position & 3u;
            uint word = fifoWords[position >> 2u] >> (lane * 8u);
            if (lane == 3u) word |= fifoWords[(position + 1u) >> 2u] << 8u;
            return ((word & 255u) << 8u) | ((word >> 8u) & 255u);
        }
        
        uint vertex32(uint offset, bool indexed)
        {
            if (indexed)
            {
                uint word = offset < 0x01800000u ? sourceWords[
                    pageWords[pageWords[regs[stateBase + (0x1180u)] + (offset >> 18u)] + ((offset >> 12u) & 63u)] +
                    ((offset & 4095u) >> 2u)] : 0u;
                uint shift = (offset & 3u) * 8u;
                if (shift == 0u) return word;
                uint next = (offset & ~3u) + 4u;
                uint following = next < 0x01800000u ? sourceWords[
                    pageWords[pageWords[regs[stateBase + (0x1180u)] + (next >> 18u)] + ((next >> 12u) & 63u)] +
                    ((next & 4095u) >> 2u)] : 0u;
                return (word << shift) | (following >> (32u - shift));
            }
            uint position = vertexRecord * regs[stateBase + (0x1183u)] + offset;
            uint shift = (position & 3u) * 8u;
            uint word = fifoWords[position >> 2u] >> shift;
            if (shift != 0u) word |= fifoWords[(position + 4u) >> 2u] << (32u - shift);
            return (word << 24u) | ((word & 0xff00u) << 8u) |
                ((word >> 8u) & 0xff00u) | (word >> 24u);
        }
        
        // Decodes vertexRecord's attributes into V0..V11.
        void DecodeAttributes()
        {
            V0 = V1 = V2 = V3 = V4 = V5 = V6 = V7 = V8 = V9 = V10 = V11 = vec4(0.0);
            V0.w = float(regs[stateBase + (0x1182u)]);
            V10 = vec4(float(regs[stateBase + (0x1184u)]), float(regs[stateBase + (0x1185u)]), float(regs[stateBase + (0x1186u)]), float(regs[stateBase + (0x1187u)]));
            V11 = vec4(float(regs[stateBase + (0x1188u)]), float(regs[stateBase + (0x1189u)]), float(regs[stateBase + (0x118au)]), float(regs[stateBase + (0x118bu)]));
            uint attributeCount = regs[stateBase + (0x1181u)];
            for (uint attrIndex = 0u; attrIndex < attributeCount; attrIndex++)
            {
                uint descriptor = 0x1190u + attrIndex * 10u;
                uint fifoOffset = regs[stateBase + (descriptor)];
                uint format = regs[stateBase + (descriptor + 1u)];
                uint components = regs[stateBase + (descriptor + 2u)];
                uint destinationIndex = regs[stateBase + (descriptor + 3u)];
                float scale = uintBitsToFloat(regs[stateBase + (descriptor + 4u)]);
                uint mode = regs[stateBase + (descriptor + 6u)];
                bool indexed = mode != 1u;
                uint address = fifoOffset;
                if (indexed)
                {
                    uint index = mode == 2u ? fifoByte(fifoOffset) :
                        vertex16(fifoOffset, false);
                    address = regs[stateBase + (descriptor + 7u)] + index * regs[stateBase + (descriptor + 8u)] + regs[stateBase + (descriptor + 9u)];
                }
                vec4 value = vec4(0.0);
                if (format < 8u)
                {
                    if (destinationIndex == 3u || destinationIndex >= 40u)
                        value.x = float(vertexByte(address, indexed) & 63u);
                    else
                    {
                        uvec3 raw = uvec3(0u);
                        if (format <= 1u)
                        {
                            raw.x = vertexByte(address, indexed);
                            if (components > 1u) raw.y = vertexByte(address + 1u, indexed);
                            if (components > 2u) raw.z = vertexByte(address + 2u, indexed);
                        }
                        else if (format <= 3u)
                        {
                            raw.x = vertex16(address, indexed);
                            if (components > 1u) raw.y = vertex16(address + 2u, indexed);
                            if (components > 2u) raw.z = vertex16(address + 4u, indexed);
                        }
                        else
                        {
                            raw.x = vertex32(address, indexed);
                            if (components > 1u) raw.y = vertex32(address + 4u, indexed);
                            if (components > 2u) raw.z = vertex32(address + 8u, indexed);
                        }
                        if (format == 1u) value.xyz = vec3(ivec3(raw << 24u) >> 24);
                        else if (format == 3u) value.xyz = vec3(ivec3(raw << 16u) >> 16);
                        else if (format >= 4u) value.xyz = uintBitsToFloat(raw);
                        else value.xyz = vec3(raw);
                        value.xyz *= scale;
                    }
                }
                else
                {
                    uint red = 0u, green = 0u, blue = 0u, alpha = 255u;
                    if (format == 8u)
                    {
                        uint packed = vertex16(address, indexed);
                        red = (packed >> 11u) & 31u; green = (packed >> 5u) & 63u; blue = packed & 31u;
                        red = (red << 3u) | (red >> 2u); green = (green << 2u) | (green >> 4u);
                        blue = (blue << 3u) | (blue >> 2u);
                    }
                    else if (format == 11u)
                    {
                        uint packed = vertex16(address, indexed);
                        red = (packed >> 12u) * 17u; green = ((packed >> 8u) & 15u) * 17u;
                        blue = ((packed >> 4u) & 15u) * 17u; alpha = (packed & 15u) * 17u;
                    }
                    else if (format == 12u)
                    {
                        uint packed = (vertex16(address, indexed) << 8u) | vertexByte(address + 2u, indexed);
                        red = packed >> 18u; green = (packed >> 12u) & 63u;
                        blue = (packed >> 6u) & 63u; alpha = packed & 63u;
                        red = (red << 2u) | (red >> 4u); green = (green << 2u) | (green >> 4u);
                        blue = (blue << 2u) | (blue >> 4u); alpha = (alpha << 2u) | (alpha >> 4u);
                    }
                    else
                    {
                        red = vertexByte(address, indexed); green = vertexByte(address + 1u, indexed);
                        blue = vertexByte(address + 2u, indexed);
                        if (format == 13u) alpha = vertexByte(address + 3u, indexed);
                    }
                    value = vec4(red, green, blue, alpha) / 255.0;
                }
                // Each descriptor produces one attribute. Route its complete
                // value once, instead of selecting a vector and lane for every
                // decoded component. Position retains its matrix index.
                switch (destinationIndex)
                {
                    case 0u: V0.xyz = value.xyz; break;
                    case 3u: V0.w = value.x; break;
                    case 4u: V1.xyz = value.xyz; break;
                    case 8u: V2.xyz = value.xyz; break;
                    case 12u: V3.xyz = value.xyz; break;
                    case 16u: V4 = value; break;
                    case 20u: V5 = value; break;
                    case 24u: V6.xy = value.xy; break;
                    case 26u: V6.zw = value.xy; break;
                    case 28u: V7.xy = value.xy; break;
                    case 30u: V7.zw = value.xy; break;
                    case 32u: V8.xy = value.xy; break;
                    case 34u: V8.zw = value.xy; break;
                    case 36u: V9.xy = value.xy; break;
                    case 38u: V9.zw = value.xy; break;
                    default:
                        if (destinationIndex < 44u) V10[destinationIndex - 40u] = value.x;
                        else V11[destinationIndex - 44u] = value.x;
                        break;
                }
            }
        }

        // Output position of the decoded vertex (as main computes gl_Position).
        vec4 ClipPosition()
        {
            vec4 position = V0;
            uint base = uint(position.w) * 4u;
            vec4 inputPosition = vec4(position.xyz, 1.0);
            vec3 world;
            for (uint row=0u; row<3u; row++)
            {
                uint offset = base + row * 4u;
                vec4 matrixRow = uintBitsToFloat(uvec4(regs[stateBase + (offset)], regs[stateBase + (offset+1u)], regs[stateBase + (offset+2u)], regs[stateBase + (offset+3u)]));
                world[row] = dot(inputPosition, matrixRow);
            }
            float p0 = uintBitsToFloat(regs[stateBase + (0x1020)]);
            float p1 = uintBitsToFloat(regs[stateBase + (0x1021)]);
            float p2 = uintBitsToFloat(regs[stateBase + (0x1022)]);
            float p3 = uintBitsToFloat(regs[stateBase + (0x1023)]);
            float p4 = uintBitsToFloat(regs[stateBase + (0x1024)]);
            float p5 = uintBitsToFloat(regs[stateBase + (0x1025)]);
            bool perspective = regs[stateBase + (0x1026)] == 0u;
            vec4 clip = vec4(world.x*p0 + p1*(perspective ? world.z : 1.0),
                             world.y*p2 + p3*(perspective ? world.z : 1.0),
                             world.z*p4 + p5, perspective ? -world.z : 1.0);
            vec3 scale = uintBitsToFloat(uvec3(regs[stateBase + (0x101a)], regs[stateBase + (0x101b)], regs[stateBase + (0x101c)]));
            vec3 offset = uintBitsToFloat(uvec3(regs[stateBase + (0x101d)], regs[stateBase + (0x101e)], regs[stateBase + (0x101f)]));
            // The BP scissor offset ((offset + 342) / 2 per axis) sets the raster origin
            // in place of the fixed 342: the second half of a two-pass anti-aliased frame
            // lands in EFB row 0.
            uint scissorOffset = regs[stateBase + (0x1058u + 0x59u)];
            offset.xy += 342.0 - vec2(float(scissorOffset & 1023u), float((scissorOffset >> 10) & 1023u)) * 2.0;
            return vec4((clip.x*scale.x + (offset.x-342.0)*clip.w) / 320.0 - clip.w,
                        (clip.y*scale.y + (offset.y-342.0)*clip.w) / 264.0 - clip.w,
                        (clip.z*scale.z + offset.z*clip.w) / 16777216.0, clip.w);
        }

        void main()
        {
            // Wide GX lines and points are drawn as quads (see GCVulkan.Draw):
            // firstInstance = first FIFO record << 2 | mode (1 line list,
            // 2 line strip, 3 points); gl_VertexIndex = segment << 2 | corner.
            // Corners: 0 first -, 1 first +, 2 second +, 3 second - (points:
            // -x-y, +x-y, +x+y, -x+y). Ordinary draws have instance 0.
            uint instanceWord = uint(gl_InstanceIndex);
            uint expandMode = instanceWord & 3u;
            uint slot = expandMode != 0u ? drawPush.expandSlot : instanceWord >> 2u;
            stateBase = slot * 0x1280u;
            stateSlot = slot;
            uint corner = 0u;
            vec4 otherClip = vec4(0.0, 0.0, 0.0, 1.0);
            vertexRecord = uint(gl_VertexIndex);
            if (expandMode != 0u)
            {
                uint segment = uint(gl_VertexIndex) >> 2u;
                uint baseRecord = instanceWord >> 2u;
                corner = uint(gl_VertexIndex) & 3u;
                if (expandMode == 3u) vertexRecord = baseRecord + segment;
                else
                {
                    uint first = expandMode == 1u ? baseRecord + segment * 2u : baseRecord + segment;
                    vertexRecord = first + 1u - (corner >> 1u);
                    DecodeAttributes();
                    otherClip = ClipPosition();
                    vertexRecord = first + (corner >> 1u);
                }
            }
            DecodeAttributes();
            vec4 position = V0;
            vec4 normal = V1;
            vec4 tangent = V2;
            vec4 binormal = V3;
            vec4 color0 = V4;
            vec4 color1 = V5;
            vec4 texMatrices0 = V10;
            vec4 texMatrices1 = V11;
            uint base = uint(position.w) * 4u;
            vec4 inputPosition = vec4(position.xyz, 1.0);
            vec3 world;
            for (uint row=0u; row<3u; row++)
            {
                uint offset = base + row * 4u;
                vec4 matrixRow = uintBitsToFloat(uvec4(regs[stateBase + (offset)], regs[stateBase + (offset+1u)], regs[stateBase + (offset+2u)], regs[stateBase + (offset+3u)]));
                world[row] = dot(inputPosition, matrixRow);
            }
            float p0 = uintBitsToFloat(regs[stateBase + (0x1020)]);
            float p1 = uintBitsToFloat(regs[stateBase + (0x1021)]);
            float p2 = uintBitsToFloat(regs[stateBase + (0x1022)]);
            float p3 = uintBitsToFloat(regs[stateBase + (0x1023)]);
            float p4 = uintBitsToFloat(regs[stateBase + (0x1024)]);
            float p5 = uintBitsToFloat(regs[stateBase + (0x1025)]);
            bool perspective = regs[stateBase + (0x1026)] == 0u;
            vec4 clip = vec4(world.x*p0 + p1*(perspective ? world.z : 1.0),
                             world.y*p2 + p3*(perspective ? world.z : 1.0),
                             world.z*p4 + p5, perspective ? -world.z : 1.0);
            // The XF viewport includes the hardware's 342-pixel raster origin. Express
            // it in clip coordinates so Vulkan retains clipping and perspective interpolation.
            vec3 scale = uintBitsToFloat(uvec3(regs[stateBase + (0x101a)], regs[stateBase + (0x101b)], regs[stateBase + (0x101c)]));
            vec3 offset = uintBitsToFloat(uvec3(regs[stateBase + (0x101d)], regs[stateBase + (0x101e)], regs[stateBase + (0x101f)]));
            // The BP scissor offset ((offset + 342) / 2 per axis) sets the raster origin
            // in place of the fixed 342: the second half of a two-pass anti-aliased frame
            // lands in EFB row 0.
            uint scissorOffset = regs[stateBase + (0x1058u + 0x59u)];
            offset.xy += 342.0 - vec2(float(scissorOffset & 1023u), float((scissorOffset >> 10) & 1023u)) * 2.0;
            gl_Position = vec4((clip.x*scale.x + (offset.x-342.0)*clip.w) / 320.0 - clip.w,
                               (clip.y*scale.y + (offset.y-342.0)*clip.w) / 264.0 - clip.w,
                               (clip.z*scale.z + offset.z*clip.w) / 16777216.0, clip.w);
            if (expandMode != 0u)
            {
                // GX widths are in 1/6 EFB pixels; one EFB pixel is 1/320 (x)
                // and 1/264 (y) of clip w here. A line widens across its
                // minor screen axis (vertically when it is wider than tall).
                // SU_LPSIZE bit 22 (GXSetFieldMode half aspect ratio): the
                // EFB holds one field, so vertical extents are halved.
                uint lpsize = regs[stateBase + (0x1058u + 0x22u)];
                float side = (corner == 1u || corner == 2u) ? 1.0 : -1.0;
                float aspect = (lpsize & 0x400000u) != 0u ? 0.5 : 1.0;
                if (expandMode == 3u)
                {
                    float extent = float((lpsize >> 8u) & 255u) / 12.0;
                    gl_Position.x += side * extent / 320.0 * gl_Position.w;
                    gl_Position.y += (corner >= 2u ? 1.0 : -1.0) * extent * aspect / 264.0 * gl_Position.w;
                }
                else
                {
                    float extent = float(lpsize & 255u) / 12.0;
                    vec2 span = abs(otherClip.xy / otherClip.w - gl_Position.xy / gl_Position.w) * vec2(320.0, 264.0);
                    if (span.y > span.x) gl_Position.x += side * extent / 320.0 * gl_Position.w;
                    else gl_Position.y += side * extent * aspect / 264.0 * gl_Position.w;
                }
            }
            gl_PointSize = 1.0;
            vec3 transformedNormal = vec3(0.0);
            uint normalBase = 0x400u + (uint(position.w)&31u)*3u;
            for (uint row=0u; row<3u; row++)
            {
                uint at = normalBase+row*3u;
                transformedNormal[row] = dot(normal.xyz, uintBitsToFloat(uvec3(regs[stateBase + (at)],regs[stateBase + (at+1u)],regs[stateBase + (at+2u)])));
            }
            if (dot(transformedNormal,transformedNormal)>0.0) transformedNormal = normalize(transformedNormal);
            vec4 colors[2] = vec4[2](color0, color1);
            for (int channel=0; channel<2; channel++)
            {
                uint material = regs[stateBase + (0x100c+channel)];
                vec4 constantColor = vec4(material>>24, material>>16 & 255u, material>>8 & 255u, material & 255u) / 255.0;
                vec4 result = vec4((regs[stateBase + (0x100e+channel)] & 1u) != 0u ? colors[channel].rgb : constantColor.rgb,
                                   (regs[stateBase + (0x1010+channel)] & 1u) != 0u ? colors[channel].a : constantColor.a);
                uint ambient = regs[stateBase + (0x100a+channel)];
                vec4 ambientColor = vec4(ambient>>24, ambient>>16&255u, ambient>>8&255u, ambient&255u)/255.0;
                for (int part=0; part<2; part++)
                {
                    uint control = regs[stateBase + (0x100e+channel+part*2)];
                    if ((control&2u)==0u) continue;
                    ivec4 accumulated = ivec4(round(((control&64u)!=0u ? colors[channel] : ambientColor)*255.0));
                    uint lights = ((control>>2)&15u)|((control>>7)&240u);
                    uint diffuse = (control>>7)&3u, attenuation = (control>>9)&3u;
                    for (uint light=0u; light<8u; light++)
                    {
                        if ((lights&(1u<<light))==0u) continue;
                        uint at = 0x600u+light*16u;
                        uint packed = regs[stateBase + (at+3u)];
                        vec4 lightColor = vec4(packed>>24,packed>>16&255u,packed>>8&255u,packed&255u);
                        vec3 location = uintBitsToFloat(uvec3(regs[stateBase + (at+10u)],regs[stateBase + (at+11u)],regs[stateBase + (at+12u)]));
                        vec3 delta = location-world;
                        float distanceSquared = dot(delta,delta), distance = sqrt(distanceSquared);
                        vec3 direction = distance>0.0 ? delta/distance : transformedNormal;
                        float amount = 1.0;
                        if (attenuation==1u || attenuation==3u)
                        {
                            vec3 axis = uintBitsToFloat(uvec3(regs[stateBase + (at+13u)],regs[stateBase + (at+14u)],regs[stateBase + (at+15u)]));
                            vec3 cosine = uintBitsToFloat(uvec3(regs[stateBase + (at+4u)],regs[stateBase + (at+5u)],regs[stateBase + (at+6u)]));
                            vec3 falloff = uintBitsToFloat(uvec3(regs[stateBase + (at+7u)],regs[stateBase + (at+8u)],regs[stateBase + (at+9u)]));
                            float angle = attenuation==3u ? max(0.0,dot(direction,axis)) :
                                (dot(transformedNormal,direction)>=0.0 ? max(0.0,dot(transformedNormal,axis)) : 0.0);
                            vec3 powers = vec3(1.0,angle,angle*angle);
                            if (attenuation==1u && diffuse!=0u && dot(falloff,falloff)>0.0) falloff = normalize(falloff);
                            float denominator = dot(falloff,attenuation==3u ? vec3(1.0,distance,distanceSquared) : powers);
                            amount = max(0.0,dot(cosine,powers))/denominator;
                        }
                        if (diffuse!=0u)
                        {
                            float facing = dot(direction,transformedNormal);
                            amount *= diffuse==1u ? facing : max(0.0,facing);
                        }
                        accumulated += ivec4(round(lightColor*amount));
                    }
                    accumulated = clamp(accumulated,0,255);
                    ivec4 materialBytes = ivec4(round(result*255.0));
                    vec4 lit = vec4((materialBytes*(accumulated+(accumulated>>7)))>>8)/255.0;
                    if (part==0) result.rgb = lit.rgb; else result.a = lit.a;
                }
                if (channel == 0) raster0 = result; else raster1 = result;
            }
            for (uint tex=0u; tex<8u; tex++)
            {
                texCoords[tex] = vec3(0.0, 0.0, 1.0);
                if (tex >= (regs[stateBase + (0x103f)] & 15u)) continue;
                uint info = regs[stateBase + (0x1040u+tex)];
                uint source = (info>>7)&31u, type = (info>>4)&7u;
                vec4 coord = vec4(0.0, 0.0, 1.0, 1.0);
                if (source==0u) coord.xyz = position.xyz;
                else if (source==1u) coord.xyz = normal.xyz;
                else if (source==3u) coord.xyz = tangent.xyz;
                else if (source==4u) coord.xyz = binormal.xyz;
                else if (source>=5u && source<=12u) coord.xy = rawTexture(source-5u);
                if ((info&4u)==0u) coord.z = 1.0;
                for (uint component=0u; component<3u; component++)
                    if (isnan(coord[component])) coord[component] = 1.0;
                vec3 transformed = vec3(0.0, 0.0, 1.0);
                if (type==2u) transformed.xy = raster0.xy;
                else if (type==3u) transformed.xy = raster1.xy;
                else if (type==1u)
                {
                    uint light = (info>>15)&7u;
                    uint lightBase = 0x600u + light*16u;
                    vec3 lightPosition = uintBitsToFloat(uvec3(regs[stateBase + (lightBase+10u)], regs[stateBase + (lightBase+11u)], regs[stateBase + (lightBase+12u)]));
                    vec3 direction = normalize(lightPosition-world);
                    vec3 t = vec3(0.0), b = vec3(0.0);
                    uint normalBase = 0x400u + (uint(position.w)&31u)*3u;
                    for (uint row=0u; row<3u; row++)
                    {
                        uint at = normalBase+row*3u;
                        vec3 matrixRow = uintBitsToFloat(uvec3(regs[stateBase + (at)], regs[stateBase + (at+1u)], regs[stateBase + (at+2u)]));
                        t[row] = dot(tangent.xyz, matrixRow); b[row] = dot(binormal.xyz, matrixRow);
                    }
                    uint previous = (info>>12)&7u;
                    transformed = previousCoordinate(previous) + vec3(dot(direction,t), dot(direction,b), 0.0);
                }
                else
                {
                    uint matrix = uint((tex < 4u ? texMatrices0 : texMatrices1)[tex&3u])*4u;
                    uint rows = (info&2u)!=0u ? 3u : 2u;
                    for (uint row=0u; row<rows; row++)
                    {
                        uint at = matrix+row*4u;
                        transformed[row] = dot(coord, uintBitsToFloat(uvec4(regs[stateBase + (at)], regs[stateBase + (at+1u)], regs[stateBase + (at+2u)], regs[stateBase + (at+3u)])));
                    }
                }
                if ((regs[stateBase + (0x1012)]&1u)!=0u)
                {
                    uint post = regs[stateBase + (0x1050u+tex)];
                    if ((post&256u)!=0u && dot(transformed,transformed)>0.0) transformed = normalize(transformed);
                    vec4 postInput = vec4(transformed,1.0);
                    for (uint row=0u; row<3u; row++)
                    {
                        uint at = 0x500u + (((post&63u)+row)&63u)*4u;
                        transformed[row] = dot(postInput, uintBitsToFloat(uvec4(regs[stateBase + (at)], regs[stateBase + (at+1u)], regs[stateBase + (at+2u)], regs[stateBase + (at+3u)])));
                    }
                }
                if (type==0u && transformed.z==0.0) transformed.xy = clamp(transformed.xy*0.5,vec2(-1.0),vec2(1.0));
                texCoords[tex] = transformed;
            }
            if (expandMode != 0u)
            {
                // Line/point texture coordinate offsets (SU_LPSIZE lineoff
                // 16-18 / pointoff 19-21: 0, 1/16, 1/8, 1/4, 1/2, 1 in
                // normalized coordinates), for the coordinates whose SU_SSIZE
                // enables them (bit 18 lines, 19 points). The vertex coordinate
                // is the quad's top-left; a line offsets s on its + side, a
                // point offsets s rightwards and t downwards.
                uint lpsize = regs[stateBase + (0x1058u + 0x22u)];
                uint code = (lpsize >> (expandMode == 3u ? 19u : 16u)) & 7u;
                if (code != 0u)
                {
                    float amount = code >= 5u ? 1.0 : 1.0 / float(32u >> code);
                    vec2 delta = vec2((corner == 1u || corner == 2u) ? amount : 0.0,
                                      expandMode == 3u && corner >= 2u ? amount : 0.0);
                    for (uint tex=0u; tex<8u; tex++)
                    {
                        if (tex >= (regs[stateBase + (0x103f)] & 15u)) break;
                        if (((regs[stateBase + (0x1058u + 0x30u + tex*2u)] >> (expandMode == 3u ? 19u : 18u)) & 1u) == 0u) continue;
                        float q = texCoords[tex].z != 0.0 ? texCoords[tex].z : 1.0;
                        texCoords[tex].xy += delta * q;
                    }
                }
            }
        }
        """;
        private const string DrawFragmentSource = """
        #version 450
        layout(set=0,binding=0,std430) readonly buffer Registers { uint regs[]; };
        layout(set=0,binding=1) uniform sampler2D textures[8];
        layout(location=0) in vec4 raster0;
        layout(location=1) in vec4 raster1;
        layout(location=2) in vec3 texCoords[8];
        layout(location=0) out vec4 outputColor;
        layout(location=10) flat in uint stateSlot;
        uint stateBase;
        
        
        // Sampling is selected in the shader. No host-side per-vertex or per-pixel
        // indirect-texture work is performed by CP or Gekko.
        vec4 GXSample(uint map, vec2 uv)
        {
            switch (map)
            {
                case 0u: return texture(textures[0], uv);
                case 1u: return texture(textures[1], uv);
                case 2u: return texture(textures[2], uv);
                case 3u: return texture(textures[3], uv);
                case 4u: return texture(textures[4], uv);
                case 5u: return texture(textures[5], uv);
                case 6u: return texture(textures[6], uv);
                default: return texture(textures[7], uv);
            }
        }
        
        vec2 GXTextureSize(uint map)
        {
            uint bank = (map & 3u) + ((map >> 2u) * 32u);
            uint image = regs[stateBase + (0x1058u + 0x88u + bank)];
            return vec2(float((image & 1023u) + 1u), float(((image >> 10u) & 1023u) + 1u));
        }
        
        vec2 GXTexel(uint coord)
        {
            coord = min(coord, 7u);
            const uint bp = 0x1058u;
            vec3 generated = texCoords[coord];
            vec2 scale = vec2(float((regs[stateBase + (bp+0x30u+coord*2u)] & 65535u) + 1u),
                              float((regs[stateBase + (bp+0x31u+coord*2u)] & 65535u) + 1u));
            return generated.xy / (generated.z != 0.0 ? generated.z : 1.0) * scale;
        }
        
        int GXSign11(uint data)
        {
            return int(data << 21u) >> 21;
        }
        
        // TEV registers and constants, and the TEV input selectors. Every index
        // is a TEV register field (uniform per draw): switches instead of
        // dynamically indexed local arrays.
        ivec4 R0, R1, R2, R3, K0, K1, K2, K3;
        ivec4 tevRegister(uint index)
        {
            switch (index) { case 0u: return R0; case 1u: return R1; case 2u: return R2; default: return R3; }
        }
        ivec4 tevKonst(uint index)
        {
            switch (index) { case 0u: return K0; case 1u: return K1; case 2u: return K2; default: return K3; }
        }
        void setRegisterColor(uint index, ivec3 value)
        {
            switch (index) { case 0u: R0.rgb = value; break; case 1u: R1.rgb = value; break; case 2u: R2.rgb = value; break; default: R3.rgb = value; break; }
        }
        void setRegisterAlpha(uint index, int value)
        {
            switch (index) { case 0u: R0.a = value; break; case 1u: R1.a = value; break; case 2u: R2.a = value; break; default: R3.a = value; break; }
        }
        ivec3 tevColorInput(uint index, ivec4 textureColor, ivec4 ras, ivec3 kcolor)
        {
            switch (index)
            {
                case 0u: return R0.rgb;  case 1u: return R0.aaa;
                case 2u: return R1.rgb;  case 3u: return R1.aaa;
                case 4u: return R2.rgb;  case 5u: return R2.aaa;
                case 6u: return R3.rgb;  case 7u: return R3.aaa;
                case 8u: return textureColor.rgb; case 9u: return textureColor.aaa;
                case 10u: return ras.rgb; case 11u: return ras.aaa;
                case 12u: return ivec3(255); case 13u: return ivec3(128);
                case 14u: return kcolor; default: return ivec3(0);
            }
        }
        int tevAlphaInput(uint index, ivec4 textureColor, ivec4 ras, int kalpha)
        {
            switch (index)
            {
                case 0u: return R0.a; case 1u: return R1.a; case 2u: return R2.a; case 3u: return R3.a;
                case 4u: return textureColor.a; case 5u: return ras.a; case 6u: return kalpha; default: return 0;
            }
        }
        ivec3 I0, I1, I2, I3;
        ivec3 indirectColor(uint index)
        {
            switch (index) { case 0u: return I0; case 1u: return I1; case 2u: return I2; default: return I3; }
        }
        void setIndirectColor(uint index, ivec3 value)
        {
            switch (index) { case 0u: I0 = value; break; case 1u: I1 = value; break; case 2u: I2 = value; break; default: I3 = value; break; }
        }

        int GXWrapCoord(int coordinate, uint mode)
        {
            if (mode == 0u) return coordinate;
            if (mode >= 6u) return 0;
            return coordinate & ((256 << 7 >> int(mode - 1u)) - 1);
        }
        
        void main()
        {
            stateBase = stateSlot * 0x1280u;
            const uint bp = 0x1058u;
            const uint tev = bp + 256u;
            for (int i=0; i<8; i++)
            {
                int ra = int(regs[stateBase + (tev+uint(i)*2u)]);
                int bg = int(regs[stateBase + (tev+uint(i)*2u+1u)]);
                ivec4 value = ivec4((ra<<21)>>21, (bg<<9)>>21, (bg<<21)>>21, (ra<<9)>>21);
                switch (i)
                {
                    case 0: R0 = value; break; case 1: R1 = value; break; case 2: R2 = value; break; case 3: R3 = value; break;
                    case 4: K0 = value; break; case 5: K1 = value; break; case 6: K2 = value; break; default: K3 = value; break;
                }
            }
            uint colorDest=0u, alphaDest=0u;
            uint stages = ((regs[stateBase + (bp)] >> 10) & 15u) + 1u;
            uint indCount = min((regs[stateBase + (bp)] >> 16u) & 7u, 4u);
            I0 = I1 = I2 = I3 = ivec3(0);
            uint indirectValid = 0u;
            ivec2 previousTexel = ivec2(0);
            int bumpAlpha = 0;
            for (uint stage=0u; stage<stages; stage++)
            {
                uint color = regs[stateBase + (bp+0xc0u+stage*2u)], alpha = regs[stateBase + (bp+0xc1u+stage*2u)];
                uint order = regs[stateBase + (bp+0x28u+stage/2u)] >> ((stage&1u)*12u);
                uint raster = (order>>7)&7u;
                // Every TEV stage begins with its generated texture coordinates in
                // GX 7-fractional-bit fixed point. Indirect stages can accumulate the
                // preceding stage's modified coordinates.
                uint coord = (order >> 3u) & 7u;
                uint generators = regs[stateBase + (0x103fu)] & 15u; // XF texgen count
                if (coord >= generators) coord = 0u;
                ivec2 baseTexel = ivec2(round(GXTexel(coord) * 128.0));
                uint indCommand = regs[stateBase + (bp + 0x10u + stage)];
                uint indIndex = indCommand & 3u;
                uint matrixIndex = (indCommand >> 9u) & 3u;
                uint bumpSelector = (indCommand >> 7u) & 3u;
                ivec2 offsetTexel = ivec2(0);
                if (indIndex < indCount && (matrixIndex != 0u || bumpSelector != 0u))
                {
                    if ((indirectValid & (1u << indIndex)) == 0u)
                    {
                        uint orderInd = regs[stateBase + (bp + 0x27u)] >> (indIndex * 6u);
                        uint indMap = orderInd & 7u;
                        uint indCoord = (orderInd >> 3u) & 7u;
                        if (indCoord >= generators) indCoord = 0u;
                        uint scaleWord = regs[stateBase + (bp + 0x25u + indIndex / 2u)];
                        uint shift = (indIndex & 1u) * 8u;
                        uint shiftS = min((scaleWord >> shift) & 15u, 8u);
                        uint shiftT = min((scaleWord >> (shift + 4u)) & 15u, 8u);
                        vec2 indTexel = GXTexel(indCoord) / vec2(float(1u << shiftS), float(1u << shiftT));
                        vec4 sampleInd = GXSample(indMap, indTexel / GXTextureSize(indMap));
                        // GX indirect samples feed TEV as A, B, G (not RGB).
                        setIndirectColor(indIndex, ivec3(round(sampleInd.abg * 255.0)));
                        indirectValid |= 1u << indIndex;
                    }
                    uint fmt = (indCommand >> 2u) & 3u;
                    int shiftFmt = fmt == 0u ? 0 : fmt == 1u ? 3 : fmt == 2u ? 4 : 5;
                    ivec3 sampleValues = indirectColor(indIndex) >> shiftFmt;
                    uint bias = (indCommand >> 4u) & 7u;
                    int biasValue = fmt == 0u ? -128 : 1;
                    if ((bias & 1u) != 0u) sampleValues.x += biasValue;
                    if ((bias & 2u) != 0u) sampleValues.y += biasValue;
                    if ((bias & 4u) != 0u) sampleValues.z += biasValue;
                    if (bumpSelector != 0u)
                    {
                        int rawBump = indirectColor(indIndex)[bumpSelector-1u];
                        bumpAlpha = (rawBump << (fmt == 0u ? 0 : fmt == 1u ? 5 : fmt == 2u ? 4 : 3)) & 248;
                    }
                    if (matrixIndex != 0u)
                    {
                        uint m = bp + 0x06u + (matrixIndex - 1u) * 3u;
                        uint ma = regs[stateBase + (m)], mb = regs[stateBase + (m+1u)], mc = regs[stateBase + (m+2u)];
                        int exponent = int(((ma >> 22u) & 3u) | (((mb >> 22u) & 3u) << 2u) | (((mc >> 22u) & 1u) << 4u));
                        uint matrixKind = (indCommand >> 11u) & 3u;
                        if (matrixKind == 0u)
                        {
                            offsetTexel = ivec2(
                                GXSign11(ma & 2047u) * sampleValues.x + GXSign11(mb & 2047u) * sampleValues.y + GXSign11(mc & 2047u) * sampleValues.z,
                                GXSign11((ma >> 11u) & 2047u) * sampleValues.x + GXSign11((mb >> 11u) & 2047u) * sampleValues.y + GXSign11((mc >> 11u) & 2047u) * sampleValues.z) >> 3;
                        }
                        else if (matrixKind == 1u) offsetTexel = (baseTexel * sampleValues.x) >> 8;
                        else if (matrixKind == 2u) offsetTexel = (baseTexel * sampleValues.y) >> 8;
                        int shiftMatrix = 17 - exponent;
                        if (shiftMatrix >= 0) offsetTexel >>= min(shiftMatrix, 31);
                        else offsetTexel <<= min(-shiftMatrix, 31);
                    }
                }
                uint wrapS = (indCommand >> 13u) & 7u;
                uint wrapT = (indCommand >> 16u) & 7u;
                ivec2 wrapped = ivec2(GXWrapCoord(baseTexel.x, wrapS), GXWrapCoord(baseTexel.y, wrapT));
                if ((indCommand & (1u << 20u)) != 0u) previousTexel += wrapped + offsetTexel;
                else previousTexel = wrapped + offsetTexel;
                previousTexel = (previousTexel << 8) >> 8;
                ivec4 ras = raster < 2u ? ivec4(round(clamp(raster==0u ? raster0 : raster1, 0.0, 1.0)*255.0)) :
                    raster == 5u ? ivec4(bumpAlpha) : raster == 6u ? ivec4(bumpAlpha | (bumpAlpha >> 5)) : ivec4(0);
                uint swap = alpha & 3u;
                uint rg = regs[stateBase + (bp+0xf6u+swap*2u)], ba = regs[stateBase + (bp+0xf7u+swap*2u)];
                ras = ivec4(ras[rg&3u], ras[(rg>>2)&3u], ras[ba&3u], ras[(ba>>2)&3u]);
                uint selection = regs[stateBase + (bp+0xf6u+stage/2u)] >> (4u+(stage&1u)*10u);
                uint kc = selection&31u, ka = (selection>>5)&31u;
                ivec3 kcolor = ivec3(0);
                int kalpha = 0;
                if (kc<8u) kcolor = ivec3(kc==0u ? 255 : (8-int(kc))*32);
                else if (kc>=12u && kc<16u) kcolor = tevKonst(kc-12u).rgb;
                else if (kc>=16u) kcolor = ivec3(tevKonst(kc&3u)[(kc-16u)/4u]);
                if (ka<8u) kalpha = ka==0u ? 255 : (8-int(ka))*32;
                else if (ka>=16u) kalpha = tevKonst(ka&3u)[(ka-16u)/4u];
        
                ivec4 textureColor = ivec4(255);
                if ((order&64u)!=0u)
                {
                    uint map = order & 7u;
                    vec2 uv = vec2(previousTexel) / (128.0 * GXTextureSize(map));
                    vec4 sampled = GXSample(map, uv);
                    textureColor = ivec4(round(sampled*255.0));
                    uint tswap = (alpha>>2)&3u;
                    uint trg = regs[stateBase + (bp+0xf6u+tswap*2u)], tba = regs[stateBase + (bp+0xf7u+tswap*2u)];
                    textureColor = ivec4(textureColor[trg&3u],textureColor[(trg>>2)&3u],textureColor[tba&3u],textureColor[(tba>>2)&3u]);
                }
                ivec3 a = tevColorInput((color>>12)&15u, textureColor, ras, kcolor)&255;
                ivec3 b = tevColorInput((color>>8)&15u, textureColor, ras, kcolor)&255;
                ivec3 c = tevColorInput((color>>4)&15u, textureColor, ras, kcolor)&255;
                ivec3 d = tevColorInput(color&15u, textureColor, ras, kcolor);
                ivec3 rgb;
                if (((color>>16)&3u) == 3u)
                {
                    uint mode = (color>>20)&3u;
                    bool comparisonEqual = (color&0x40000u)!=0u;
                    bvec3 pass;
                    if (mode == 3u) pass = comparisonEqual ? equal(a,b) : greaterThan(a,b);
                    else
                    {
                        int av = a.r + (mode>=1u ? a.g<<8 : 0) + (mode==2u ? a.b<<16 : 0);
                        int bv = b.r + (mode>=1u ? b.g<<8 : 0) + (mode==2u ? b.b<<16 : 0);
                        pass = bvec3(comparisonEqual ? av==bv : av>bv);
                    }
                    rgb = d + ivec3(pass.x ? c.x : 0, pass.y ? c.y : 0, pass.z ? c.z : 0);
                }
                else
                {
                    c += c>>7;
                    ivec3 blend = (a<<8) + (b-a)*c;
                    uint bias = (color>>16)&3u, shift = (color>>20)&3u;
                    bool subtract = (color&0x40000u)!=0u;
                    rgb = d + (bias==1u ? 128 : bias==2u ? -128 : 0);
                    if (shift<3u) { rgb <<= shift; blend <<= shift; blend += subtract ? 127 : 128; }
                    rgb += subtract ? -(blend>>8) : blend>>8;
                    if (shift==3u) rgb >>= 1;
                }
                int aa = tevAlphaInput((alpha>>13)&7u, textureColor, ras, kalpha)&255;
                int ab = tevAlphaInput((alpha>>10)&7u, textureColor, ras, kalpha)&255;
                int ac = tevAlphaInput((alpha>>7)&7u, textureColor, ras, kalpha)&255;
                int ad = tevAlphaInput((alpha>>4)&7u, textureColor, ras, kalpha);
                int resultAlpha;
                if (((alpha>>16)&3u)==3u)
                {
                    uint mode = (alpha>>20)&3u;
                    int av = mode==3u ? aa : a.r + (mode>=1u ? a.g<<8 : 0) + (mode==2u ? a.b<<16 : 0);
                    int bv = mode==3u ? ab : b.r + (mode>=1u ? b.g<<8 : 0) + (mode==2u ? b.b<<16 : 0);
                    resultAlpha = ad + (((alpha&0x40000u)!=0u ? av==bv : av>bv) ? ac : 0);
                }
                else
                {
                    ac += ac>>7;
                    int blend = (aa<<8)+(ab-aa)*ac;
                    uint bias=(alpha>>16)&3u, shift=(alpha>>20)&3u;
                    bool subtract = (alpha&0x40000u)!=0u;
                    resultAlpha = ad+(bias==1u ? 128 : bias==2u ? -128 : 0);
                    if (shift<3u) { resultAlpha <<= shift; blend <<= shift; blend += subtract ? 127 : 128; }
                    resultAlpha += subtract ? -(blend>>8) : blend>>8;
                    if (shift==3u) resultAlpha >>= 1;
                }
                colorDest=(color>>22)&3u; alphaDest=(alpha>>22)&3u;
                setRegisterColor(colorDest, (color&0x80000u)!=0u ? clamp(rgb,0,255) : clamp(rgb,-1024,1023));
                setRegisterAlpha(alphaDest, (alpha&0x80000u)!=0u ? clamp(resultAlpha,0,255) : clamp(resultAlpha,-1024,1023));
            }
            ivec4 result = ivec4(tevRegister(colorDest).rgb, tevRegister(alphaDest).a)&255;
            uint test = regs[stateBase + (bp+0xf3u)];
            bool pass[2];
            for (uint i=0u; i<2u; i++)
            {
                int reference = int((test>>(i*8u))&255u);
                uint compare = (test>>(16u+i*3u))&7u;
                switch (compare)
                {
                    case 0u: pass[i]=false; break;
                    case 1u: pass[i]=result.a<reference; break;
                    case 2u: pass[i]=result.a==reference; break;
                    case 3u: pass[i]=result.a<=reference; break;
                    case 4u: pass[i]=result.a>reference; break;
                    case 5u: pass[i]=result.a!=reference; break;
                    case 6u: pass[i]=result.a>=reference; break;
                    default: pass[i]=true; break;
                }
            }
            uint combine = (test>>22)&3u;
            bool visible = combine==0u ? pass[0]&&pass[1] : combine==1u ? pass[0]||pass[1] : combine==2u ? pass[0]!=pass[1] : pass[0]==pass[1];
            if (!visible) discard;
            uint fogControl = regs[stateBase + (bp+0xf1u)], fogType = fogControl>>21;
            if (fogType!=0u)
            {
                float fa = uintBitsToFloat((regs[stateBase + (bp+0xeeu)]&0xfffffu)<<12);
                float fc = uintBitsToFloat((fogControl&0xfffffu)<<12);
                uint z = uint(clamp(gl_FragCoord.z*16777216.0,0.0,16777215.0));
                float eye = (fogControl&0x100000u)!=0u ? fa*float(z)/16777216.0 :
                    fa*16777216.0/float(int(regs[stateBase + (bp+0xefu)])-int(z>>min(regs[stateBase + (bp+0xf0u)],31u)));
                uint fogRange = regs[stateBase + (bp+0xe8u)];
                if ((fogRange & 0x400u) != 0u)
                {
                    // Flipper stores ten unsigned 12-bit K coefficients in BP E9-ED.
                    // They adjust eye-space depth across the native horizontal EFB.
                    float position = clamp(abs(gl_FragCoord.x - float(fogRange & 1023u)) / 32.0, 0.0, 9.0);
                    uint k0Index = uint(position);
                    uint k1Index = min(k0Index + 1u, 9u);
                    uint pair0 = regs[stateBase + (bp+0xe9u+k0Index/2u)];
                    uint pair1 = regs[stateBase + (bp+0xe9u+k1Index/2u)];
                    uint k0 = (pair0 >> ((k0Index & 1u)*12u)) & 4095u;
                    uint k1 = (pair1 >> ((k1Index & 1u)*12u)) & 4095u;
                    eye *= mix(float(k0), float(k1), fract(position)) / 256.0;
                }
                float fog = clamp(eye-fc,0.0,1.0);
                switch (fogType)
                {
                    case 4u: fog = 1.0-exp2(-8.0*fog); break;
                    case 5u: fog = 1.0-exp2(-8.0*fog*fog); break;
                    case 6u: fog = exp2(-8.0*(1.0-fog)); break;
                    case 7u: fog = exp2(-8.0*(1.0-fog)*(1.0-fog)); break;
                }
                int weight = int(round(fog*256.0));
                uint packed = regs[stateBase + (bp+0xf2u)];
                ivec3 fogColor = ivec3(packed>>16&255u,packed>>8&255u,packed&255u);
                result.rgb = (result.rgb*(256-weight)+fogColor*weight)>>8;
            }
            if ((regs[stateBase + (bp+0x42u)]&256u)!=0u) result.a=int(regs[stateBase + (bp+0x42u)]&255u);
            outputColor = vec4(result)/255.0;
        }
        """;

    }
}
