using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public unsafe partial class TLB
    {
        // ==============================================================================
        //  Hardware reads. One entry point per processor view:
        //
        //    HW_Read_EE        the EE's 0x10000000 register space, every width
        //    HW_Read_COP1      the FPU's view of that same space
        //    HW_Read_IOP       the IOP's SBUS/SIF mirror window
        //    HW_Regs_Read_IOP  the IOP's own 0x1F801000 register space
        //
        //  Each one takes the width and the signedness and does the whole job. The
        //  translation already produced mem8/mem16/mem32/mem64 for the region, so a
        //  register that is plain storage is read at its natural width straight off the
        //  pointer -- no reading a word and cutting a lane out of it, and no bouncing
        //  through a scratch GPR to reach a narrower reader.
        //
        //  A lane is only ever cut when a DEVICE produced the value, because a device
        //  hands over a whole 32-bit register and the sub-word view has to come from it.
        // ==============================================================================

        public void HW_Read_EE(EE.EE cpu, uint pAddr, byte* mem8, ushort* mem16, uint* mem32,
            ulong* mem64, int regIndex, int bits, bool signed)
        {
            uint loAddr = pAddr & 0xFFFFu;

            // ------------------------------------------------------------------
            //  Quadword: the devices that hand over a whole 128-bit register.
            // ------------------------------------------------------------------
            if (bits == 128)
            {
                switch (loAddr)
                {
                    case 0x4000: // VIF0 FIFO is write-only for 128-bit EE reads.
                        cpu.GPr[regIndex].u64_1 = 0;
                        cpu.GPr[regIndex].u64_3 = 0;
                        return;

                    case 0x5000: // VIF1 FIFO read side, used for GS local->host downloads.
                        Vif.Read128(loAddr, out ulong vifLo, out ulong vifHi);
                        cpu.GPr[regIndex].u64_1 = vifLo;
                        cpu.GPr[regIndex].u64_3 = vifHi;
                        return;

                    case 0x7000: // IPU Out FIFO -- LQ drains one decoded output quadword.
                        HWController.IPU.ReadOutput128Static(out ulong ipuLo, out ulong ipuHi);
                        cpu.GPr[regIndex].u64_1 = ipuLo;
                        cpu.GPr[regIndex].u64_3 = ipuHi;
                        return;

                    default:
                        Vif.FlushMirrorAt(loAddr);
                        Gif.FlushMirrorAt(loAddr);
                        cpu.GPr[regIndex].u64_1 = mem64[loAddr >> 3];
                        cpu.GPr[regIndex].u64_3 = mem64[(loAddr >> 3) + 1];
                        return;
                }
            }

            // ------------------------------------------------------------------
            //  Doubleword: IPU's registers are 64 bits wide in hardware and must be
            //  read whole. TOP's bit 63 is the flag FMV libraries poll to refill their
            //  bitstream cache at slice boundaries, so it cannot come from two
            //  independent 32-bit reads.
            // ------------------------------------------------------------------
            if (bits == 64)
            {
                switch (loAddr)
                {
                    case 0x2000: // IPU_CMD  (low = DATA/window, bit 63 = BUSY)
                    case 0x2010: // IPU_CTRL
                    case 0x2020: // IPU_BP
                    case 0x2030: // IPU_TOP  (low = window, bit 63 = "<32 bits left")
                    case 0x7000: // IPU Out FIFO -- drains the low 64 bits of output
                        cpu.GPr[regIndex].u64_1 = HWController.IPU.Read64Static(loAddr);
                        return;
                }
            }

            // ------------------------------------------------------------------
            //  Everything else resolves one 32-bit hardware word at a time: two of
            //  them for LD, one for LB/LH/LW.
            // ------------------------------------------------------------------
            int words = bits == 64 ? 2 : 1;
            ulong assembled = 0;
            uint word = 0;
            bool device = false;
            bool known = true;

            for (int w = 0; w < words; w++)
            {
                uint wordAddr = (loAddr & ~3u) + ((uint)w << 2);

                device = false;
                known = true;

                switch (wordAddr)
                {
                    // ====================================================
                    // EE Timers
                    // ====================================================
                    case 0x0000:
                    case 0x0010:
                    case 0x0020:
                    case 0x0030:
                    case 0x0800:
                    case 0x0810:
                    case 0x0820:
                    case 0x0830:
                    case 0x1000:
                    case 0x1010:
                    case 0x1020:
                    case 0x1030:
                    case 0x1800:
                    case 0x1810:
                    case 0x1820:
                    case 0x1830:
                        word = EETimers.Read32(wordAddr);
                        device = true;
                        break;

                    case 0x2000: // IPU_CMD
                    case 0x2004: // IPU_CMD.BUSY
                    case 0x2010: // IPU_CTRL / IPU_STAT
                    case 0x2020: // IPU_BP (bit position)
                    case 0x2030: // IPU_TOP
                    case 0x2034: // IPU_TOP.BUSY
                    case 0x7000: // IPU Out FIFO (read side)
                        word = HWController.IPU.Read32Static(wordAddr);
                        device = true;
                        break;

                    case 0x7010: // IPU In FIFO (write side) -- reads fall back to storage
                        break;

                    // ====================================================
                    // GIF
                    // ====================================================
                    case 0x3000:
                    case 0x3010:
                    case 0x3020:
                    case 0x3040:
                    case 0x3050:
                    case 0x3060:
                    case 0x3070:
                    case 0x3080:
                    case 0x3090:
                    case 0x30A0:
                    case 0x6000:
                        word = Gif.Read32(wordAddr);
                        device = true;
                        break;

                    // ====================================================
                    // VIF0 / VIF1 registers and FIFOs
                    // ====================================================
                    case >= 0x3800 and <= 0x3970 when (wordAddr & 0xFu) == 0:
                    case >= 0x3C00 and <= 0x3D70 when (wordAddr & 0xFu) == 0:
                    case 0x4000: // VIF0 FIFO
                    case 0x5000: // VIF1 FIFO
                        word = Vif.Read32(wordAddr);
                        device = true;
                        break;

                    // ====================================================
                    // EE DMA channel registers
                    // ====================================================
                    case 0x8000:
                    case 0x8010:
                    case 0x8020:
                    case 0x8030:
                    case 0x8040:
                    case 0x8050:
                    case 0x8080:
                    case 0x9000:
                    case 0x9010:
                    case 0x9020:
                    case 0x9030:
                    case 0x9040:
                    case 0x9050:
                    case 0x9080:
                    case 0xA000:
                    case 0xA010:
                    case 0xA020:
                    case 0xA030:
                    case 0xA040:
                    case 0xA050:
                    case 0xA080:
                    case 0xB000:
                    case 0xB010:
                    case 0xB020:
                    case 0xB030:
                    case 0xB040:
                    case 0xB050:
                    case 0xB080:
                    case 0xB400:
                    case 0xB410:
                    case 0xB420:
                    case 0xB430:
                    case 0xB440:
                    case 0xB450:
                    case 0xB480:
                    case 0xC000:
                    case 0xC010:
                    case 0xC020:
                    case 0xC030:
                    case 0xC040:
                    case 0xC050:
                    case 0xC080:
                    case 0xC400:
                    case 0xC410:
                    case 0xC420:
                    case 0xC430:
                    case 0xC440:
                    case 0xC450:
                    case 0xC480:
                    case 0xC800:
                    case 0xC810:
                    case 0xC820:
                    case 0xC830:
                    case 0xC840:
                    case 0xC850:
                    case 0xC880:
                    case 0xD000:
                    case 0xD010:
                    case 0xD020:
                    case 0xD030:
                    case 0xD040:
                    case 0xD050:
                    case 0xD080:
                    case 0xD400:
                    case 0xD410:
                    case 0xD420:
                    case 0xD430:
                    case 0xD440:
                    case 0xD450:
                    case 0xD480:
                        break;

                    // ====================================================
                    // EE DMAC global
                    // ====================================================
                    case 0xE000: // D_CTRL
                    case 0xE010: // D_STAT
                    case 0xE020: // D_PCR
                    case 0xE030: // D_SQWC
                    case 0xE040: // D_RBSR
                    case 0xE050: // D_RBOR
                    case 0xE060: // D_STADR
                    case 0xE100: // fake/stat mirror if you use it
                        break;

                    // ====================================================
                    // EE INTC -- only fifteen sources exist
                    // ====================================================
                    case 0xF000: // INTC_STAT
                    case 0xF010: // INTC_MASK
                        word = mem32[wordAddr >> 2] & 0x00007FFFu;
                        device = true;
                        break;

                    // ====================================================
                    // SBUS / SIF / F-region
                    // ====================================================
                    case 0xF100:
                    case 0xF120:
                    case 0xF140:
                    case 0xF150:
                        break;

                    case 0xF200: // SIF_MSCOM
                    case 0xF210: // SIF_SMCOM
                    case 0xF220: // SIF_MSFLG
                    case 0xF230: // SIF_SMFLG
                    case 0xF240: // SIF_CTRL / SBUS_F240
                    case 0xF260:
                        word = Sif.ReadEeRegister32(wordAddr);
                        device = true;
                        break;

                    // ====================================================
                    // MCH / RDRAM controller
                    // ====================================================
                    case 0xF420:
                        break;

                    case 0xF130:
                    case 0xF400:
                    case 0xF410:
                    case 0xF430: // MCH_RICM
                        word = 0;
                        device = true;
                        break;

                    case 0xF440: // MCH_DRD
                        {
                            uint ricm = mem32[0xF430 >> 2];
                            uint cmd = (ricm >> 16) & 0xFFF;
                            uint sbc = (ricm >> 6) & 0xF;
                            uint ret = 0;

                            if (sbc == 0)
                            {
                                switch (cmd)
                                {
                                    case 0x21: // INIT
                                        if (Dram.RDRAM_SDevID < Dram.RDRAM_Devices)
                                        {
                                            Dram.RDRAM_SDevID++;
                                            ret = 0x1F;
                                        }
                                        else
                                        {
                                            ret = 0;
                                        }
                                        break;
                                    case 0x23: // CNFGA
                                        ret = 0x0D0D;
                                        break;
                                    case 0x24: // CNFGB
                                        ret = 0x0090;
                                        break;
                                    case 0x40: // DEVID
                                        ret = ricm & 0x1F;
                                        break;
                                }
                            }

                            word = ret;
                            device = true;
                            break;
                        }

                    case 0xF450:
                    case 0xF460:
                    case 0xF480:
                    case 0xF490:
                        break;

                    // ====================================================
                    // DMAC enable / suspend area
                    // ====================================================
                    case 0xF500:
                    case 0xF510:
                        break;

                    case 0xF520: // DMAC_ENABLE
                        word = Dmac.ReadEnable();
                        device = true;
                        break;

                    case 0xF590: // DMAC_ENABLEW is write-only
                        word = 0;
                        device = true;
                        break;

                    default:
                        known = false;
                        break;
                }

                if (!device)
                    word = mem32[wordAddr >> 2];


                assembled |= (ulong)word << (w << 5);
            }

            if (bits == 64)
            {
                cpu.GPr[regIndex].u64_1 = assembled;
                return;
            }

            // A register nobody claims is worth saying out loud once, on the signed
            // word read -- the same place it has always been reported.
            if (!known && signed && bits == 32)
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"UNHANDLED EE HW Read32s from {loAddr:X4} = {word:X8}");

            switch (bits)
            {
                case 8:
                    {
                        byte value = device ? (byte)(word >> (int)((loAddr & 3u) * 8u)) : mem8[loAddr];
                        if (signed)
                            cpu.GPr[regIndex].s64_1 = (sbyte)value;
                        else
                            cpu.GPr[regIndex].u64_1 = value;
                        return;
                    }

                case 16:
                    {
                        ushort value = device ? (ushort)(word >> (int)((loAddr & 2u) * 8u)) : mem16[loAddr >> 1];
                        if (signed)
                            cpu.GPr[regIndex].s64_1 = (short)value;
                        else
                            cpu.GPr[regIndex].u64_1 = value;
                        return;
                    }

                default:
                    if (signed)
                        cpu.GPr[regIndex].s64_1 = (int)word;
                    else
                        cpu.GPr[regIndex].u64_1 = word;
                    return;
            }
        }

        // ==============================================================================
        //  The FPU's view of the EE hardware space.
        //
        //  LWC1 from a hardware address reads the register file as plain storage -- it
        //  does not go to the devices for a live value. That is what this path has
        //  always done, in both the interpreter and the recompiler, and it is kept
        //  deliberately: routing it through HW_Read_EE's device switch would start
        //  draining FIFOs and recomputing IPU state on an FPU load.
        // ==============================================================================
        public void HW_Read_COP1(EE.EE cpu, uint pAddr, uint* mem32, int regIndex)
        {
            cpu.FPr[regIndex].u32 = mem32[pAddr >> 2];
        }

        // ==============================================================================
        //  The IOP's SBUS/SIF mirror window.
        //
        //  The six SBUS registers are live; everything else in the window is storage.
        // ==============================================================================
        public void HW_Read_IOP(IOP.IOP cpu, uint pAddr, byte* mem8, ushort* mem16, uint* mem32,
            int regIndex, int bits, bool signed)
        {
            switch (bits)
            {
                case 8:
                    {
                        byte value;
                        switch (pAddr & ~3u)
                        {
                            case 0x0000u:
                            case 0x0010u:
                            case 0x0020u:
                            case 0x0030u:
                            case 0x0040u:
                            case 0x0060u:
                                value = (byte)(Sif.ReadIopSbus32(pAddr & ~3u) >> (int)((pAddr & 3u) * 8u));
                                break;

                            default:
                                value = mem8[pAddr];
                                break;
                        }

                        cpu.GPr[regIndex].s32 = signed ? (sbyte)value : value;
                        return;
                    }

                case 16:
                    {
                        // Note: this has always zero-extended, for LH as well as LHU.
                        ushort value;
                        switch (pAddr & ~3u)
                        {
                            case 0x0000u:
                            case 0x0010u:
                            case 0x0020u:
                            case 0x0030u:
                            case 0x0040u:
                            case 0x0060u:
                                value = Sif.ReadIopSbus16(pAddr);
                                break;

                            default:
                                value = mem16[pAddr >> 1];
                                break;
                        }

                        cpu.GPr[regIndex].s32 = value;
                        return;
                    }

                default:
                    switch (pAddr & ~3u)
                    {
                        case 0x0000u:
                        case 0x0010u:
                        case 0x0020u:
                        case 0x0030u:
                        case 0x0040u:
                        case 0x0060u:
                            cpu.GPr[regIndex].u32 = Sif.ReadIopSbus32(pAddr);
                            return;

                        default:
                            cpu.GPr[regIndex].u32 = mem32[pAddr >> 2];
                            return;
                    }
            }
        }

        // ==============================================================================
        //  The IOP's own hardware register space.
        //
        //  Only the devices listed here produce a value; every other register in the
        //  window is storage and is read at its natural width straight off the pointer.
        //  The old byte/halfword readers re-derived those from the containing word --
        //  the same bytes, reached the long way round.
        // ==============================================================================
        public void HW_Regs_Read_IOP(IOP.IOP cpu, uint pAddr, byte* mem8, ushort* mem16,
            uint* mem32, int regIndex, int bits, bool signed)
        {
            // Dev9/IOPTimers/Sio2 all take the same width code the rest of the emulator
            // uses: 0 = byte, 1 = halfword, 2 = word.
            int widthCode = bits == 8 ? 0 : bits == 16 ? 1 : 2;
            uint value;

            switch (pAddr)
            {
                case >= 0x0200 and <= 0x0280: // SIO2 alias (low mirror)
                case >= 0x7200 and <= 0x7280: // SIO2 alias (high mirror)
                    {
                        uint sio2Addr = pAddr >= 0x0200u && pAddr <= 0x0280u
                            ? 0x7200u + (pAddr - 0x0200u)
                            : pAddr;
                        value = bits == 8 ? Sio2.Read8(sio2Addr)
                              : bits == 16 ? Sio2.Read16(sio2Addr)
                              : Sio2.Read32(sio2Addr);
                        break;
                    }

                case >= 0x0600 and <= 0x068F: // OHCI
                    value = bits == 8 ? Ohci.Read8(pAddr)
                          : bits == 16 ? Ohci.Read16(pAddr)
                          : Ohci.Read32(pAddr);
                    break;

                // I_CTRL is only live on a word read; narrower reads are backing storage.
                case 0x0078 when bits == 32:
                    value = IOP_Intc.Read32(0x78);
                    break;

                case >= 0x00F4 and <= 0x00F7: // DICR
                    value = bits == 8 ? Dmac_IOP.ReadRegister8(Dmac_IOP.DICR, pAddr)
                          : bits == 16 ? Dmac_IOP.ReadRegister16(Dmac_IOP.DICR, pAddr)
                          : Dmac_IOP.ReadRegister(Dmac_IOP.DICR);
                    break;

                case >= 0x0574 and <= 0x0577: // DICR2
                    value = bits == 8 ? Dmac_IOP.ReadRegister8(Dmac_IOP.DICR2, pAddr)
                          : bits == 16 ? Dmac_IOP.ReadRegister16(Dmac_IOP.DICR2, pAddr)
                          : Dmac_IOP.ReadRegister(Dmac_IOP.DICR2);
                    break;

                case >= 0x0578 and <= 0x057B: // DMACEN
                    value = bits == 8 ? Dmac_IOP.ReadRegister8(Dmac_IOP.DMACEN, pAddr)
                          : bits == 16 ? Dmac_IOP.ReadRegister16(Dmac_IOP.DMACEN, pAddr)
                          : Dmac_IOP.ReadDmacEnable();
                    break;

                case >= 0x057C and <= 0x057F: // DMACINTEN
                    value = bits == 8 ? Dmac_IOP.ReadRegister8(Dmac_IOP.DMACINTEN, pAddr)
                          : bits == 16 ? Dmac_IOP.ReadRegister16(Dmac_IOP.DMACINTEN, pAddr)
                          : Dmac_IOP.ReadDmacInten();
                    break;

                case 0x0100: case 0x0104: case 0x0108:
                case 0x0110: case 0x0114: case 0x0118:
                case 0x0120: case 0x0124: case 0x0128:
                case 0x0480: case 0x0484: case 0x0488:
                case 0x0490: case 0x0494: case 0x0498:
                case 0x04A0: case 0x04A4: case 0x04A8:
                    value = IOPTimers.ReadStatic(pAddr, widthCode);
                    break;

                case 0x046E:
                case >= 0x7000 and <= 0x90FF: // DEV9 window (SIO2 sub-range is claimed above)
                    value = Dev9.ReadStatic(pAddr, widthCode);
                    break;

                default:
                    switch (bits)
                    {
                        case 8:
                            byte b = mem8[pAddr];
                            cpu.GPr[regIndex].s32 = signed ? (sbyte)b : b;
                            return;

                        case 16:
                            ushort h = mem16[pAddr >> 1];
                            cpu.GPr[regIndex].s32 = signed ? (short)h : h;
                            return;

                        default:
                            cpu.GPr[regIndex].u32 = mem32[pAddr >> 2];
                            return;
                    }
            }

            switch (bits)
            {
                case 8:
                    byte b = (byte)value;
                    cpu.GPr[regIndex].s32 = signed ? (sbyte)b : b;
                    return;

                case 16:
                    ushort h = (ushort)value;
                    cpu.GPr[regIndex].s32 = signed ? (short)h : h;
                    return;

                default:
                    cpu.GPr[regIndex].u32 = value;
                    return;
            }
        }

        private static uint CanonicalIopSio2Address(uint pAddr)
        {
            if (pAddr >= 0x0200u && pAddr <= 0x0280u)
                return 0x7200u + (pAddr - 0x0200u);

            return pAddr;
        }
    }
}
