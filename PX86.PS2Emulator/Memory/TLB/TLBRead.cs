using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.HWController;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public partial class TLB
    {
        public unsafe uint Read32(uint memAddr)
        {
            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;

            int ex = Translate(
                memAddr,
                ref vBase,
                ref pAddr,
                ref mem64,
                ref mem32,
                ref mem16,
                ref mem8
            );
            if (ex != 0) return 0;

            return mem32[pAddr >> 2];
        }

        public unsafe int TLB_Read_EE(EE.EE cpu, uint memAddr, int regIndex, int bits)
        {
            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;

            int ramType = RAM_TYPE_CACHED;

            int ex = Translate(
                memAddr,
                ref vBase,
                ref pAddr,
                ref mem64,
                ref mem32,
                ref mem16,
                ref mem8
            );
            if (ex != 0) return ex;

            ramType = table[memAddr >> 12].ramType;
            if (ramType >= RAM_TYPE_WATCH_CACHED)
            {
                // A debugger watch: tested here, then the access as the page's own type.
                int bytes = global::PX86.PS2Emulator.Debugger.MemoryWatches.AccessBytes(bits);
                int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, false, 0);
                if (stop != 0) return stop;
                ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
            }
            if (ramType == RAM_TYPE_VU0_DATA)
                global::PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe();
            bool isHwRead = ramType == RAM_TYPE_EE_HW;
            bool isGsRead = ramType == RAM_TYPE_GS;

            switch (bits)
            {
                case 8:     // LB
                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 8, signed: true);
                    else if (isGsRead)
                    {
                        cpu.GPr[regIndex].s64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read8Static(pAddr, true); //(sbyte)mem8[pAddr];
                        //ConsoleOutput.PrintLine(ConsoleColor.Red, "GSRead8s Needed." + " PC@_" + cpu.Position.ToString("X8") + " Read: " + memAddr.ToString("x8") + " " + mem32[pAddr >> 2].ToString("X8"));
                    }
                    else
                        cpu.GPr[regIndex].s64_1 = (sbyte)mem8[pAddr];


                    break;

                case 9:     // LBU
                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 8, signed: false);
                    else if (isGsRead)
                    {
                        cpu.GPr[regIndex].u64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read8Static(pAddr, false); // mem8[pAddr];
                        //ConsoleOutput.PrintLine(ConsoleColor.Red, "GSRead8u Needed." + " PC@_" + cpu.Position.ToString("X8") + " Read: " + memAddr.ToString("x8") + " " + mem32[pAddr >> 2].ToString("X8"));
                    }
                    else
                        cpu.GPr[regIndex].u64_1 = mem8[pAddr];

                    break;

                case 16:    // LH
                    if ((memAddr & 1u) != 0) return EXC_AddressError_LoadFetch;

                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 16, signed: true);
                    else if (isGsRead)
                    {
                        cpu.GPr[regIndex].s64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read16Static(pAddr, true); //(short)mem16[pAddr >> 1];
                        //ConsoleOutput.PrintLine(ConsoleColor.Red, "GSRead16s Needed." + " PC@_" + cpu.Position.ToString("X8") + " Read: " + memAddr.ToString("x8") + " " + mem32[pAddr >> 2].ToString("X8"));
                    }
                    else
                        cpu.GPr[regIndex].s64_1 = (short)mem16[pAddr >> 1];

                    break;

                case 17:    // LHU
                    if ((memAddr & 1u) != 0) return EXC_AddressError_LoadFetch;

                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 16, signed: false);
                    else if (isGsRead)
                    {
                        cpu.GPr[regIndex].u64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read16Static(pAddr, false); //mem16[pAddr >> 1];
                        //ConsoleOutput.PrintLine(ConsoleColor.Red, "GSRead16u Needed." + " PC@_" + cpu.Position.ToString("X8") + " Read: " + memAddr.ToString("x8") + " " + mem32[pAddr >> 2].ToString("X8"));
                    }
                    else
                        cpu.GPr[regIndex].u64_1 = mem16[pAddr >> 1];

                    break;

                case 32:    // LW
                    if ((memAddr & 3u) != 0) return EXC_AddressError_LoadFetch;

                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 32, signed: true);
                    else if (isGsRead)
                        cpu.GPr[regIndex].s64_1 = (int)global::PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(pAddr);
                    else
                        cpu.GPr[regIndex].s64_1 = (int)mem32[pAddr >> 2];

                    break;
                case 33:    // LWU
                    if ((memAddr & 3u) != 0) return EXC_AddressError_LoadFetch;

                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 32, signed: false);
                    else if (isGsRead)
                        cpu.GPr[regIndex].u64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(pAddr);
                    else
                        cpu.GPr[regIndex].u64_1 = mem32[pAddr >> 2];

                    break;

                case -32:   // LWL
                    {
                        uint word = mem32[pAddr >> 2];
                        int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                        uint loadMask = 0xFFFFFFFFu << shift;
                        uint reg = cpu.GPr[regIndex].u32_1;

                        // LWL always writes the whole doubleword: the merged word, sign-extended.
                        cpu.GPr[regIndex].s64_1 = (int)((reg & ~loadMask) | (word << shift));
                        break;
                    }

                case -33:   // LWR
                    {
                        uint word = mem32[pAddr >> 2];
                        int shift = (int)(pAddr & 3u) * 8;
                        uint loadMask = 0xFFFFFFFFu >> shift;
                        uint reg = cpu.GPr[regIndex].u32_1;

                        // LWR at byte 0 loads the whole word and sign-extends it; any other
                        // offset only replaces the low word and keeps the upper 32 bits.
                        if (shift == 0)
                            cpu.GPr[regIndex].s64_1 = (int)word;
                        else
                            cpu.GPr[regIndex].u32_1 = (reg & ~loadMask) | (word >> shift);
                        break;
                    }

                case 64:    // LD
                    if ((memAddr & 7u) != 0) return EXC_AddressError_LoadFetch;

                    if (isHwRead)
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 64, signed: false);
                    else if (isGsRead)
                        cpu.GPr[regIndex].u64_1 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read64Static(pAddr);
                    else
                        cpu.GPr[regIndex].u64_1 = mem64[pAddr >> 3];

                    break;
                case -64: // LDL
                    {
                        int shift = (int)((pAddr & 7u) ^ 7u) * 8;
                        ulong word = mem64[pAddr >> 3];
                        ulong loadMask = ulong.MaxValue << shift;
                        ulong reg = cpu.GPr[regIndex].u64_1;

                        cpu.GPr[regIndex].u64_1 = (reg & ~loadMask) | (word << shift);
                        break;
                    }

                case -65: // LDR
                    {
                        int shift = (int)(pAddr & 7u) * 8;
                        ulong word = mem64[pAddr >> 3];
                        ulong loadMask = ulong.MaxValue >> shift;
                        ulong reg = cpu.GPr[regIndex].u64_1;

                        cpu.GPr[regIndex].u64_1 = (reg & ~loadMask) | (word >> shift);
                        break;
                    }

                case 128:   // LQ
                    memAddr &= ~0xFu;
                    pAddr &= ~0xFu;

                    if (isHwRead)
                    {
                        HW_Read_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 128, signed: false);
                    }
                    else if (isGsRead)
                    {
                        ulong loGs = mem64[pAddr >> 3];
                        ulong hiGs = mem64[(pAddr >> 3) + 1];
                        cpu.GPr[regIndex].u64_1 = loGs;
                        cpu.GPr[regIndex].u64_3 = hiGs;
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "GSRead128 Needed." + " PC@_" + cpu.Position.ToString("X8") + " Read: " + memAddr.ToString("x8") + " " + mem32[pAddr >> 2].ToString("X8"));
                    }
                    else
                    {
                        ulong lo = mem64[pAddr >> 3];
                        ulong hi = mem64[(pAddr >> 3) + 1];
                        cpu.GPr[regIndex].u64_1 = lo;
                        cpu.GPr[regIndex].u64_3 = hi;
                    }

                    break;
                default:
                    return -99;
            }

            return 0;
        }

        public unsafe int TLB_Read_COP1(EE.EE cpu, uint memAddr, int regIndex)
        {
            if ((memAddr & 3u) != 0) return EXC_AddressError_LoadFetch;

            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;

            int ex = Translate(
                memAddr,
                ref vBase,
                ref pAddr,
                ref mem64,
                ref mem32,
                ref mem16,
                ref mem8
            );
            if (ex != 0) return ex;

            int ramType = table[memAddr >> 12].ramType;
            if (ramType >= RAM_TYPE_WATCH_CACHED)
            {
                // A debugger watch: tested here, then the access as the page's own type.
                int bytes = global::PX86.PS2Emulator.Debugger.MemoryWatches.AccessBytes(32);
                int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, false, 0);
                if (stop != 0) return stop;
                ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
            }
            if (ramType == RAM_TYPE_VU0_DATA)
                global::PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe();
            if (ramType == RAM_TYPE_EE_HW)
                HW_Read_COP1(cpu, pAddr, mem32, regIndex);
            else if (ramType == RAM_TYPE_GS)
                cpu.FPr[regIndex].u32 = global::PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(pAddr);
            else
                cpu.FPr[regIndex].u32 = mem32[pAddr >> 2];
            return 0;
        }

        public unsafe int TLB_Read_IOP(IOP.IOP cpu, uint memAddr, int regIndex, int bits)
        {
            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;

            int ramType = RAM_TYPE_CACHED;

            if (IsolatedCacheMode)
            {
                vBase = 0;
                pAddr = memAddr & 0xFFFF;

                mem8 = IsolatedCacheEntry.mem8;
                mem16 = IsolatedCacheEntry.mem16;
                mem32 = IsolatedCacheEntry.mem32;
                mem64 = IsolatedCacheEntry.mem64;
                ramType = IsolatedCacheEntry.ramType;
                return 0;
            }
            else
            {
                int ex = Translate(
                    memAddr,
                    ref vBase,
                    ref pAddr,
                    ref mem64,
                    ref mem32,
                    ref mem16,
                    ref mem8
                );
                if (ex != 0) return ex;

                ramType = table[memAddr >> 12].ramType;
                if (ramType >= RAM_TYPE_WATCH_CACHED)
                {
                    // A debugger watch: tested here, then the access as the page's own type.
                    int bytes = global::PX86.PS2Emulator.Debugger.MemoryWatches.AccessBytes(bits);
                    int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, false, 1);
                    if (stop != 0) return stop;
                    ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
                }
            }

            bool isHwRead = ramType == RAM_TYPE_IOP_SIF;
            bool isRgRead = ramType == RAM_TYPE_IOP_HW;
            bool isSpuRead = ramType == RAM_TYPE_SPU2;
            bool isCdvdRead = ramType == RAM_TYPE_CDVD;
            bool isDev9Read = ramType == RAM_TYPE_DEV9;

            switch (bits)
            {
                case 8:     // LB
                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8, signed: true);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].s32 = (sbyte)(byte)Dev9.ReadStatic(pAddr, 0);
                    else
                        cpu.GPr[regIndex].s32 = (sbyte)mem8[pAddr];

                    if (isSpuRead)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 8-bit read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].s32 = (int)Cdvd.ReadStatic(pAddr, 0);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8, signed: true);

                    break;

                case 9:     // LBU
                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8, signed: false);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].u32 = (byte)Dev9.ReadStatic(pAddr, 0);
                    else
                        cpu.GPr[regIndex].u32 = mem8[pAddr];

                    if (isSpuRead)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 8-bit read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].u32 = Cdvd.ReadStatic(pAddr, 0);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8, signed: false);

                    break;

                case 16:    // LH
                    if ((memAddr & 1u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_LoadFetch; }

                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16, signed: true);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16, signed: true);
                    else if (isSpuRead)
                        cpu.GPr[regIndex].s32 = SPU2.ReadStatic(pAddr);
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].s32 = (int)Cdvd.ReadStatic(pAddr, 1);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].s32 = (short)(ushort)Dev9.ReadStatic(pAddr, 1);
                    else
                        cpu.GPr[regIndex].s32 = (short)mem16[pAddr >> 1];

                    break;

                case 17:    // LHU
                    if ((memAddr & 1u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_LoadFetch; }

                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16, signed: false);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16, signed: false);
                    else if (isSpuRead)
                        cpu.GPr[regIndex].u32 = SPU2.ReadStatic(pAddr);
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].u32 = Cdvd.ReadStatic(pAddr, 1);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].u32 = (ushort)Dev9.ReadStatic(pAddr, 1);
                    else
                        cpu.GPr[regIndex].u32 = mem16[pAddr >> 1];

                    break;

                case 32:    // LW
                    if ((memAddr & 3u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_LoadFetch; }

                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32, signed: true);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32, signed: true);
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].s32 = (int)Cdvd.ReadStatic(pAddr, 2);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].s32 = (int)Dev9.ReadStatic(pAddr, 2);
                    else if (isSpuRead)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit-s read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                    else
                        cpu.GPr[regIndex].s32 = (int)mem32[pAddr >> 2];
                    break;

                case 33:    // LWU
                    if ((memAddr & 3u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_LoadFetch; }

                    if (isHwRead)
                        HW_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32, signed: false);
                    else if (isRgRead)
                        HW_Regs_Read_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32, signed: true);
                    else if (isCdvdRead)
                        cpu.GPr[regIndex].u32 = Cdvd.ReadStatic(pAddr, 2);
                    else if (isDev9Read)
                        cpu.GPr[regIndex].u32 = Dev9.ReadStatic(pAddr, 2);
                    else if (isSpuRead)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit-u read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                    else
                        cpu.GPr[regIndex].u32 = mem32[pAddr >> 2];

                    break;

                case -32:   // LWL
                    {
                        uint word = isDev9Read ? Dev9.ReadStatic(pAddr & ~3u, 2) : mem32[pAddr >> 2];
                        int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                        uint mask = 0xFFFFFFFFu << shift;
                        uint reg = cpu.GPr[regIndex].u32;

                        if (isHwRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW 32-bit L read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isRgRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP REG 32-bit L read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isCdvdRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP CDVD 32-bit L read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isSpuRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit L read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isDev9Read && regIndex != 0)
                            cpu.GPr[regIndex].u32 = (reg & ~mask) | (word << shift);
                        else if (regIndex != 0)
                            cpu.GPr[regIndex].u32 = (reg & ~mask) | (word << shift);

                        break;
                    }

                case -33:   // LWR
                    {
                        uint word = isDev9Read ? Dev9.ReadStatic(pAddr & ~3u, 2) : mem32[pAddr >> 2];
                        int shift = (int)(pAddr & 3u) * 8;
                        uint mask = 0xFFFFFFFFu >> shift;
                        uint reg = cpu.GPr[regIndex].u32;

                        if (isHwRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW 32-bit R read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isRgRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP REG 32-bit R read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isCdvdRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP CDVD 32-bit R read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isSpuRead)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit R read. Addr:{memAddr:X8} mem={mem32[pAddr >> 2]}");
                        else if (isDev9Read && regIndex != 0)
                            cpu.GPr[regIndex].u32 = (reg & ~mask) | (word >> shift);
                        else if (regIndex != 0)
                            cpu.GPr[regIndex].u32 = (reg & ~mask) | (word >> shift);

                        break;
                    }
                default:
                    return -99;
            }

            if (regIndex == 0) cpu.GPr[0].u32 = 0;
            return 0;
        }
    }
}
