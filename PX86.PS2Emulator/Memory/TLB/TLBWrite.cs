using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using System;

namespace PX86.PS2Emulator.Memory
{
    public partial class TLB
    {
        public unsafe bool Write32(EE.EE cpu, uint memAddr, uint val)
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
            if (ex != 0) return false;

            mem32[pAddr >> 2] = val;
            cpu.InvalidateCache((int)pAddr >> 2);

            return true;
        }

        public unsafe int TLB_Write_EE(EE.EE cpu, uint memAddr, int regIndex, int bits, bool skipTranslate = false)
        {
            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;
            uint* backing32 = null;

            int ramType = RAM_TYPE_CACHED;

            int ex = Translate(
                memAddr,
                ref vBase,
                ref pAddr,
                ref backing32,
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
                int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, true, 0);
                if (stop != 0) return stop;
                ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
            }
            if (ramType == RAM_TYPE_VU0_CODE || ramType == RAM_TYPE_VU1_CODE)
                return Write_VuCode_EE(cpu, ramType == RAM_TYPE_VU1_CODE, memAddr, pAddr, mem32, regIndex, bits);
            if (ramType == RAM_TYPE_VU0_DATA)
                global::PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe();
            bool isHwWrite = ramType == RAM_TYPE_EE_HW;
            bool isGsWrite = ramType == RAM_TYPE_GS;

            bool invalidateEECache = false;
            bool invalidateIOPCache = false;
            if (backing32 == RAM.EE || backing32 == RAM.EE_EXPANSION_RAM) invalidateEECache = true;
            if (backing32 == RAM.IOP) invalidateIOPCache = true;

