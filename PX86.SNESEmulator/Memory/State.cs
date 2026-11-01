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
            writer.Write(RAM.WRAM);
            writer.Write(RAM.ARAM);
            writer.Write(RAM.VRAM);
            writer.Write(RAM.CGRAM);
            writer.Write(RAM.OAM);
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
            reader.BaseStream.ReadExactly(RAM.WRAM);
            reader.BaseStream.ReadExactly(RAM.ARAM);
            reader.BaseStream.ReadExactly(RAM.VRAM);
            reader.BaseStream.ReadExactly(RAM.CGRAM);
            reader.BaseStream.ReadExactly(RAM.OAM);
            reader.BaseStream.ReadExactly(AudioTimerTargets);
            reader.BaseStream.ReadExactly(AudioTimerOutputs);
            for (int i = 0; i < audioTimerStages.Length; i++) audioTimerStages[i] = reader.ReadUInt16();
        }
    }
}
