using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.M68000
{
    public unsafe partial class M68000
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(Stopped);
            writer.Write(Position);
            writer.Write(runState->Count);
            writer.Write(runState->Opcode);
        }

        internal void LoadState(BinaryReader reader)
        {
            Stopped = reader.ReadBoolean();
            Position = reader.ReadUInt32();
            runState->Count = reader.ReadInt64();
            runState->Opcode = reader.ReadUInt32();
            // Raw instruction and extension words are verified by the existing cache before execution.
            LastError = string.Empty;

        }
    }
}
