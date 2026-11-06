using System;
using System.IO;

namespace PX86.GBAEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(OpenBus);
            writer.Write(BIOSLatch);
            writer.Write(clock);
            writer.Write(BIOSLoaded);
            writer.Write(Registers);
            writer.Write(RAM.EWRAM);
            writer.Write(RAM.IWRAM);
            writer.Write(RAM.Palette);
            writer.Write(RAM.VRAM);
            writer.Write(RAM.OAM);
            writer.Write(prefetchAddress);
            writer.Write(prefetchCount);
            writer.Write(prefetchPhase);
            writer.Write(prefetchClock);
            writer.Write(sioCycles);
            writer.Write(sioLocal);
            writer.Write(sioRemote);
            writer.Write(sioBusy);
            writer.Write(sioAwaitPeer);
            writer.Write(sioMode);
            writer.Write(sioRequestId);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            OpenBus = reader.ReadUInt32();
            BIOSLatch = reader.ReadUInt32();
            clock = reader.ReadInt64();
            BIOSLoaded = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(Registers);
            reader.BaseStream.ReadExactly(RAM.EWRAM);
            reader.BaseStream.ReadExactly(RAM.IWRAM);
            reader.BaseStream.ReadExactly(RAM.Palette);
            reader.BaseStream.ReadExactly(RAM.VRAM);
            reader.BaseStream.ReadExactly(RAM.OAM);
            prefetchAddress = stream.Position < stream.Length ? reader.ReadUInt32() : 0;
            prefetchCount = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            prefetchPhase = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            prefetchClock = stream.Position < stream.Length ? reader.ReadInt64() : clock;
            sioCycles = stream.Position < stream.Length ? reader.ReadInt32() : 0;
            sioLocal = stream.Position < stream.Length ? reader.ReadUInt32() : 0;
            sioRemote = stream.Position < stream.Length ? reader.ReadUInt32() : 0;
            sioBusy = stream.Position < stream.Length && reader.ReadBoolean();
            sioAwaitPeer = stream.Position < stream.Length && reader.ReadBoolean();
            sioMode = stream.Position < stream.Length ? reader.ReadByte() : (byte)0;
            sioRequestId = stream.Position + 4 <= stream.Length ? reader.ReadUInt32() : 0;
            sioPeerWasConnected = false;
        }
    }
}
