using PX86.PS2Emulator.EE;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public partial class TLB
    {
        public const int RAM_TYPE_UNCACHED = -1;
        public const int RAM_TYPE_CACHED = 0;
        public const int RAM_TYPE_GS = 1;
        public const int RAM_TYPE_EE_HW = 2;
        public const int RAM_TYPE_IOP_SIF = 3;
        public const int RAM_TYPE_IOP_HW = 4;
        public const int RAM_TYPE_SPU2 = 5;
        public const int RAM_TYPE_CDVD = 6;
        public const int RAM_TYPE_ISOLATED_CACHE = 7;
        public const int RAM_TYPE_DEV9 = 8;
        public const int RAM_TYPE_HLE = 9;
        // VU micro memory (0x11000000 VU0, 0x11008000 VU1): plain storage, but the VU
        // recompilers hold code compiled from it, so an EE store there is an upload
        // (games copy microcode in with LQ/SQ loops) and must reach them like an MPG.
        public const int RAM_TYPE_VU0_CODE = 10;
        public const int RAM_TYPE_VU1_CODE = 11;
        // VU0 data memory (0x11004000): plain storage, but VU0 may be behind the EE (its
        // EE gate defers syncs that only register state could need), so an EE access levels
        // it first.
        public const int RAM_TYPE_VU0_DATA = 12;
        // EE table only: a page nothing maps (mem32 == null). Positive like the hardware
        // types, so the EE JIT's one ramType test diverts it to the rare path, which raises
        // the bus error the separate null test used to; Translate still checks mem32 first.
        public const int RAM_TYPE_UNMAPPED = 13;
        public TLB(int cpu)
        {
            // Designed after the indexing table I made for the disassembler.
            // The dramatic improvment of repeated look-ups made it worth the
            // extra memory consumption. Memory is cheap, processing power isn't.
            
            PinIsolatedCacheMode();
            IsolatedCacheMode = false;

            if (cpu == 0) // EE
            {
                table = new MapEntry[1 << 20]; //MapEntry[4096];
                tableHandles = new MapEntry2[1 << 20];
                Initialize_EE_Table();
                if (Environment.GetEnvironmentVariable("PX86_PS2_NO_UNMAPPEDTYPE") != "1") // DIAG
                    unsafe
                    {
                        for (int i = 0; i < table.Length; i++)
                            if (table[i].mem32 == null)
                                table[i].ramType = RAM_TYPE_UNMAPPED;
                    }
            }
            else if (cpu == 1) // IOP
            {
                table = new MapEntry[1 << 20]; //MapEntry[4096];
                tableHandles = new MapEntry2[1 << 20];
                Initialize_IOP_Table();
            }

        }

        public unsafe int Translate(uint vAddr, ref uint vBase, ref uint pAddr, ref ulong* mem64, ref uint* mem32, ref ushort* mem16, ref byte* mem8)
        {
            mem8 = null;
            mem16 = null;
            mem32 = null;
            mem64 = null;
            vBase = 0;
            pAddr = 0;

            MapEntry e = table[vAddr >> 12];

            if (e.mem32 == null) return EXC_BusError_Data;

            uint off = vAddr - e.vBase;
            if (off >= e.size) return EXC_AddressError_LoadFetch;

            vBase = e.vBase;
            pAddr = off;

            mem8 = e.mem8;
            mem16 = e.mem16;
            mem32 = e.mem32;
            mem64 = e.mem64;

            return 0;
        }

        public unsafe int Translate(uint vAddr, ref uint vBase, ref uint pAddr, ref uint[] backing32, ref ulong* mem64, ref uint* mem32, ref ushort* mem16, ref byte* mem8)
        {
            mem8 = null;
            mem16 = null;
            mem32 = null;
            mem64 = null;
            vBase = 0;
            pAddr = 0;

            MapEntry e = table[vAddr >> 12];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e.mem32 == null) return EXC_BusError_Data;

            uint off = vAddr - e.vBase;
            if (off >= e.size) return EXC_AddressError_LoadFetch;

            vBase = e.vBase;
            pAddr = off;

            mem8 = e.mem8;
            mem16 = e.mem16;
            mem32 = e.mem32;
            mem64 = e.mem64;
            backing32 = e2.backing32;

            return 0;
        }

        public unsafe int TranslateAddress(uint vAddr, ref uint bAddr, ref uint pAddr, ref uint* mem32)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];

            if (e.mem32 == null) return EXC_AddressError_LoadFetch;

            bAddr = e.vBase;
            pAddr = vAddr - e.vBase;
            mem32 = e.mem32;

            if (pAddr >= e.size) return EXC_AddressError_LoadFetch;

            return 0;
        }
        public int TranslateAddress(uint vAddr, ref uint bAddr, ref uint pAddr, ref uint[] mem32)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return EXC_AddressError_LoadFetch;

            bAddr = e.vBase;
            pAddr = vAddr - e.vBase;
            mem32 = e2.backing32;
            if (pAddr >= e.size) return EXC_AddressError_LoadFetch;

            return 0;
        }
        public unsafe int TranslateAddress(uint vAddr, ref uint bAddr, ref uint pAddr, ref uint[] mem32, ref uint* mem32ptr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return EXC_AddressError_LoadFetch;

            bAddr = e.vBase;
            pAddr = vAddr - e.vBase;
            mem32 = e2.backing32;
            if (pAddr >= e.size) return EXC_AddressError_LoadFetch;

            mem32ptr = e.mem32;
            return 0;
        }
        public unsafe int TranslateAddress(uint vAddr, ref uint* mem32ptr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return EXC_AddressError_LoadFetch;

            uint pAddr;
            pAddr = vAddr - e.vBase;
            mem32ptr = e.mem32;
            if (pAddr >= e.size) return EXC_AddressError_LoadFetch;

            return 0;
        }
        public unsafe byte* TranslateAddress8(uint vAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            uint pAddr;
            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem8;
        }
        public unsafe byte* TranslateAddress8(uint vAddr, ref uint pAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem8;
        }
        public unsafe ushort* TranslateAddress16(uint vAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            uint pAddr;
            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem16;
        }
        public unsafe ushort* TranslateAddress16(uint vAddr, ref uint pAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem16;
        }
        public unsafe uint* TranslateAddress32(uint vAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            uint pAddr;
            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem32;
        }
        public unsafe uint* TranslateAddress32(uint vAddr, ref uint pAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem32;
        }
        public unsafe ulong* TranslateAddress64(uint vAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            uint pAddr;
            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem64;
        }
        public unsafe ulong* TranslateAddress64(uint vAddr, ref uint pAddr)
        {
            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];
            MapEntry2 e2 = tableHandles[vAddr >> 12];

            if (e2.backing32 == null) return null;

            pAddr = vAddr - e.vBase;
            if (pAddr >= e.size) return null;

            return e.mem64;
        }
        public unsafe int TranslateAddress(uint vAddr, ref uint bAddr, ref uint pAddr, ref byte* mem8)
        {
            mem8 = null;

            MapEntry e = table[vAddr >> 12]; //table[vAddr >> 20];

            if (e.mem32 == null) return EXC_AddressError_LoadFetch;

            bAddr = e.vBase;
            pAddr = vAddr - e.vBase;
            mem8 = e.mem8;

            if (pAddr >= e.size) return EXC_AddressError_LoadFetch;

            return 0;
        }
    }
}
