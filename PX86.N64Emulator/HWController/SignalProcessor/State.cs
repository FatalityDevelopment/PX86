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
            Processor.ReadState(r, version);
            // Version 19 contained deferred DMA work. Older snapshots may have
            // saved before that work reached RDRAM or SP memory. Retire it now
            // while restoring into the immediate-completion model.
            if (version == 19)
            {
                bool busy = r.ReadBoolean();
                bool full = r.ReadBoolean();
                r.ReadInt64();
                DmaTransfer current = ReadTransfer(r);
                DmaTransfer queued = ReadTransfer(r);
                r.ReadUInt32(); r.ReadUInt32();
                r.ReadBoolean(); r.ReadBoolean();
                if (busy && current.Count != 0 && current.Count <= 256 && current.Length >= 8 && current.Length <= 4096)
                    CompleteTransfer(ref current);
                if (full && queued.Count != 0 && queued.Count <= 256 && queued.Length >= 8 && queued.Length <= 4096)
                    CompleteTransfer(ref queued);
            }
            State->Status &= ~12u;
        }

        private static DmaTransfer ReadTransfer(BinaryReader r)
        {
            return new DmaTransfer
            {
                MemAddress = r.ReadUInt32(), DramAddress = r.ReadUInt32(),
                Length = r.ReadUInt32(), Count = r.ReadUInt32(),
                Skip = r.ReadUInt32(), ToRdram = r.ReadBoolean()
            };
        }
    }
}
