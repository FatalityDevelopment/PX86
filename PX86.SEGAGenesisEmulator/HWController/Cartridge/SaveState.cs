using System.IO;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class Cartridge
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Hash);
            w.Write(SRAMSize);
            w.Write(Battery);
            w.Write(SRAMStart);
            w.Write(SRAMEnd);
            w.Write(SRAMStride);
            w.Write(SRAMControl);
            w.Write(SRAM, 0, SRAMSize);
            w.Write(BankedROM);
            w.Write(romBanks);
        }

        internal void ReadState(BinaryReader r, int version)
        {
            if (r.ReadString() != Hash || r.ReadInt32() != SRAMSize || r.ReadBoolean() != Battery ||
                r.ReadUInt32() != SRAMStart || r.ReadUInt32() != SRAMEnd || r.ReadUInt32() != SRAMStride)
                throw new InvalidDataException("Genesis save state does not match the loaded cartridge.");
            byte control = r.ReadByte();
            if (control > 3)
                throw new InvalidDataException("Invalid Genesis SRAM control register.");
            r.BaseStream.ReadExactly(SRAM.AsSpan(0, SRAMSize));
            SRAMControl = control;
            if (version >= 5)
            {
                if (r.ReadBoolean() != BankedROM)
                    throw new InvalidDataException("Genesis save state does not match the cartridge mapper.");
                r.BaseStream.ReadExactly(romBanks);
                if (romBanks[0] != 0)
                    throw new InvalidDataException("Invalid Genesis cartridge bank zero.");
            }
            else
                ResetMapper();
            saveDirty = SRAMSize != 0 && Battery;
        }
    }
}
