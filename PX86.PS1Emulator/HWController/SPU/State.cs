using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SPU
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(fifoCount);
            writer.Write(transferAddress);
            writer.Write(captureAddress);
            writer.Write(sampleCycles);
            writer.Write(transferCycles);
            writer.Write(keyOn);
            writer.Write(keyOff);
            writer.Write(MemoryMarshal.AsBytes(fifo.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(voices.AsSpan()));
            writer.Write(reverbOffset);
            writer.Write(reverbPosition);
            writer.Write(reverbChannel);
            writer.Write(MemoryMarshal.AsBytes(reverbHistory.AsSpan()));
            writer.Write(noiseTimer);
            writer.Write(noiseLevel);
            writer.Write(MemoryMarshal.AsBytes(volumeCounters.AsSpan()));
        }

        internal void LoadState(BinaryReader reader, int version)
        {
            fifoCount = reader.ReadInt32();
            transferAddress = reader.ReadInt32();
            captureAddress = reader.ReadInt32();
            sampleCycles = reader.ReadInt64();
            transferCycles = reader.ReadInt64();
            keyOn = reader.ReadUInt32();
            keyOff = reader.ReadUInt32();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(fifo.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(voices.AsSpan()));
            reverbOffset = reverbPosition = reverbChannel = 0;
            Array.Clear(reverbHistory);
            if (version >= 7)
            {
                reverbOffset = reader.ReadInt32();
                reverbPosition = reader.ReadInt32();
                reverbChannel = reader.ReadInt32();
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(reverbHistory.AsSpan()));
                if (reverbOffset is < 0 or >= 0x40000 || reverbPosition is < 0 or >= 64 || reverbChannel is < 0 or > 1)
                    throw new InvalidDataException("Invalid SPU reverb state.");
            }
            noiseTimer = 0;
            noiseLevel = 0;
            Array.Clear(volumeCounters);
            if (version >= 8)
            {
                noiseTimer = reader.ReadInt32();
                noiseLevel = reader.ReadUInt16();
                reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(volumeCounters.AsSpan()));
                if (noiseTimer is < -7 or > 0x20000 || volumeCounters.Any(c => c is < 0 or >= 0x8000))
                    throw new InvalidDataException("Invalid SPU sweep/noise state.");
            }
            else
            {
                ushort* regs = (ushort*)HW_REGS32;
                for (int i = 0; i < 24; i++)
                {
                    regs[(0xE00 >> 1) + i * 2] = (ushort)(regs[(0xC00 >> 1) + i * 8] << 1);
                    regs[(0xE00 >> 1) + i * 2 + 1] = (ushort)(regs[(0xC00 >> 1) + i * 8 + 1] << 1);
                }
                regs[0xDB8 >> 1] = (ushort)(regs[0xD80 >> 1] << 1);
                regs[0xDBA >> 1] = (ushort)(regs[0xD82 >> 1] << 1);
            }
            if (fifoCount is < 0 or > 32 || transferAddress is < 0 or >= 0x80000 || captureAddress is < 0 or >= 0x80000)
                throw new InvalidDataException("Invalid SPU state.");
        }
    }
}
