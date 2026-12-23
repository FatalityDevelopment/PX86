using System.Buffers.Binary;

namespace PX86.SEGADreamcastEmulator.HLE.NoBios
{
    // A flash ROM made from nothing: the factory block with the region, the system configuration
    // (language, stereo sound) and empty partitions for what games store.
    internal static class SystemFlash
    {
        private const int Factory = 0x1A000, FactoryCopy = 0x1A0A0, Record = 64;
        private static readonly (int Start, int Size, int Number)[] Partitions = [(0x1C000, 0x4000, 2), (0x10000, 0x8000, 3), (0x00000, 0x10000, 4)];
        private const int Configuration = 5;    // the record number in partition 2

        internal static byte[] Create()
        {
            byte[] image = new byte[Memory.RAM.SIZE_FLASH];
            Array.Fill(image, (byte)0xFF);
            foreach (int block in (ReadOnlySpan<int>)[Factory, FactoryCopy])
            {
                Span<byte> factory = image.AsSpan(block);
                factory[..0x56].Fill((byte)' ');
                "00110"u8.CopyTo(factory);
                "Dreamcast"u8.CopyTo(factory[5..]);
                factory.Slice(0x25, 0x31).Fill((byte)'0');
                "PX86DC01"u8.CopyTo(factory[0x56..]);  // the console's number
            }
            foreach ((int start, int size, int number) in Partitions)
            {
                "KATANA_FLASH____"u8.CopyTo(image.AsSpan(start));
                BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(start + 16), (ushort)number);
            }

            // The first record of partition 2, and its bit in the partition's map of used records.
            Span<byte> record = image.AsSpan(Partitions[0].Start + Record, Record);
            BinaryPrimitives.WriteUInt16LittleEndian(record, Configuration);
            BinaryPrimitives.WriteUInt32LittleEndian(record[2..], (uint)(DateTime.Now - new DateTime(1950, 1, 1)).TotalSeconds);
            record[7] = 1;      // English
            record[8] = 0;      // stereo
            record[9] = 0;      // discs start by themselves
            Seal(record);
            image[Partitions[0].Start + Partitions[0].Size - Record] = 0x7F;
            return image;
        }

        // 0 Japanese, 1 English, 2 German, 3 French, 4 Spanish, 5 Italian: into the newest configuration.
        internal static void SetLanguage(Span<byte> image, int language)
        {
            (int start, int size, _) = Partitions[0];
            for (int at = start + size - 2 * Record; at > start; at -= Record)
            {
                Span<byte> record = image.Slice(at, Record);
                if (BinaryPrimitives.ReadUInt16LittleEndian(record) != Configuration || BinaryPrimitives.ReadUInt16LittleEndian(record[62..]) != Checksum(record)) continue;
                record[7] = (byte)language;
                Seal(record);
                return;
            }
        }

        // Characters 2 and 4 of both factory blocks (see Flash.Load).
        internal static void SetRegion(Span<byte> image, int region, int broadcast)
        {
            foreach (int block in (ReadOnlySpan<int>)[Factory, FactoryCopy])
            {
                if (region >= 0) image[block + 2] = (byte)('0' + region);
                if (broadcast >= 0) image[block + 4] = (byte)('0' + broadcast);
            }
        }

        private static void Seal(Span<byte> record) => BinaryPrimitives.WriteUInt16LittleEndian(record[62..], Checksum(record));

        // CRC-16 (CCITT) of a record's first 62 bytes, inverted.
        private static ushort Checksum(ReadOnlySpan<byte> record)
        {
            uint crc = 0xFFFF;
            foreach (byte value in record[..62])
            {
                crc ^= (uint)value << 8;
                for (int bit = 0; bit < 8; bit++) crc = (crc & 0x8000) != 0 ? crc << 1 ^ 0x1021 : crc << 1;
                crc &= 0xFFFF;
            }
            return (ushort)~crc;
        }
    }
}
