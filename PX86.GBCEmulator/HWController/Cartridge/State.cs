using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed partial class Cartridge 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(mapper);
            writer.Write(romLow);
            writer.Write(romHigh);
            writer.Write(ramBank);
            writer.Write(mode);
            writer.Write(ramEnabled);
            writer.Write(latchValue);
            writer.Write(rtcCycles);
            writer.Write(Dirty);
            writer.Write(Save.AsSpan(0, SaveSize));
            writer.Write(rtc);
            writer.Write(latchedRTC);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            mapper = reader.ReadInt32();
            romLow = reader.ReadInt32();
            romHigh = reader.ReadInt32();
            ramBank = reader.ReadInt32();
            mode = reader.ReadInt32();
            ramEnabled = reader.ReadBoolean();
            latchValue = reader.ReadByte();
            rtcCycles = reader.ReadInt32();
            Dirty = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(Save.AsSpan(0, SaveSize));
            reader.BaseStream.ReadExactly(rtc);
            reader.BaseStream.ReadExactly(latchedRTC);
        }
    }
}
