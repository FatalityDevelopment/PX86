using System;
using System.IO;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(pixel0Offset);
            writer.Write(pixel1Offset);
            writer.Write(pixel0Mask);
            writer.Write(pixel1Mask);
            writer.Write(status);
            writer.Write(cacheBase);
            writer.Write(lastRAMAddress);
            writer.Write(programBank);
            writer.Write(romBank);
            writer.Write(ramBank);
            writer.Write(screenBase);
            writer.Write(screenMode);
            writer.Write(color);
            writer.Write(plotOptions);
            writer.Write(config);
            writer.Write(clockSelect);
            writer.Write(backupRAM);
            writer.Write(pipeline);
            writer.Write(romBuffer);
            writer.Write(romDelay);
            writer.Write(ramDelay);
            writer.Write(pendingRAMAddress);
            writer.Write(pendingRAMData);
            writer.Write(src);
            writer.Write(dst);
            writer.Write(credit);
            writer.Write(synchronizedCount);
            writer.Write(pcWritten);
            writer.Write(Memory.RAM.CPU_REGISTERS_GSU);
            writer.Write(cache);
            writer.Write(pixel0);
            writer.Write(pixel1);
            foreach (var value in cacheValid) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            pixel0Offset = reader.ReadInt32();
            pixel1Offset = reader.ReadInt32();
            pixel0Mask = reader.ReadByte();
            pixel1Mask = reader.ReadByte();
            status = reader.ReadUInt16();
            cacheBase = reader.ReadUInt16();
            lastRAMAddress = reader.ReadUInt16();
            programBank = reader.ReadByte();
            romBank = reader.ReadByte();
            ramBank = reader.ReadByte();
            screenBase = reader.ReadByte();
            screenMode = reader.ReadByte();
            color = reader.ReadByte();
            plotOptions = reader.ReadByte();
            config = reader.ReadByte();
            clockSelect = reader.ReadByte();
            backupRAM = reader.ReadByte();
            pipeline = reader.ReadByte();
            PipelineAddress = NotFollowed;
            romBuffer = reader.ReadByte();
            romDelay = reader.ReadInt32();
            ramDelay = reader.ReadInt32();
            pendingRAMAddress = reader.ReadUInt16();
            pendingRAMData = reader.ReadByte();
            src = reader.ReadInt32();
            dst = reader.ReadInt32();
            credit = reader.ReadInt64();
            synchronizedCount = reader.ReadInt64();
            pcWritten = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(Memory.RAM.CPU_REGISTERS_GSU);
            reader.BaseStream.ReadExactly(cache);
            reader.BaseStream.ReadExactly(pixel0);
            reader.BaseStream.ReadExactly(pixel1);
            for (int i = 0; i < cacheValid.Length; i++) cacheValid[i] = reader.ReadBoolean();
        }
    }
}
