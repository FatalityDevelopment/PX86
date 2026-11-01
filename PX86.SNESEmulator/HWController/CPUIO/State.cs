using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(NMITIMEN);
            writer.Write(WRIO);
            writer.Write(RDIO);
            writer.Write(MEMSEL);
            writer.Write(HTIME);
            writer.Write(VTIME);
            writer.Write(WRDIV);
            writer.Write(RDDIV);
            writer.Write(RDMPY);
            writer.Write(WRMPYA);
            writer.Write(RDNMI);
            writer.Write(TIMEUP);
            writer.Write(VBlank);
            writer.Write(HBlank);
            writer.Write(JoyBusy);
            writer.Write(mathReady);
            writer.Write(pendingDivision);
            writer.Write(pendingProduct);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            NMITIMEN = reader.ReadByte();
            WRIO = reader.ReadByte();
            RDIO = reader.ReadByte();
            MEMSEL = reader.ReadByte();
            HTIME = reader.ReadUInt16();
            VTIME = reader.ReadUInt16();
            WRDIV = reader.ReadUInt16();
            RDDIV = reader.ReadUInt16();
            RDMPY = reader.ReadUInt16();
            WRMPYA = reader.ReadByte();
            RDNMI = reader.ReadByte();
            TIMEUP = reader.ReadByte();
            VBlank = reader.ReadBoolean();
            HBlank = reader.ReadBoolean();
            JoyBusy = reader.ReadBoolean();
            mathReady = reader.ReadInt64();
            pendingDivision = reader.ReadUInt16();
            pendingProduct = reader.ReadUInt16();
        }
    }
}
