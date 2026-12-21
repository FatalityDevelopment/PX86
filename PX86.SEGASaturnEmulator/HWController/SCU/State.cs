using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class SCU
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(IMS);
            writer.Write(IST);
            writer.Write(latchedVector);
            writer.Write(timer0Compare);
            writer.Write(timer0Count);
            writer.Write(timer1Set);
            writer.Write(timerMode);
            writer.Write(abus0);
            writer.Write(abus1);
            writer.Write(abusRefresh);
            writer.Write(sdramSelect);
            writer.Write(latchedLevel);
            writer.Write(timer1Cycles);
            writer.Write(activeDMA);
            writer.Write(abusAcknowledged);
            writer.Write(MemoryMarshal.AsBytes(dma.AsSpan()));
            dsp.DumpState(writer);
        }

        internal void LoadState(BinaryReader reader)
        {
            IMS = reader.ReadUInt32();
            IST = reader.ReadUInt32();
            latchedVector = reader.ReadUInt32();
            timer0Compare = reader.ReadUInt32();
            timer0Count = reader.ReadUInt32();
            timer1Set = reader.ReadUInt32();
            timerMode = reader.ReadUInt32();
            abus0 = reader.ReadUInt32();
            abus1 = reader.ReadUInt32();
            abusRefresh = reader.ReadUInt32();
            sdramSelect = reader.ReadUInt32();
            latchedLevel = reader.ReadInt32();
            timer1Cycles = reader.ReadInt32();
            activeDMA = reader.ReadInt32();
            abusAcknowledged = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(dma.AsSpan()));
            dsp.LoadState(reader);
            // Older states removed the selected source from IST before vector
            // acquisition. Restore that pending source without changing the layout.
            if (latchedLevel != 0 && (latchedVector >= 0x40 && latchedVector <= 0x4D || latchedVector == 0x50))
                IST |= 1u << (int)(latchedVector - 0x40);
            LatchInterrupt();
            DMAError = string.Empty;

        }
    }
}
