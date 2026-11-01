using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.VU.VU1
{
    public partial class VU1
    {
        //=================================================================================================================================================
        [StructLayout(LayoutKind.Explicit, Size = 200)]
        public unsafe struct VU_ICacheEntry
        {
            // Encoded word views share their eight bytes on little-endian x64.
            // Only identically decoded fields are aliased; VU1 integer U_IT/IS/ID
            // are four-bit fields and must NOT alias five-bit U_FT/FS/FD.
            [FieldOffset(0)] public ulong u64;
            [FieldOffset(0)] public uint LowerRaw;
            [FieldOffset(4)] public uint UpperRaw;
            [FieldOffset(8)] public short LowerIndex;
            [FieldOffset(10)] public short UpperIndex;
            [FieldOffset(16)] public delegate*<VU1, ref VU_ICacheEntry, void> LowerExec;
            [FieldOffset(24)] public delegate*<VU1, ref VU_ICacheEntry, void> UpperExec;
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

        //=================================================================================================================================================
        // Cycle Dependant Caching
        [StructLayout(LayoutKind.Sequential)]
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
        //=================================================================================================================================================
        // Decodes one instruction pair straight out of micro memory, using the same
        // decoder the interpreter uses, so the recompiler never re-implements decoding.
        internal unsafe VU_ICacheEntry DecodeCyclePair(int pairIndex)
        {
            uint lower = CodeMem[pairIndex * 2];
            uint upper = CodeMem[pairIndex * 2 + 1];

            VU_ICacheEntry pair = default;
            FetchLowerRegsCached(lower, MicroLowerAsm.Fetch(lower), ref pair, this);
            FixLowerCachedImmediates(lower, ref pair);
            FetchUpperRegsCached(upper, MicroUpperAsm.Fetch(upper), ref pair, this);
            BuildFmacMetadata(ref pair);
            pair.u64 = lower | ((ulong)upper << 32);
            pair.LowerRaw = lower;
            pair.UpperRaw = upper;
            pair.Valid = true;
            return pair;
        }

        private static unsafe void FetchLowerRegsCached(uint u32, int index, ref VU_ICacheEntry ic, VU1 vu)
        {
            MicroLowerAsm.FetchRegs(u32, index, ref System.Runtime.CompilerServices.Unsafe.As<VU_ICacheEntry, global::PX86.VUiCache.ICacheEntry>(ref ic));
            if (vu != null)
                ic.LowerExec = (index >= 0 && vu.MicroLowerTable != null && index < vu.MicroLowerTable.Length) ? vu.MicroLowerTable[index] : null;
        }

        private static unsafe void FetchUpperRegsCached(uint u32, int index, ref VU_ICacheEntry ic, VU1 vu)
        {
            MicroUpperAsm.FetchRegs(u32, index, ref System.Runtime.CompilerServices.Unsafe.As<VU_ICacheEntry, global::PX86.VUiCache.ICacheEntry>(ref ic));
            if (vu != null)
                ic.UpperExec = (index >= 0 && vu.MicroUpperTable != null && index < vu.MicroUpperTable.Length) ? vu.MicroUpperTable[index] : null;
        }

        public VU_ICacheEntry[] VU_ICache = new VU_ICacheEntry[RAM.SIZE_VU1_CODE / 8];
        public VU_CD_ICacheEntry[] VU_CD_ICache = new VU_CD_ICacheEntry[RAM.SIZE_VU1_CODE / 8];

        //=================================================================================================================================================
        // smartVU: one entry per instruction pair of the micro-memory image the unit is
        // currently in. Every image state owns its own table (VIF's program catalog
        // allocates it natively and never moves it); selecting a state -- including a
        // swap back to an image already compiled -- is a store of this pointer, never a
        // copy. Entry is where that pair's code begins inside the program compiled for
        // the image, and stays zero until it has been compiled.
        [StructLayout(LayoutKind.Sequential)]
        public struct SmartVU_CacheEntry
        {
            // Generic whole-program smart entry. Kept as the first field so existing
            // cold/generic dispatch remains trivial.
            public IntPtr Entry;

            // Dense [0..3095] exact-budget row for this pair.
            public IntPtr Requested;

            // Saturation alias for deterministic terminal paths. Once a requested
            // specialization proves that every reachable path from this PC terminates
            // by MaxCycle, every request >= MaxCycle is exactly equivalent and can jump
            // straight to MaxPtr without filling thousands of duplicate pointer slots.
            public IntPtr MaxPtr;
            public int MaxCycle;

            // 0 = exact requested specialization is still eligible for this PC.
            // 1 = this PC belongs to a cyclic/dynamic CFG that cannot prove a finite
            //     terminal MaxCycle. Run the already-compiled generic smart body for
            //     every requested budget instead of compiling one delegate per cycle.
            // Reuses the old padding word, so SmartVU_CacheEntry remains 32 bytes.
            public int RequestedMode;
        }

        // Stored in the runtime state so the chain's dispatch reads it natively.
        public unsafe SmartVU_CacheEntry* SmartVU_Cache
        {
            get => (SmartVU_CacheEntry*)runState->SmartCache;
            set => runState->SmartCache = (ulong)value;
        }

        //=================================================================================================================================================
        // smartV2: ONE table of 2048 rows, one per pair index, for the whole unit. A row
        // describes the pair as the program currently published over it compiled it.
        // Publishing a program writes the rows of its own region; selecting a program
        // that is already compiled is that write and nothing else. A row whose Entry is
        // zero is a pair no published program may be entered at.
        //   Entry   where the chain enters a program at this pair from outside it (a
        //           launch, a dispatch, a branch from another program), or 0.
        //   Resume  where a run that left just before this pair continues next time,
        //           through the program's register reload.
        //   Carry   the same place, continued inside the same run (registers live).
        //   Flags   bit 0: the pair is the delay pair of the branch before it.
        //   Owner   id of the published program, -1 for none.
        [StructLayout(LayoutKind.Sequential)]
        public struct SmartV2_IndexEntry
        {
            public IntPtr Entry;
            public IntPtr Resume;
            public IntPtr Carry;
            public int Flags;
            public int Owner;
        }

        // The unit's one smartV2 row table, allocated once and never moved.
        public unsafe SmartV2_IndexEntry* SmartV2_Table
        {
            get => (SmartV2_IndexEntry*)runState->SmartV2Table;
            set => runState->SmartV2Table = (ulong)value;
        }
    }
}
