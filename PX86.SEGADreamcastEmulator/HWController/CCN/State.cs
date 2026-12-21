namespace PX86.SEGADreamcastEmulator.HWController
{
    public sealed unsafe partial class Ccn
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
            if (stream.Position != stream.Length) throw new InvalidDataException("Invalid Ccn state.");
        }

        internal void WriteState(BinaryWriter writer)
        {
            writer.Put(storeQueues);
            writer.Write(OCRAM);
            writer.Write(Tra); writer.Write(Expevt); writer.Write(Intevt); writer.Write(Tea);
            writer.Put<uint>([pteh, ptel, ttb, mmucr, ccr, ptea, qacr0, qacr1, basra, basrb]);
            writer.Put(utlbAddress); writer.Put(utlbData); writer.Put(utlbAssistance); writer.Write(itlbReplace);
            writer.Put(itlbAddress); writer.Put(itlbData);
            writer.Put(pmcr); writer.Put(performanceCount); writer.Put(performanceBase);
        }

        internal void ReadState(BinaryReader reader)
        {
            UnmapAll();
            reader.Get(storeQueues);
            reader.BaseStream.ReadExactly(OCRAM);
            Tra = reader.ReadUInt32(); Expevt = reader.ReadUInt32(); Intevt = reader.ReadUInt32(); Tea = reader.ReadUInt32();
            Span<uint> u = stackalloc uint[10];
            reader.Get(u);
            pteh = u[0]; ptel = u[1]; ttb = u[2]; mmucr = u[3]; ccr = u[4]; ptea = u[5]; qacr0 = u[6]; qacr1 = u[7]; basra = u[8]; basrb = u[9];
            reader.Get(utlbAddress); reader.Get(utlbData); reader.Get(utlbAssistance); itlbReplace = reader.ReadInt32() & 3;
            reader.Get(itlbAddress); reader.Get(itlbData);
            // The page table follows MMUCR.AT; the SH4 (loaded first) finds its fetch page again in
            // the UTLB just read.
            hw.sh4.tlb.SetTranslation((mmucr & 1u) != 0);
            hw.sh4.Position = hw.sh4.Position;
            reader.Get(pmcr); reader.Get(performanceCount); reader.Get(performanceBase);
        }
    }
}
