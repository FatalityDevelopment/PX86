using PX86.SEGADreamcastEmulator.HWController;
using System.Runtime.Intrinsics;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // Tile accelerator input: 32/64-byte parameters from the polygon FIFO path,
    // decoded into a render context (one per ISP parameter buffer).
    public sealed unsafe partial class PVR
    {
        public const int ListOpaque = 0, ListOpaqueModifier = 1, ListTranslucent = 2, ListTranslucentModifier = 3, ListPunchThrough = 4;
        private const int ListNone = -1;
        // Poly flags: two parameter sets (PCW volume) and cheap-shadow modifiable (PCW shadow).
        public const byte PolyTwoVolume = 1, PolyShadow = 2;

        public struct Vertex
        {
            public float X, Y, Z, U, V;
            public float BA, BR, BG, BB;   // base color
            public float OA, OR, OG, OB;   // offset color
        }

        // Second parameter set of a two-volume vertex (used inside modifier volumes).
        public struct VertexAlt
        {
            public float U, V;
            public float BA, BR, BG, BB;
            public float OA, OR, OG, OB;
        }

        public struct Poly
        {
            public uint Isp, Tsp, Tcw;
            public uint Tsp2, Tcw2;        // second parameter set (two-volume polygons)
            public int List;
            public int First, Count;       // vertex range: strip (or 4-vertex sprite quad)
            public bool Sprite;
            public byte Flags;
            public uint Clip;              // user tile clip: x0 | y0 << 6 | x1 << 12 | y1 << 18 | mode << 24
        }

        public struct ModifierTriangle
        {
            public float X0, Y0, Z0, X1, Y1, Z1, X2, Y2, Z2;
            public uint Isp;               // bits 31-29: volume end (1 inside last, 2 outside last)
            public int List;
            public uint Clip;
        }

        // The geometry is in UnifiedMemory.
        public sealed class RenderContext
        {
            public const int MaxVertices = 1 << 19, MaxPolys = 1 << 17, MaxModifiers = 1 << 15;
            public static readonly int Bytes = MaxVertices * (sizeof(Vertex) + sizeof(VertexAlt)) + MaxPolys * sizeof(Poly) + MaxModifiers * sizeof(ModifierTriangle);
            public uint IspBase = uint.MaxValue;
            public ulong Stamp;
            public readonly Vertex* Vertices;
            public readonly VertexAlt* Alternate;
            public readonly Poly* Polys;
            public readonly ModifierTriangle* Modifiers;
            public int VertexCount, PolyCount, ModifierCount;
            public bool Overflow;

            public RenderContext(int index)
            {
                Vertices = (Vertex*)(UnifiedMemory.Base + MemoryLayout.RENDER_CONTEXTS + index * Bytes);
                Alternate = (VertexAlt*)(Vertices + MaxVertices);
                Polys = (Poly*)(Alternate + MaxVertices);
                Modifiers = (ModifierTriangle*)(Polys + MaxPolys);
            }

            public void Clear()
            {
                VertexCount = PolyCount = ModifierCount = 0;
                Overflow = false;
            }
        }

        private readonly RenderContext[] contexts = [new(0), new(1)];
        private RenderContext ta = null!;
        private ulong contextStamp;

        // First half of a 64-byte parameter, or a 32-byte unit that arrives word by word.
        private readonly uint[] pendingUnit = GC.AllocateArray<uint>(16, pinned: true);
        private uint* PendingUnit => (uint*)System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(pendingUnit, 0);
        private int blockWords;
        private int expectedWords;
        private int currentList;
        private readonly bool[] listDone = new bool[5];

        // Current global parameter state.
        private uint gIsp, gTsp, gTcw, gPcw, gTsp2, gTcw2;
        private byte gFlags;
        // Last user tile clip rectangle (tiles), and the clip word of the current global parameter.
        private uint userClip, gClip;
        private int vertexType;          // polygon vertex type 0-14, 15 = sprite, 16 = modifier volume
        private bool stripOpen;
        private float faceA = 1, faceR = 1, faceG = 1, faceB = 1;
        private float faceOA, faceOR, faceOG, faceOB;
        // Face color of the second parameter set (two-volume intensity polygons).
        private float faceA2 = 1, faceR2 = 1, faceG2 = 1, faceB2 = 1;
        private uint spriteBase, spriteOffset;

        public int ParameterCount { get; private set; }

        private void ResetTA()
        {
            foreach (RenderContext c in contexts) { c.Clear(); c.IspBase = uint.MaxValue; c.Stamp = 0; }
            ta = contexts[0];
            ResetTAState();
            ParameterCount = 0;
            YuvRestart();
        }

        // Also TA_LIST_CONT: further lists are appended to the same context.
        private void ResetTAState()
        {
            blockWords = 0;
            expectedWords = 8;
            currentList = ListNone;
            stripOpen = false;
            Array.Clear(listDone);
        }

        // TA_LIST_INIT: start a fresh context for the ISP buffer at TA_ISP_BASE.
        private void ListInit()
        {
            ResetTAState();
            ParameterCount = 0;
            registers[0x134 >> 2] = registers[0x164 >> 2];   // TA_NEXT_OPB = TA_NEXT_OPB_INIT
            registers[0x138 >> 2] = registers[0x128 >> 2];   // TA_ITP_CURRENT = TA_ISP_BASE
            uint key = registers[0x128 >> 2] & 0x00F00000u;
            RenderContext pick = contexts[0].IspBase == key ? contexts[0]
                : contexts[1].IspBase == key ? contexts[1]
                : contexts[0].Stamp <= contexts[1].Stamp ? contexts[0] : contexts[1];
            pick.Clear();
            pick.IspBase = key;
            pick.Stamp = ++contextStamp;
            ta = pick;
        }

        public int WriteTA(uint physical, int bits, uint value)
        {
            uint area = physical & 0x03800000u;
            if ((physical & 0x01000000u) != 0)
            {
                // Direct texture path: LMMODE0/1 selects the 64- or 32-bit layout.
                uint mode = (physical & 0x02000000u) != 0 ? hw.holly.lmmode1 : hw.holly.lmmode0;
                uint target = 0x04000000u | (mode != 0 ? 0x01000000u : 0u) | (physical & 0x00FFFFFFu);
                return WriteVRAM(target, bits, value);
            }
            if (area == 0x00800000u)
            {
                // YUV converter input: macroblocks of 384 (4:2:0) or 512 (4:2:2) bytes.
                if (bits != 32) return hw.Fail($"PVR YUV converter write of {bits} bits is not supported.");
                yuvBlock[yuvBytes++] = (byte)value;
                yuvBlock[yuvBytes++] = (byte)(value >> 8);
                yuvBlock[yuvBytes++] = (byte)(value >> 16);
                yuvBlock[yuvBytes++] = (byte)(value >> 24);
                int blockBytes = (registers[0x14C >> 2] & 0x01000000u) != 0 ? 512 : 384;
                if (yuvBytes >= blockBytes)
                {
                    yuvBytes = 0;
                    YuvMacroblock();
                }
                return 0;
            }
            if (bits != 32)
                return hw.Fail($"TA FIFO write of {bits} bits is not supported.");
            pendingUnit[blockWords++] = value;
            if ((blockWords & 7) != 0) return 0;
            blockWords -= 8;
            return TAUnit(PendingUnit + blockWords);
        }

        // Whole 32-byte units for area 4: the texture path, the YUV converter or the TA.
        internal int WriteTABlock(uint physical, uint* data, uint bytes)
        {
            if ((physical & 0x01000000u) != 0)
            {
                uint mode = (physical & 0x02000000u) != 0 ? hw.holly.lmmode1 : hw.holly.lmmode0;
                WriteVRAMBlock(0x04000000u | (mode != 0 ? 0x01000000u : 0u) | (physical & 0x00FFFFFFu), data, bytes);
                return 0;
            }
            if ((physical & 0x00800000u) != 0 || (blockWords & 7) != 0 || (bytes & 31) != 0)
            {
                for (uint n = 0; n < bytes; n += 4)
                {
                    int written = WriteTA(physical + n, 32, data[n >> 2]);
                    if (written < 0) return written;
                }
                return 0;
            }
            for (uint n = 0; n < bytes; n += 32)
            {
                int result = TAUnit(data + (n >> 2));
                if (result < 0) return result;
            }
            return 0;
        }

        // One 32-byte unit of the polygon FIFO.
        private int TAUnit(uint* unit)
        {
            if (blockWords == 8)
            {
                // The second half of a 64-byte parameter.
                if (unit != PendingUnit + 8) new ReadOnlySpan<uint>(unit, 8).CopyTo(pendingUnit.AsSpan(8));
                blockWords = 0;
                expectedWords = 8;
                return TAParameter(PendingUnit);
            }
            // Parameter length from its first 32 bytes.
            int words = 8;
            uint pcw = unit[0];
            switch ((int)(pcw >> 29))
            {
                case 0: case 1: case 2: case 5:
                    expectedWords = 8;
                    break;
                case 4:
                {
                    int list = currentList == ListNone ? (int)((pcw >> 24) & 7) : currentList;
                    bool large = list is not (ListOpaqueModifier or ListTranslucentModifier)
                        && ((pcw >> 4) & 3) == 2 && (pcw & 0x44u) != 0;
                    words = large ? 16 : 8;
                    break;
                }
                case 7:
                    if (currentList == ListNone)
                    {
                        // Illegal parameter: the TA raises its error interrupt and drops the data.
                        hw.holly.isterr |= 1u << Holly.ERR_TA_ILLEGAL_PARAMETER;
                        hw.holly.UpdateIRL();
                        return 0;
                    }
                    words = vertexType is 5 or 6 or 11 or 12 or 13 or 14 or 15 or 16 ? 16 : 8;
                    break;
                default:
                    // Reserved parameter types are illegal parameters.
                    hw.holly.isterr |= 1u << Holly.ERR_TA_ILLEGAL_PARAMETER;
                    hw.holly.UpdateIRL();
                    return 0;
            }
            if (words == 8) return TAParameter(unit);
            if (unit != PendingUnit) new ReadOnlySpan<uint>(unit, 8).CopyTo(pendingUnit);
            blockWords = 8;
            expectedWords = 16;
            return 0;
        }

        private int TAParameter(uint* block)
        {
            ParameterCount += 8;
            switch (block[0] >> 29)
            {
                case 0: // End of list
                    stripOpen = false;
                    if (currentList != ListNone)
                    {
                        listDone[currentList] = true;
                        hw.holly.istnrm |= 1u << (currentList switch
                        {
                            ListOpaque => Holly.IRQ_OPAQUE,
                            ListOpaqueModifier => Holly.IRQ_OPAQUE_MOD,
                            ListTranslucent => Holly.IRQ_TRANS,
                            ListTranslucentModifier => Holly.IRQ_TRANS_MOD,
                            _ => Holly.IRQ_PUNCH
                        });
                        hw.holly.UpdateIRL();
                    }
                    currentList = ListNone;
                    return 0;
                case 1: // User tile clip: X min, Y min, X max, Y max in 32-pixel tiles
                    userClip = (block[4] & 0x3Fu) | (block[5] & 0x3Fu) << 6 | (block[6] & 0x3Fu) << 12 | (block[7] & 0x3Fu) << 18;
                    return 0;
                case 2: // Object list set
                    return 0;
                case 4:
                case 5:
                    return GlobalParameter(block);
                default:
                    if (vertexType == 16) return ModifierVertex(block);
                    if (vertexType == 15) return SpriteVertex(block);
                    return VertexParameter(block);
            }
        }

        private int GlobalParameter(uint* block)
        {
            uint pcw = block[0];
            stripOpen = false;
            if (currentList == ListNone)
            {
                int list = (int)((pcw >> 24) & 7);
                if (list > ListPunchThrough)
                {
                    // Reserved list types are illegal parameters.
                    hw.holly.isterr |= 1u << Holly.ERR_TA_ILLEGAL_PARAMETER;
                    hw.holly.UpdateIRL();
                    return 0;
                }
                currentList = list;
            }
            gPcw = pcw;
            // The TA replaces the ISP word's texture/offset/gouraud/16-bit UV bits
            // with the parameter control word's object control bits.
            gIsp = (block[1] & ~0x03C00000u) | (pcw & 0xFu) << 22;
            gTsp = block[2];
            gTcw = block[3];
            gTsp2 = gTsp;
            gTcw2 = gTcw;
            // PCW user clip: 2 draws only inside the rectangle, 3 only outside it.
            gClip = userClip | ((pcw >> 16) & 3u) << 24;
            if (currentList is ListOpaqueModifier or ListTranslucentModifier)
            {
                vertexType = 16;
                return 0;
            }
            bool volume = (pcw & 0x40u) != 0;
            gFlags = (byte)((volume ? PolyTwoVolume : 0) | ((pcw & 0x80u) != 0 ? PolyShadow : 0));
            if (pcw >> 29 == 5)
            {
                vertexType = 15;
                spriteBase = block[4];
                spriteOffset = block[5];
                return 0;
            }
            int colType = (int)((pcw >> 4) & 3);
            bool textured = (pcw & 8u) != 0, offset = (pcw & 4u) != 0, uv16 = (pcw & 1u) != 0;
            if (volume)
            {
                gTsp2 = block[4];
                gTcw2 = block[5];
            }
            if (!volume)
            {
                if (!textured) vertexType = colType switch { 0 => 0, 1 => 1, _ => 2 };
                else vertexType = colType switch { 0 => uv16 ? 4 : 3, 1 => uv16 ? 6 : 5, _ => uv16 ? 8 : 7 };
            }
            else
            {
                if (!textured) vertexType = colType == 0 ? 9 : 10;
                else vertexType = colType == 0 ? (uv16 ? 12 : 11) : (uv16 ? 14 : 13);
            }
            // Intensity mode 1 carries the face color(s); mode 2 reuses the previous ones.
            if (colType == 2)
            {
                bool large = volume || offset;
                int at = large ? 8 : 4;
                faceA = BitConverter.UInt32BitsToSingle(block[at]); faceR = BitConverter.UInt32BitsToSingle(block[at + 1]);
                faceG = BitConverter.UInt32BitsToSingle(block[at + 2]); faceB = BitConverter.UInt32BitsToSingle(block[at + 3]);
                faceOA = faceOR = faceOG = faceOB = 0;
                if (large && offset && !volume)
                {
                    faceOA = BitConverter.UInt32BitsToSingle(block[12]); faceOR = BitConverter.UInt32BitsToSingle(block[13]);
                    faceOG = BitConverter.UInt32BitsToSingle(block[14]); faceOB = BitConverter.UInt32BitsToSingle(block[15]);
                }
                if (volume)
                {
                    faceA2 = BitConverter.UInt32BitsToSingle(block[12]); faceR2 = BitConverter.UInt32BitsToSingle(block[13]);
                    faceG2 = BitConverter.UInt32BitsToSingle(block[14]); faceB2 = BitConverter.UInt32BitsToSingle(block[15]);
                }
            }
            return 0;
        }

        // ARGB bytes to four floats in that order.
        private static void UnpackColor(uint argb, ref float a)
        {
            Vector128<byte> bytes = Vector128.CreateScalarUnsafe(System.Buffers.Binary.BinaryPrimitives.ReverseEndianness(argb)).AsByte();
            Vector128<uint> words = Vector128.WidenLower(Vector128.WidenLower(bytes));
            Vector128.StoreUnsafe(Vector128.ConvertToSingle(words.AsInt32()) / Vector128.Create(255f), ref a);
        }

        private int VertexParameter(uint* block)
        {
            uint pcw = block[0];
            RenderContext c = ta;
            if (c.VertexCount >= RenderContext.MaxVertices || c.PolyCount >= RenderContext.MaxPolys)
            {
                c.Overflow = true;
                return 0;
            }
            ref Vertex v = ref c.Vertices[c.VertexCount];
            ref VertexAlt alt = ref c.Alternate[c.VertexCount];
            v = default;
            // Only two-volume polygons read the second set.
            if ((gFlags & PolyTwoVolume) != 0) alt = default;
            v.X = BitConverter.UInt32BitsToSingle(block[1]);
            v.Y = BitConverter.UInt32BitsToSingle(block[2]);
            v.Z = BitConverter.UInt32BitsToSingle(block[3]);

            // Word positions per vertex type: UV (two floats, or one packed 16-bit pair),
            // base color and offset color as packed ARGB, float ARGB or intensity.
            int type = vertexType;
            bool packedUV = type is 4 or 6 or 8 or 12 or 14;
            bool hasUV = type is >= 3 and <= 8 or >= 11 and <= 14;
            if (hasUV)
            {
                if (packedUV)
                {
                    v.U = BitConverter.UInt32BitsToSingle(block[4] & 0xFFFF0000u);
                    v.V = BitConverter.UInt32BitsToSingle(block[4] << 16);
                }
                else
                {
                    v.U = BitConverter.UInt32BitsToSingle(block[4]);
                    v.V = BitConverter.UInt32BitsToSingle(block[5]);
                }
            }
            switch (type)
            {
                case 0: case 3: case 4: case 9: case 11: case 12:
                {
                    // Packed ARGB base (and offset for textured types).
                    uint baseColor = block[type == 9 ? 4 : 6];
                    UnpackColor(baseColor, ref v.BA);
                    if (type is 3 or 4 or 11 or 12)
                    {
                        uint offsetColor = block[7];
                        UnpackColor(offsetColor, ref v.OA);
                    }
                    if (type == 9)
                    {
                        uint second = block[5];
                        alt.BA = (second >> 24) / 255f; alt.BR = ((second >> 16) & 0xFF) / 255f;
                        alt.BG = ((second >> 8) & 0xFF) / 255f; alt.BB = (second & 0xFF) / 255f;
                    }
                    else if (type is 11 or 12)
                    {
                        if (type == 11)
                        {
                            alt.U = BitConverter.UInt32BitsToSingle(block[8]);
                            alt.V = BitConverter.UInt32BitsToSingle(block[9]);
                        }
                        else
                        {
                            alt.U = BitConverter.UInt32BitsToSingle(block[8] & 0xFFFF0000u);
                            alt.V = BitConverter.UInt32BitsToSingle(block[8] << 16);
                        }
                        uint second = block[10], secondOffset = block[11];
                        alt.BA = (second >> 24) / 255f; alt.BR = ((second >> 16) & 0xFF) / 255f;
                        alt.BG = ((second >> 8) & 0xFF) / 255f; alt.BB = (second & 0xFF) / 255f;
                        alt.OA = (secondOffset >> 24) / 255f; alt.OR = ((secondOffset >> 16) & 0xFF) / 255f;
                        alt.OG = ((secondOffset >> 8) & 0xFF) / 255f; alt.OB = (secondOffset & 0xFF) / 255f;
                    }
                    break;
                }
                case 1: case 5: case 6:
                {
                    // Float ARGB: base at word 4 (untextured) or 8, offset at 12.
                    int at = type == 1 ? 4 : 8;
                    float a = BitConverter.UInt32BitsToSingle(block[at]), r = BitConverter.UInt32BitsToSingle(block[at + 1]);
                    float g = BitConverter.UInt32BitsToSingle(block[at + 2]), b = BitConverter.UInt32BitsToSingle(block[at + 3]);
                    v.BA = a >= 0f ? MathF.Min(a, 1f) : 0f; v.BR = r >= 0f ? MathF.Min(r, 1f) : 0f;
                    v.BG = g >= 0f ? MathF.Min(g, 1f) : 0f; v.BB = b >= 0f ? MathF.Min(b, 1f) : 0f;
                    if (type != 1)
                    {
                        a = BitConverter.UInt32BitsToSingle(block[12]); r = BitConverter.UInt32BitsToSingle(block[13]);
                        g = BitConverter.UInt32BitsToSingle(block[14]); b = BitConverter.UInt32BitsToSingle(block[15]);
                        v.OA = a >= 0f ? MathF.Min(a, 1f) : 0f; v.OR = r >= 0f ? MathF.Min(r, 1f) : 0f;
                        v.OG = g >= 0f ? MathF.Min(g, 1f) : 0f; v.OB = b >= 0f ? MathF.Min(b, 1f) : 0f;
                    }
                    break;
                }
                case 2: case 7: case 8: case 10: case 13: case 14:
                {
                    // Intensity: base (and offset) scale the global face colors.
                    float baseIntensity = BitConverter.UInt32BitsToSingle(block[type == 10 ? 4 : 6]);
                    float offsetIntensity = type is 7 or 8 or 13 or 14 ? BitConverter.UInt32BitsToSingle(block[7]) : 0f;
                    baseIntensity = baseIntensity >= 0f ? MathF.Min(baseIntensity, 1f) : 0f;
                    offsetIntensity = offsetIntensity >= 0f ? MathF.Min(offsetIntensity, 1f) : 0f;
                    v.BA = faceA >= 0f ? MathF.Min(faceA, 1f) : 0f;
                    v.BR = MathF.Min(MathF.Max(faceR * baseIntensity, 0f), 1f);
                    v.BG = MathF.Min(MathF.Max(faceG * baseIntensity, 0f), 1f);
                    v.BB = MathF.Min(MathF.Max(faceB * baseIntensity, 0f), 1f);
                    v.OA = faceOA >= 0f ? MathF.Min(faceOA, 1f) : 0f;
                    v.OR = MathF.Min(MathF.Max(faceOR * offsetIntensity, 0f), 1f);
                    v.OG = MathF.Min(MathF.Max(faceOG * offsetIntensity, 0f), 1f);
                    v.OB = MathF.Min(MathF.Max(faceOB * offsetIntensity, 0f), 1f);
                    if (type is 10 or 13 or 14)
                    {
                        if (type == 13)
                        {
                            alt.U = BitConverter.UInt32BitsToSingle(block[8]);
                            alt.V = BitConverter.UInt32BitsToSingle(block[9]);
                        }
                        else if (type == 14)
                        {
                            alt.U = BitConverter.UInt32BitsToSingle(block[8] & 0xFFFF0000u);
                            alt.V = BitConverter.UInt32BitsToSingle(block[8] << 16);
                        }
                        float second = BitConverter.UInt32BitsToSingle(block[type == 10 ? 5 : 10]);
                        second = second >= 0f ? MathF.Min(second, 1f) : 0f;
                        alt.BA = faceA2 >= 0f ? MathF.Min(faceA2, 1f) : 0f;
                        alt.BR = MathF.Min(MathF.Max(faceR2 * second, 0f), 1f);
                        alt.BG = MathF.Min(MathF.Max(faceG2 * second, 0f), 1f);
                        alt.BB = MathF.Min(MathF.Max(faceB2 * second, 0f), 1f);
                    }
                    break;
                }
            }
            if (!stripOpen)
            {
                ref Poly p = ref c.Polys[c.PolyCount++];
                p.Isp = gIsp; p.Tsp = gTsp; p.Tcw = gTcw;
                p.Tsp2 = gTsp2; p.Tcw2 = gTcw2;
                p.Flags = gFlags;
                p.Clip = gClip;
                p.List = currentList;
                p.First = c.VertexCount;
                p.Count = 0;
                p.Sprite = false;
                stripOpen = true;
            }
            c.Polys[c.PolyCount - 1].Count++;
            c.VertexCount++;
            if ((pcw & 0x10000000u) != 0) stripOpen = false; // end of strip
            return 0;
        }

        // Sprite: three corners plus D's X/Y; D's Z and UV follow the parallelogram.
        private int SpriteVertex(uint* block)
        {
            RenderContext c = ta;
            if (c.VertexCount + 4 > RenderContext.MaxVertices || c.PolyCount >= RenderContext.MaxPolys)
            {
                c.Overflow = true;
                return 0;
            }
            bool textured = (gPcw & 8u) != 0;
            float ba = (spriteBase >> 24) / 255f, br = ((spriteBase >> 16) & 0xFF) / 255f, bg = ((spriteBase >> 8) & 0xFF) / 255f, bb = (spriteBase & 0xFF) / 255f;
            float oa = (spriteOffset >> 24) / 255f, or = ((spriteOffset >> 16) & 0xFF) / 255f, og = ((spriteOffset >> 8) & 0xFF) / 255f, ob = (spriteOffset & 0xFF) / 255f;
            int first = c.VertexCount;
            for (int k = 0; k < 4; k++)
            {
                ref Vertex v = ref c.Vertices[first + k];
                v = default;
                v.BA = ba; v.BR = br; v.BG = bg; v.BB = bb;
                v.OA = oa; v.OR = or; v.OG = og; v.OB = ob;
                c.Alternate[first + k] = default;
            }
            ref Vertex a = ref c.Vertices[first], b = ref c.Vertices[first + 1], cc = ref c.Vertices[first + 2], d = ref c.Vertices[first + 3];
            a.X = BitConverter.UInt32BitsToSingle(block[1]); a.Y = BitConverter.UInt32BitsToSingle(block[2]); a.Z = BitConverter.UInt32BitsToSingle(block[3]);
            b.X = BitConverter.UInt32BitsToSingle(block[4]); b.Y = BitConverter.UInt32BitsToSingle(block[5]); b.Z = BitConverter.UInt32BitsToSingle(block[6]);
            cc.X = BitConverter.UInt32BitsToSingle(block[7]); cc.Y = BitConverter.UInt32BitsToSingle(block[8]); cc.Z = BitConverter.UInt32BitsToSingle(block[9]);
            d.X = BitConverter.UInt32BitsToSingle(block[10]); d.Y = BitConverter.UInt32BitsToSingle(block[11]);
            // Z of D from the plane through A, B, C.
            float abx = b.X - a.X, aby = b.Y - a.Y, abz = b.Z - a.Z;
            float acx = cc.X - a.X, acy = cc.Y - a.Y, acz = cc.Z - a.Z;
            float nx = aby * acz - abz * acy, ny = abz * acx - abx * acz, nz = abx * acy - aby * acx;
            d.Z = nz != 0 ? a.Z - (nx * (d.X - a.X) + ny * (d.Y - a.Y)) / nz : a.Z;
            if (textured)
            {
                a.U = BitConverter.UInt32BitsToSingle(block[13] & 0xFFFF0000u); a.V = BitConverter.UInt32BitsToSingle(block[13] << 16);
                b.U = BitConverter.UInt32BitsToSingle(block[14] & 0xFFFF0000u); b.V = BitConverter.UInt32BitsToSingle(block[14] << 16);
                cc.U = BitConverter.UInt32BitsToSingle(block[15] & 0xFFFF0000u); cc.V = BitConverter.UInt32BitsToSingle(block[15] << 16);
                d.U = a.U + cc.U - b.U;
                d.V = a.V + cc.V - b.V;
            }
            ref Poly p = ref c.Polys[c.PolyCount++];
            p.Isp = gIsp; p.Tsp = gTsp; p.Tcw = gTcw;
            p.Tsp2 = gTsp; p.Tcw2 = gTcw;
            p.Flags = (byte)(gFlags & PolyShadow);
            p.Clip = gClip;
            p.List = currentList;
            p.First = first;
            p.Count = 4;
            p.Sprite = true;
            c.VertexCount += 4;
            return 0;
        }

        //================================================================ YUV converter
        private readonly byte[] yuvBlock = new byte[512];
        private int yuvBytes, yuvX, yuvY;

        // TA_YUV_TEX_BASE written: the converter restarts at the new texture.
        private void YuvRestart()
        {
            yuvBytes = yuvX = yuvY = 0;
            registers[0x150 >> 2] = 0;
        }

        // One 16x16 macroblock (U, V, then four 8x8 Y blocks) into YUV422 texels
        // (U Y0 V Y1 per pixel pair) at TA_YUV_TEX_BASE; the frame's last macroblock
        // raises the YUV interrupt.
        private void YuvMacroblock()
        {
            uint control = registers[0x14C >> 2];
            int blocksWide = (int)(control & 0x3F) + 1, blocksHigh = (int)((control >> 8) & 0x3F) + 1;
            bool separate = (control & 0x10000u) != 0, format422 = (control & 0x01000000u) != 0;
            int chroma = format422 ? 128 : 64;
            uint baseAddress = registers[0x148 >> 2] & 0x00FFFFF8u;
            int width = separate ? 16 : blocksWide * 16;
            uint origin = separate
                ? baseAddress + (uint)((yuvY / 16 * blocksWide + yuvX / 16) * 512)
                : baseAddress + (uint)((yuvY * width + yuvX) * 2);
            for (int row = 0; row < 16; row++)
            {
                for (int pair = 0; pair < 8; pair++)
                {
                    int chromaIndex = (format422 ? row : row >> 1) * 8 + pair;
                    int u = yuvBlock[chromaIndex], v = yuvBlock[chroma + chromaIndex];
                    int x0 = pair * 2, x1 = x0 + 1;
                    int y0 = yuvBlock[chroma * 2 + ((row >= 8 ? 2 : 0) + (x0 >= 8 ? 1 : 0)) * 64 + (row & 7) * 8 + (x0 & 7)];
                    int y1 = yuvBlock[chroma * 2 + ((row >= 8 ? 2 : 0) + (x1 >= 8 ? 1 : 0)) * 64 + (row & 7) * 8 + (x1 & 7)];
                    uint at = (origin + (uint)(row * width + x0) * 2) & VramMask & ~3u;
                    uint word = (uint)(u | y0 << 8 | v << 16 | y1 << 24);
                    *(uint*)(Vram + at) = word;
                    changes.Mark((int)(at >> 2));
                }
            }
            registers[0x150 >> 2]++;
            yuvX += 16;
            if (yuvX < blocksWide * 16) return;
            yuvX = 0;
            yuvY += 16;
            if (yuvY < blocksHigh * 16) return;
            yuvY = 0;
            hw.holly.istnrm |= 1u << Holly.IRQ_YUV;
            hw.holly.UpdateIRL();
        }

        private int ModifierVertex(uint* block)
        {
            RenderContext c = ta;
            if (c.ModifierCount >= RenderContext.MaxModifiers) { c.Overflow = true; return 0; }
            ref ModifierTriangle t = ref c.Modifiers[c.ModifierCount++];
            t.X0 = BitConverter.UInt32BitsToSingle(block[1]); t.Y0 = BitConverter.UInt32BitsToSingle(block[2]); t.Z0 = BitConverter.UInt32BitsToSingle(block[3]);
            t.X1 = BitConverter.UInt32BitsToSingle(block[4]); t.Y1 = BitConverter.UInt32BitsToSingle(block[5]); t.Z1 = BitConverter.UInt32BitsToSingle(block[6]);
            t.X2 = BitConverter.UInt32BitsToSingle(block[7]); t.Y2 = BitConverter.UInt32BitsToSingle(block[8]); t.Z2 = BitConverter.UInt32BitsToSingle(block[9]);
            t.Isp = gIsp;
            t.List = currentList;
            t.Clip = gClip;
            return 0;
        }
    }
}
