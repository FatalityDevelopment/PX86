using System;
using System.IO;

namespace PX86.NESEmulator.CPU
{
    public unsafe sealed partial class CPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(A);
                writer.Write(X);
                writer.Write(Y);
                writer.Write(SP);
                writer.Write(P);
                writer.Write(runState->Address);
                writer.Write(Jammed);
                writer.Write(irqMaskAtPoll);

            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                A = reader.ReadByte();
                X = reader.ReadByte();
                Y = reader.ReadByte();
                SP = reader.ReadByte();
                P = reader.ReadByte();
                runState->Address = reader.ReadUInt16();
            runState->GlobalIndex = runState->Address;
                Jammed = reader.ReadBoolean();
                irqMaskAtPoll = stream.Position < stream.Length ? reader.ReadInt32() : -1;

        }
    }
}
