using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class DMAC 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(oamSource);
            writer.Write(oamIndex);
            writer.Write(oamClock);
            writer.Write(source);
            writer.Write(destination);
            writer.Write(blocks);
            writer.Write(blockBytes);
            writer.Write(videoClock);
            writer.Write(hblank);
            writer.Write(OAMActive);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            oamSource = reader.ReadInt32();
            oamIndex = reader.ReadInt32();
            oamClock = reader.ReadInt32();
            source = reader.ReadInt32();
            destination = reader.ReadInt32();
            blocks = reader.ReadInt32();
            blockBytes = reader.ReadInt32();
            videoClock = reader.ReadInt32();
            hblank = reader.ReadBoolean();
            OAMActive = reader.ReadBoolean();
        }
    }
}
