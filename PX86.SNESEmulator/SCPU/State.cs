using System;
using System.IO;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(runState->Count);
            writer.Write(runState->Opcode);
            writer.Write(runState->Stopped);
            writer.Write(runState->Waiting);
            writer.Write(runState->Emulation);
            writer.Write(runState->IRQ);
            writer.Write(runState->NMI);
            writer.Write(Memory.RAM.CPU_REGISTERS_SCPU);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            runState->Count = reader.ReadInt64();
            runState->Opcode = reader.ReadByte();
            runState->Stopped = reader.ReadBoolean();
            runState->Waiting = reader.ReadBoolean();
            runState->Emulation = reader.ReadBoolean();
            runState->IRQ = reader.ReadBoolean();
            runState->NMI = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(Memory.RAM.CPU_REGISTERS_SCPU);
            runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
        }
    }
}
