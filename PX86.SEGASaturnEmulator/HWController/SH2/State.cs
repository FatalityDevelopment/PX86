using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public partial class SH2OnChip
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(CCR);
            writer.Write(SBYCR);
            writer.Write(RTCSR);
            writer.Write(RTCNT);
            writer.Write(RTCOR);
            writer.Write(SMR);
            writer.Write(BRR);
            writer.Write(SCR);
            writer.Write(TDR);
            writer.Write(SSR);
            writer.Write(RDR);
            writer.Write(sciFlagsRead);
            writer.Write(TIER);
            writer.Write(FTCSR);
            writer.Write(TCR);
            writer.Write(TOCR);
            writer.Write(FRTTemp);
            writer.Write(frtFlagsRead);
            writer.Write(WTCSR);
            writer.Write(WTCNT);
            writer.Write(RSTCSR);
            writer.Write(BCR1);
            writer.Write(BCR2);
            writer.Write(WCR);
            writer.Write(MCR);
            writer.Write(SDRAMMode);
            writer.Write(IPRA);
            writer.Write(IPRB);
            writer.Write(VCRA);
            writer.Write(VCRB);
            writer.Write(VCRC);
            writer.Write(VCRD);
            writer.Write(VCRWDT);
            writer.Write(ICR);
            writer.Write(FRC);
            writer.Write(OCRA);
            writer.Write(OCRB);
            writer.Write(FICR);
            writer.Write(DVSR);
            writer.Write(DVDNTH);
            writer.Write(DVDNTL);
            writer.Write(DVCR);
            writer.Write(VCRDIV);
            writer.Write(DMAOR);
            writer.Write(dmaFlagsRead);
            writer.Write(refreshPhase);
            writer.Write(sciCyclesRemaining);
            writer.Write(frtPhase);
            writer.Write(wdtPhase);
            writer.Write(NmiPending);
            writer.Write(refreshFlagRead);
            writer.Write(sciReceiving);
            writer.Write(wdtFlagRead);
            writer.Write(resetFlagRead);
            writer.Write(dmaNext1);
            writer.Write(DMAAddressErrorPending);
            writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref dma0, 1)));
            writer.Write(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref dma1, 1)));

        }

        internal void LoadState(BinaryReader reader)
        {
            CCR = reader.ReadByte();
            SBYCR = reader.ReadByte();
            RTCSR = reader.ReadByte();
            RTCNT = reader.ReadByte();
            RTCOR = reader.ReadByte();
            SMR = reader.ReadByte();
            BRR = reader.ReadByte();
            SCR = reader.ReadByte();
            TDR = reader.ReadByte();
            SSR = reader.ReadByte();
            RDR = reader.ReadByte();
            sciFlagsRead = reader.ReadByte();
            TIER = reader.ReadByte();
            FTCSR = reader.ReadByte();
            TCR = reader.ReadByte();
            TOCR = reader.ReadByte();
            FRTTemp = reader.ReadByte();
            frtFlagsRead = reader.ReadByte();
            WTCSR = reader.ReadByte();
            WTCNT = reader.ReadByte();
            RSTCSR = reader.ReadByte();
            BCR1 = reader.ReadUInt16();
            BCR2 = reader.ReadUInt16();
            WCR = reader.ReadUInt16();
            MCR = reader.ReadUInt16();
            SDRAMMode = reader.ReadUInt16();
            IPRA = reader.ReadUInt16();
            IPRB = reader.ReadUInt16();
            VCRA = reader.ReadUInt16();
            VCRB = reader.ReadUInt16();
            VCRC = reader.ReadUInt16();
            VCRD = reader.ReadUInt16();
            VCRWDT = reader.ReadUInt16();
            ICR = reader.ReadUInt16();
            FRC = reader.ReadUInt16();
            OCRA = reader.ReadUInt16();
            OCRB = reader.ReadUInt16();
            FICR = reader.ReadUInt16();
            DVSR = reader.ReadUInt32();
            DVDNTH = reader.ReadUInt32();
            DVDNTL = reader.ReadUInt32();
            DVCR = reader.ReadUInt32();
            VCRDIV = reader.ReadUInt32();
            DMAOR = reader.ReadUInt32();
            dmaFlagsRead = reader.ReadUInt32();
            refreshPhase = reader.ReadInt32();
            sciCyclesRemaining = reader.ReadInt32();
            frtPhase = reader.ReadInt32();
            wdtPhase = reader.ReadInt32();
            NmiPending = reader.ReadBoolean();
            refreshFlagRead = reader.ReadBoolean();
            sciReceiving = reader.ReadBoolean();
            wdtFlagRead = reader.ReadBoolean();
            resetFlagRead = reader.ReadBoolean();
            dmaNext1 = reader.ReadBoolean();
            DMAAddressErrorPending = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref dma0, 1)));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(MemoryMarshal.CreateSpan(ref dma1, 1)));
            DMAError = string.Empty;

        }
    }
}
