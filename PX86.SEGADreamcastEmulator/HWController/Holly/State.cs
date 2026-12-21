namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Holly
    {
        public byte[] DumpState()
        {
            using MemoryStream stream = new();
            using BinaryWriter writer = new(stream);
            WriteState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] stateData)
        {
            using MemoryStream stream = new(stateData, false);
            using BinaryReader reader = new(stream);
            ReadState(reader);
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Holly state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put<uint>([istnrm, istext, isterr, iml2nrm, iml2ext, iml2err, iml4nrm, iml4ext, iml4err, iml6nrm, iml6ext, iml6err,
                pdtnrm, pdtext, g2dtnrm, g2dtext, c2dstat, c2dlen, c2dst, sdstaw, sdbaaw, sdwlt, sdlas,
                dbreqm, bavlwc, c2dpryc, c2dmaxl, lmmode0, lmmode1, rbsplt, unknown68A4, unknown68AC, unknown693C]);
            // G1 / GD-DMA
            writer.Put<uint>([gdstar, gdlen, gddir, gden, gdst, gdstard, gdlend,
                g1rrc, g1rwc, g1frc, g1fwc, g1crc, g1cwc, g1gdrc, g1gdwc, g1crdyc, gdapro, gdunlock]);
            // G2 DMA
            writer.Put(adstag); writer.Put(adstar); writer.Put(adlen); writer.Put(addir);
            writer.Put(adtsel); writer.Put(aden); writer.Put(adst); writer.Put(adsusp);
            writer.Put(adstagd); writer.Put(adstard); writer.Put(adlend);
            writer.Put<uint>([g2dsto, g2trto, g2mdmto, g2mdmw, g2apro]);
            writer.Put(g2control);
            // PVR DMA
            writer.Put<uint>([pdstap, pdstar, pdlen, pddir, pdtsel, pden, pdst, pdapro, pdstapd, pdstard, pdlend]);
            writer.Write(sddiv); writer.Write(resetRequested);
        }

        internal void ReadState(BinaryReader reader)
        {
            Span<uint> v = stackalloc uint[33];
            reader.Get(v);
            istnrm = v[0]; istext = v[1]; isterr = v[2];
            iml2nrm = v[3]; iml2ext = v[4]; iml2err = v[5]; iml4nrm = v[6]; iml4ext = v[7]; iml4err = v[8];
            iml6nrm = v[9]; iml6ext = v[10]; iml6err = v[11];
            pdtnrm = v[12]; pdtext = v[13]; g2dtnrm = v[14]; g2dtext = v[15];
            c2dstat = v[16]; c2dlen = v[17]; c2dst = v[18];
            sdstaw = v[19]; sdbaaw = v[20]; sdwlt = v[21]; sdlas = v[22];
            dbreqm = v[23]; bavlwc = v[24]; c2dpryc = v[25]; c2dmaxl = v[26]; lmmode0 = v[27]; lmmode1 = v[28]; rbsplt = v[29];
            unknown68A4 = v[30]; unknown68AC = v[31]; unknown693C = v[32];
            reader.Get(v[..18]);
            gdstar = v[0]; gdlen = v[1]; gddir = v[2]; gden = v[3]; gdst = v[4]; gdstard = v[5]; gdlend = v[6];
            g1rrc = v[7]; g1rwc = v[8]; g1frc = v[9]; g1fwc = v[10]; g1crc = v[11]; g1cwc = v[12];
            g1gdrc = v[13]; g1gdwc = v[14]; g1crdyc = v[15]; gdapro = v[16]; gdunlock = v[17];
            reader.Get(adstag); reader.Get(adstar); reader.Get(adlen); reader.Get(addir);
            reader.Get(adtsel); reader.Get(aden); reader.Get(adst); reader.Get(adsusp);
            reader.Get(adstagd); reader.Get(adstard); reader.Get(adlend);
            reader.Get(v[..5]);
            g2dsto = v[0]; g2trto = v[1]; g2mdmto = v[2]; g2mdmw = v[3]; g2apro = v[4];
            reader.Get(g2control);
            reader.Get(v[..11]);
            pdstap = v[0]; pdstar = v[1]; pdlen = v[2]; pddir = v[3]; pdtsel = v[4]; pden = v[5];
            pdst = v[6]; pdapro = v[7]; pdstapd = v[8]; pdstard = v[9]; pdlend = v[10];
            sddiv = reader.ReadUInt32(); resetRequested = reader.ReadBoolean();
            // Triggers fire on interrupts raised after this point.
            triggerNrm = istnrm;
            triggerExt = istext;
        }
    }
}
