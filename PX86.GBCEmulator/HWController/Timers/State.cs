using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Timers 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Divider);
            writer.Write(reloadDelay);
            writer.Write(reloaded);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            Divider = reader.ReadUInt16();
            reloadDelay = reader.ReadInt32();
            reloaded = reader.ReadBoolean();
        }
    }
}
