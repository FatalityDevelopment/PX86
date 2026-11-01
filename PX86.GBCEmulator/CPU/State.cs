using System.IO;

namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(runState->Address);
            writer.Write(SP);
            writer.Write(IME);
            writer.Write(Halted);
            writer.Write(Stopped);
            writer.Write(Locked);
            writer.Write(HaltBug);
            writer.Write(enableDelay);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            runState->Address = reader.ReadUInt16();
            runState->GlobalIndex = runState->Address;
            SP = reader.ReadUInt16();
            IME = reader.ReadBoolean();
            Halted = reader.ReadBoolean();
            Stopped = reader.ReadBoolean();
            Locked = reader.ReadBoolean();
            HaltBug = reader.ReadBoolean();
            enableDelay = reader.ReadInt32();
        }
    }
}
