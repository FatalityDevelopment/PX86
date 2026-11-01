using PX86;
using PX86.PS2Emulator.HWController;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public unsafe partial class TLB
    {

        // ==============================================================================
        //  Hardware writes. One entry point per processor view, the same shape as the
        //  reads: the width says what to do, and the pointers the translation already
        //  produced are what plain storage is written through.
        //
        //  A partial store to a DEVICE register still arrives as a full 32-bit register
        //  write, because that is the only width a device accepts, so the lanes the
        //  store did not touch are merged in from the register's current contents. What
        //  is gone is the round trip that used to do it -- the merged word was parked in
        //  GPR k1 so the 32-bit writer could be re-entered through the register file,
        //  and the 64-bit path did the same thing twice.
        // ==============================================================================
        public unsafe void HW_Write_EE(EE.EE cpu, uint pAddr, byte* mem8, ushort* mem16, uint* mem32, ulong* mem64, int regIndex, int bits)
        {
            uint loAddr = pAddr & 0xFFFFu;

            // ------------------------------------------------------------------
            //  Quadword: the FIFOs take the whole thing.
            // ------------------------------------------------------------------
            if (bits == 128)
            {
                ulong lo = cpu.GPr[regIndex].u64_1;
                ulong hi = cpu.GPr[regIndex].u64_3;

                switch (loAddr)
                {
                    case 0x4000: // VIF0 FIFO
                    case 0x5000: // VIF1 FIFO
                        Vif.Write128(loAddr, lo, hi);
                        return;

                    case 0x6000: // GIF FIFO
                        Gif.Write128(loAddr, lo, hi);
                        return;

                    case 0x7010: // IPU FIFO/table
                        IPU.Write128(loAddr, lo, hi);
                        return;

                    default:
                        mem64[loAddr >> 3] = lo;
                        mem64[(loAddr >> 3) + 1] = hi;
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"UNHANDLED HW WRITE 128: {loAddr:X4} <= {hi:X16}{lo:X16}");
                        return;
                }
            }

            // ------------------------------------------------------------------
            //  Doubleword: the FIFOs take it whole; everything else is two adjacent
            //  32-bit registers and goes round the word loop twice.
            // ------------------------------------------------------------------
            if (bits == 64)
            {
                ulong value = cpu.GPr[regIndex].u64_1;

                switch (loAddr)
                {
                    case 0x4000: // VIF0 FIFO
                    case 0x5000: // VIF1 FIFO
                        Vif.Write64(loAddr, value);
                        return;

                    case 0x6000: // GIF FIFO
                        Gif.Write64(loAddr, value);
                        return;

                    case 0x7010: // IPU FIFO/table
                        IPU.Write64(loAddr, value);
                        return;
                }
            }

            // ------------------------------------------------------------------
            //  Byte and halfword stores that must NOT be merged.
            //
            //  INTC_STAT and D_STAT are write-1-to-clear. Filling the untouched lanes
            //  from the register's live contents would turn "this byte was not written"
            //  into "clear whatever is pending in this byte", because a live pending bit
            //  reads back as 1 and would be echoed into the replayed word. Zero-pad the
            //  untouched lanes instead, so a real "no clear requested here" reaches the
            //  handler. D_STAT's upper half is also write-1-to-toggle, which is
            //  self-cancelling for an untouched lane and needs nothing extra.
            // ------------------------------------------------------------------
            if (bits < 32)
            {
                uint aligned = loAddr & ~3u;
                int laneShift = (int)((loAddr & 3u) * 8u);
                uint laneMask = (bits == 8 ? 0xFFu : 0xFFFFu) << laneShift;
                uint lane = (bits == 8 ? cpu.GPr[regIndex].u8_1 : cpu.GPr[regIndex].u16_1);

                if (bits == 8 && loAddr == 0xF180)
                {
                    Dram.WriteConsoleFifoF180(cpu.GPr[regIndex].u8_1);
                    return;
                }

                if (aligned == 0xF000 || aligned == 0xE010)
                {
                    uint scoped = (lane << laneShift) & laneMask;

                    if (aligned == 0xF000)
                    {

                        mem32[aligned >> 2] &= ~scoped;
                        Intc.CheckInterrupt();

                    }
                    else
                    {
                        Dmac.WriteStat(scoped);
                    }

                    return;
                }
            }

            // ------------------------------------------------------------------
            //  One 32-bit hardware register at a time: two of them for SD, one for
            //  SB/SH/SW. A narrower store carries the lanes it did not touch forward
            //  from the register itself.
            // ------------------------------------------------------------------
            int words = bits == 64 ? 2 : 1;

            for (int w = 0; w < words; w++)
            {
                uint wordAddr = (loAddr & ~3u) + ((uint)w << 2);
                uint u32;

                if (bits == 64)
                {
                    ulong value = cpu.GPr[regIndex].u64_1;
                    u32 = w == 0 ? (uint)value : (uint)(value >> 32);
                }
                else if (bits == 32)
                {
                    u32 = cpu.GPr[regIndex].u32_1;
                }
                else
                {
                    int laneShift = (int)((loAddr & 3u) * 8u);
                    uint laneMask = (bits == 8 ? 0xFFu : 0xFFFFu) << laneShift;
                    uint lane = (bits == 8 ? cpu.GPr[regIndex].u8_1 : cpu.GPr[regIndex].u16_1);
                    u32 = (mem32[wordAddr >> 2] & ~laneMask) | ((lane << laneShift) & laneMask);
                }

                switch (wordAddr)
                {
                    case 0x0000:
                    case 0x0010:
                    case 0x0020:
                    case 0x0030: // Timer0 COUNT/MODE/COMP/HOLD
                    case 0x0800:
                    case 0x0810:
                    case 0x0820:
                    case 0x0830: // Timer1
                    case 0x1000:
                    case 0x1010:
                    case 0x1020:
                    case 0x1030: // Timer2
                    case 0x1800:
                    case 0x1810:
                    case 0x1820:
                    case 0x1830: // Timer3
                        EETimers.Write32(wordAddr, u32);
                        break;

                    case 0x2000: // IPU_CMD
                    case 0x2010: // IPU_CTRL / STATUS
                    case 0x7010: // IPU FIFO/table
                        IPU.Write32Static(wordAddr, u32);
                        break;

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
                        Gif.Write32(wordAddr, u32);
                        break;

                    // VIF0 registers / FIFO
                    case 0x3800:
                    case 0x3810:
                    case 0x3820:
                    case 0x3830:
                    case 0x3840:
                    case 0x3850:
                    case 0x3860:
                    case 0x3870:
                    case 0x3880:
                    case 0x3890:
                    case 0x38A0:
                    case 0x38B0:
                    case 0x38C0:
                    case 0x38D0:
                    case >= 0x3900 and <= 0x3970 when (wordAddr & 0xFu) == 0:
                    case 0x4000: // VIF0 FIFO
                        Vif.Write32(wordAddr, u32);
                        break;

                    // VIF1 registers / FIFO
                    case 0x3C00:
                    case 0x3C10:
                    case 0x3C20:
                    case 0x3C30:
                    case 0x3C40:
                    case 0x3C50:
                    case 0x3C60:
                    case 0x3C70:
                    case 0x3C80:
                    case 0x3C90:
                    case 0x3CA0:
                    case 0x3CB0:
                    case 0x3CC0:
                    case 0x3CD0:
                    case 0x3CE0:
                    case >= 0x3D00 and <= 0x3D70 when (wordAddr & 0xFu) == 0:
                    case 0x5000: // VIF1 FIFO
                        Vif.Write32(wordAddr, u32);
                        break;

                    // DMA channel fields, non-CHCR stores
                    case 0x8010:
                    case 0x9010:
                    case 0xA010:
                    case 0xB010:
                    case 0xB410:
                    case 0xC010:
                    case 0xC410:
                    case 0xC810:
                    case 0xD010:
                    case 0xD410:
                        {
                            // MADR
                            if (wordAddr == 0xD010 || wordAddr == 0xD410)
                            {
                                mem32[wordAddr >> 2] = u32 & 0x7FFFFFFFu; // SPR channels clear MSB
                            }
                            else
                                mem32[wordAddr >> 2] = u32;
                            break;
                        }

                    case 0x8020:
                    case 0x9020:
                    case 0xA020:
                    case 0xB020:
                    case 0xB420:
                    case 0xC020:
                    case 0xC420:
                    case 0xC820:
                    case 0xD020:
                    case 0xD420:
                        // QWC
                        mem32[wordAddr >> 2] = u32 & 0xFFFFu;
                        break;

                    case 0x8030:
                    case 0x9030:
                    case 0xA030:
                    case 0xB030:
                    case 0xB430:
                    case 0xC030:
                    case 0xC430:
                    case 0xC830:
                    case 0xD030:
                    case 0xD430:
                        // TADR
                        mem32[wordAddr >> 2] = u32;
                        break;

                    case 0x8040:
                    case 0x9040:
                    case 0xA040:
                    case 0xB040:
                    case 0xB440:
                    case 0xC040:
                    case 0xC440:
                    case 0xC840:
                    case 0xD040:
                    case 0xD440:
                        // ASR0
                        mem32[wordAddr >> 2] = u32;
                        break;

                    case 0x8050:
                    case 0x9050:
                    case 0xA050:
                    case 0xB050:
                    case 0xB450:
                    case 0xC050:
                    case 0xC450:
                    case 0xC850:
                    case 0xD050:
                    case 0xD450:
                        // ASR1
                        mem32[wordAddr >> 2] = u32;
                        break;

                    case 0x8080:
                    case 0x9080:
                    case 0xA080:
                    case 0xB080:
                    case 0xB480:
                    case 0xC080:
                    case 0xC480:
                    case 0xC880:
                    case 0xD080:
                    case 0xD480:
                        // SADR
                        mem32[wordAddr >> 2] = u32 & 0x3FF0u;
                        break;

                    case 0x8000: // DMA0 VIF0 CHCR
                    case 0x9000: // DMA1 VIF1 CHCR
                    case 0xA000: // DMA2 GIF CHCR
                    case 0xB000: // DMA3 fromIPU CHCR
                    case 0xB400: // DMA4 toIPU CHCR
                    case 0xC000: // EE DMA5 SIF0 CHCR
                    case 0xC400: // EE DMA6 SIF1 CHCR
                    case 0xC800: // EE DMA7 SIF2 CHCR
                    case 0xD000: // DMA8 SPR from
                    case 0xD400: // DMA9 SPR to
                        {
                            int channel = wordAddr switch
                            {
                                0x8000 => 0,
                                0x9000 => 1,
                                0xA000 => 2,
                                0xB000 => 3,
                                0xB400 => 4,
                                0xC000 => 5,
                                0xC400 => 6,
                                0xC800 => 7,
                                0xD000 => 8,
                                0xD400 => 9,
                                _ => -1
                            };

                            uint old = mem32[wordAddr >> 2];
                            bool oldStart = (old & Dmac.CHCR_START) != 0;
                            bool newStart = (u32 & Dmac.CHCR_START) != 0;

                            if (oldStart)
                            {
                                if (!newStart && channel >= 0)
                                {
                                    mem32[wordAddr >> 2] = old & ~Dmac.CHCR_START;
                                    Dmac.CancelChannelOnSoftwareClear(channel);
                                }
                                break;
                            }

                            mem32[wordAddr >> 2] = u32;

                            if (oldStart && !newStart && channel >= 0)
                                Dmac.CancelChannelOnSoftwareClear(channel);

                            if (!oldStart && newStart && channel >= 0)
                                Dmac.TriggerDMA(channel);

                            break;
                        }

                    case 0xF000: // INTC_STAT

                        mem32[wordAddr >> 2] &= ~u32;
                        Intc.CheckInterrupt();

                        break;
                    case 0xF010: // INTC_MASK
                        mem32[wordAddr >> 2] ^= (ushort)u32;
                        Intc.CheckInterrupt();
                        break;

                    // SBUS / unknown F-region direct stores
                    case 0xF100:
                    case 0xF120:
                    case 0xF130:
                    case 0xF140:
                    case 0xF150:
                        mem32[wordAddr >> 2] = u32;
                        break;

                    case 0xF200:
                    case 0xF210:
                    case 0xF220:
                    case 0xF230:
                    case 0xF240:
                    case 0xF260:
                        Sif.WriteEeRegister32(wordAddr, u32);
                        break;
                    case 0xF410:
                        break;
                    case 0xF430: // MCH_RICM
                        {
                            uint cmd = (u32 >> 16) & 0xFFF;
                            uint sbc = (u32 >> 6) & 0xF;
                            uint drd_busy = (mem32[0xF440 >> 2] >> 7) & 1;

                            // Reset sdevid only on INIT (0x21) with sbc==1 AND MCH_DRD not busy
                            if (cmd == 0x21 && sbc == 1 && drd_busy == 0)
                                Dram.RDRAM_SDevID = 0;

                            mem32[wordAddr >> 2] = u32 & ~0x80000000u;
                            break;
                        }
                    case 0xF440: // MCH_DRD
                        mem32[wordAddr >> 2] = u32;
                        break;

                    // Memory controller / RDRAM setup direct-ish stores
                    case 0xF400:
                    case 0xF420:
                    case 0xF450:
                    case 0xF460:
                    case 0xF480:
                    case 0xF490:
                        mem32[wordAddr >> 2] = u32;
                        break;


                    //---------------------------------------------------------------------- DMAC
                    case 0xE000: // D_CTRL
                        {
                            bool wasDisabled = (mem32[wordAddr >> 2] & 1u) == 0;
                            mem32[wordAddr >> 2] = u32;

                            uint mfifoDrain = (u32 >> 2) & 0x3;
                            uint stallCtrl = (u32 >> 4) & 0x3;
                            uint stallDrain = (u32 >> 6) & 0x3;

                            Dmac.SetMfifoDrain((int)mfifoDrain);
                            Dmac.SetStallControl((int)stallCtrl, (int)stallDrain);
                            Dmac.NotifyControlChanged(wasDisabled);

                            break;
                        }

                    case 0xE100: // DMAC_FAKESTAT
                    case 0xE010: // DMAC_STAT
                        Dmac.WriteStat(u32, (uint)cpu.Position);
                        break;

                    case 0xE020: // D_PCR
                        {
                            mem32[wordAddr >> 2] = u32;

                            Dmac.CheckInterrupt();

                            break;
                        }
                    case 0xE030: // D_SQWC
                    case 0xE040: // D_RBSR
                    case 0xE050: // D_RBOR
                    case 0xE060: // D_STADR
                        mem32[wordAddr >> 2] = u32;
                        break;
                    // DMAC enable/suspend area
                    case 0xF500:
                    case 0xF510:
                        mem32[wordAddr >> 2] = u32;
                        break;

                    case 0xF520: // DMAC_ENABLE read-only
                        break;

                    case 0xF590: // DMAC_ENABLEW
                        Dmac.WriteEnable(u32);
                        break;

                    default:
                        //ConsoleOutput.PrintLine(ConsoleColor.White, $"UNHANDLED HW WRITE 32: {wordAddr:X4} <= {u32:X8}");
                        mem32[wordAddr >> 2] = u32;
                        break;
                }
            }
        }

        // ==============================================================================
        //  The IOP's SBUS/SIF mirror window.
        //
        //  The six SBUS registers are live and a partial store to one has to be merged
        //  and handed over as a word. Everything else in the window is storage and is
        //  written at its natural width straight through the pointer.
        // ==============================================================================
        public unsafe void HW_Write_IOP(IOP.IOP cpu, uint pAddr, byte* mem8, ushort* mem16, uint* mem32, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                    {
                        byte value = cpu.GPr[regIndex].u8_1;

                        switch (pAddr & ~3u)
                        {
                            case 0x0000u:
                            case 0x0010u:
                            case 0x0020u:
                            case 0x0030u:
                            case 0x0040u:
                            case 0x0060u:
                                {
                                    uint aligned = pAddr & ~3u;
                                    int shift = (int)((pAddr & 3u) * 8u);
                                    uint mask = 0xFFu << shift;
                                    Sif.WriteIopSbus32(aligned,
                                        (Sif.ReadIopSbus32(aligned) & ~mask) | ((uint)value << shift));
                                    return;
                                }

                            default:
                                mem8[pAddr] = value;
                                return;
                        }
                    }

                case 16:
                    {
                        ushort value = cpu.GPr[regIndex].u16_1;

                        switch (pAddr & ~3u)
                        {
                            case 0x0000u:
                            case 0x0010u:
                            case 0x0020u:
                            case 0x0030u:
                            case 0x0040u:
                            case 0x0060u:
                                Sif.WriteIopSbus16(pAddr, value);
                                return;

                            default:
                                mem16[pAddr >> 1] = value;
                                return;
                        }
                    }

                default:
                    {
                        uint value = cpu.GPr[regIndex].u32;

                        switch (pAddr & ~3u)
                        {
                            case 0x0000u:
                            case 0x0010u:
                            case 0x0020u:
                            case 0x0030u:
                            case 0x0040u:
                            case 0x0060u:
                                Sif.WriteIopSbus32(pAddr, value);
                                return;

                            default:
                                mem32[pAddr >> 2] = value;
                                return;
                        }
                    }
            }
        }


        public unsafe void HW_Regs_Write_IOP(IOP.IOP cpu, uint pAddr, byte* mem8, ushort* mem16,
            uint* mem32, int regIndex, int bits)
        {
            switch (bits)
            {
                case 8:
                {
                                byte u8 = cpu.GPr[regIndex].u8_1;

                                uint index = pAddr;

                                switch (pAddr)
                                {
                                    case >= 0x0200 and <= 0x0280: // SIO2 alias (low mirror)
                                    case >= 0x7200 and <= 0x7280: // SIO2 alias (high mirror)
                                        Sio2.Write8(CanonicalIopSio2Address(pAddr), u8);
                                        return;

                                    case >= 0x0600 and <= 0x068F: // OHCI
                                        Ohci.Write8(pAddr, u8);
                                        return;

                                    case <= 0x0023:
                                    case >= 0x0400 and <= 0x0423:
                                    case >= 0x0560 and <= 0x056B:
                                        WriteIopRawRegister8(pAddr, u8);
                                        return;

                                    case 0x0070:
                                    case 0x0071:
                                    case 0x0072:
                                    case 0x0073:
                                        WriteIopIntcRegister8(0x0070, pAddr, u8, acknowledge: true);
                                        break;
                                    case 0x0074:
                                    case 0x0075:
                                    case 0x0076:
                                    case 0x0077:
                                        WriteIopIntcRegister8(0x0074, pAddr, u8, acknowledge: false);
                                        break;
                                    case 0x0078:
                                    case 0x0079:
                                    case 0x007A:
                                    case 0x007B:
                                        WriteIopIntcRegister8(0x0078, pAddr, u8, acknowledge: false);
                                        break;

                                    case 0x0088:
                                    case 0x0089:
                                    case 0x008A:
                                    case 0x008B:
                                        Dmac_IOP.WriteChcr8(0, pAddr, u8);
                                        break;
                                    case 0x0098:
                                    case 0x0099:
                                    case 0x009A:
                                    case 0x009B:
                                        Dmac_IOP.WriteChcr8(1, pAddr, u8);
                                        break;
                                    case 0x00A8:
                                    case 0x00A9:
                                    case 0x00AA:
                                    case 0x00AB:
                                        Dmac_IOP.WriteChcr8(2, pAddr, u8);
                                        break;
                                    case 0x00B8:
                                    case 0x00B9:
                                    case 0x00BA:
                                    case 0x00BB:
                                        Dmac_IOP.WriteChcr8(3, pAddr, u8);
                                        break;
                                    case 0x00C8:
                                    case 0x00C9:
                                    case 0x00CA:
                                    case 0x00CB:
                                        Dmac_IOP.WriteChcr8(4, pAddr, u8);
                                        break;
                                    case 0x00D8:
                                    case 0x00D9:
                                    case 0x00DA:
                                    case 0x00DB:
                                        Dmac_IOP.WriteChcr8(5, pAddr, u8);
                                        break;
                                    case 0x00E8:
                                    case 0x00E9:
                                    case 0x00EA:
                                    case 0x00EB:
                                        Dmac_IOP.WriteChcr8(6, pAddr, u8);
                                        break;

                                    case 0x00F0:
                                    case 0x00F1:
                                    case 0x00F2:
                                    case 0x00F3:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DPCR, pAddr, u8);
                                        break;
                                    case 0x0570:
                                    case 0x0571:
                                    case 0x0572:
                                    case 0x0573:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DPCR2, pAddr, u8);
                                        break;
                                    case 0x05F0:
                                    case 0x05F1:
                                    case 0x05F2:
                                    case 0x05F3:
                                        WriteIopRawRegister8(pAddr, u8);
                                        break;
                                    case 0x00F4:
                                    case 0x00F5:
                                    case 0x00F6:
                                    case 0x00F7:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DICR, pAddr, u8);
                                        break;
                                    case 0x0574:
                                    case 0x0575:
                                    case 0x0576:
                                    case 0x0577:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DICR2, pAddr, u8);
                                        break;
                                    case 0x0578:
                                    case 0x0579:
                                    case 0x057A:
                                    case 0x057B:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DMACEN, pAddr, u8);
                                        break;
                                    case 0x057C:
                                    case 0x057D:
                                    case 0x057E:
                                    case 0x057F:
                                        Dmac_IOP.WriteRegister8(Dmac_IOP.DMACINTEN, pAddr, u8);
                                        break;

                                    case 0x0100: // Timer 0: Count
                                    case 0x0104: // Timer 0: Mode
                                    case 0x0108: // Timer 0: Target
                                    case 0x0110: // Timer 1: Count
                                    case 0x0114: // Timer 1: Mode
                                    case 0x0118: // Timer 1: Target
                                    case 0x0120: // Timer 2: Count
                                    case 0x0124: // Timer 2: Mode
                                    case 0x0128: // Timer 2: Target
                                    case 0x0480: // Timer 3: Count
                                    case 0x0484: // Timer 3: Mode
                                    case 0x0488: // Timer 3: Target
                                    case 0x0490: // Timer 4: Count
                                    case 0x0494: // Timer 4: Mode
                                    case 0x0498: // Timer 4: Target
                                    case 0x04A0: // Timer 5: Count
                                    case 0x04A4: // Timer 5: Mode
                                    case 0x04A8: // Timer 5: Target
                                        IOPTimers.WriteStatic(pAddr, u8, 0);
                                        break;

                                    case 0x046E:
                                    case >= 0x7000 and <= 0x90FF: // DEV9 expansion window (SIO2 sub-range already claimed above)
                                        Dev9.WriteStatic(pAddr, u8, 0);
                                        return;

                                    case 0x0508:
                                    case 0x0509:
                                    case 0x050A:
                                    case 0x050B:
                                        Dmac_IOP.WriteChcr8(7, pAddr, u8);
                                        break;
                                    case 0x0518:
                                    case 0x0519:
                                    case 0x051A:
                                    case 0x051B:
                                        Dmac_IOP.WriteChcr8(8, pAddr, u8);
                                        break;
                                    case 0x0528:
                                    case 0x0529:
                                    case 0x052A:
                                    case 0x052B:
                                        Dmac_IOP.WriteChcr8(9, pAddr, u8);
                                        break;
                                    case 0x0538:
                                    case 0x0539:
                                    case 0x053A:
                                    case 0x053B:
                                        Dmac_IOP.WriteChcr8(10, pAddr, u8);
                                        break;
                                    case 0x0548:
                                    case 0x0549:
                                    case 0x054A:
                                    case 0x054B:
                                        Dmac_IOP.WriteChcr8(11, pAddr, u8);
                                        break;
                                    case 0x0558:
                                    case 0x0559:
                                    case 0x055A:
                                    case 0x055B:
                                        Dmac_IOP.WriteChcr8(12, pAddr, u8);
                                        break;
                                    case 0x0450:
                                    case 0x0451:
                                    case 0x0452:
                                    case 0x0453:
                                        WriteIopRawRegister8(pAddr, u8);
                                        if (pAddr == 0x0450 && (u8 & 0x2u) != 0)
                                            Intc.SetInterrupt(Intc.IRQ.SBUS);
                                        break;
                                    case >= 0x0460 and <= 0x047F:
                                        WriteIopRawRegister8(pAddr, u8);
                                        break;

                                    // IOP DMA channels 0-6 / 7-12: MADR/BCR/TADR (every offset except
                                    // CHCR, which the explicit per-channel cases above already own --
                                    // this only runs for values they didn't match).
                                    case >= 0x0080 and <= 0x00EF:
                                    case >= 0x0500 and <= 0x055F:
                                        mem8[index] = u8;
                                        break;

                                    // PS1-legacy Expansion Region 2 (physical 0x1F802000-0x1F80207F):
                                    // devkit-only debug/POST-code port, unconnected on retail hardware.
                                    case >= 0x1000 and <= 0x107F:
                                        break;

                                    default:
                                        mem8[index] = u8;
                                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP Reg Write8: {(pAddr + 0x1F801000):X8} {u8:X2} => {mem8[index]:X2}");
                                        break;
                                }

                    return;
                }

                case 16:
                {
                                ushort u16 = cpu.GPr[regIndex].u16_1;

                                uint index = pAddr >> 1;

                                switch (pAddr)
                                {
                                    case >= 0x0200 and <= 0x0280: // SIO2 alias (low mirror)
                                    case >= 0x7200 and <= 0x7280: // SIO2 alias (high mirror)
                                        Sio2.Write16(CanonicalIopSio2Address(pAddr), u16);
                                        return;

                                    case >= 0x0600 and <= 0x068F: // OHCI
                                        Ohci.Write16(pAddr, u16);
                                        return;

                                    case 0x004a: // SIO_CTRL
                                    case 0x004e: // SIO_BAUD
                                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"IOP Write16-> SIO_CTRL/BAUD: {pAddr:X8}");
                                        break;
                                    case 0x0070: // I_STAT low half, acknowledge by AND
                                        RAM.IOP_HW_REGS[0x0070 >> 2] = (RAM.IOP_HW_REGS[0x0070 >> 2] & 0xFFFF0000u) | ((RAM.IOP_HW_REGS[0x0070 >> 2] & 0x0000FFFFu) & u16);
                                        IOP_Intc.CheckInterrupt();
                                        break;
                                    case 0x0072: // I_STAT high half, acknowledge by AND
                                        RAM.IOP_HW_REGS[0x0070 >> 2] = (RAM.IOP_HW_REGS[0x0070 >> 2] & 0x0000FFFFu) | ((RAM.IOP_HW_REGS[0x0070 >> 2] & 0xFFFF0000u) & ((uint)u16 << 16));
                                        IOP_Intc.CheckInterrupt();
                                        break;
                                    case 0x0074: // I_MASK low half
                                        RAM.IOP_HW_REGS[0x0074 >> 2] = (RAM.IOP_HW_REGS[0x0074 >> 2] & 0xFFFF0000u) | u16;
                                        IOP_Intc.CheckInterrupt();
                                        break;
                                    case 0x0076: // I_MASK high half
                                        RAM.IOP_HW_REGS[0x0074 >> 2] = (RAM.IOP_HW_REGS[0x0074 >> 2] & 0x0000FFFFu) | ((uint)u16 << 16);
                                        IOP_Intc.CheckInterrupt();
                                        break;
                                    case 0x0078: // I_CTRL low half
                                        RAM.IOP_HW_REGS[0x0078 >> 2] = (RAM.IOP_HW_REGS[0x0078 >> 2] & 0xFFFF0000u) | u16;
                                        IOP_Intc.CheckInterrupt();
                                        break;
                                    case 0x007A: // I_CTRL high half
                                        RAM.IOP_HW_REGS[0x0078 >> 2] = (RAM.IOP_HW_REGS[0x0078 >> 2] & 0x0000FFFFu) | ((uint)u16 << 16);
                                        IOP_Intc.CheckInterrupt();
                                        break;

                                    case 0x0088:
                                    case 0x008A:
                                        Dmac_IOP.WriteChcr16(0, pAddr, u16);
                                        break;
                                    case 0x0098:
                                    case 0x009A:
                                        Dmac_IOP.WriteChcr16(1, pAddr, u16);
                                        break;
                                    case 0x00A8:
                                    case 0x00AA:
                                        Dmac_IOP.WriteChcr16(2, pAddr, u16);
                                        break;
                                    case 0x00B8:
                                    case 0x00BA:
                                        Dmac_IOP.WriteChcr16(3, pAddr, u16);
                                        break;
                                    case 0x00C8:
                                    case 0x00CA:
                                        Dmac_IOP.WriteChcr16(4, pAddr, u16);
                                        break;
                                    case 0x00D8:
                                    case 0x00DA:
                                        Dmac_IOP.WriteChcr16(5, pAddr, u16);
                                        break;
                                    case 0x00E8:
                                    case 0x00EA:
                                        Dmac_IOP.WriteChcr16(6, pAddr, u16);
                                        break;

                                    case 0x00F0:
                                    case 0x00F2:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DPCR, pAddr, u16);
                                        break;
                                    case 0x0570:
                                    case 0x0572:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DPCR2, pAddr, u16);
                                        break;
                                    case 0x05F0:
                                    case 0x05F2:
                                        WriteIopRawRegister16(pAddr, u16);
                                        break;
                                    case 0x00F4:
                                    case 0x00F6:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DICR, pAddr, u16);
                                        break;
                                    case 0x0574:
                                    case 0x0576:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DICR2, pAddr, u16);
                                        break;
                                    case 0x0578:
                                    case 0x057A:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DMACEN, pAddr, u16);
                                        break;
                                    case 0x057C:
                                    case 0x057E:
                                        Dmac_IOP.WriteRegister16(Dmac_IOP.DMACINTEN, pAddr, u16);
                                        break;

                                    case 0x0100: // Timer 0: Count
                                    case 0x0104: // Timer 0: Mode
                                    case 0x0108: // Timer 0: Target
                                    case 0x0110: // Timer 1: Count
                                    case 0x0114: // Timer 1: Mode
                                    case 0x0118: // Timer 1: Target
                                    case 0x0120: // Timer 2: Count
                                    case 0x0124: // Timer 2: Mode
                                    case 0x0128: // Timer 2: Target
                                    case 0x0480: // Timer 3: Count
                                    case 0x0484: // Timer 3: Mode
                                    case 0x0488: // Timer 3: Target
                                    case 0x0490: // Timer 4: Count
                                    case 0x0494: // Timer 4: Mode
                                    case 0x0498: // Timer 4: Target
                                    case 0x04A0: // Timer 5: Count
                                    case 0x04A4: // Timer 5: Mode
                                    case 0x04A8: // Timer 5: Target
                                        IOPTimers.WriteStatic(pAddr, u16, 1);
                                        break;

                                    case 0x046E:
                                    case >= 0x7000 and <= 0x90FF: // DEV9 expansion window (SIO2 sub-range already claimed above)
                                        Dev9.WriteStatic(pAddr, u16, 1);
                                        return;

                                    case 0x0508:
                                    case 0x050A:
                                        Dmac_IOP.WriteChcr16(7, pAddr, u16);
                                        break;
                                    case 0x0518:
                                    case 0x051A:
                                        Dmac_IOP.WriteChcr16(8, pAddr, u16);
                                        break;
                                    case 0x0528:
                                    case 0x052A:
                                        Dmac_IOP.WriteChcr16(9, pAddr, u16);
                                        break;
                                    case 0x0538:
                                    case 0x053A:
                                        Dmac_IOP.WriteChcr16(10, pAddr, u16);
                                        break;
                                    case 0x0548:
                                    case 0x054A:
                                        Dmac_IOP.WriteChcr16(11, pAddr, u16);
                                        break;
                                    case 0x0558:
                                    case 0x055A:
                                        Dmac_IOP.WriteChcr16(12, pAddr, u16);
                                        break;

                                    case 0x0000:
                                    case 0x0002:
                                    case 0x0004:
                                    case 0x0006:
                                    case 0x0008:
                                    case 0x000A:
                                    case 0x000C:
                                    case 0x000E:
                                    case 0x0010:
                                    case 0x0012:
                                    case 0x0014:
                                    case 0x0016:
                                    case 0x0018:
                                    case 0x001A:
                                    case 0x001C:
                                    case 0x001E:
                                    case 0x0020:
                                    case 0x0022:
                                    case 0x0060:
                                    case 0x0062:
                                    case 0x0400:
                                    case 0x0402:
                                    case 0x0404:
                                    case 0x0406:
                                    case 0x0408:
                                    case 0x040A:
                                    case 0x040C:
                                    case 0x040E:
                                    case 0x0410:
                                    case 0x0412:
                                    case 0x0414:
                                    case 0x0416:
                                    case 0x0418:
                                    case 0x041A:
                                    case 0x041C:
                                    case 0x041E:
                                    case 0x0420:
                                    case 0x0422:
                                    case 0x0450:
                                    case 0x0452:
                                        WriteIopRawRegister16(pAddr, u16);
                                        if (pAddr == 0x0450 && (u16 & 0x2u) != 0)
                                            Intc.SetInterrupt(Intc.IRQ.SBUS);
                                        break;
                                    case 0x0560:
                                    case 0x0562:
                                    case 0x0564:
                                    case 0x0566:
                                    case 0x0568:
                                    case 0x056A:
                                        WriteIopRawRegister16(pAddr, u16);
                                        break;

                                    case >= 0x0460 and <= 0x047F:
                                        WriteIopRawRegister16(pAddr, u16);
                                        break;

                                    // IOP DMA channels 0-6 / 7-12: MADR/BCR/TADR (every offset except
                                    // CHCR, which the explicit per-channel cases above already own --
                                    // this only runs for values they didn't match).
                                    case >= 0x0080 and <= 0x00EF:
                                    case >= 0x0500 and <= 0x055F:
                                        mem16[index] = u16;
                                        break;

                                    // PS1-legacy Expansion Region 2 (physical 0x1F802000-0x1F80207F):
                                    // devkit-only debug/POST-code port, unconnected on retail hardware.
                                    case >= 0x1000 and <= 0x107F:
                                        break;

                                    default:
                                        mem16[index] = u16;
                                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP Reg Write16: {(pAddr + 0x1F801000):X8} {u16:X4} => {mem16[index]:X4}");
                                        break;
                                }

                    return;
                }

                default:
                {
                                uint u32 = cpu.GPr[regIndex].u32;
                                uint index = pAddr >> 2;

                                switch (pAddr)
                                {
                                    case >= 0x0200 and <= 0x0280: // SIO2 alias (low mirror)
                                    case >= 0x7200 and <= 0x7280: // SIO2 alias (high mirror)
                                        Sio2.Write32(CanonicalIopSio2Address(pAddr), u32);
                                        return;

                                    case >= 0x0600 and <= 0x068F: // OHCI
                                        Ohci.Write32(pAddr, u32);
                                        return;

                                    // ------------------------------------------------------------------------
                                    //

                                    //case (0x1088):  // DMA0 CHCR -- MDEC IN
                                    // psx mode
                                    //    HW_DMA0_CHCR = val;
                                    //    IopDma0(HW_DMA0_MADR, HW_DMA0_BCR, HW_DMA0_CHCR);
                                    //    break;

                                    //case (0x1098):  // DMA1 CHCR -- MDEC OUT
                                    // psx mode
                                    //    HW_DMA1_CHCR = val;
                                    //    IopDma1(HW_DMA1_MADR, HW_DMA1_BCR, HW_DMA1_CHCR);
                                    //    break;
                                    //case (0x10ac):
                                    //    DevCon.Warning("SIF2 IOP TADR?? write");
                                    //    mem32[index] = u32;
                                    //    break;
                                    case 0x0040: // SIO_DATA
                                    case 0x0044: // SIO_STAT
                                    case 0x0048: // SIO_MODE
                                        // Legacy PS1 SIO0 port, no dedicated device model in this codebase
                                        // and essentially unused by PS2 titles (SIO2 is the real pad/mc
                                        // path). Plain store, matching the 16-bit/8-bit writers' handling
                                        // of these same addresses -- was previously falling through into
                                        // I_STAT's AND-merge-and-check-interrupt body below.
                                        mem32[index] = u32;
                                        break;

                                    case 0x0070: // I_STAT
                                        mem32[index] &= u32;
                                        IOP_Intc.CheckInterrupt();
                                        break;

                                    case 0x0074: // I_MASK
                                        mem32[index] = u32;
                                        IOP_Intc.CheckInterrupt();
                                        break;

                                    case 0x0078: // I_CTRL
                                        mem32[index] = u32;
                                        IOP_Intc.CheckInterrupt();
                                        break;

                                    case 0x0088: Dmac_IOP.WriteChcr(0, u32); break;
                                    case 0x0098: Dmac_IOP.WriteChcr(1, u32); break;
                                    case 0x00a8: Dmac_IOP.WriteChcr(2, u32); break;

                                    case 0x00b8: Dmac_IOP.WriteChcr(3, u32); break;

                                    case 0x00c8: Dmac_IOP.WriteChcr(4, u32); break;

                                    case 0x00d8: Dmac_IOP.WriteChcr(5, u32); break;
                                    case 0x00e8: Dmac_IOP.WriteChcr(6, u32); break;

                                    case 0x0508: Dmac_IOP.WriteChcr(7, u32); break;
                                    case 0x0518: Dmac_IOP.WriteChcr(8, u32); break;

                                    case 0x0528: Dmac_IOP.WriteChcr(9, u32); break;

                                    case 0x0538: Dmac_IOP.WriteChcr(10, u32); break;


                                    case 0x0548: Dmac_IOP.WriteChcr(11, u32); break;

                                    case 0x0558: Dmac_IOP.WriteChcr(12, u32); break;

                                    case 0x0100: // Timer 0: Count
                                    case 0x0104: // Timer 0: Mode
                                    case 0x0108: // Timer 0: Target
                                    case 0x0110: // Timer 1: Count
                                    case 0x0114: // Timer 1: Mode
                                    case 0x0118: // Timer 1: Target
                                    case 0x0120: // Timer 2: Count
                                    case 0x0124: // Timer 2: Mode
                                    case 0x0128: // Timer 2: Target
                                    case 0x0480: // Timer 3: Count
                                    case 0x0484: // Timer 3: Mode
                                    case 0x0488: // Timer 3: Target
                                    case 0x0490: // Timer 4: Count
                                    case 0x0494: // Timer 4: Mode
                                    case 0x0498: // Timer 4: Target
                                    case 0x04A0: // Timer 5: Count
                                    case 0x04A4: // Timer 5: Mode
                                    case 0x04A8: // Timer 5: Target
                                        IOPTimers.WriteStatic(pAddr, u32, 2);
                                        break;

                                    case 0x046E:
                                    case >= 0x7000 and <= 0x90FF: // DEV9 expansion window (SIO2 sub-range already claimed above)
                                        Dev9.WriteStatic(pAddr, u32, 2);
                                        return;

                                    case 0x00F0:
                                        Dmac_IOP.WriteDpcr(u32);
                                        break;

                                    case 0x0570:
                                        Dmac_IOP.WriteDpcr2(u32);
                                        break;

                                    case 0x05F0: // IOP DPCR3 / DMA enable area
                                        mem32[index] = u32;
                                        break;

                                    case 0x00F4: // IOP DICR
                                        Dmac_IOP.WriteDicr(u32);
                                        break;
                                    case 0x0574: // IOP DICR2
                                        Dmac_IOP.WriteDicr2(u32);
                                        break;
                                    case 0x0578: // DMACEN
                                        Dmac_IOP.WriteDmacEnable(u32);
                                        break;
                                    case 0x057C: // DMACINTEN
                                        Dmac_IOP.WriteDmacInten(u32);
                                        break;

                                    case 0x280c:
                                        ConsoleOutput.PrintLine(ConsoleColor.White, ">>>>>>>>>>>>>>>>>>>>>>>>>>  IOP STDOUT Write: " + cpu.GPr[regIndex].u32.ToString("X2"));
                                        break;

                                    case 0x0000:
                                    case 0x0004:
                                    case 0x0008:
                                    case 0x000C:
                                    case 0x0010:
                                    case 0x0014:
                                    case 0x0018:
                                    case 0x001C:
                                    case 0x0020:
                                    case 0x0060:
                                    case 0x0400:
                                    case 0x0404:
                                    case 0x0408:
                                    case 0x040C:
                                    case 0x0410:
                                    case 0x0414:
                                    case 0x0418:
                                    case 0x041C:
                                    case 0x0420:
                                    case 0x0560:
                                    case 0x0564:
                                    case 0x0568:
                                        mem32[index] = u32;
                                        break;

                                    case 0x0450: // IOP SBUS control. Writing bit 1 pulses the EE SBUS interrupt.
                                        mem32[index] = u32;
                                        if ((u32 & 0x2u) != 0)
                                            Intc.SetInterrupt(Intc.IRQ.SBUS);
                                        break;

                                    case >= 0x0460 and <= 0x047F:
                                        mem32[index] = u32;
                                        break;

                                    // IOP DMA channels 0-6 / 7-12: MADR/BCR/TADR (every offset except
                                    // CHCR, which the explicit per-channel cases above already own --
                                    // this only runs for values they didn't match). Plain register
                                    // write, same as every other channel register in this switch.
                                    case >= 0x0080 and <= 0x00EF:
                                    case >= 0x0500 and <= 0x055F:
                                        mem32[index] = u32;
                                        break;

                                    // PS1-legacy Expansion Region 2 (physical 0x1F802000-0x1F80207F):
                                    // devkit-only debug/POST-code port, unconnected on retail hardware.
                                    // IOP kernel/SDK boot code writes progress bytes here unconditionally
                                    // regardless of whether a debug board is attached -- on real retail
                                    // silicon nothing is listening, so absorb the write and move on
                                    // instead of flagging it as an error.
                                    case >= 0x1000 and <= 0x107F:
                                        break;

                                    default:
                                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"Unhandled IOP Reg Write32: {(pAddr + 0x1F801000):X8} >> {pAddr:X8} {u32:X8}");
                                        mem32[index] = u32;
                                        break;
                                }

                    return;
                }
            }
        }

        private static void WriteIopRawRegister16(uint pAddr, ushort value)
        {
            uint aligned = pAddr & ~3u;
            uint shift = (pAddr & 2u) * 8u;
            uint mask = 0xFFFFu << (int)shift;
            uint old = RAM.IOP_HW_REGS[aligned >> 2];

            RAM.IOP_HW_REGS[aligned >> 2] = (old & ~mask) | ((uint)value << (int)shift);
        }

        private static void WriteIopRawRegister8(uint pAddr, byte value)
        {
            uint aligned = pAddr & ~3u;
            uint shift = (pAddr & 3u) * 8u;
            uint mask = 0xFFu << (int)shift;
            uint old = RAM.IOP_HW_REGS[aligned >> 2];

            RAM.IOP_HW_REGS[aligned >> 2] = (old & ~mask) | ((uint)value << (int)shift);
        }

        private static void WriteIopIntcRegister8(uint reg, uint pAddr, byte value, bool acknowledge)
        {
            uint shift = (pAddr & 3u) * 8u;
            uint mask = 0xFFu << (int)shift;
            uint old = RAM.IOP_HW_REGS[reg >> 2];

            if (acknowledge)
                RAM.IOP_HW_REGS[reg >> 2] = (old & ~mask) | ((old & mask) & ((uint)value << (int)shift));
            else
                RAM.IOP_HW_REGS[reg >> 2] = (old & ~mask) | ((uint)value << (int)shift);

            IOP_Intc.CheckInterrupt();
        }

    }
}
