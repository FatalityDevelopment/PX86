using System.IO;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        internal void WriteState(BinaryWriter writer)
        {
            foreach (ulong value in RAM.CPU_REGISTERS) writer.Write(value);
            foreach (ulong value in FPU_REGISTERS) writer.Write(value);
            writer.Write(runState->FCR31);
            writer.Write(runState->GlobalIndex);
            writer.Write(runState->BranchIndex);
            writer.Write(runState->BranchPending);
            writer.Write(runState->SkipDelay);
            writer.Write(runState->Redirect);
            writer.Write(runState->Linked);
            writer.Write(runState->CountPhase);
            writer.Write(runState->ExceptionCoprocessor);
            writer.Write(*tlb.Mode);
            foreach (TLB.Entry entry in tlb.Entries)
            {
                writer.Write(entry.EntryHi);
                writer.Write(entry.EntryLo0);
                writer.Write(entry.EntryLo1);
                writer.Write(entry.PageMask);
                writer.Write(entry.Defined);
            }
        }

        internal void ReadState(BinaryReader reader)
        {
            for (int i = 0; i < RAM.CPU_REGISTERS.Length; i++) RAM.CPU_REGISTERS[i] = reader.ReadUInt64();
            for (int i = 0; i < FPU_REGISTERS.Length; i++) FPU_REGISTERS[i] = reader.ReadUInt64();
            runState->FCR31 = reader.ReadUInt32();
            runState->GlobalIndex = reader.ReadUInt64();
            runState->BranchIndex = reader.ReadUInt64();
            runState->BranchPending = reader.ReadByte();
            runState->SkipDelay = reader.ReadByte();
            runState->Redirect = reader.ReadByte();
            runState->Linked = reader.ReadByte();
            runState->CountPhase = reader.ReadByte();
            runState->ExceptionCoprocessor = reader.ReadByte();
            *tlb.Mode = reader.ReadByte();
            runState->RefreshedStatus = NoRefreshedStatus;
            for (int i = 0; i < tlb.Entries.Length; i++)
            {
                tlb.Entries[i] = new TLB.Entry
                {
                    EntryHi = reader.ReadUInt64(),
                    EntryLo0 = reader.ReadUInt32(),
                    EntryLo1 = reader.ReadUInt32(),
                    PageMask = reader.ReadUInt32(),
                    Defined = reader.ReadByte()
                };
            }
            InvalidateInstructionCache();

            tlb.Invalidate();
            LastError = string.Empty;
        }
    }
}
