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
            writer.Write(new ReadOnlySpan<byte>(RAM.EWRAM, RAM.SIZE_EWRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.IWRAM, RAM.SIZE_IWRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.Palette, RAM.SIZE_Palette));
            writer.Write(new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.OAM, RAM.SIZE_OAM));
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
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.EWRAM, RAM.SIZE_EWRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.IWRAM, RAM.SIZE_IWRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.Palette, RAM.SIZE_Palette));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.OAM, RAM.SIZE_OAM));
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
