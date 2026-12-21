using System.IO;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        internal void WriteState(BinaryWriter writer)
        {
            for (int i = 0; i < 32; i++) writer.Write(gpr[i]);
            // Preserve the original pending-branch fields and save-state layout.
            writer.Write(State->IsBranching != 0);
            writer.Write(State->BranchTarget);
            writer.Write(false);
            writer.Write(0u);
            for (int i = 0; i < 32 * 8; i++) writer.Write(vector[i]);
            for (int i = 0; i < 8; i++) writer.Write(ReadAccumulator(i));
            writer.Write(State->Vco);
            writer.Write(State->Vcc);
            writer.Write(State->Vce);
            writer.Write(State->DividerInput);
            writer.Write(State->DividerResult);
            writer.Write(State->DividerHigh != 0);
            writer.Write(State->Stages.S0);
            writer.Write(State->Stages.S1);
            writer.Write(State->Stages.V0);
            writer.Write(State->Stages.V1);
            writer.Write(State->Stages.V2);
            writer.Write(singleIssue);
        }

        internal void ReadState(BinaryReader reader, int version)
        {
            for (int i = 0; i < 32; i++) gpr[i] = reader.ReadUInt32();
            State->IsBranching = reader.ReadBoolean() ? (byte)1 : (byte)0;
            State->BranchTarget = reader.ReadUInt32() & 0xffc;
            reader.ReadBoolean();
            reader.ReadUInt32();
            executed = sliceLimit = faultCode = 0;
            for (int i = 0; i < 32 * 8; i++) vector[i] = reader.ReadUInt16();
            for (int i = 0; i < 8; i++) WriteAccumulator(i, reader.ReadInt64());
            State->Vco = reader.ReadUInt16();
            State->Vcc = reader.ReadUInt16();
            State->Vce = reader.ReadByte();
            State->DividerInput = reader.ReadInt32();
            State->DividerResult = reader.ReadInt32();
            State->DividerHigh = reader.ReadBoolean() ? (byte)1 : (byte)0;
            State->Stages.S0 = version >= 22 ? reader.ReadUInt32() : 0;
            State->Stages.S1 = version >= 22 ? reader.ReadUInt32() : 0;
            State->Stages.V0 = version >= 24 ? reader.ReadUInt32() : 0;
            State->Stages.V1 = version >= 24 ? reader.ReadUInt32() : 0;
            State->Stages.V2 = version >= 24 ? reader.ReadUInt32() : 0;
            singleIssue = version >= 24 ? reader.ReadBoolean() : State->IsBranching != 0;
            System.Runtime.InteropServices.NativeMemory.Clear(instructionCache, 1024 * (nuint)sizeof(PX86.RSP.ICacheEntry));
            JITx86_RSP.ResetJitMetadata();
            FaultPC = FaultInstruction = 0;
            FaultIndex = -1;
        }
    }
}
