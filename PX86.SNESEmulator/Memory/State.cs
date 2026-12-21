using System;
using System.IO;

namespace PX86.SNESEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(wramPortAddress);
            writer.Write(AudioControl);
            writer.Write(audioTimerClock);
            writer.Write(AutoJoypadEnabled);
            writer.Write(AudioIPL);
            writer.Write(OpenBus);
            writer.Write(DMAAccessDepth);
            writer.Write(new ReadOnlySpan<byte>(RAM.WRAM, RAM.SIZE_WRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.ARAM, RAM.SIZE_ARAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.CGRAM, RAM.SIZE_CGRAM));
            writer.Write(new ReadOnlySpan<byte>(RAM.OAM, RAM.SIZE_OAM));
            writer.Write(AudioTimerTargets);
            writer.Write(AudioTimerOutputs);
            foreach (var value in audioTimerStages) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            wramPortAddress = reader.ReadInt32();
            AudioControl = reader.ReadByte();
            audioTimerClock = reader.ReadInt64();
            AutoJoypadEnabled = reader.ReadBoolean();
            AudioIPL = reader.ReadBoolean();
            OpenBus = reader.ReadByte();
            DMAAccessDepth = reader.ReadInt32();
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.WRAM, RAM.SIZE_WRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.ARAM, RAM.SIZE_ARAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.CGRAM, RAM.SIZE_CGRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.OAM, RAM.SIZE_OAM));
            reader.BaseStream.ReadExactly(AudioTimerTargets);
            reader.BaseStream.ReadExactly(AudioTimerOutputs);
            for (int i = 0; i < audioTimerStages.Length; i++) audioTimerStages[i] = reader.ReadUInt16();
        }
    }
}
