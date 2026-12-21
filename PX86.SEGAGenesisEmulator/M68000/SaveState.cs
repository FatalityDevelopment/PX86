using System.IO;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(RAM.M68000_REGISTERS);
            w.Write(Stopped);
            w.Write(runState->Count);
            w.Write(runState->Opcode);
        }

        internal void ReadState(BinaryReader r)
        {
            r.BaseStream.ReadExactly(RAM.M68000_REGISTERS);
            Stopped = r.ReadBoolean();
            runState->Count = r.ReadInt64();
            SliceCycles = 0;
            SliceOverrun = 0;
            runState->Opcode = r.ReadUInt32();
            runState->Address = GPr[PC].u32;

            LastError = string.Empty;
        }
    }
}
