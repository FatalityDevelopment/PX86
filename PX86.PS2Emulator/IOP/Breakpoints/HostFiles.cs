using PX86.PS2Emulator.Memory;
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        private void WriteIopFileBytes(uint address, ReadOnlySpan<byte> source)
        {
            Span<byte> ram = RAM.Bytes(RAM.IOP, RAM.SIZE_IOP);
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

        private static bool TryReadHostStatTime(ReadOnlySpan<byte> source, out DateTime time)
        {
            time = default;
            int year = BinaryPrimitives.ReadUInt16LittleEndian(source[6..]);
            if (year < 1980 || year > 9999 || source[5] is < 1 or > 12 || source[4] < 1 ||
                source[4] > DateTime.DaysInMonth(year, source[5]) || source[3] > 23 || source[2] > 59 || source[1] > 59) return false;
            time = new DateTime(year, source[5], source[4], source[3], source[2], source[1], DateTimeKind.Local);
            return true;
        }

        private static void FillHostStat(Span<byte> stat, FileSystemInfo info, bool extended)
        {
            stat.Clear();
            bool directory = info is DirectoryInfo;
            uint mode = extended ? (directory ? 0x1000u : 0x2000u) : (directory ? 0x20u : 0x10u);
            mode |= (info.Attributes & FileAttributes.ReadOnly) != 0 ? 5u : 7u;
            ulong length = directory ? 0 : (ulong)((FileInfo)info).Length;
            BinaryPrimitives.WriteUInt32LittleEndian(stat, mode);
            BinaryPrimitives.WriteUInt32LittleEndian(stat[8..], (uint)length);
            BinaryPrimitives.WriteUInt32LittleEndian(stat[36..], (uint)(length >> 32));
            WriteHostStatTime(stat[12..20], info.CreationTime);
            WriteHostStatTime(stat[20..28], info.LastAccessTime);
            WriteHostStatTime(stat[28..36], info.LastWriteTime);
        }

        // Open folders: what was in them when they were opened, and the entry that is read next.
        // They share their numbers with the files. A save state does not keep them.
        private readonly Dictionary<int, (List<FileSystemInfo> Entries, int Next)> _iomanFolders = new();

        private int NextIomanFd()
        {
            while (_iomanFiles.ContainsKey(_nextIomanFd) || _iomanFolders.ContainsKey(_nextIomanFd))
                _nextIomanFd = _nextIomanFd == int.MaxValue ? 0x10000 : _nextIomanFd + 1;
            int fd = _nextIomanFd;
            _nextIomanFd = fd == int.MaxValue ? 0x10000 : fd + 1;
            return fd;
        }

        private int HostResult(int value)
        {
            GPr[2].s32 = value;
            return 1;
        }

        private int OpenHostFolder()
        {
            if (!IsHostPath(GPr[4].u32)) return 0;
            if (!hw.FILEIO.TryListHostFolder(ReadIOPString(GPr[4].u32), out List<FileSystemInfo> entries)) return HostResult(-1);
            int fd = NextIomanFd();
            _iomanFolders[fd] = (entries, 0);
            return HostResult(fd);
        }

        private bool CloseHostFolder(int fd)
        {
            if (!_iomanFolders.Remove(fd)) return false;
            GPr[2].s32 = 0;
            return true;
        }

        // Writes the state and the name of the next entry. Returns the length of the name, or 0 at the end.
        private int ReadHostFolder(bool extended)
        {
            int fd = GPr[4].s32;
            if (!_iomanFolders.TryGetValue(fd, out var folder)) return 0;
            int statSize = extended ? 64 : 40;
            Span<byte> entry = stackalloc byte[statSize + 256 + 4];
            while (folder.Next < folder.Entries.Count)
            {
                FileSystemInfo info = folder.Entries[folder.Next++];
                _iomanFolders[fd] = folder;
                try
                {
                    entry.Clear();
                    FillHostStat(entry[..statSize], info, extended);
                    int length = System.Text.Encoding.ASCII.GetBytes(info.Name, entry.Slice(statSize, 255));
                    WriteIopFileBytes(GPr[5].u32, entry);
                    return HostResult(length);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } // It is gone by now.
            }
            return HostResult(0);
        }

        private int RemoveHostEntry(bool folder)
        {
            if (!IsHostPath(GPr[4].u32)) return 0;
            return HostResult(hw.FILEIO.TryRemoveHostEntry(ReadIOPString(GPr[4].u32), folder) ? 0 : -1);
        }

        private int MakeHostFolder()
        {
            if (!IsHostPath(GPr[4].u32)) return 0;
            return HostResult(hw.FILEIO.TryMakeHostFolder(ReadIOPString(GPr[4].u32)) ? 0 : -1);
        }

        private int RenameHostEntry()
        {
            if (!IsHostPath(GPr[4].u32)) return 0;
            string to = ReadIOPString(GPr[5].u32);
            return HostResult(IsHostPath(to) && hw.FILEIO.TryRenameHostEntry(ReadIOPString(GPr[4].u32), to) ? 0 : -1);
        }

        // Only the dates can be set: $08 = created, $10 = last access, $20 = changed.
        private int SetHostStat()
        {
            if (!IsHostPath(GPr[4].u32)) return 0;
            Span<byte> stat = stackalloc byte[40];
            for (int i = 0; i < stat.Length; i++) stat[i] = ReadIOP8(GPr[5].u32 + (uint)i);
            uint which = GPr[6].u32;
            DateTime? created = (which & 0x08) != 0 && TryReadHostStatTime(stat[12..20], out DateTime time) ? time : null;
            DateTime? accessed = (which & 0x10) != 0 && TryReadHostStatTime(stat[20..28], out time) ? time : null;
            DateTime? changed = (which & 0x20) != 0 && TryReadHostStatTime(stat[28..36], out time) ? time : null;
            return HostResult(hw.FILEIO.TrySetHostDates(ReadIOPString(GPr[4].u32), created, accessed, changed) ? 0 : -1);
        }

        private void CloseIomanFiles()
        {
            _iomanFolders.Clear();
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
