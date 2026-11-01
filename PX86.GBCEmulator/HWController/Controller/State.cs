using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Controller 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(buttons);
            writer.Write(previous);
            writer.Write(WakeRequested);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            buttons = reader.ReadInt32();
            previous = reader.ReadByte();
            WakeRequested = reader.ReadBoolean();
        }
    }
}
