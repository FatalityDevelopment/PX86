using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal struct VkDrawConfig
    {
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static uint ConvertFramebufferMask16(uint mask) =>
            ((mask >> 3) & 0x1Fu) | ((mask >> 6) & 0x3E0u) |
            ((mask >> 9) & 0x7C00u) | ((mask >> 16) & 0x8000u);

        // Depth-layout FRAME formats keep their swizzle, but use the same color lanes.
        // readonly: a getter called through an `in` reference otherwise copies the whole struct first.
        internal readonly uint FrameColorFormat => FramePsm & 0xFu;

        internal readonly uint EffectiveFbMask => FrameColorFormat switch
        {
            GSPsm.PSMCT24 => FbMask & 0x00FFFFFFu,
            GSPsm.PSMCT16 or GSPsm.PSMCT16S => ConvertFramebufferMask16(FbMask),
            _ => FbMask,
        };

        // Frame (color) target.
        public uint FrameKey;      // GSVram.FrameBaseBytes(FBP)
        public uint Fbw;           // pixels (GS memory pitch, not clip width)
        public uint FramePsm;
        public uint FbMask;

        // Depth target.
        public uint ZKey;          // GSVram.FrameBaseBytes(ZBP)
        public uint ZPsm;
        public bool DepthTestEnabled;   // TEST.ZTE
        public uint DepthCompare;       // TEST.ZTST: 0=NEVER 1=ALWAYS 2=GEQUAL 3=GREATER
        public bool DepthWrite;         // !ZBUF.ZMSK

        // Host target extent chosen by VkBindDrawTarget (union of pitch/scissor/PCRTC).
        public int TargetWidth;
        public int TargetHeight;

        // TEST register pixel tests.
        public bool AlphaTestEnabled;   // TEST.ATE
        public uint AlphaTest;          // TEST.ATST (0=NEVER..7=NOTEQUAL GS encoding)
        public uint AlphaRef;           // TEST.AREF (0..255 GS domain)
        public uint AlphaFail;          // TEST.AFAIL: 0=KEEP 1=FB_ONLY 2=ZB_ONLY 3=RGB_ONLY
        public bool DateEnabled;        // TEST.DATE (applied in Phase 4)
        public uint DateMode;           // TEST.DATM

        // Blend.
        public bool AlphaBlend;         // PRIM.ABE
        public ulong Alpha;             // raw ALPHA register (A/B/C/D/FIX)
        public bool PabeEnabled;        // PABE (per-pixel alpha blend gate, Phase 4)
        public bool FbaEnabled;         // FBA (alpha |= 0x80 on write, Phase 4)
        public bool ColorClamp;         // COLCLAMP (clamp vs wrap)

        // Shading / fog.
        public bool Gouraud;            // PRIM.IIP
        public bool FogEnabled;         // PRIM.FGE
        public uint FogColor;           // FOGCOL RGB

        // Scissor (pixels, inclusive, post field-expand).
        public int ScissorX0, ScissorY0, ScissorX1, ScissorY1;

        // Misc raster state.
        public uint ScanMask;           // SCANMSK: 2=skip even lines, 3=skip odd
        public bool InterlacedFieldMode; // SMODE2.INT/FFMD: interlaced field display
        public bool DitherEnabled;      // DTHE (Phase 4 dither matrix)
        public ulong Dimx;
        public bool Aa1Enabled;          // PRIM.AA1 coverage alpha
        public uint PrimClass;           // 0=point 1=line 2=triangle 3=sprite

        // Texture (Phase 3).
        public bool TextureEnabled;
        public bool UseUV;              // PRIM.FST
        public ulong Tex0;
        public ulong Tex1;
        public ulong MipTbp1;
        public ulong MipTbp2;
        public ulong Clamp;
        public ulong TexA;
        public ulong TexClut;
        public uint TexBaseBytes;       // GSVram.TextureBaseBytes(TBP0) — render-target lookup key

        public readonly bool SameAs(in VkDrawConfig o)
        {
            // Compare effective draw state, not dormant register payloads. GS registers
            // may legally change while the feature that consumes them is disabled; those
            // writes cannot affect pixels in the current batch and must not fragment it.
            bool dateA = DateEnabled && FrameColorFormat != GSPsm.PSMCT24;
            bool dateB = o.DateEnabled && o.FrameColorFormat != GSPsm.PSMCT24;
            bool fbaA = FbaEnabled && FrameColorFormat != GSPsm.PSMCT24;
            bool fbaB = o.FbaEnabled && o.FrameColorFormat != GSPsm.PSMCT24;
            uint fbMaskA = EffectiveFbMask;
            uint fbMaskB = o.EffectiveFbMask;

            if (FrameKey != o.FrameKey || Fbw != o.Fbw || FramePsm != o.FramePsm || fbMaskA != fbMaskB
                || ZKey != o.ZKey || ZPsm != o.ZPsm || DepthTestEnabled != o.DepthTestEnabled
                || DepthWrite != o.DepthWrite
                || AlphaTestEnabled != o.AlphaTestEnabled || dateA != dateB
                || AlphaBlend != o.AlphaBlend || fbaA != fbaB || ColorClamp != o.ColorClamp
                || Gouraud != o.Gouraud || FogEnabled != o.FogEnabled
                || ScissorX0 != o.ScissorX0 || ScissorY0 != o.ScissorY0
                || ScissorX1 != o.ScissorX1 || ScissorY1 != o.ScissorY1
                || ScanMask != o.ScanMask || InterlacedFieldMode != o.InterlacedFieldMode
                || DitherEnabled != o.DitherEnabled
                || Aa1Enabled != o.Aa1Enabled
                || PrimClass != o.PrimClass
                || TextureEnabled != o.TextureEnabled)
                return false;

            if (DepthTestEnabled && DepthCompare != o.DepthCompare)
                return false;

            if (AlphaTestEnabled &&
                (AlphaTest != o.AlphaTest || AlphaRef != o.AlphaRef || AlphaFail != o.AlphaFail))
                return false;

            if (dateA && DateMode != o.DateMode)
                return false;

            if (AlphaBlend && (Alpha != o.Alpha || PabeEnabled != o.PabeEnabled))
                return false;

            if (FogEnabled && FogColor != o.FogColor)
                return false;

            if (DitherEnabled && Dimx != o.Dimx)
                return false;

            if (TextureEnabled)
            {
                const ulong cldMask = 0x7UL << 61;
                ulong tex0A = Tex0 & ~cldMask;
                ulong tex0B = o.Tex0 & ~cldMask;

                uint psm = (uint)((Tex0 >> 20) & 0x3FUL);
                bool indexed = psm == 0x13u || psm == 0x14u || psm == 0x1Bu ||
                    psm == 0x24u || psm == 0x2Cu;

                if (!indexed)
                {
                    // CBP/CPSM/CSM/CSA are dormant for direct-color textures.
                    const ulong clutStateMask = 0x1FFFFFFUL << 37;
                    tex0A &= ~clutStateMask;
                    tex0B &= ~clutStateMask;
                }

                ulong tex1A = Tex1;
                ulong tex1B = o.Tex1;
                uint mminA = (uint)((Tex1 >> 6) & 0x7UL);
                uint mminB = (uint)((o.Tex1 >> 6) & 0x7UL);
                uint mxlA = (uint)((Tex1 >> 2) & 0x7UL);
                uint mxlB = (uint)((o.Tex1 >> 2) & 0x7UL);
                bool mipA = mxlA != 0u && mminA >= 2u && mminA <= 5u;
                bool mipB = mxlB != 0u && mminB >= 2u && mminB <= 5u;

                if (!mipA && !mipB)
                {
                    // With no selectable mip level, only MMAG/MMIN affect sampling.
                    const ulong effectiveFilterMask = (1UL << 5) | (0x7UL << 6);
                    tex1A &= effectiveFilterMask;
                    tex1B &= effectiveFilterMask;
                }

                if (UseUV != o.UseUV || tex0A != tex0B || tex1A != tex1B ||
                    Clamp != o.Clamp || TexA != o.TexA ||
                    (indexed && TexClut != o.TexClut) ||
                    TexBaseBytes != o.TexBaseBytes)
                    return false;

                if ((mipA || mipB) &&
                    (MipTbp1 != o.MipTbp1 || MipTbp2 != o.MipTbp2))
                    return false;

            }

            return true;
        }
    }

    // GPU vertex. Position is in target pixel space (XYOFFSET already applied by the
    // GSState decode); Z is the raw 32-bit GS depth value; color is the raw GS
    // AABBGGRR byte quad (unpacked in the vertex shader so alpha keeps its 0x80=1.0
    // domain for AREF/DATE/blend math).
    [StructLayout(LayoutKind.Sequential)]
    internal struct VkHwVertex
    {
        public int XFog;     // bits 8-31: X; bits 0-7: FOG coefficient
        public int YCorner;  // bits 8-31: Y; bits 0-1: AA1 triangle corner 1..3, else 0
        public uint Z;       // raw GS Z (normalized against ZPSM range in the shader)
        public uint Rgba;    // GS native AABBGGRR
        public float S, T, Q; // perspective texcoords
        public uint UV;      // U | V << 16

        // Native GS 12.4 fixed-point pixels, XYOFFSET already applied: a 16-bit coordinate
        // less a 16-bit offset, so 17 signed bits.
        public int X { readonly get => XFog >> 8; set => XFog = (value << 8) | (XFog & 0xFF); }
        public int Y { readonly get => YCorner >> 8; set => YCorner = (value << 8) | (YCorner & 0xFF); }
        // Native GS 10.4 fixed-point texel coordinates (14 bits each).
        public readonly uint U => UV & 0xFFFFu;
        public readonly uint V => UV >> 16;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static VkHwVertex From(in GSVertex v)
        {
            System.Runtime.CompilerServices.Unsafe.SkipInit(out VkHwVertex r);
            r.XFog = (v.FixedX << 8) | v.Fog;
            r.YCorner = v.FixedY << 8;
            r.Z = v.Z;
            r.Rgba = v.Color; // GS native bytes; alpha domain handled in-shader (0x80 = 1.0)
            r.S = v.S;
            r.T = v.T;
            r.Q = v.Q;
            r.UV = (uint)v.U | ((uint)v.V << 16);
            return r;
        }
    }
}
