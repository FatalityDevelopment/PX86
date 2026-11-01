using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal class RomDir
    {
        private const int EntrySize = 16;

        private readonly Dictionary<string, RomDirEntry> entries = new Dictionary<string, RomDirEntry>(StringComparer.OrdinalIgnoreCase);
        private byte[]? sourceBytes;

        public void SetSource(byte[]? bytes)
        {
            sourceBytes = bytes;
            Refresh();
        }

        public void Refresh()
        {
            entries.Clear();
            Parse();
        }


        public bool TryGetEntry(string name, out RomDirEntry entry)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                entry = default;
                return false;
            }

            return entries.TryGetValue(name.Trim().ToUpperInvariant(), out entry);
        }

        public IReadOnlyDictionary<string, RomDirEntry> Entries => entries;

        public ReadOnlySpan<byte> GetBytes(int offset, int length)
        {
            ReadOnlySpan<byte> bytes = sourceBytes != null
                ? sourceBytes
                : MemoryMarshal.AsBytes((ReadOnlySpan<uint>)RAM.ROM0);

            if (offset < 0 || length < 0 || offset + length > bytes.Length)
                return default;

            return bytes.Slice(offset, length);
        }

        private void Parse()
        {
            entries.Clear();

            int entryOffset = FindRomDirOffset();
            if (entryOffset < 0)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "[ROMDIR] RESET entry not found");
                return;
            }

            int fileOffset = 0;

            int sourceLength = SourceLength;

            while (entryOffset + EntrySize <= sourceLength)
            {
                string name = ReadName(entryOffset, 10);
                ushort extInfoSize = ReadU16(entryOffset + 10);
                int size = unchecked((int)ReadU32(entryOffset + 12));

                if (string.IsNullOrEmpty(name))
                    break;

                entries[name] = new RomDirEntry(name, fileOffset, size, extInfoSize);

                fileOffset += Align16(size);
                entryOffset += EntrySize;
            }

            ConsoleOutput.PrintLine(ConsoleColor.Cyan, $"[ROMDIR] Parsed {entries.Count} entries");
        }

        private int FindRomDirOffset()
        {
            for (int off = 0; off < SourceLength - EntrySize; off += EntrySize)
            {
                string name = ReadName(off, 10);

                if (name.Equals("RESET", StringComparison.OrdinalIgnoreCase))
                    return off;
            }

            return -1;
        }

        private string ReadName(int offset, int length)
        {
            byte[] buffer = new byte[length];
            int count = 0;

            for (int i = 0; i < length; i++)
            {
                byte b = ReadByte(offset + i);
                if (b == 0)
                    break;

                buffer[count++] = b;
            }

            if (count <= 0)
                return string.Empty;

            return Encoding.ASCII.GetString(buffer, 0, count).Trim().ToUpperInvariant();
        }

        private byte ReadByte(int byteOffset)
        {
            if (byteOffset < 0)
                return 0;

            if (sourceBytes != null)
            {
                if (byteOffset >= sourceBytes.Length)
                    return 0;

                return sourceBytes[byteOffset];
            }

            int wordIndex = byteOffset >> 2;
            int byteShift = (byteOffset & 3) * 8;

            if (wordIndex < 0 || wordIndex >= RAM.ROM0.Length)
                return 0;

            return (byte)((RAM.ROM0[wordIndex] >> byteShift) & 0xFF);
        }

        private ushort ReadU16(int offset)
        {
            return (ushort)(ReadByte(offset) | (ReadByte(offset + 1) << 8));
        }

        private uint ReadU32(int offset)
        {
            return (uint)(ReadByte(offset) |
                         (ReadByte(offset + 1) << 8) |
                         (ReadByte(offset + 2) << 16) |
                         (ReadByte(offset + 3) << 24));
        }

        public int SourceLength => sourceBytes?.Length ?? checked((int)RAM.SIZE_ROM0);

        private static int Align16(int value)
        {
            return (value + 15) & ~15;
        }
    }

    internal struct RomDirEntry
    {
        public string Name;
        public int Offset;
        public int Size;
        public ushort ExtInfoSize;

        public RomDirEntry(string name, int offset, int size, ushort extInfoSize)
        {
            Name = name;
            Offset = offset;
            Size = size;
            ExtInfoSize = extInfoSize;
        }

        public override string ToString()
        {
            return $"{Name} Offset=0x{Offset:X} Size=0x{Size:X}";
        }
    }
}
