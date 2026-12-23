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
            writer.Write(heldLine);
            foreach (ushort raw in held) writer.Write(raw);
        }

        internal void LoadState(BinaryReader reader, int version)
        {
            ClearICache();
            Position = reader.ReadUInt32();
            runState->Count = reader.ReadInt64();
            runState->Opcode = reader.ReadUInt32();
            runState->DelayTarget = reader.ReadUInt32();
            runState->isBranching = reader.ReadByte();
            runState->Sleeping = reader.ReadBoolean();
            if (version < 10) return;
            heldLine = reader.ReadInt32();
            for (int i = 0; i < held.Length; i++) held[i] = reader.ReadUInt16();
        }
    }
}
