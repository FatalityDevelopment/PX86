using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class APU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(sampleClock);
            writer.Write(oscillatorCycles);
            writer.Write(sequencerClock);
            writer.Write(sequencerStep);
            writer.Write(sweepClock);
            writer.Write(sweepFrequency);
            writer.Write(noise);
            foreach (var value in direct) writer.Write(value);
            foreach (var value in waveRAM) writer.Write(value);
            foreach (var value in phase) writer.Write(value);
            foreach (var value in timer) writer.Write(value);
            foreach (var value in length) writer.Write(value);
            foreach (var value in volume) writer.Write(value);
            foreach (var value in envelope) writer.Write(value);
            foreach (var value in enabled) writer.Write(value);
            for (int i = 0; i < fifo.Length; i++)
            {
                writer.Write(fifo[i].Count);
                foreach (sbyte sample in fifo[i]) writer.Write(sample);
            }
            writer.Write(sweepEnabled);
            writer.Write(sweepNegated);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            sampleClock = reader.ReadInt32();
            oscillatorCycles = reader.ReadInt32();
            sequencerClock = reader.ReadInt32();
            sequencerStep = reader.ReadInt32();
            sweepClock = reader.ReadInt32();
            sweepFrequency = reader.ReadInt32();
            noise = reader.ReadUInt32();
            for (int i = 0; i < direct.Length; i++) direct[i] = reader.ReadSByte();
            for (int i = 0; i < waveRAM.Length; i++) waveRAM[i] = reader.ReadByte();
            for (int i = 0; i < phase.Length; i++) phase[i] = reader.ReadInt32();
            for (int i = 0; i < timer.Length; i++) timer[i] = reader.ReadInt32();
            for (int i = 0; i < length.Length; i++) length[i] = reader.ReadInt32();
            for (int i = 0; i < volume.Length; i++) volume[i] = reader.ReadInt32();
            for (int i = 0; i < envelope.Length; i++) envelope[i] = reader.ReadInt32();
            for (int i = 0; i < enabled.Length; i++) enabled[i] = reader.ReadBoolean();
            for (int i = 0; i < fifo.Length; i++)
            {
                fifo[i].Clear();
                int count = reader.ReadInt32();
                for (int j = 0; j < count; j++) fifo[i].Enqueue(reader.ReadSByte());
            }
            sweepEnabled = stream.Position < stream.Length ? reader.ReadBoolean() : (bus.Registers[0x60] & 0x77) != 0;
            sweepNegated = stream.Position < stream.Length && reader.ReadBoolean();
        }
    }
}
