using System;
using System.Buffers.Binary;
using System.IO;
using System.Runtime.InteropServices;
using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController;

namespace PX86.PS2Emulator
{
    public sealed unsafe class ELF
    {
        public readonly struct LoadSegment
        {
            public readonly uint DestinationAddress;
            public readonly uint PhysicalAddress;
            public readonly uint FileOffset;
            public readonly uint FileSize;
            public readonly uint MemorySize;

            public LoadSegment(uint destinationAddress, uint physicalAddress, uint fileOffset, uint fileSize, uint memorySize)
            {
                DestinationAddress = destinationAddress;
                PhysicalAddress = physicalAddress;
                FileOffset = fileOffset;
                FileSize = fileSize;
                MemorySize = memorySize;
            }
        }

        private readonly byte[] data;
        private readonly LoadSegment[] segments;

        public string PathName { get; }
        public string FileName => GetPs2FileName(PathName);
        public bool LoadedFromCdvd { get; }
        public uint EntryPoint { get; }
        public uint GP { get; }
        public ushort Type { get; }
        public ushort Machine { get; }
        public uint ArgvAddress { get; set; } = 0x01FFFF00;
        public uint ArgStringAddress { get; set; } = 0x01FFFE00;
        public ReadOnlySpan<LoadSegment> Segments => segments;

        private ELF(string path, byte[] bytes, bool fromCdvd, ushort type, ushort machine,
                    uint entryPoint, uint gp, LoadSegment[] loadSegments)
        {
            PathName = path;
            LoadedFromCdvd = fromCdvd;
            data = bytes;
            Type = type;
            Machine = machine;
            EntryPoint = entryPoint;
            GP = gp;
            segments = loadSegments;
        }