            switch (bits)
            {
                case 8:     // SB
                    if (isHwWrite)
                        HW_Write_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 8);
                    else if (isGsWrite)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"HW-GS Write8 needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X2}");
                    else
                    {
                        mem8[pAddr] = (byte)cpu.GPr[regIndex].u32_1;

                        if (invalidateEECache)
                            cpu.InvalidateCache((int)pAddr >> 2, backing32);
                    }

                    break;

                case 16:    // SH
                    if ((memAddr & 1u) != 0) return EXC_AddressError_Store;
                    if (isHwWrite)
                        HW_Write_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 16);
                    else if (isGsWrite)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-HW-GS Write16 needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X4}");
                    else
                    {
                        mem16[pAddr >> 1] = (ushort)cpu.GPr[regIndex].u32_1;

                        if (invalidateEECache)
                            cpu.InvalidateCache((int)pAddr >> 2, backing32);
                    }

                    break;

                case 32:    // SW
                    if ((memAddr & 3u) != 0) return EXC_AddressError_Store;

                    if (isHwWrite)
                    {
                        HW_Write_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 32);
                    }
                    else if (isGsWrite)
                    {
                        global::PX86.PS2Emulator.GS.PS2Vulkan.Write32Static(pAddr, cpu.GPr[regIndex].u32_1);
                    }
                    else
                    {
                        mem32[pAddr >> 2] = cpu.GPr[regIndex].u32_1;

                        if (invalidateEECache)
                            cpu.InvalidateCache((int)pAddr >> 2, backing32);
                    }

                    break;

                case -32:   // SWL
                    {
                        uint reg = cpu.GPr[regIndex].u32_1;
                        uint word = mem32[pAddr >> 2];
                        int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                        uint mask = 0xFFFFFFFFu >> shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-HW Write32L needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X8}");
                        else if (isGsWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-GS Write32L needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X8}");
                        else
                        {
                            mem32[pAddr >> 2] = (word & ~mask) | (reg >> shift);

                            if (invalidateEECache)
                                cpu.InvalidateCache((int)pAddr >> 2, backing32);
                        }

                        break;
                    }

                case -33:   // SWR
                    {
                        uint reg = cpu.GPr[regIndex].u32_1;
                        uint word = mem32[pAddr >> 2];
                        int shift = (int)(pAddr & 3u) * 8;
                        uint mask = 0xFFFFFFFFu << shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-HW Write32R needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X8}");
                        else if (isGsWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-GS Write32R needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u32_1:X8}");
                        else
                        { 
                            mem32[pAddr >> 2] = (word & ~mask) | (reg << shift);

                            if (invalidateEECache)
                                cpu.InvalidateCache((int)pAddr >> 2, backing32);
                        }

                        break;
                    }

                case 64:    // SD
                    if ((memAddr & 7u) != 0) return EXC_AddressError_Store;

                    if (isHwWrite)
                        HW_Write_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 64);
                    else if (isGsWrite)
                        global::PX86.PS2Emulator.GS.PS2Vulkan.Write64Static(pAddr, cpu.GPr[regIndex].u64_1);
                    else
                    {
                        mem64[pAddr >> 3] = cpu.GPr[regIndex].u64_1;

                        if (invalidateEECache)
                        {
                            cpu.InvalidateCache((int)pAddr >> 2, backing32);
                            cpu.InvalidateCache(((int)pAddr >> 2) + 1, backing32);
                        }
                    }

                    break;

                case -64:   // SDL
                    {
                        ulong reg = cpu.GPr[regIndex].u64_1;
                        ulong word = mem64[pAddr >> 3];
                        int shift = (int)((pAddr & 7u) ^ 7u) * 8;
                        ulong mask = ulong.MaxValue >> shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-HW Write64L needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u64_1:X16}");
                        else if (isGsWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-GS Write64L needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u64_1:X16}");
                        else
                        { 
                            mem64[pAddr >> 3] = (word & ~mask) | (reg >> shift);

                            int baseWord = (int)((pAddr & ~7u) >> 2);
                            if (invalidateEECache)
                                cpu.InvalidateCacheRange(baseWord, baseWord + 1, backing32);
                        }

                        break;
                    }

                case -65:   // SDR
                    {
                        ulong reg = cpu.GPr[regIndex].u64_1;
                        ulong word = mem64[pAddr >> 3];
                        int shift = (int)(pAddr & 7u) * 8;
                        ulong mask = ulong.MaxValue << shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-HW Write64R needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u64_1:X16}");
                        else if (isGsWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"EE-GS Write64R needed. Addr:{memAddr:X8}->{cpu.GPr[regIndex].u64_1:X16}");
                        else
                        { 
                            mem64[pAddr >> 3] = (word & ~mask) | (reg << shift);

                            int baseWord = (int)((pAddr & ~7u) >> 2);
                            if (invalidateEECache)
                                cpu.InvalidateCacheRange(baseWord, baseWord + 1, backing32);
                        }

                        break;
                    }

                case 128:   // SQ
                    memAddr &= ~0xFu;
                    pAddr &= ~0xFu;

                    if (isHwWrite)
                        HW_Write_EE(cpu, pAddr, mem8, mem16, mem32, mem64, regIndex, 128);
                    else if (isGsWrite)
                        global::PX86.PS2Emulator.GS.PS2Vulkan.Write128Static(pAddr, cpu.GPr[regIndex].u64_1, cpu.GPr[regIndex].u64_3);
                    else
                    {
                        mem64[pAddr >> 3] = cpu.GPr[regIndex].u64_1;
                        mem64[(pAddr >> 3) + 1] = cpu.GPr[regIndex].u64_3;

                        if (invalidateEECache)
                        {
                            cpu.InvalidateCache((int)pAddr >> 2, backing32);
                            cpu.InvalidateCache(((int)pAddr >> 2) + 1, backing32);
                            cpu.InvalidateCache(((int)pAddr >> 2) + 2, backing32);
                            cpu.InvalidateCache(((int)pAddr >> 2) + 3, backing32);
                        }
                    }

                    break;
            }

            return 0;
        }

        // An EE store into VU micro memory: the word(s) it produces, merged as any store
        // merges, handed to the VIF one MPG payload word at a time (Vif.EeStoreVuCodeWord).
        private unsafe int Write_VuCode_EE(EE.EE cpu, bool vu1, uint memAddr, uint pAddr, uint* mem32, int regIndex, int bits)
        {
            uint w = pAddr >> 2;
            uint reg = cpu.GPr[regIndex].u32_1;
            switch (bits)
            {
                case 8:     // SB
                    {
                        int shift = (int)(pAddr & 3u) * 8;
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, w, (mem32[w] & ~(0xFFu << shift)) | ((reg & 0xFFu) << shift));
                        return 0;
                    }
                case 16:    // SH
                    {
                        if ((memAddr & 1u) != 0) return EXC_AddressError_Store;
                        int shift = (int)(pAddr & 2u) * 8;
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, w, (mem32[w] & ~(0xFFFFu << shift)) | ((reg & 0xFFFFu) << shift));
                        return 0;
                    }
                case 32:    // SW
                    if ((memAddr & 3u) != 0) return EXC_AddressError_Store;
                    global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, w, reg);
                    return 0;
                case -32:   // SWL
                    {
                        int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                        uint mask = 0xFFFFFFFFu >> shift;
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, w, (mem32[w] & ~mask) | (reg >> shift));
                        return 0;
                    }
                case -33:   // SWR
                    {
                        int shift = (int)(pAddr & 3u) * 8;
                        uint mask = 0xFFFFFFFFu << shift;
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, w, (mem32[w] & ~mask) | (reg << shift));
                        return 0;
                    }
                case 64:    // SD
                case -64:   // SDL
                case -65:   // SDR
                    {
                        if (bits == 64 && (memAddr & 7u) != 0) return EXC_AddressError_Store;
                        uint d = (pAddr & ~7u) >> 2;
                        ulong value = cpu.GPr[regIndex].u64_1;
                        if (bits != 64)
                        {
                            ulong word = ((ulong)mem32[d + 1] << 32) | mem32[d];
                            int shift = bits == -64 ? (int)((pAddr & 7u) ^ 7u) * 8 : (int)(pAddr & 7u) * 8;
                            ulong mask = bits == -64 ? ulong.MaxValue >> shift : ulong.MaxValue << shift;
                            value = (word & ~mask) | (bits == -64 ? value >> shift : value << shift);
                        }
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, d, (uint)value);
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, d + 1, (uint)(value >> 32));
                        return 0;
                    }
                case 128:   // SQ
                    {
                        uint q = (pAddr & ~0xFu) >> 2;
                        ulong lo = cpu.GPr[regIndex].u64_1, hi = cpu.GPr[regIndex].u64_3;
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, q, (uint)lo);
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, q + 1, (uint)(lo >> 32));
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, q + 2, (uint)hi);
                        global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(vu1, q + 3, (uint)(hi >> 32));
                        return 0;
                    }
            }
            return 0;
        }

        public unsafe int TLB_Write_COP1(EE.EE cpu, uint memAddr, int regIndex)
        {
            if ((memAddr & 3u) != 0) return EXC_AddressError_Store;

            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;
            uint* backing32 = null;
            int ramType = RAM_TYPE_CACHED;

            int ex = Translate(
                memAddr,
                ref vBase,
                ref pAddr,
                ref backing32,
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
                int bytes = global::PX86.PS2Emulator.Debugger.MemoryWatches.AccessBytes(32);
                int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, true, 0);
                if (stop != 0) return stop;
                ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
            }
            if (ramType == RAM_TYPE_VU0_CODE || ramType == RAM_TYPE_VU1_CODE)
            {
                global::PX86.PS2Emulator.HWController.Vif.EeStoreVuCodeWord(ramType == RAM_TYPE_VU1_CODE, pAddr >> 2, cpu.FPr[regIndex].u32);
                return 0;
            }
            if (ramType == RAM_TYPE_VU0_DATA)
                global::PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe();
            bool isHwWrite = ramType == RAM_TYPE_EE_HW;
            bool isGsWrite = ramType == RAM_TYPE_GS;

            bool invalidateEECache = false;
            bool invalidateIOPCache = false;
            if (backing32 == RAM.EE || backing32 == RAM.EE_EXPANSION_RAM) invalidateEECache = true;
            if (backing32 == RAM.IOP) invalidateIOPCache = true;



            if (isHwWrite)
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"COP1 HW Write64R needed. Addr:{memAddr:X8}->{cpu.FPr[regIndex].u32:X4}");
            else if (isGsWrite)
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"COP1 GS Write64R needed. Addr:{memAddr:X8}->{cpu.FPr[regIndex].u32:X4}");
            else
            {
                mem32[pAddr >> 2] = cpu.FPr[regIndex].u32;

                if (invalidateEECache)
                    cpu.InvalidateCache((int)pAddr >> 2, backing32);
            }
                return 0;
        }

        public unsafe int TLB_Write_IOP(IOP.IOP cpu, uint memAddr, int regIndex, int bits)
        {
            uint vBase = 0;
            uint pAddr = 0;
            ulong* mem64 = null;
            uint* mem32 = null;
            ushort* mem16 = null;
            byte* mem8 = null;
            uint* backing32 = null;
            uint u32;

            int ramType = RAM_TYPE_CACHED;

            if (IsolatedCacheMode)
            {
                return 0;
            }
            else
            {
                int ex = Translate(
                    memAddr,
                    ref vBase,
                    ref pAddr,
                    ref backing32,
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
                    int stop = global::PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref table[memAddr >> 12], pAddr & ~(uint)(bytes - 1), bytes, true, 1);
                    if (stop != 0) return stop;
                    ramType = global::PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref table[memAddr >> 12]);
                }
            }

            bool isHwWrite = ramType == RAM_TYPE_IOP_SIF;
            bool isRgWrite = ramType == RAM_TYPE_IOP_HW;
            bool isSpuWrite = ramType == RAM_TYPE_SPU2;
            bool isCdvdWrite = ramType == RAM_TYPE_CDVD;
            bool isDev9Write = ramType == RAM_TYPE_DEV9;

            bool invalidateEECache = false;
            bool invalidateIOPCache = false;
            if (backing32 == RAM.EE) invalidateEECache = true;
            if (backing32 == RAM.IOP) invalidateIOPCache = true;

            switch (bits)
            {
                case 8:     // SB

                    if (isHwWrite)
                        HW_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8);
                    else if (isSpuWrite)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 8-bit write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                    else if (isCdvdWrite)
                        Cdvd.WriteStatic(pAddr, cpu.GPr[regIndex].u8_1, 0);
                    else if (isDev9Write)
                        Dev9.WriteStatic(pAddr, cpu.GPr[regIndex].u8_1, 0);
                    else if (isRgWrite)
                        HW_Regs_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 8);
                    else
                    {
                        mem8[pAddr] = (byte)cpu.GPr[regIndex].u8_1;
                        if (invalidateIOPCache)
                            cpu.InvalidateICacheWrite((int)pAddr >> 2, RAM.IOP);
                    }

                    break;

                case 16:    // SH
                    if ((memAddr & 1u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_Store; }

                    if (isHwWrite)
                        HW_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16);
                    else if (isRgWrite)
                        HW_Regs_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 16);
                    else if (isSpuWrite)
                        SPU2.WriteStatic(pAddr, cpu.GPr[regIndex].u16_1);
                    else if (isCdvdWrite)
                        Cdvd.WriteStatic(pAddr, cpu.GPr[regIndex].u16_1, 1);
                    else if (isDev9Write)
                        Dev9.WriteStatic(pAddr, cpu.GPr[regIndex].u16_1, 1);
                    else
                    { 
                        mem16[pAddr >> 1] = cpu.GPr[regIndex].u16_1;
                        if (invalidateIOPCache)
                            cpu.InvalidateICacheWrite((int)pAddr >> 2, RAM.IOP);
                    }

                    break;

                case 32:    // SW
                    if ((memAddr & 3u) != 0) { cpu.CPr[8] = memAddr; return EXC_AddressError_Store; }

                    if (isHwWrite)
                        HW_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32);
                    else if (isRgWrite)
                        HW_Regs_Write_IOP(cpu, pAddr, mem8, mem16, mem32, regIndex, 32);
                    else if (isSpuWrite)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                    else if (isCdvdWrite)
                        Cdvd.WriteStatic(pAddr, cpu.GPr[regIndex].u32, 2);
                    else if (isDev9Write)
                        Dev9.WriteStatic(pAddr, cpu.GPr[regIndex].u32, 2);
                    else
                    { 
                        mem32[pAddr >> 2] = cpu.GPr[regIndex].u32;
                        if (invalidateIOPCache)
                            cpu.InvalidateICacheWrite((int)pAddr >> 2, RAM.IOP);
                    }


                    break;

                case -32:   // SWL
                    {
                        uint reg = cpu.GPr[regIndex].u32;
                        uint word = isDev9Write ? Dev9.ReadStatic(pAddr & ~3u, 2) : mem32[pAddr >> 2];
                        int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                        uint mask = 0xFFFFFFFFu >> shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW 32-bit L write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isRgWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW Reg 32-bit L write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isSpuWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit L write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isCdvdWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP Cdvd 32-bit L write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isDev9Write)
                            Dev9.WriteStatic(pAddr & ~3u, (word & ~mask) | (reg >> shift), 2);
                        else
                        { 
                            mem32[pAddr >> 2] = (word & ~mask) | (reg >> shift);
                            if (invalidateIOPCache)
                                cpu.InvalidateICacheWrite((int)pAddr >> 2, RAM.IOP);
                        }

                        break;
                    }

                case -33:   // SWR
                    {
                        uint reg = cpu.GPr[regIndex].u32;
                        uint word = isDev9Write ? Dev9.ReadStatic(pAddr & ~3u, 2) : mem32[pAddr >> 2];
                        int shift = (int)(pAddr & 3u) * 8;
                        uint mask = 0xFFFFFFFFu << shift;

                        if (isHwWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW 32-bit R write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isRgWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP HW Reg 32-bit R write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isSpuWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP SPU2 32-bit R write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isCdvdWrite)
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP Cdvd 32-bit R write. Addr:{memAddr:X8} val:{cpu.GPr[regIndex].u32}");
                        else if (isDev9Write)
                            Dev9.WriteStatic(pAddr & ~3u, (word & ~mask) | (reg << shift), 2);
                        else
                        { 
                            mem32[pAddr >> 2] = (word & ~mask) | (reg << shift);
                            if (invalidateIOPCache)
                                cpu.InvalidateICacheWrite((int)pAddr >> 2, RAM.IOP);
                        }

                        break;
                    }
            }

            return 0;
        }


    }
}
