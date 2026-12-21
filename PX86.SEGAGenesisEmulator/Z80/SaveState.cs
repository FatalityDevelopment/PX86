using System.IO;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(RAM.Z80_REGISTERS);
            w.Write(Halted);
            w.Write(runState->Count);
            w.Write(runState->Opcode);
            w.Write(InterruptDelay);
            w.Write(runState->ClocksRemaining);
        }

        internal void ReadState(BinaryReader r, int version)
        {
            r.BaseStream.ReadExactly(RAM.Z80_REGISTERS);
            if (*IFF1 > 1 || *IFF2 > 1 || *IM > 2)
                throw new InvalidDataException("Invalid Genesis Z80 interrupt state.");
            Halted = r.ReadBoolean();
            runState->Count = r.ReadInt64();
            synchronizedCount = 0;
            SliceCycles = 0;
            instructionClocks = 0;
            runState->Opcode = r.ReadUInt32();
            runState->Address = GPr[PC].u16;
            InterruptDelay = r.ReadInt32();
            runState->ClocksRemaining = version >= 6 ? r.ReadInt32() : 0;
            if ((uint)runState->ClocksRemaining > 0x40020)
                throw new InvalidDataException("Invalid Genesis Z80 machine cycle state.");

            LastError = string.Empty;
        }
    }
}