        // Host executable only; game discs are read through the active CDVD device.
        public static bool BootELF(string path, out ELF? elf)
        {
            elf = null;
            if (string.IsNullOrWhiteSpace(path) || IsCdvdPath(path))
                return false;

            try
            {
                if (!File.Exists(path))
                    return false;

                return ReadBytes(path, File.ReadAllBytes(path), false, out elf);
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
            catch (ArgumentException) { return false; }
            catch (NotSupportedException) { return false; }
        }

        // Do not create another ISO reader. Use the mounted CDVD and its SYSTEM.CNF.
        public static bool BootDisk(out ELF? elf)
        {
            elf = null;
            Cdvd? cdvd = Cdvd.instance;
            return cdvd != null && cdvd.TryGetDiscBootPath(out string path) &&
                   TryLoadFromCdvd(path, out elf);
        }

        public static bool BootDisk(string drive, out ELF? elf)
        {
            elf = null;
            Cdvd? cdvd = Cdvd.instance;
            if (cdvd == null || string.IsNullOrWhiteSpace(drive))
                return false;

            cdvd.Drive = drive;
            return cdvd.HasDisc && BootDisk(out elf);
        }

        public static bool BootISO(string isoPath, out ELF? elf)
        {
            elf = null;
            if (string.IsNullOrWhiteSpace(isoPath) || !File.Exists(isoPath))
                return false;

            return BootDisk(isoPath, out elf);
        }

        public static bool TryLoadFromCdvd(string path, out ELF? elf)
        {
            elf = null;
            Cdvd? cdvd = Cdvd.instance;
            if (cdvd == null || string.IsNullOrWhiteSpace(path) ||
                !cdvd.TryReadIsoFile(path, out byte[] bytes) || bytes == null)
                return false;

            return ReadBytes(path, bytes, true, out elf);
        }

        // Also accepts already-read ELF data without depending on host paths or CDVD.
        public static bool ReadBytes(string path, byte[] bytes, bool loadedFromCdvd, out ELF? elf)
        {
            elf = null;
            if (string.IsNullOrWhiteSpace(path) || bytes == null)
                return false;

            ReadOnlySpan<byte> source = bytes;
            if (source.Length < 0x34 || source[0] != 0x7F || source[1] != 'E' ||
                source[2] != 'L' || source[3] != 'F' || source[4] != 1 || source[5] != 1)
                return false;

            ushort type = Read16(source, 0x10);
            ushort machine = Read16(source, 0x12);
            if (machine != 8) // EM_MIPS
                return false;

            uint entryPoint = Read32(source, 0x18);
            uint phOffset = Read32(source, 0x1C);
            uint shOffset = Read32(source, 0x20);
            ushort phSize = Read16(source, 0x2A);
            ushort phCount = Read16(source, 0x2C);
            ushort shSize = Read16(source, 0x2E);
            ushort shCount = Read16(source, 0x30);
            ushort shStringIndex = Read16(source, 0x32);

            if (phCount != 0 && (phSize < 32 || !InBounds(source, phOffset, (ulong)phCount * phSize)))
                return false;

            LoadSegment[] loaded = new LoadSegment[phCount];
            int loadCount = 0;
            for (int i = 0; i < phCount; i++)
            {
                int offset = (int)((ulong)phOffset + (ulong)i * phSize);
                if (Read32(source, offset) != 1) // PT_LOAD
                    continue;

                uint fileOffset = Read32(source, offset + 4);
                uint vaddr = Read32(source, offset + 8);
                uint paddr = Read32(source, offset + 12);
                uint fileSize = Read32(source, offset + 16);
                uint memorySize = Read32(source, offset + 20);
                if (fileSize > memorySize || !InBounds(source, fileOffset, fileSize))
                    return false;

                uint destination = paddr != 0 ? paddr : vaddr;
                uint address = destination & 0x1FFFFFFF;
                loaded[loadCount++] = new LoadSegment(destination, address, fileOffset, fileSize, memorySize);
            }
            Array.Resize(ref loaded, loadCount);

            uint gp = 0;
            if (shOffset != 0 && shCount != 0 && shSize != 0 && shStringIndex < shCount)
            {
                if (shSize < 40 || !InBounds(source, shOffset, (ulong)shSize * shCount))
                    return false;

                int namesHeader = (int)((ulong)shOffset + (ulong)shStringIndex * shSize);
                uint namesOffset = Read32(source, namesHeader + 0x10);
                uint namesSize = Read32(source, namesHeader + 0x14);
                if (!InBounds(source, namesOffset, namesSize))
                    return false;

                for (int i = 0; i < shCount; i++)
                {
                    int offset = (int)((ulong)shOffset + (ulong)i * shSize);
                    uint nameOffset = Read32(source, offset);
                    if (nameOffset >= namesSize ||
                        !SectionNameEquals(source, (ulong)namesOffset + nameOffset,
                                           (ulong)namesOffset + namesSize, ".reginfo"))
                        continue;

                    uint infoOffset = Read32(source, offset + 0x10);
                    uint infoSize = Read32(source, offset + 0x14);
                    if (infoSize < 0x18 || !InBounds(source, infoOffset, infoSize))
                        return false;

                    gp = Read32(source, (int)infoOffset + 0x14);
                    break;
                }
            }

            elf = new ELF(path, bytes, loadedFromCdvd, type, machine, entryPoint, gp, loaded);
            return true;
        }

        // Preserve the original loader's behavior: copy file bytes only. In particular,
        // do NOT silently clear the remaining PT_LOAD memory size during a live BIOS boot.
        public bool Load(uint* eeRam)
        {
            if (eeRam == null)
                return false;

            Span<byte> memory = RAM.Bytes(eeRam, RAM.SIZE_EE);
            foreach (LoadSegment segment in segments)
            {
                if ((ulong)segment.PhysicalAddress + segment.MemorySize > (ulong)memory.Length ||
                    !InBounds(data, segment.FileOffset, segment.FileSize))
                    return false;
            }

            foreach (LoadSegment segment in segments)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[ELF] LOAD dst=0x{segment.DestinationAddress:X8} paddr=0x{segment.PhysicalAddress:X8} off=0x{segment.FileOffset:X8} file=0x{segment.FileSize:X} mem=0x{segment.MemorySize:X}");

                data.AsSpan((int)segment.FileOffset, (int)segment.FileSize)
                    .CopyTo(memory.Slice((int)segment.PhysicalAddress, (int)segment.FileSize));
            }

            return true;
        }

        public static string GetPs2FileName(string path)
        {
            if (string.IsNullOrEmpty(path))
                return string.Empty;

            string name = path.Replace('\\', '/');
            int semicolon = name.IndexOf(';');
            if (semicolon >= 0)
                name = name[..semicolon];

            int slash = name.LastIndexOf('/');
            return slash >= 0 ? name[(slash + 1)..] : Path.GetFileName(name);
        }

        private static ushort Read16(ReadOnlySpan<byte> source, int offset) =>
            BinaryPrimitives.ReadUInt16LittleEndian(source.Slice(offset, 2));

        private static uint Read32(ReadOnlySpan<byte> source, int offset) =>
            BinaryPrimitives.ReadUInt32LittleEndian(source.Slice(offset, 4));

        private static bool InBounds(ReadOnlySpan<byte> source, ulong offset, ulong length) =>
            offset <= (ulong)source.Length && length <= (ulong)source.Length - offset;

        private static bool SectionNameEquals(ReadOnlySpan<byte> source, ulong start, ulong end, string name)
        {
            if (start + (ulong)name.Length >= end)
                return false;

            for (int i = 0; i < name.Length; i++)
                if (source[(int)start + i] != name[i])
                    return false;

            return source[(int)start + name.Length] == 0;
        }

        private static bool IsCdvdPath(string path) =>
            path.StartsWith("cdrom0:", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("cdrom:", StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith("cdfs:", StringComparison.OrdinalIgnoreCase);
    }
}
