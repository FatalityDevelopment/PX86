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

        // The UseBIOS flag behind the registers, the run position and the three run flags.
        internal static bool StateUsesBIOS(byte[] data) => data[Memory.RAM.CPU_REGISTERS.Length + 19] != 0;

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
            // Same 31-byte record as before IRQ frames moved onto the IRQ stack. Kind 2 carries the
            // wait address; kinds 0/1 are older states (1 = ISR in flight with its frame stored here).
            private const byte StateKind = 2;

            internal void DumpState(BinaryWriter writer)
            {
                writer.Write(WaitMask);
                writer.Write(StateKind);
                writer.Write(WaitAddress);
                for (int i = 0; i < 6; i++) writer.Write(0u);
            }

            internal void LoadState(BinaryReader reader)
            {
                WaitMask = reader.ReadUInt16();
                byte kind = reader.ReadByte();
                uint address = reader.ReadUInt32();
                uint status = reader.ReadUInt32();
                Span<uint> saved = stackalloc uint[5];
                for (int i = 0; i < saved.Length; i++) saved[i] = reader.ReadUInt32();

                if (kind == StateKind)
                {
                    WaitAddress = address;
                    return;
                }

                // Older states waited at the IRQ return address, or at PC when no ISR was running.
                WaitAddress = WaitMask == 0 ? NotWaiting : kind == 1 ? address : cpu.runState->Address;
                if (kind == 1)
                    ConvertLegacyIRQ(address, status, saved);
            }
        }

    }
}
