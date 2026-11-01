using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86
{
    public class VUiCache
    {
        [StructLayout(LayoutKind.Explicit, Size = 200)]
        public unsafe struct ICacheEntry
        {
            // Encoded word views share their eight bytes on little-endian x64.
            // The assembly helper decodes U_IT/IS/ID as four bits for VU0 too;
            // keep them distinct from the five-bit U_FT/FS/FD fields.
            [FieldOffset(0)] public ulong u64;
            [FieldOffset(0)] public uint LowerRaw;
            [FieldOffset(4)] public uint UpperRaw;
            [FieldOffset(8)] public short LowerIndex;
            [FieldOffset(10)] public short UpperIndex;
            [FieldOffset(16)] public IntPtr LowerExec;
            [FieldOffset(24)] public IntPtr UpperExec;
            [FieldOffset(32)] public int L_DEST;
            [FieldOffset(36)] public int L_FT;
            [FieldOffset(40)] public int L_FS;
            [FieldOffset(44)] public int L_FD;
            [FieldOffset(48)] public int L_IT;
            [FieldOffset(52)] public int L_IS;
            [FieldOffset(56)] public int L_ID;
            [FieldOffset(60)] public int L_FTF;
            [FieldOffset(64)] public int L_FSF;
            [FieldOffset(68)] public int L_IMM5;
            [FieldOffset(72)] public int L_IMM11;
            [FieldOffset(76)] public int L_IMM12;
            [FieldOffset(80)] public int L_IMM15;
            [FieldOffset(84)] public int L_IMM16;
            [FieldOffset(88)] public int L_IMM24;
            [FieldOffset(92)] public int L_FUNC6;
            [FieldOffset(96)] public int L_FUNC11;
            [FieldOffset(100)] public int U_DEST;
            [FieldOffset(104)] public int U_FT;
            [FieldOffset(108)] public int U_FS;
            [FieldOffset(112)] public int U_FD;
            [FieldOffset(116)] public int U_IT;
            [FieldOffset(120)] public int U_IS;
            [FieldOffset(124)] public int U_ID;
            [FieldOffset(128)] public int U_FTF;
            [FieldOffset(132)] public int U_FSF;
            [FieldOffset(136)] public int U_IMM5;
            [FieldOffset(140)] public int U_IMM11;
            [FieldOffset(144)] public int U_IMM12;
            [FieldOffset(148)] public int U_IMM15;
            [FieldOffset(152)] public int U_IMM16;
            [FieldOffset(156)] public int U_IMM24;
            [FieldOffset(160)] public int U_FUNC6;
            [FieldOffset(140)] public int U_FUNC11;
            [FieldOffset(164)] public uint FmacRead0;
            [FieldOffset(168)] public uint FmacRead1;
            [FieldOffset(172)] public uint FmacRead2;
            [FieldOffset(176)] public uint FmacRead3;
            [FieldOffset(180)] public uint FmacUpperWrite;
            [FieldOffset(184)] public uint FmacLowerWrite;
            [FieldOffset(188)] public bool Valid;
            [FieldOffset(189)] public bool I_BIT;
            [FieldOffset(190)] public bool E_BIT;
            [FieldOffset(191)] public bool M_BIT;
            [FieldOffset(192)] public bool D_BIT;
            [FieldOffset(193)] public bool T_BIT;
        }
    }
}
