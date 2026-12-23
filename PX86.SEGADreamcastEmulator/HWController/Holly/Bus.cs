using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Holly
    {
        //================================================================ G1 0x005F7400
        // GD-DMA channel (the drive reads them at SB_GDST and writes the end state).
        internal uint gdstar, gdlen, gddir, gdst, gdstard, gdlend;
        private uint gden;
        private uint g1rrc, g1rwc, g1frc, g1fwc, g1crc, g1cwc, g1gdrc, g1gdwc, g1crdyc, gdapro, gdunlock;

        private void ResetG1()
        {
            gdstar = gdlen = gddir = gden = gdst = gdstard = gdlend = 0;
            g1rrc = g1rwc = g1frc = g1fwc = g1crc = g1cwc = g1gdrc = g1gdwc = g1crdyc = gdapro = gdunlock = 0;
        }


        public int ReadG1(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32)
            {
                int narrow = ReadG1(address & ~3u, 32, out uint word);
                value = (word >> (int)((address & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return narrow;
            }
            switch (address)
            {
                case 0x005F7404: value = gdstar; return 0;
                case 0x005F7408: value = gdlen; return 0;
                case 0x005F740C: value = gddir; return 0;
                case 0x005F7414: value = gden; return 0;
                case 0x005F7418: value = gdst; return 0;
                case 0x005F7480: value = g1rrc; return 0;
                case 0x005F7484: value = g1rwc; return 0;
                case 0x005F7488: value = g1frc; return 0;
                case 0x005F748C: value = g1fwc; return 0;
                case 0x005F7490: value = g1crc; return 0;
                case 0x005F7494: value = g1cwc; return 0;
                case 0x005F74A0: value = g1gdrc; return 0;
                case 0x005F74A4: value = g1gdwc; return 0;
                case 0x005F74B4: value = g1crdyc; return 0;
                case 0x005F74B8: value = gdapro; return 0;
                case 0x005F74E4: value = gdunlock; return 0;
                case 0x005F74B0: value = 0; return 0;   // SB_G1SYSM: system mode (read-only)
                case 0x005F74F4: value = gdstard; return 0;
                case 0x005F74F8: value = gdlend; return 0;
            }
            return hw.Fail($"G1 read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteG1(uint address, int bits, uint value)
        {
            if (bits != 32)
            {
                uint shift = (address & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                int current = ReadG1(address & ~3u, 32, out uint word);
                if (current < 0) return current;
                return WriteG1(address & ~3u, 32, (word & ~lanes) | ((value << (int)shift) & lanes));
            }
            switch (address)
            {
                case 0x005F7404: gdstar = value & 0x1FFFFFE0u; return 0;
                case 0x005F7408: gdlen = value & 0x01FFFFFEu; return 0;
                case 0x005F740C: gddir = value & 1u; return 0;
                case 0x005F7414: 
                    gden = value & 1u;
                    if (gden == 0)
                    {
                        gdst = 0;
                        hw.gdrom.DisarmDMA();
                    }
                    return 0;
                case 0x005F7418:
                    gdst = value & 1u;
                    if (gdst != 0 && gden != 0) return hw.gdrom.StartDMA();
                    return 0;
                case 0x005F7480: g1rrc = value; return 0;
                case 0x005F7484: g1rwc = value; return 0;
                case 0x005F7488: g1frc = value; return 0;
                case 0x005F748C: g1fwc = value; return 0;
                case 0x005F7490: g1crc = value; return 0;
                case 0x005F7494: g1cwc = value; return 0;
                case 0x005F74A0: g1gdrc = value; return 0;
                case 0x005F74A4: g1gdwc = value; return 0;
                case 0x005F74B4: g1crdyc = value & 1u; return 0;
                case 0x005F74B8:
                    // Upper half must carry the 0x8843 key.
                    if ((value >> 16) == 0x8843u) gdapro = value & 0x7F7Fu;
                    return 0;
                case 0x005F74E4: gdunlock = value; return 0; // boot ROM unlock of the GD-ROM bus
            }
            return hw.Fail($"G1 write {address:X8} ({bits}-bit) is not implemented.");
        }

        //================================================================ G2 0x005F7800
        private readonly uint[] adstag = new uint[4], adstar = new uint[4], adlen = new uint[4], addir = new uint[4];
        private readonly uint[] adtsel = new uint[4], aden = new uint[4], adst = new uint[4], adsusp = new uint[4];
        private readonly uint[] adstagd = new uint[4], adstard = new uint[4], adlend = new uint[4];
        private uint g2dsto, g2trto, g2mdmto, g2mdmw, g2apro;
        // 0x005F78A0-0x005F78B8: G2 bus control words the boot ROM initialises (undocumented).
        private readonly uint[] g2control = new uint[7];

        private void ResetG2()
        {
            Array.Clear(adstag); Array.Clear(adstar); Array.Clear(adlen); Array.Clear(addir);
            Array.Clear(adtsel); Array.Clear(aden); Array.Clear(adst); Array.Clear(adsusp);
            Array.Clear(adstagd); Array.Clear(adstard); Array.Clear(adlend);
            g2dsto = g2trto = g2mdmto = g2mdmw = g2apro = 0;
            Array.Clear(g2control);
        }

        public int ReadG2(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32)
            {
                int narrow = ReadG2(address & ~3u, 32, out uint word);
                value = (word >> (int)((address & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return narrow;
            }
            uint offset = address - 0x005F7800u;
            if (offset < 0x80)
            {
                int ch = (int)(offset >> 5);
                switch (offset & 0x1F)
                {
                    case 0x00: value = adstag[ch]; return 0;
                    case 0x04: value = adstar[ch]; return 0;
                    case 0x08: value = adlen[ch]; return 0;
                    case 0x0C: value = addir[ch]; return 0;
                    case 0x10: value = adtsel[ch]; return 0;
                    case 0x14: value = aden[ch]; return 0;
                    case 0x18: value = adst[ch]; return 0;
                    case 0x1C: value = adsusp[ch]; return 0;
                }
            }
            switch (address)
            {
                case 0x005F7880: value = 0x12; return 0; // G2 bus ID
                case 0x005F7890: value = g2dsto; return 0;
                case 0x005F7894: value = g2trto; return 0;
                case 0x005F7898: value = g2mdmto; return 0;
                case 0x005F789C: value = g2mdmw; return 0;
                case 0x005F78BC: value = g2apro; return 0;
                case >= 0x005F78A0 and <= 0x005F78B8 when (address & 3) == 0:
                    value = g2control[(address - 0x005F78A0) >> 2]; return 0;
            }
            if (offset >= 0xC0 && offset < 0x100)
            {
                int ch = (int)((offset - 0xC0) >> 4);
                switch ((offset - 0xC0) & 0xF)
                {
                    case 0x0: value = adstagd[ch]; return 0;
                    case 0x4: value = adstard[ch]; return 0;
                    case 0x8: value = adlend[ch]; return 0;
                }
            }
            return hw.Fail($"G2 read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteG2(uint address, int bits, uint value)
        {
            if (bits != 32)
            {
                uint shift = (address & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                int current = ReadG2(address & ~3u, 32, out uint word);
                if (current < 0) return current;
                return WriteG2(address & ~3u, 32, (word & ~lanes) | ((value << (int)shift) & lanes));
            }
            uint offset = address - 0x005F7800u;
            if (offset < 0x80)
            {
                int ch = (int)(offset >> 5);
                switch (offset & 0x1F)
                {
                    case 0x00: adstag[ch] = value & 0x1FFFFFE0u; return 0;
                    case 0x04: adstar[ch] = value & 0x1FFFFFE0u; return 0;
                    case 0x08: adlen[ch] = value & 0x81FFFFE0u; return 0;
                    case 0x0C: addir[ch] = value & 1u; return 0;
                    case 0x10: adtsel[ch] = value & 7u; return 0;
                    case 0x14: aden[ch] = value & 1u; if (aden[ch] == 0) adst[ch] = 0; return 0;
                    case 0x18:
                        adst[ch] = value & 1u;
                        // ADTSEL bit 1: the channel starts on a G2DTNRM/G2DTEXT interrupt instead of ADST.
                        if (adst[ch] != 0 && aden[ch] != 0 && (adtsel[ch] & 2u) == 0)
                            return RunG2DMA(ch);
                        return 0;
                    case 0x1C: adsusp[ch] = value & 7u; return 0;
                }
            }
            switch (address)
            {
                case 0x005F7890: g2dsto = value; return 0;
                case 0x005F7894: g2trto = value; return 0;
                case 0x005F7898: g2mdmto = value; return 0;
                case 0x005F789C: g2mdmw = value; return 0;
                case 0x005F78BC:
                    if ((value >> 16) == 0x4659u) g2apro = value & 0x7F7Fu;
                    return 0;
                case >= 0x005F78A0 and <= 0x005F78B8 when (address & 3) == 0:
                    g2control[(address - 0x005F78A0) >> 2] = value; return 0;
            }
            return hw.Fail($"G2 write {address:X8} ({bits}-bit) is not implemented.");
        }

        private int RunG2DMA(int ch)
        {
            uint length = adlen[ch] & 0x01FFFFE0u;
            uint g2 = adstag[ch], root = adstar[ch];
            bool toRoot = addir[ch] != 0;
            if (hw.sh4.tlb.Transfer(toRoot ? g2 : root, toRoot ? root : g2, length) < 0)
                return hw.Fail($"G2 DMA channel {ch} between {root:X8} and {g2:X8} ({length:X} bytes) failed.");
            adstagd[ch] = g2 + length;
            adstard[ch] = root + length;
            adlend[ch] = 0;
            adst[ch] = 0;
            // ADLEN bit 31: clear ADEN at the end of the transfer.
            if ((adlen[ch] & 0x80000000u) != 0) aden[ch] = 0;
            istnrm |= 1u << (IRQ_G2_AICA + ch);
            UpdateIRL();
            return 0;
        }

        //================================================================ PVR DMA 0x005F7C00
        private uint pdstap, pdstar, pdlen, pddir, pdtsel, pden, pdst, pdapro, pdstapd, pdstard, pdlend;

        private void ResetPVRIF()
        {
            pdstap = pdstar = pdlen = pddir = pdtsel = pden = pdst = pdapro = pdstapd = pdstard = pdlend = 0;
        }

        public int ReadPVRIF(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32)
            {
                int narrow = ReadPVRIF(address & ~3u, 32, out uint word);
                value = (word >> (int)((address & 3u) * 8)) & (bits == 16 ? 0xFFFFu : 0xFFu);
                return narrow;
            }
            switch (address)
            {
                case 0x005F7C00: value = pdstap; return 0;
                case 0x005F7C04: value = pdstar; return 0;
                case 0x005F7C08: value = pdlen; return 0;
                case 0x005F7C0C: value = pddir; return 0;
                case 0x005F7C10: value = pdtsel; return 0;
                case 0x005F7C14: value = pden; return 0;
                case 0x005F7C18: value = pdst; return 0;
                case 0x005F7C80: value = pdapro; return 0;
                case 0x005F7CF0: value = pdstapd; return 0;
                case 0x005F7CF4: value = pdstard; return 0;
                case 0x005F7CF8: value = pdlend; return 0;
            }
            return hw.Fail($"PVR-IF read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WritePVRIF(uint address, int bits, uint value)
        {
            if (bits != 32)
            {
                uint shift = (address & 3u) * 8, lanes = (bits == 16 ? 0xFFFFu : 0xFFu) << (int)shift;
                int current = ReadPVRIF(address & ~3u, 32, out uint word);
                if (current < 0) return current;
                return WritePVRIF(address & ~3u, 32, (word & ~lanes) | ((value << (int)shift) & lanes));
            }
            switch (address)
            {
                case 0x005F7C00: pdstap = value & 0x1FFFFFE0u; return 0;
                case 0x005F7C04: pdstar = value & 0x1FFFFFE0u; return 0;
                case 0x005F7C08: pdlen = value & 0x00FFFFE0u; return 0;
                case 0x005F7C0C: pddir = value & 1u; return 0;
                case 0x005F7C10:
                    // 1: the DMA starts on a PDTNRM/PDTEXT interrupt instead of PDST.
                    pdtsel = value & 1u;
                    return 0;
                case 0x005F7C14: pden = value & 1u; if (pden == 0) pdst = 0; return 0;
                case 0x005F7C18:
                    pdst = value & 1u;
                    if (pdst != 0 && pden != 0 && pdtsel == 0) return RunPVRDMA();
                    return 0;
                case 0x005F7C80:
                    if ((value >> 16) == 0x6702u) pdapro = value & 0x7F7Fu;
                    return 0;
            }
            return hw.Fail($"PVR-IF write {address:X8} ({bits}-bit) is not implemented.");
        }

        private int RunPVRDMA()
        {
            bool toRoot = pddir != 0;
            if (hw.sh4.tlb.Transfer(toRoot ? pdstap : pdstar, toRoot ? pdstar : pdstap, pdlen) < 0)
                return hw.Fail($"PVR DMA between {pdstar:X8} and {pdstap:X8} ({pdlen:X} bytes) failed.");
            pdstapd = pdstap + pdlen;
            pdstard = pdstar + pdlen;
            pdlend = 0;
            pdst = 0;
            istnrm |= 1u << IRQ_PVR_DMA;
            UpdateIRL();
            return 0;
        }
    }
}
