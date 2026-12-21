using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class SCUDSP
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(PC);
            writer.Write(TOP);
            writer.Write(hostAddress);
            writer.Write(LOP);
            writer.Write(flags);
            writer.Write(RA0);
            writer.Write(WA0);
            writer.Write(dmaAddress);
            writer.Write(dmaCount);
            writer.Write(dmaStep);
            writer.Write(RX);
            writer.Write(RY);
            writer.Write(phase);
            writer.Write(branch);
            writer.Write(repeat);
            writer.Write(dmaBank);
            writer.Write(dmaProgramIndex);
            writer.Write(A);
            writer.Write(P);
            writer.Write(ALU);
            writer.Write(MUL);
            writer.Write(paused);
            writer.Write(step);
            writer.Write(dmaWrite);
            writer.Write(dmaHold);
            writer.Write(dmaProgramLead);
            writer.Write(MemoryMarshal.AsBytes(CT.AsSpan()));

        }

        internal void LoadState(BinaryReader reader)
        {
            PC = reader.ReadByte();
            TOP = reader.ReadByte();
            hostAddress = reader.ReadByte();
            LOP = reader.ReadUInt16();
            flags = reader.ReadUInt32();
            RA0 = reader.ReadUInt32();
            WA0 = reader.ReadUInt32();
            dmaAddress = reader.ReadUInt32();
            dmaCount = reader.ReadUInt32();
            dmaStep = reader.ReadUInt32();
            RX = reader.ReadInt32();
            RY = reader.ReadInt32();
            phase = reader.ReadInt32();
            branch = reader.ReadInt32();
            repeat = reader.ReadInt32();
            dmaBank = reader.ReadInt32();
            dmaProgramIndex = reader.ReadInt32();
            A = reader.ReadInt64();
            P = reader.ReadInt64();
            ALU = reader.ReadInt64();
            MUL = reader.ReadInt64();
            paused = reader.ReadBoolean();
            step = reader.ReadBoolean();
            dmaWrite = reader.ReadBoolean();
            dmaHold = reader.ReadBoolean();
            dmaProgramLead = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(CT.AsSpan()));
            Array.Clear(ICache);
            Array.Clear(XCache);
            Error = string.Empty;

        }
    }
}
