using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Halted);
            w.Write(runState->Count);
            w.Write(runState->Address);
            w.Write(runState->Opcode);
        }
        internal void ReadState(BinaryReader r)
        {
            Halted = r.ReadBoolean();
            runState->Count = r.ReadInt64();
            runState->Address = r.ReadUInt32();
            runState->Opcode = r.ReadUInt32();
            int bank = (*CPSR & 31) switch { 0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0 };
            SPSR = bank == 0 ? null : banked + bank * 3 + 2;
            for (int i = 0; i < RegionCaches.Length; i++) { Array.Clear(RegionCaches[i]); Array.Clear(RegionXCaches[i]); Array.Clear(DecodedPages[i]); }
            CacheCounter = RecacheCounter = 0;
            LastError = string.Empty;
            tlb.ResetMappings();
        }
    }
}
