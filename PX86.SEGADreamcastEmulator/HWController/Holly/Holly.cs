using PX86.SEGADreamcastEmulator.Memory;

using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // Holly system bus block: interrupt status/mask (IRL 9/11/13), channel-2 DMA,
    // G1 (GD-ROM/boot ROM bus), G2 (AICA/modem/expansion) and PVR DMA control.
    public sealed unsafe partial class Holly
    {
        // SB_ISTNRM bits.
        public const int IRQ_RENDER_VIDEO = 0, IRQ_RENDER_ISP = 1, IRQ_RENDER_TSP = 2;
        public const int IRQ_VBLANK_IN = 3, IRQ_VBLANK_OUT = 4, IRQ_HBLANK = 5;
        public const int IRQ_YUV = 6, IRQ_OPAQUE = 7, IRQ_OPAQUE_MOD = 8, IRQ_TRANS = 9, IRQ_TRANS_MOD = 10;
        public const int IRQ_PVR_DMA = 11, IRQ_MAPLE_DMA = 12, IRQ_MAPLE_VBLANK = 13, IRQ_GDROM_DMA = 14;
        public const int IRQ_G2_AICA = 15, IRQ_G2_EXT1 = 16, IRQ_G2_EXT2 = 17, IRQ_G2_DEV = 18;
        public const int IRQ_CH2_DMA = 19, IRQ_SORT_DMA = 20, IRQ_PUNCH = 21;
        // SB_ISTEXT bits (level inputs).
        public const int EXT_GDROM = 0, EXT_AICA = 1, EXT_MODEM = 2, EXT_EXPANSION = 3;

        private readonly HWController hw;
        // SB_ISTNRM: devices set their normal interrupt bit, then UpdateIRL().
        internal uint istnrm;
        private uint istext;
        internal uint isterr;
        // SB_ISTERR bits raised by the bus interfaces.
        public const int ERR_TA_ILLEGAL_PARAMETER = 4, ERR_PVR_ILLEGAL_ADDRESS = 6, ERR_MAPLE_ILLEGAL_ADDRESS = 8, ERR_MAPLE_ILLEGAL_COMMAND = 11,
            ERR_G1_ILLEGAL_ADDRESS = 12, ERR_G2_AICA_ILLEGAL_ADDRESS = 15, ERR_SH4_INHIBITED_AREA = 31;
        private uint iml2nrm, iml2ext, iml2err, iml4nrm, iml4ext, iml4err, iml6nrm, iml6ext, iml6err;
        private uint pdtnrm, pdtext, g2dtnrm, g2dtext;
        private uint c2dstat, c2dlen, c2dst;
        private uint sdstaw, sdbaaw, sdwlt, sdlas;
        private uint dbreqm, bavlwc, c2dpryc, c2dmaxl, rbsplt;
        // SB_LMMODE0/1: TA direct-path bus width (read by the TA).
        internal uint lmmode0, lmmode1;
        private uint unknown68A4, unknown68AC, unknown693C;
        // Sort DMA start-link index (SB_SDDIV) and the interrupt state the DMA
        // hardware triggers last saw (they start on newly raised interrupts).
        private uint sddiv, triggerNrm, triggerExt;
        // SB_SFRES: the whole system resets after the current slice.
        internal bool resetRequested;

        public Holly(HWController hw)
        {
            this.hw = hw;
        }

        public void Reset()
        {
            istnrm = istext = isterr = 0;
            iml2nrm = iml2ext = iml2err = iml4nrm = iml4ext = iml4err = iml6nrm = iml6ext = iml6err = 0;
            pdtnrm = pdtext = g2dtnrm = g2dtext = 0;
            c2dstat = c2dlen = c2dst = 0;
            sdstaw = sdbaaw = sdwlt = sdlas = 0;
            dbreqm = bavlwc = c2dpryc = c2dmaxl = lmmode0 = lmmode1 = rbsplt = 0;
            unknown68A4 = unknown68AC = unknown693C = 0;
            sddiv = triggerNrm = triggerExt = 0;
            resetRequested = false;
            ResetG1();
            ResetG2();
            ResetPVRIF();
            UpdateIRL();
        }

        internal string InterruptMetrics => $"HOLLY IST={istnrm:X8}/{istext:X2}/{isterr:X8} IML6={iml6nrm:X8}/{iml6ext:X2} IML4={iml4nrm:X8} IML2={iml2nrm:X8}";

        //================================================================ Interrupts
        public void SetExternal(int bit, bool asserted)
        {
            uint next = asserted ? istext | (1u << bit) : istext & ~(1u << bit);
            if (next == istext) return;
            istext = next;
            UpdateIRL();
        }

        internal void UpdateIRL()
        {
            // PVR / G2 DMA hardware triggers: interrupts newly raised in the trigger masks.
            uint risingNrm = istnrm & ~triggerNrm, risingExt = istext & ~triggerExt;
            triggerNrm = istnrm;
            triggerExt = istext;
            if ((risingNrm | risingExt) != 0)
            {
                if (pdtsel != 0 && pden != 0 && ((risingNrm & pdtnrm) | (risingExt & pdtext)) != 0)
                {
                    pdst = 1;
                    RunPVRDMA();
                }
                for (int ch = 0; ch < 4; ch++)
                {
                    if ((adtsel[ch] & 2u) != 0 && aden[ch] != 0 && ((risingNrm & g2dtnrm) | (risingExt & g2dtext)) != 0)
                    {
                        adst[ch] = 1;
                        RunG2DMA(ch);
                    }
                }
            }
            int irl = 15;
            if ((istnrm & iml2nrm) != 0 || (istext & iml2ext) != 0 || (isterr & iml2err) != 0) irl = 13;
            if ((istnrm & iml4nrm) != 0 || (istext & iml4ext) != 0 || (isterr & iml4err) != 0) irl = 11;
            if ((istnrm & iml6nrm) != 0 || (istext & iml6ext) != 0 || (isterr & iml6err) != 0) irl = 9;
            if (hw.intc.irl != irl) { hw.intc.irl = irl; hw.intc.CheckInterrupt(); }
        }

        //================================================================ SB block 0x005F6800
        public int ReadSB(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32)
            {
                // Narrow reads return the addressed lanes of the 32-bit register.
                int narrow = ReadSB(address & ~3u, 32, out uint word);
                value = (word >> (int)((address & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return narrow;
            }
            switch (address)
            {
                case 0x005F6860: value = sddiv; return 0;
                case 0x005F6800: value = c2dstat; return 0;
                case 0x005F6804: value = c2dlen; return 0;
                case 0x005F6808: value = c2dst; return 0;
                case 0x005F6810: value = sdstaw; return 0;
                case 0x005F6814: value = sdbaaw; return 0;
                case 0x005F6818: value = sdwlt; return 0;
                case 0x005F681C: value = sdlas; return 0;
                case 0x005F6820: value = 0; return 0;
                case 0x005F6840: value = dbreqm; return 0;
                case 0x005F6844: value = bavlwc; return 0;
                case 0x005F6848: value = c2dpryc; return 0;
                case 0x005F684C: value = c2dmaxl; return 0;
                case 0x005F6880: value = 8; return 0; // TA FIFO: all 8 32-byte slots free
                case 0x005F6884: value = lmmode0; return 0;
                case 0x005F6888: value = lmmode1; return 0;
                case 0x005F688C: value = 0; return 0; // FIFO status: every FIFO empty
                case 0x005F689C: value = 0x0B; return 0; // SB revision
                case 0x005F68A0: value = rbsplt; return 0;
                case 0x005F68A4: value = unknown68A4; return 0;
                case 0x005F68AC: value = unknown68AC; return 0;
                case 0x005F6900: value = ((istnrm & 0x003FFFFFu) | (istext != 0 ? 0x40000000u : 0u) | (isterr != 0 ? 0x80000000u : 0u)); return 0;
                case 0x005F6904: value = istext; return 0;
                case 0x005F6908: value = isterr; return 0;
                case 0x005F6910: value = iml2nrm; return 0;
                case 0x005F6914: value = iml2ext; return 0;
                case 0x005F6918: value = iml2err; return 0;
                case 0x005F6920: value = iml4nrm; return 0;
                case 0x005F6924: value = iml4ext; return 0;
                case 0x005F6928: value = iml4err; return 0;
                case 0x005F6930: value = iml6nrm; return 0;
                case 0x005F6934: value = iml6ext; return 0;
                case 0x005F6938: value = iml6err; return 0;
                case 0x005F693C: value = unknown693C; return 0;
                case 0x005F6940: value = pdtnrm; return 0;
                case 0x005F6944: value = pdtext; return 0;
                case 0x005F6950: value = g2dtnrm; return 0;
                case 0x005F6954: value = g2dtext; return 0;
            }
            return hw.Fail($"SB read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteSB(uint address, int bits, uint value)
        {
            if (bits != 32)
            {
                // Narrow writes merge into the register; status registers clear only the written lanes.
                uint shift = (address & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                uint aligned = address & ~3u;
                uint merged = (value << (int)shift) & lanes;
                if (aligned is not (0x005F6900u or 0x005F6908u))
                {
                    int current = ReadSB(aligned, 32, out uint word);
                    if (current < 0) return current;
                    merged |= word & ~lanes;
                }
                return WriteSB(aligned, 32, merged);
            }
            switch (address)
            {
                case 0x005F6800: c2dstat = value & 0x13FFFFE0u | 0x10000000u; return 0;
                case 0x005F6804: c2dlen = value & 0x00FFFFE0u; return 0;
                case 0x005F6808:
                    if ((value & 1u) == 0) return 0;
                    return StartChannel2();
                case 0x005F6810: sdstaw = value & 0x0FFFFFE0u; return 0;
                case 0x005F6814: sdbaaw = value & 0x0FFFFFE0u; return 0;
                case 0x005F6818: sdwlt = value & 1u; return 0;
                case 0x005F681C: sdlas = value & 1u; return 0;
                case 0x005F6820:
                {
                    if ((value & 1u) == 0) return 0;
                    // Sort DMA: start links from the table at SDSTAW (16- or 32-bit, SDWLT)
                    // name polygon data at SDBAAW + link (x32 when SDLAS). Each block's global
                    // parameter holds its size (32-byte units, word 6) and next link (word 7);
                    // link 1 ends that chain, 2 ends the DMA. The data goes to the TA FIFO.
                    const uint Mask = RAM.SIZE_MAIN_RAM - 1;
                    sddiv = 0;
                    int blocks = 0;
                    while (true)
                    {
                        uint tableAt = ((sdstaw & 0x00FFFFE0u) + sddiv * (sdwlt != 0 ? 4u : 2u)) & Mask;
                        uint link = sdwlt != 0 ? RAM.MAIN_RAM[tableAt >> 2] : (ushort)(RAM.MAIN_RAM[tableAt >> 2] >> (int)((tableAt & 2) * 8));
                        sddiv++;
                        if (link == 2) break;
                        while (link != 1 && link != 2)
                        {
                            if (++blocks > 0x100000) return hw.Fail("Sort DMA link chain does not terminate.");
                            uint at = ((sdbaaw & 0x00FFFFE0u) + (sdlas != 0 ? link * 32 : link)) & Mask & ~3u;
                            uint size = RAM.MAIN_RAM[((at + 0x18) & Mask) >> 2];
                            uint next = RAM.MAIN_RAM[((at + 0x1C) & Mask) >> 2];
                            for (uint k = 0; k < size; k++)
                            {
                                int written = hw.sh4.tlb.Transfer(0x0C000000u | (at + k * 32) & Mask, 0x10000000u, 32);
                                if (written < 0) return written;
                            }
                            link = next;
                        }
                        if (link == 2) break;
                    }
                    istnrm |= 1u << IRQ_SORT_DMA;
                    UpdateIRL();
                    return 0;
                }
                case 0x005F6840: dbreqm = value & 1u; return 0;
                case 0x005F6844: bavlwc = value & 0x1Fu; return 0;
                case 0x005F6848: c2dpryc = value & 0xFu; return 0;
                case 0x005F684C: c2dmaxl = value & 3u; return 0;
                case 0x005F6884: lmmode0 = value & 1u; return 0;
                case 0x005F6888: lmmode1 = value & 1u; return 0;
                case 0x005F6890:
                    // The 0x7611 key resets the whole system (the boot ROM restarts).
                    if ((value & 0xFFFFu) == 0x7611u) resetRequested = true;
                    return 0;
                case 0x005F68A0: rbsplt = value & 0x80000000u; return 0;
                case 0x005F68A4: unknown68A4 = value; return 0;
                case 0x005F68AC: unknown68AC = value; return 0;
                case 0x005F6900: istnrm &= ~(value & 0x003FFFFFu); break;
                case 0x005F6904: return 0; // external status follows the devices
                case 0x005F6908: isterr &= ~value; break;
                case 0x005F6910: iml2nrm = value & 0x003FFFFFu; break;
                case 0x005F6914: iml2ext = value & 0xFu; break;
                case 0x005F6918: iml2err = value; break;
                case 0x005F6920: iml4nrm = value & 0x003FFFFFu; break;
                case 0x005F6924: iml4ext = value & 0xFu; break;
                case 0x005F6928: iml4err = value; break;
                case 0x005F6930: iml6nrm = value & 0x003FFFFFu; break;
                case 0x005F6934: iml6ext = value & 0xFu; break;
                case 0x005F6938: iml6err = value; break;
                case 0x005F693C: unknown693C = value; return 0;
                // DMA trigger masks: interrupts that start the PVR / G2 DMA in hardware-trigger mode.
                case 0x005F6940: pdtnrm = value & 0x003FFFFFu; return 0;
                case 0x005F6944: pdtext = value & 0xFu; return 0;
                case 0x005F6950: g2dtnrm = value & 0x003FFFFFu; return 0;
                case 0x005F6954: g2dtext = value & 0xFu; return 0;
                default: return hw.Fail($"SB write {address:X8} ({bits}-bit) is not implemented.");
            }
            UpdateIRL();
            return 0;
        }

        // SH4 DMAC channel 2 into the TA FIFO / texture paths.
        private int StartChannel2()
        {
            int result = hw.dmac.StartChannel2(c2dstat, c2dlen, out uint transferred);
            if (result < 0) return result;
            // The texture paths advance with the transfer; the TA FIFO address is fixed.
            if ((c2dstat & 0x01000000u) != 0)
                c2dstat += transferred;
            c2dlen = 0;
            c2dst = 0;
            istnrm |= 1u << IRQ_CH2_DMA;
            UpdateIRL();
            return 0;
        }
    }
}
