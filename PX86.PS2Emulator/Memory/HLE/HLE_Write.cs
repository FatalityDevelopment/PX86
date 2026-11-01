using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace PX86.PS2Emulator.Memory.HLE
{
    public unsafe static partial class HLE_Ram
    {

        public static unsafe int EE_Write(EE.EE cpu, uint memAddr, int regIndex, int bits)
        {
            int rt;

            uint pAddr = memAddr & 0xFFFF;
            switch(pAddr)
            {
                case 0x0014: // PrintString
                    rt = Write(cpu, memAddr, regIndex, bits);
                    if (rt < 0) return rt;

                    HLE_Ram.PrintString();
                    return 0;

                default:
                    return Write(cpu, memAddr, regIndex, bits);
            }
        }

        public static unsafe void COP1_Write(EE.EE cpu, uint memAddr, int regIndex, int bits)
        {

        }

        public static unsafe int IOP_Write(IOP.IOP cpu, uint memAddr, int regIndex, int bits)
        {
            int rt;

            uint pAddr = memAddr & 0xFFFF;
            switch (pAddr)
            {
                case 0x0014: // PrintString
                    rt = Write(cpu, memAddr, regIndex, bits);
                    if (rt < 0) return rt;

                    HLE_Ram.PrintString();
                    return 0;

                default:
                    return Write(cpu, memAddr, regIndex, bits);
            }
        }

        private static int Write(EE.EE cpu, uint memAddr, int regIndex, int bits)
        {
            uint pAddr = memAddr & 0xFFFF;

            fixed (uint* ptr = RAM.HLE_RAM)
            {
                byte* mem8 = (byte*)ptr;
                ushort* mem16 = (ushort*)ptr;
                uint* mem32 = (uint*)ptr;
                ulong* mem64 = (ulong*)ptr;

                switch (bits)
                {
                    case 8:     // SB
                        mem8[pAddr] = (byte)cpu.GPr[regIndex].u32_1;
                        break;

                    case 16:    // SH
                        if ((memAddr & 1u) != 0) return EE.EE.EXC_AddressError_Store;
                        mem16[pAddr >> 1] = (ushort)cpu.GPr[regIndex].u32_1;
                        break;

                    case 32:    // SW
                        if ((memAddr & 3u) != 0) return EE.EE.EXC_AddressError_Store;

                        mem32[pAddr >> 2] = cpu.GPr[regIndex].u32_1;
                        break;

                    case -32:   // SWL
                        {
                            uint reg = cpu.GPr[regIndex].u32_1;
                            uint word = mem32[pAddr >> 2];
                            int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                            uint mask = 0xFFFFFFFFu >> shift;

                            mem32[pAddr >> 2] = (word & ~mask) | (reg >> shift);
                            break;
                        }

                    case -33:   // SWR
                        {
                            uint reg = cpu.GPr[regIndex].u32_1;
                            uint word = mem32[pAddr >> 2];
                            int shift = (int)(pAddr & 3u) * 8;
                            uint mask = 0xFFFFFFFFu << shift;

                            mem32[pAddr >> 2] = (word & ~mask) | (reg << shift);
                            break;
                        }

                    case 64:    // SD
                        if ((memAddr & 7u) != 0) return EE.EE.EXC_AddressError_Store;

                        mem64[pAddr >> 3] = cpu.GPr[regIndex].u64_1;
                        break;

                    case -64:   // SDL
                        {
                            ulong reg = cpu.GPr[regIndex].u64_1;
                            ulong word = mem64[pAddr >> 3];
                            int shift = (int)((pAddr & 7u) ^ 7u) * 8;
                            ulong mask = ulong.MaxValue >> shift;

                            mem64[pAddr >> 3] = (word & ~mask) | (reg >> shift);
                            break;
                        }

                    case -65:   // SDR
                        {
                            ulong reg = cpu.GPr[regIndex].u64_1;
                            ulong word = mem64[pAddr >> 3];
                            int shift = (int)(pAddr & 7u) * 8;
                            ulong mask = ulong.MaxValue << shift;

                            mem64[pAddr >> 3] = (word & ~mask) | (reg << shift);
                            break;
                        }

                    case 128:   // SQ
                        memAddr &= ~0xFu;
                        pAddr &= ~0xFu;

                        mem64[pAddr >> 3] = cpu.GPr[regIndex].u64_1;
                        mem64[(pAddr >> 3) + 1] = cpu.GPr[regIndex].u64_3;
                        break;
                }
            }

            return 0;
        }
        private static int Write(IOP.IOP cpu, uint memAddr, int regIndex, int bits)
        {
            uint pAddr = memAddr & 0xFFFF;

            fixed (uint* ptr = RAM.HLE_RAM)
            {
                byte* mem8 = (byte*)ptr;
                ushort* mem16 = (ushort*)ptr;
                uint* mem32 = (uint*)ptr;
                ulong* mem64 = (ulong*)ptr;

                switch (bits)
                {
                    case 8:     // SB
                        mem8[pAddr] = (byte)cpu.GPr[regIndex].u8_1;
                        break;

                    case 16:    // SH
                        if ((memAddr & 1u) != 0) { cpu.CPr[8] = memAddr; return IOP.IOP.EXC_AddrError_Store; }

                        mem16[pAddr >> 1] = cpu.GPr[regIndex].u16_1;
                        break;

                    case 32:    // SW
                        if ((memAddr & 3u) != 0) { cpu.CPr[8] = memAddr; return IOP.IOP.EXC_AddrError_Store; }

                        mem32[pAddr >> 2] = cpu.GPr[regIndex].u32;
                        break;

                    case -32:   // SWL
                        {
                            uint reg = cpu.GPr[regIndex].u32;
                            uint word = mem32[pAddr >> 2];
                            int shift = (int)((pAddr & 3u) ^ 3u) * 8;
                            uint mask = 0xFFFFFFFFu >> shift;

                            mem32[pAddr >> 2] = (word & ~mask) | (reg >> shift);
                            break;
                        }

                    case -33:   // SWR
                        {
                            uint reg = cpu.GPr[regIndex].u32;
                            uint word = mem32[pAddr >> 2];
                            int shift = (int)(pAddr & 3u) * 8;
                            uint mask = 0xFFFFFFFFu << shift;

                            mem32[pAddr >> 2] = (word & ~mask) | (reg << shift);
                            break;
                        }
                }
            }

            return 0;
        }
    }
}
