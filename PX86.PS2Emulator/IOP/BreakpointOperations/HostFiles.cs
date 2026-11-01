using PX86.PS2Emulator.Memory;
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        private void WriteIopFileBytes(uint address, ReadOnlySpan<byte> source)
        {
            Span<byte> ram = MemoryMarshal.AsBytes(RAM.IOP.AsSpan());
            while (!source.IsEmpty)
            {
                int physical = (int)(address & 0x1FFFFF);
                int count = Math.Min(source.Length, ram.Length - physical);
                source[..count].CopyTo(ram.Slice(physical, count));
                InvalidateICacheWriteRange(physical >> 2, ((physical & 3) + count + 3) >> 2);
                address += (uint)count;
                source = source[count..];
            }
        }

        private static void WriteHostStatTime(Span<byte> target, DateTime time)
        {
            target[1] = (byte)time.Second;
            target[2] = (byte)time.Minute;
            target[3] = (byte)time.Hour;
            target[4] = (byte)time.Day;
            target[5] = (byte)time.Month;
            target[6] = (byte)time.Year;
            target[7] = (byte)(time.Year >> 8);
        }

        private void CloseIomanFiles()
        {
            foreach (var file in _iomanFiles.Values)
            {
                try { file.Stream.Dispose(); }
                catch (IOException) { }
            }
            _iomanFiles.Clear();
            _nextIomanFd = 0x10000;
        }

        // Open descriptors are host resources, not RAM. Save their identities and
        // offsets, and reopen without CREATE/TRUNC when restoring guest state.
        private byte[] DumpIomanFiles()
        {
            using MemoryStream data = new();
            using BinaryWriter writer = new(data);
            writer.Write(0x314F4946); // FIO1
            writer.Write(hw.FILEIO.HostMode);
            writer.Write(hw.FILEIO.HostRoot ?? string.Empty);
            writer.Write(_nextIomanFd);
            writer.Write(_iomanFiles.Count);
            foreach (var entry in _iomanFiles)
            {
                writer.Write(entry.Key);
                writer.Write(entry.Value.Flags);
                writer.Write(entry.Value.Stream.Name);
                writer.Write(entry.Value.Stream.Position);
            }
            return data.ToArray();
        }

        private void LoadIomanFiles(byte[] data, int offset)
        {
            CloseIomanFiles();
            if (offset == data.Length) return; // States made before host descriptors were saved.
            try
            {
                using MemoryStream input = new(data, offset, data.Length - offset, false);
                using BinaryReader reader = new(input);
                if (reader.ReadInt32() != 0x314F4946) return;
                int mode = reader.ReadInt32();
                string root = reader.ReadString();
                hw.FILEIO.SetHostMode(mode, root);
                _nextIomanFd = Math.Max(0x10000, reader.ReadInt32());
                int count = reader.ReadInt32();
                if (count < 0 || count > (input.Length - input.Position) / 17) return;
                for (int i = 0; i < count; i++)
                {
                    int fd = reader.ReadInt32();
                    int flags = reader.ReadInt32();
                    string path = reader.ReadString();
                    long position = reader.ReadInt64();
                    if (fd < 0x10000 || (flags & 3) == 0 || position < 0 || _iomanFiles.ContainsKey(fd)) continue;
                    FileStream stream = null;
                    try
                    {
                        stream = new FileStream(path, FileMode.Open, (FileAccess)(flags & 3),
                            FileShare.ReadWrite | FileShare.Delete, 1);
                        stream.Position = position;
                        _iomanFiles.Add(fd, (stream, flags));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                    { stream?.Dispose(); }
                }
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or FormatException)
            { CloseIomanFiles(); }
        }
    }
}
