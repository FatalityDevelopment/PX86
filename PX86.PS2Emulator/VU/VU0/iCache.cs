using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Text;

namespace PX86.PS2Emulator.VU.VU0
{
    public partial class VU0
    {
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit, Size = 200)]
        public unsafe struct VU_ICacheEntry
        {
            // Encoded word views share their eight bytes on little-endian x64.
            // The assembly helper decodes U_IT/IS/ID as four bits for VU0 too;
            // keep them distinct from the five-bit U_FT/FS/FD fields.
            [System.Runtime.InteropServices.FieldOffset(0)] public ulong u64;
            [System.Runtime.InteropServices.FieldOffset(0)] public uint LowerRaw;
            [System.Runtime.InteropServices.FieldOffset(4)] public uint UpperRaw;
            [System.Runtime.InteropServices.FieldOffset(8)] public short LowerIndex;
            [System.Runtime.InteropServices.FieldOffset(10)] public short UpperIndex;
            [System.Runtime.InteropServices.FieldOffset(16)] public delegate*<VU0, ref VU_ICacheEntry, void> LowerExec;
            [System.Runtime.InteropServices.FieldOffset(24)] public delegate*<VU0, ref VU_ICacheEntry, void> UpperExec;
            [System.Runtime.InteropServices.FieldOffset(32)] public int L_DEST;
            [System.Runtime.InteropServices.FieldOffset(36)] public int L_FT;
            [System.Runtime.InteropServices.FieldOffset(40)] public int L_FS;
            [System.Runtime.InteropServices.FieldOffset(44)] public int L_FD;
            [System.Runtime.InteropServices.FieldOffset(48)] public int L_IT;
            [System.Runtime.InteropServices.FieldOffset(52)] public int L_IS;
            [System.Runtime.InteropServices.FieldOffset(56)] public int L_ID;
            [System.Runtime.InteropServices.FieldOffset(60)] public int L_FTF;
            [System.Runtime.InteropServices.FieldOffset(64)] public int L_FSF;
            [System.Runtime.InteropServices.FieldOffset(68)] public int L_IMM5;
            [System.Runtime.InteropServices.FieldOffset(72)] public int L_IMM11;
            [System.Runtime.InteropServices.FieldOffset(76)] public int L_IMM12;
            [System.Runtime.InteropServices.FieldOffset(80)] public int L_IMM15;
            [System.Runtime.InteropServices.FieldOffset(84)] public int L_IMM16;
            [System.Runtime.InteropServices.FieldOffset(88)] public int L_IMM24;
            [System.Runtime.InteropServices.FieldOffset(92)] public int L_FUNC6;
            [System.Runtime.InteropServices.FieldOffset(96)] public int L_FUNC11;
            [System.Runtime.InteropServices.FieldOffset(100)] public int U_DEST;
            [System.Runtime.InteropServices.FieldOffset(104)] public int U_FT;
            [System.Runtime.InteropServices.FieldOffset(108)] public int U_FS;
            [System.Runtime.InteropServices.FieldOffset(112)] public int U_FD;
            [System.Runtime.InteropServices.FieldOffset(116)] public int U_IT;
            [System.Runtime.InteropServices.FieldOffset(120)] public int U_IS;
            [System.Runtime.InteropServices.FieldOffset(124)] public int U_ID;
            [System.Runtime.InteropServices.FieldOffset(128)] public int U_FTF;
            [System.Runtime.InteropServices.FieldOffset(132)] public int U_FSF;
            [System.Runtime.InteropServices.FieldOffset(136)] public int U_IMM5;
            [System.Runtime.InteropServices.FieldOffset(140)] public int U_IMM11;
            [System.Runtime.InteropServices.FieldOffset(144)] public int U_IMM12;
            [System.Runtime.InteropServices.FieldOffset(148)] public int U_IMM15;
            [System.Runtime.InteropServices.FieldOffset(152)] public int U_IMM16;
            [System.Runtime.InteropServices.FieldOffset(156)] public int U_IMM24;
            [System.Runtime.InteropServices.FieldOffset(160)] public int U_FUNC6;
            [System.Runtime.InteropServices.FieldOffset(140)] public int U_FUNC11;
            [System.Runtime.InteropServices.FieldOffset(164)] public uint FmacRead0;
            [System.Runtime.InteropServices.FieldOffset(168)] public uint FmacRead1;
            [System.Runtime.InteropServices.FieldOffset(172)] public uint FmacRead2;
            [System.Runtime.InteropServices.FieldOffset(176)] public uint FmacRead3;
            [System.Runtime.InteropServices.FieldOffset(180)] public uint FmacUpperWrite;
            [System.Runtime.InteropServices.FieldOffset(184)] public uint FmacLowerWrite;
            [System.Runtime.InteropServices.FieldOffset(188)] public bool Valid;
            [System.Runtime.InteropServices.FieldOffset(189)] public bool I_BIT;
            [System.Runtime.InteropServices.FieldOffset(190)] public bool E_BIT;
            [System.Runtime.InteropServices.FieldOffset(191)] public bool M_BIT;
            [System.Runtime.InteropServices.FieldOffset(192)] public bool D_BIT;
            [System.Runtime.InteropServices.FieldOffset(193)] public bool T_BIT;
        }

        //=========================================================================
        // Cycle-dependent icache: what the recompiled chain reads. One entry per
        // instruction pair, carrying the decoded pair, the address of its native
        // block, and the address of the block that follows it.
        //=========================================================================
        public unsafe struct VU_CD_ICacheEntry
        {
            // The native chain reads this compact dispatch record, not a
            // second copy of the interpreter decoded instruction fields.
            public ulong u64; // Retained for native-code diagnostics.
            public uint NextPC;
            public uint NextIndex;
            public short LowerIndex; // Branch-aware predecessor linking.
            public bool I_BIT;
            public bool Valid;
            public IntPtr x86DelegatePtr;
            public IntPtr Linear_x86DelegatePtr;
            public IntPtr Next_x86DelegatePtr;
            // Native FMAC interlock reads all four adjacent descriptors.
            public uint FmacRead0, FmacRead1, FmacRead2, FmacRead3;
        }

        //=========================================================================
        // Decodes one instruction pair straight out of micro memory, through the
        // same decoder the interpreter uses, so the recompiler never re-implements
        // decoding.
        internal unsafe VU_ICacheEntry DecodeCyclePair(int pairIndex)
        {
            uint lower = CodeMem[pairIndex * 2];
            uint upper = CodeMem[pairIndex * 2 + 1];

            VU_ICacheEntry pair = default;
            FetchLowerRegsCached(lower, MicroLowerAsm.Fetch(lower), ref pair);
            FetchUpperRegsCached(upper, MicroUpperAsm.Fetch(upper), ref pair);
            BuildFmacMetadata(ref pair);
            pair.u64 = lower | ((ulong)upper << 32);
            pair.LowerRaw = lower;
            pair.UpperRaw = upper;
            pair.Valid = true;
            return pair;
        }

        public VU_ICacheEntry[] VU_ICache = new VU_ICacheEntry[RAM.SIZE_VU0_CODE / 8];
        public VU_CD_ICacheEntry[] VU_CD_ICache = new VU_CD_ICacheEntry[RAM.SIZE_VU0_CODE / 8];

        //=================================================================================================================================================
        // smartVU: one entry per instruction pair of the micro-memory image the unit is
        // currently in. Every image state owns its own table (VIF's program catalog
        // allocates it natively and never moves it); selecting a state -- including a
        // swap back to an image already compiled -- is a store of this pointer, never a
        // copy. Entry is where that pair's code begins inside the program compiled for
        // the image, and stays zero until it has been compiled.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct SmartVU_CacheEntry
        {
            public IntPtr Entry;
        }

        public unsafe SmartVU_CacheEntry* SmartVU_Cache;

        // smartV2 (mode 3): one row per pair index. Entry is where a program compiled for
        // the code in micro memory now can be entered at that pair, or zero; Owner is the
        // catalog program that published it. Written only by the VIF cache, read by the
        // chain's dispatch.
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct SmartV2_IndexEntry
        {
            public IntPtr Entry;
            public int Owner;
            public int Reserved;
        }

        // The unit's one smartV2 row table, allocated once and never moved.
        public unsafe SmartV2_IndexEntry* SmartV2_Table;

        private unsafe void FetchLowerRegsCached(uint u32, int index, ref VU_ICacheEntry ic)
        {
            MicroLowerAsm.FetchRegs(u32, index, ref System.Runtime.CompilerServices.Unsafe.As<VU_ICacheEntry, global::PX86.VUiCache.ICacheEntry>(ref ic));
            ic.LowerExec = (index >= 0 && MicroLowerTable != null && index < MicroLowerTable.Length) ? MicroLowerTable[index] : null;
        }

        private unsafe void FetchUpperRegsCached(uint u32, int index, ref VU_ICacheEntry ic)
        {
            MicroUpperAsm.FetchRegs(u32, index, ref System.Runtime.CompilerServices.Unsafe.As<VU_ICacheEntry, global::PX86.VUiCache.ICacheEntry>(ref ic));
            ic.UpperExec = (index >= 0 && MicroUpperTable != null && index < MicroUpperTable.Length) ? MicroUpperTable[index] : null;
        }
    }
}
