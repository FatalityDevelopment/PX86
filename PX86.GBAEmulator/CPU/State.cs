using System;
using System.IO;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Memory.RAM.CPU_REGISTERS);
            writer.Write(runState->Count);
            writer.Write(runState->Address);
            writer.Write(runState->Opcode);
            writer.Write(runState->Halted);
            writer.Write(runState->Stopped);
            writer.Write(runState->Sequential);
            writer.Write(UseBIOS);
            noBios.DumpState(writer);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            reader.BaseStream.ReadExactly(Memory.RAM.CPU_REGISTERS);
            runState->Count = reader.ReadInt64();
            runState->Address = reader.ReadUInt32();
            runState->Opcode = reader.ReadUInt32();
            runState->Halted = reader.ReadBoolean();
            runState->Stopped = reader.ReadBoolean();
            runState->Sequential = reader.ReadBoolean();
            UseBIOS = reader.ReadBoolean();
            noBios.LoadState(reader);
            // The register pin and banked-register backing remain at the same address.
            int bank = (*CPSR & 31) switch { 0x11 => 1, 0x12 => 2, 0x13 => 3, 0x17 => 4, 0x1B => 5, _ => 0 };
            SPSR = bank == 0 ? null : banked + bank * 3 + 2;

            uint address = runState->Address;
            runState->GlobalIndex = RAMIndex(address);
        }

        private unsafe sealed partial class NoBios
        {
            internal void DumpState(BinaryWriter writer)
            {
                writer.Write(WaitMask);
                writer.Write(IRQActive);
                writer.Write(hleIRQReturn);
                writer.Write(hleIRQStatus);
                foreach (uint value in hleIRQSaved) writer.Write(value);
            }

            internal void LoadState(BinaryReader reader)
            {
                WaitMask = reader.ReadUInt16();
                IRQActive = reader.ReadBoolean();
                hleIRQReturn = reader.ReadUInt32();
                hleIRQStatus = reader.ReadUInt32();
                for (int i = 0; i < hleIRQSaved.Length; i++) hleIRQSaved[i] = reader.ReadUInt32();
            }
        }

    }
}
