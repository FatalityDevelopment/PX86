using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Cartridge
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(flash);
            writer.Write(flash128);
            writer.Write(flashID);
            writer.Write(flashStage);
            writer.Write(flashBank);
            writer.Write(Dirty);
            writer.Write(eeprom);
            writer.Write(eepromAddressBits);
            writer.Write(eepromCommand);
            writer.Write(eepromInputBits);
            writer.Write(eepromAddress);
            writer.Write(eepromReadBit);
            writer.Write(eepromWriteData);
            writer.Write(eepromReadyAt);
            writer.Write(Save);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            flash = reader.ReadBoolean();
            flash128 = reader.ReadBoolean();
            flashID = reader.ReadBoolean();
            flashStage = reader.ReadInt32();
            flashBank = reader.ReadInt32();
            Dirty = reader.ReadBoolean();
            eeprom = reader.ReadBoolean();
            eepromAddressBits = reader.ReadInt32();
            eepromCommand = reader.ReadInt32();
            eepromInputBits = reader.ReadInt32();
            eepromAddress = reader.ReadInt32();
            eepromReadBit = reader.ReadInt32();
            eepromWriteData = reader.ReadUInt64();
            eepromReadyAt = reader.ReadInt64();
            reader.BaseStream.ReadExactly(Save);
        }
    }
}
