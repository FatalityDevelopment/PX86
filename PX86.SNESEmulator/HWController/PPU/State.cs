using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class PPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Brightness);
            writer.Write(ForcedBlank);
            writer.Write(BGMode);
            writer.Write(CGAddress);
            writer.Write(FixedColor);
            writer.Write(Overscan);
            writer.Write(PAL);
            writer.Write(ActiveDisplay);
            writer.Write(CounterLatchEnabled);
            writer.Write(BeamHorizontal);
            writer.Write(BeamVertical);
            writer.Write(mode7Latch);
            writer.Write(bgOffsetLatch);
            writer.Write(bgHorizontalLatch);
            writer.Write(vramAddress);
            writer.Write(oamAddress);
            writer.Write(oamPointer);
            writer.Write(oamLatch);
            writer.Write(oamHigh);
            writer.Write(colorHigh);
            writer.Write(colorLatch);
            writer.Write(vmain);
            writer.Write(vramReadBuffer);
            writer.Write(counterHighX);
            writer.Write(counterHighY);
            writer.Write(latchedH);
            writer.Write(latchedV);
            writer.Write(countersLatched);
            writer.Write(interlaceField);
            writer.Write(spriteOverflow);
            writer.Write(ppu1Bus);
            writer.Write(ppu2Bus);
            writer.Write(Mode7ScrollX);
            writer.Write(Mode7ScrollY);
            writer.Write(Registers);
            writer.Write(Frame);
            writer.Write(pixelPriority);
            foreach (var value in BGScrollX) writer.Write(value);
            foreach (var value in BGScrollY) writer.Write(value);
            foreach (var value in Mode7Matrix) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            Brightness = reader.ReadByte();
            ForcedBlank = reader.ReadBoolean();
            BGMode = reader.ReadByte();
            CGAddress = reader.ReadByte();
            FixedColor = reader.ReadUInt16();
            Overscan = reader.ReadBoolean();
            PAL = reader.ReadBoolean();
            ActiveDisplay = reader.ReadBoolean();
            CounterLatchEnabled = reader.ReadBoolean();
            BeamHorizontal = reader.ReadInt32();
            BeamVertical = reader.ReadInt32();
            mode7Latch = reader.ReadByte();
            bgOffsetLatch = reader.ReadByte();
            bgHorizontalLatch = reader.ReadByte();
            vramAddress = reader.ReadUInt16();
            oamAddress = reader.ReadUInt16();
            oamPointer = reader.ReadUInt16();
            oamLatch = reader.ReadByte();
            oamHigh = reader.ReadBoolean();
            colorHigh = reader.ReadBoolean();
            colorLatch = reader.ReadByte();
            vmain = reader.ReadByte();
            vramReadBuffer = reader.ReadUInt16();
            counterHighX = reader.ReadBoolean();
            counterHighY = reader.ReadBoolean();
            latchedH = reader.ReadUInt16();
            latchedV = reader.ReadUInt16();
            countersLatched = reader.ReadBoolean();
            interlaceField = reader.ReadBoolean();
            spriteOverflow = reader.ReadByte();
            ppu1Bus = reader.ReadByte();
            ppu2Bus = reader.ReadByte();
            Mode7ScrollX = reader.ReadUInt16();
            Mode7ScrollY = reader.ReadUInt16();
            reader.BaseStream.ReadExactly(Registers);
            reader.BaseStream.ReadExactly(Frame);
            reader.BaseStream.ReadExactly(pixelPriority);
            for (int i = 0; i < BGScrollX.Length; i++) BGScrollX[i] = reader.ReadUInt16();
            for (int i = 0; i < BGScrollY.Length; i++) BGScrollY[i] = reader.ReadUInt16();
            for (int i = 0; i < Mode7Matrix.Length; i++) Mode7Matrix[i] = reader.ReadUInt16();
        }
    }
}
