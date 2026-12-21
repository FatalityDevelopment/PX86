using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(Position);
            writer.Write(runState->Count);
            writer.Write(runState->Opcode);
            writer.Write(runState->DelayTarget);
            writer.Write(runState->isBranching);
            writer.Write(runState->Sleeping);
        }

        internal void LoadState(BinaryReader reader)
        {
            ClearICache();
            Position = reader.ReadUInt32();
            runState->Count = reader.ReadInt64();
            runState->Opcode = reader.ReadUInt32();
            runState->DelayTarget = reader.ReadUInt32();
            runState->isBranching = reader.ReadByte();
            runState->Sleeping = reader.ReadBoolean();
        }
    }
}
