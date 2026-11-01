using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class SP
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(MemAddress); w.Write(DramAddress); w.Write(ReadLength); w.Write(WriteLength);
            w.Write(State->Status); w.Write(Semaphore); w.Write(State->PC);
            Processor.WriteState(w);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            MemAddress = r.ReadUInt32(); DramAddress = r.ReadUInt32();
            ReadLength = r.ReadUInt32(); WriteLength = r.ReadUInt32();
            State->Status = r.ReadUInt32(); Semaphore = r.ReadUInt32(); State->PC = r.ReadUInt32();
            if (version < 3) r.ReadInt32();
            Processor.ReadState(r);
        }
    }
}
