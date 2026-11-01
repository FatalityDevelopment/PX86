using System;
using System.IO;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class Cartridge
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(prgBank);
                writer.Write(chrBank);
                writer.Write(axromPage);
                writer.Write(mmc1Shift);
                writer.Write(mmc1Control);
                writer.Write(mmc1Prg);
                writer.Write(mmc1Chr0);
                writer.Write(mmc1Chr1);
                writer.Write(mmc3Select);
                writer.Write(mmc3Counter);
                writer.Write(mmc3Reload);
                writer.Write(mmc3ReloadPending);
                writer.Write(mmc3IRQEnabled);
                writer.Write(IRQ);
                writer.Write(VerticalMirroring);
                writer.Write(lastMMC1Write);
                writer.Write(mmc3Banks);
                writer.Write(SaveRAM.AsSpan(0, SaveRAMSize));
            if (CHRRAM) writer.Write(CHR.AsSpan(0, CHRSize));
            writer.Write(mmc3RAMControl);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                prgBank = reader.ReadInt32();
                chrBank = reader.ReadInt32();
                axromPage = reader.ReadInt32();
                mmc1Shift = reader.ReadByte();
                mmc1Control = reader.ReadByte();
                mmc1Prg = reader.ReadByte();
                mmc1Chr0 = reader.ReadByte();
                mmc1Chr1 = reader.ReadByte();
                mmc3Select = reader.ReadByte();
                mmc3Counter = reader.ReadInt32();
                mmc3Reload = reader.ReadInt32();
                mmc3ReloadPending = reader.ReadBoolean();
                mmc3IRQEnabled = reader.ReadBoolean();
                IRQ = reader.ReadBoolean();
                VerticalMirroring = reader.ReadBoolean();
                lastMMC1Write = reader.ReadInt64();
                reader.ReadExactly(mmc3Banks);
                reader.ReadExactly(SaveRAM.AsSpan(0, SaveRAMSize));
            if (CHRRAM) reader.ReadExactly(CHR.AsSpan(0, CHRSize));
            mmc3RAMControl = stream.Position < stream.Length ? reader.ReadByte() : (byte)0x80;
            bus.ppu.InvalidateCHR();
        }
    }
}
