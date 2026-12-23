using PX86;
using System;
using System.Collections.Generic;
using System.IO;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    public sealed partial class Dev9
    {
    public sealed class HardDrive
    {
        public const uint DefaultTotalSectors = 40u * 1024u * 1024u * 2u; // 40 GiB / 512

        private const uint ATA_SPEED_BASE = 0x0040;
        private const uint ATA_EXPANSION_BASE = 0x7040;
        private const uint ATA_BASE = 0x7400;
        private const int HddSectorSize = 512;

        // One line per guest read/write command, like the CDVD read trace: command, LBA,
        // sector count and what it lands on (partition, and file when one owns it).
        public static bool DEBUG_HDD = false;
        public static bool DEBUG_HDD_READ = false;
        public static bool DEBUG_HDD_WRITE = false;

        private const uint ATA_DATA = 0x00;
        private const uint ATA_ERROR = 0x02;
        private const uint ATA_FEATURES = 0x02;
        private const uint ATA_SECCOUNT = 0x04;
        private const uint ATA_LBA_LOW = 0x06;
        private const uint ATA_LBA_MID = 0x08;
        private const uint ATA_LBA_HIGH = 0x0A;
        private const uint ATA_DEVICE = 0x0C;
        private const uint ATA_STATUS = 0x0E;
        private const uint ATA_COMMAND = 0x0E;
        private const uint ATA_ALTSTATUS = 0x1C;
        private const uint ATA_CONTROL = 0x1C;

        private const byte ATA_STAT_ERR = 0x01;
        private const byte ATA_STAT_DRQ = 0x08;
        private const byte ATA_STAT_DRDY = 0x40;
        private const byte ATA_STAT_BSY = 0x80;
        private const byte ATA_ERR_ABRT = 0x04;
        private const byte ATA_ERR_IDNF = 0x10;

        private const byte ATA_CMD_DEVICE_RESET = 0x08;
        private const byte ATA_CMD_RECALIBRATE = 0x10;
        private const byte ATA_CMD_READ_SECTORS = 0x20;
        private const byte ATA_CMD_READ_SECTORS_EXT = 0x24;
        private const byte ATA_CMD_WRITE_SECTORS = 0x30;
        private const byte ATA_CMD_WRITE_SECTORS_EXT = 0x34;
        private const byte ATA_CMD_EXECUTE_DEVICE_DIAGNOSTIC = 0x90;
        private const byte ATA_CMD_IDENTIFY_PACKET_DEVICE = 0xA1;
        private const byte ATA_CMD_STANDBY_IMMEDIATE = 0xE0;
        private const byte ATA_CMD_IDLE_IMMEDIATE = 0xE1;
        private const byte ATA_CMD_CHECK_POWER_MODE = 0xE5;
        private const byte ATA_CMD_FLUSH_CACHE = 0xE7;
        private const byte ATA_CMD_IDENTIFY_DEVICE = 0xEC;
        private const byte ATA_CMD_SET_FEATURES = 0xEF;

        private readonly Action raiseAtaInterrupt;
        private readonly Action clearAtaInterrupt;
        private readonly Dictionary<uint, byte[]> sectors = new();
        private readonly byte[] pioBuffer = new byte[HddSectorSize];

        private string hddDirectoryPath = string.Empty;
        private DirectoryHardDrive? directoryDrive;
        private string hddImagePath = string.Empty;
        private FileStream? hddImageStream;
        // Open-handle-close: the image is opened by the operation that needs it and closed
        // when that operation ends (ReleaseStorage), never held between operations.
        private FileStream ImageStream => hddImageStream ??= new FileStream(hddImagePath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        private uint hddTotalSectors = DefaultTotalSectors;

        private byte ataError;
        private byte ataStatus;
        private byte ataFeatures;
        private byte ataSecCount;
        private byte ataLbaLow;
        private byte ataLbaMid;
        private byte ataLbaHigh;
        private byte ataDevice;
        private byte ataControl;

        private int pioIndex;
        private int pioLength;
        private bool pioReadActive;
        private bool pioWriteActive;
        private uint pioWriteLba;
        private uint sectorsRemaining;
        private bool sectorTransfer;
        private bool dmaTransfer;
        private bool writeTransfer;
        private bool ataInterruptPending;

        internal void WriteState(System.IO.BinaryWriter writer)
        {
            writer.Write(ataError);
            writer.Write(ataStatus);
            writer.Write(ataFeatures);
            writer.Write(ataSecCount);
            writer.Write(ataLbaLow);
            writer.Write(ataLbaMid);
            writer.Write(ataLbaHigh);
            writer.Write(ataDevice);
            writer.Write(ataControl);
            writer.Write(pioIndex);
            writer.Write(pioLength);
            writer.Write(pioReadActive);
            writer.Write(pioWriteActive);
            writer.Write(sectorTransfer);
            writer.Write(dmaTransfer);
            writer.Write(writeTransfer);
            writer.Write(ataInterruptPending);
            writer.Write(pioWriteLba);
            writer.Write(sectorsRemaining);
            writer.Write(pioBuffer);
        }

        internal void ReadState(System.IO.BinaryReader reader)
        {
            ataError = reader.ReadByte();
            ataStatus = reader.ReadByte();
            ataFeatures = reader.ReadByte();
            ataSecCount = reader.ReadByte();
            ataLbaLow = reader.ReadByte();
            ataLbaMid = reader.ReadByte();
            ataLbaHigh = reader.ReadByte();
            ataDevice = reader.ReadByte();
            ataControl = reader.ReadByte();
            pioIndex = reader.ReadInt32();
            pioLength = reader.ReadInt32();
            pioReadActive = reader.ReadBoolean();
            pioWriteActive = reader.ReadBoolean();
            sectorTransfer = reader.ReadBoolean();
            dmaTransfer = reader.ReadBoolean();
            writeTransfer = reader.ReadBoolean();
            ataInterruptPending = reader.ReadBoolean();
            pioWriteLba = reader.ReadUInt32();
            sectorsRemaining = reader.ReadUInt32();
            reader.BaseStream.ReadExactly(pioBuffer);
        }

        public bool DmaActive => dmaTransfer && sectorsRemaining != 0;
        public bool DmaWrite => DmaActive && writeTransfer;
        public int DmaReadAvailable => DmaActive && !writeTransfer
            ? (int)Math.Min(8192u, sectorsRemaining * 512u - (uint)pioIndex) : 0;

        public HardDrive(Action raiseAtaInterrupt, Action clearAtaInterrupt)
        {
            this.raiseAtaInterrupt = raiseAtaInterrupt;
            this.clearAtaInterrupt = clearAtaInterrupt;
            Reset();
        }

        public bool Present { get; private set; }

        // Startup report: guest-written sectors on a folder drive (0 for an image).
        public int RecordCount => directoryDrive?.GuestRecords ?? 0;
        public int NewRecordCount => directoryDrive?.NewGuestRecords ?? 0;
        public bool IsFolderDrive => directoryDrive != null;
        public uint SectorCount => hddTotalSectors;

        public void Attach(bool clearSectors = false)
        {
            if (clearSectors)
                sectors.Clear();

            CloseHddImage();
            hddDirectoryPath = string.Empty;
            hddImagePath = string.Empty;
            hddTotalSectors = DefaultTotalSectors;
            Present = true;
            ResetIdleState();
        }

        public void Detach(bool clearSectors = false)
        {
            if (clearSectors)
                sectors.Clear();

            CloseHddImage();
            hddDirectoryPath = string.Empty;
            hddImagePath = string.Empty;
            hddTotalSectors = DefaultTotalSectors;
            Present = false;
            ResetIdleState();
        }

        public void AttachFolder(string path, uint totalSectors = DefaultTotalSectors)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                Detach();
                return;
            }

            CloseHddImage();
            sectors.Clear();

            Present = false;
            try
            {
                string fullPath = Path.GetFullPath(path.Trim('"'));
                Directory.CreateDirectory(fullPath);
                hddDirectoryPath = fullPath;
                directoryDrive = new DirectoryHardDrive(fullPath, totalSectors);
                hddImagePath = string.Empty;
                hddTotalSectors = directoryDrive.TotalSectors;
                Present = directoryDrive.Valid;
                if (!Present) Console.Error.WriteLine("[HDD] Invalid directory shadow metadata; drive not attached.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                Console.Error.WriteLine($"[HDD] Cannot attach directory drive: {ex.Message}");
            }
            ResetIdleState();

        }

        public void AttachImage(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
            {
                Detach();
                return;
            }

            CloseHddImage();
            sectors.Clear();

            string fullPath = Path.GetFullPath(path.Trim('"'));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath) ?? ".");
            hddImageStream = new FileStream(fullPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
            if (ImageStream.Length == 0)
                ImageStream.SetLength((long)DefaultTotalSectors * HddSectorSize);

            hddImagePath = fullPath;
            hddDirectoryPath = string.Empty;
            hddTotalSectors = (uint)Math.Min(uint.MaxValue, ImageStream.Length / HddSectorSize);
            ReleaseStorage();
            Present = true;
            ResetIdleState();

        }

        internal string StoragePath => hddDirectoryPath.Length != 0 ? hddDirectoryPath : hddImagePath;

        // A new empty drive image, which takes no more room than what is written to it.
        internal static void CreateImage(string path, long size)
        {
            using FileStream file = new(path, FileMode.CreateNew, FileAccess.ReadWrite);
            DeviceIoControl(file.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
            file.SetLength(size);
        }

        private const uint FsctlSetSparse = 0x000900C4;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code,
            IntPtr inBuffer, uint inSize, IntPtr outBuffer, uint outSize, out uint returned, IntPtr overlapped);

        // ---- Conversion -------------------------------------------------------------
        // Paths are used exactly as given, here and in ToImage/ToFolder: imgPath is the
        // image file itself, and dirPath is the drive folder itself (dirPath =
        // "/folders/MyDrive" creates and fills "MyDrive"; nothing is appended to either).

        // Converts the folder drive at dirPath into a raw image at imgPath. The active
        // drive is not touched.
        public static bool ConvertToImage(string dirPath, string imgPath)
        {
            if (string.IsNullOrWhiteSpace(dirPath) || string.IsNullOrWhiteSpace(imgPath))
                return false;
            string dir = Path.GetFullPath(dirPath.Trim('"'));
            if (!File.Exists(Path.Combine(dir, ".part")))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[HDD] ConvertToImage: \"{dir}\" is not a drive folder (no .part).");
                return false;
            }
            var drive = new HardDrive(() => { }, () => { });
            drive.AttachFolder(dir);
            bool saved = drive.Present && drive.ToImage(imgPath);
            drive.Detach();
            return saved;
        }

        // Converts the raw image at imgPath into a folder drive at dirPath. The active
        // drive is not touched.
        public static bool ConvertToFolder(string imgPath, string dirPath)
        {
            if (string.IsNullOrWhiteSpace(imgPath) || string.IsNullOrWhiteSpace(dirPath))
                return false;
            string img = Path.GetFullPath(imgPath.Trim('"'));
            if (!File.Exists(img))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[HDD] ConvertToFolder: \"{img}\" does not exist.");
                return false;
            }
            var drive = new HardDrive(() => { }, () => { });
            drive.AttachImage(img);
            bool saved = drive.Present && drive.ToFolder(dirPath);
            drive.Detach();
            return saved;
        }

        public bool ToImage(string imgPath)
        {
            if (!Present || string.IsNullOrWhiteSpace(imgPath))
                return false;
            string full = Path.GetFullPath(imgPath.Trim('"'));
            if (File.Exists(full) || Directory.Exists(full))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[HDD] ToImage: \"{full}\" already exists; not overwritten.");
                return false;
            }
            if (!FlushStorage())
                return false;

            Directory.CreateDirectory(Path.GetDirectoryName(full) ?? ".");
            long sectorsWritten = 0;
            using (var output = new FileStream(full, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
            {
                // Sparse on NTFS: an image of a mostly-empty drive occupies only what it
                // holds and is never zero-filled up to the sectors written near its end.
                if (OperatingSystem.IsWindows())
                    DeviceIoControl(output.SafeFileHandle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                output.SetLength((long)hddTotalSectors * HddSectorSize);
                if (!string.IsNullOrEmpty(hddDirectoryPath) && directoryDrive != null)
                {
                    directoryDrive.ExportSectors((sector, data) =>
                    {
                        output.Position = (long)sector * HddSectorSize;
                        output.Write(data);
                        sectorsWritten++;
                    });
                }
                else if (!string.IsNullOrEmpty(hddImagePath))
                {
                    long position = ImageStream.Position;
                    ImageStream.Position = 0;
                    ImageStream.CopyTo(output, 1 << 20);
                    ImageStream.Position = position;
                    sectorsWritten = ImageStream.Length / HddSectorSize;
                }
                output.Flush(true);
            }
            ReleaseStorage();
            ConsoleOutput.PrintLine(ConsoleColor.White,
                $"HDD saved to image \"{full}\": {hddTotalSectors} sectors, {sectorsWritten} written.");
            return true;
        }

        // Saves the active drive (folder or image mode) as a folder-mode drive at
        // folderPath: APA headers first so the partitions exist, then every non-empty
        // sector, then the folder drive's own export turns each PFS partition's files into
        // host files. Refuses a folder that already has contents.
        public bool ToFolder(string folderPath)
        {
            if (!Present || string.IsNullOrWhiteSpace(folderPath))
                return false;
            string full = Path.GetFullPath(folderPath.Trim('"'));
            if (File.Exists(full) || (Directory.Exists(full) && Directory.EnumerateFileSystemEntries(full).GetEnumerator().MoveNext()))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[HDD] ToFolder: \"{full}\" is not empty; not overwritten.");
                return false;
            }
            if (!FlushStorage())
                return false;

            using var target = new DirectoryHardDrive(full, hddTotalSectors);
            if (!target.Valid)
                return false;
            byte[] sector = new byte[HddSectorSize];

            // Pass 1: the APA headers (each main partition and its sub-partitions).
            var visited = new HashSet<uint>();
            uint header = 0;
            byte[] apa = new byte[1024];
            do
            {
                if (!visited.Add(header) || header >= hddTotalSectors - 1)
                    break;
                ReadHddSector(header, sector); sector.CopyTo(apa, 0);
                ReadHddSector(header + 1, sector); sector.CopyTo(apa, 512);
                if (BitConverter.ToUInt32(apa, 4) != 0x00415041)
                    break;
                target.Write(header, apa.AsSpan(0, 512));
                target.Write(header + 1, apa.AsSpan(512, 512));
                uint subs = Math.Min(BitConverter.ToUInt32(apa, 76), 64u);
                for (int i = 0; i < subs; i++)
                {
                    uint sub = BitConverter.ToUInt32(apa, 512 + i * 8);
                    if (sub == 0 || sub >= hddTotalSectors - 1) continue;
                    ReadHddSector(sub, sector); target.Write(sub, sector);
                    ReadHddSector(sub + 1, sector); target.Write(sub + 1, sector);
                }
                header = BitConverter.ToUInt32(apa, 8);
            } while (header != 0);
            if (!target.Flush())
                return false;

            // Pass 2: every non-empty sector of the drive.
            long sectorsWritten = 0;
            if (!string.IsNullOrEmpty(hddDirectoryPath) && directoryDrive != null)
            {
                directoryDrive.ExportSectors((lba, data) =>
                {
                    target.Write(lba, data);
                    sectorsWritten++;
                });
            }
            else if (!string.IsNullOrEmpty(hddImagePath))
            {
                long position = ImageStream.Position;
                ImageStream.Position = 0;
                byte[] chunk = new byte[HddSectorSize * 2048];
                uint lba = 0;
                while (true)
                {
                    // Fill the whole chunk so sectors never split across reads.
                    int read = 0;
                    while (read < chunk.Length)
                    {
                        int got = ImageStream.Read(chunk, read, chunk.Length - read);
                        if (got == 0) break;
                        read += got;
                    }
                    if (read == 0) break;
                    for (int at = 0; at + HddSectorSize <= read; at += HddSectorSize, lba++)
                    {
                        ReadOnlySpan<byte> data = chunk.AsSpan(at, HddSectorSize);
                        if (data.IndexOfAnyExcept((byte)0) < 0)
                            continue;
                        target.Write(lba, data);
                        sectorsWritten++;
                    }
                }
                ImageStream.Position = position;
            }
            if (!target.Flush())
                return false;
            ReleaseStorage();
            ConsoleOutput.PrintLine(ConsoleColor.White,
                $"HDD saved to folder \"{full}\": {sectorsWritten} sectors written.");
            return true;
        }

        public void Reset()
        {
            sectors.Clear();
            CloseHddImage();
            hddDirectoryPath = string.Empty;
            hddImagePath = string.Empty;
            hddTotalSectors = DefaultTotalSectors;
            Present = false;
            ResetIdleState();
        }

        public void ResetIdleState()
        {
            ClearPio();
            ataFeatures = 0;
            ataSecCount = 1;
            ataLbaLow = 1;
            ataLbaMid = 0;
            ataLbaHigh = 0;
            ataDevice = 0xA0;
            ataControl = 0;
            ataError = Present ? (byte)0x00 : ATA_ERR_ABRT;
            ataStatus = Present ? ATA_STAT_DRDY : ATA_STAT_ERR;
            ataInterruptPending = false;
            clearAtaInterrupt();
        }

        public uint Read(uint offset, int size)
        {
            try { return Present ? ReadAta(offset, size) : ReadAbsentAta(offset, size); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StorageError(ex);
                return 0;
            }
        }

        public void Write(uint offset, uint value, int size)
        {
            try
            {
                if (Present) WriteAta(offset, value, size);
                else WriteAbsentAta(offset, value, size);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                StorageError(ex);
            }
        }

        private uint ReadAbsentAta(uint offset, int size)
        {
            uint ataOff = ToAtaOffset(offset);
            uint raw = ataOff switch
            {
                ATA_STATUS or ATA_ALTSTATUS => 0xFF7Fu,
                ATA_ERROR => ATA_ERR_ABRT,
                ATA_DEVICE => ataDevice,
                _ => 0
            };

            return ExtractBySize(raw, size);
        }

        private void WriteAbsentAta(uint offset, uint value, int size)
        {
            uint ataOff = ToAtaOffset(offset);
            if (ataOff == ATA_COMMAND)
            {
                ataError = ATA_ERR_ABRT;
                ataStatus = ATA_STAT_ERR;
                RaiseInterrupt();
            }
        }

        private uint ReadAta(uint offset, int size)
        {
            uint ataOff = ToAtaOffset(offset);

            if (ataOff == ATA_DATA)
                return ReadPioData(size);

            uint b0 = ReadAta8(ataOff);
            if (size == 0) return b0;

            uint b1 = ReadAta8(ataOff + 1);
            if (size == 1) return b0 | (b1 << 8);

            uint b2 = ReadAta8(ataOff + 2);
            uint b3 = ReadAta8(ataOff + 3);
            return b0 | (b1 << 8) | (b2 << 16) | (b3 << 24);
        }

        private byte ReadAta8(uint ataOff)
        {
            if ((ataDevice & 0x10) != 0 && ataOff != ATA_DEVICE) return 0;
            switch (ataOff)
            {
                case ATA_DATA:
                    return ReadPioDataByte();
                case ATA_ERROR:
                    return ataError;
                case ATA_SECCOUNT:
                    return ataSecCount;
                case ATA_LBA_LOW:
                    return ataLbaLow;
                case ATA_LBA_MID:
                    return ataLbaMid;
                case ATA_LBA_HIGH:
                    return ataLbaHigh;
                case ATA_DEVICE:
                    return ataDevice;
                case ATA_STATUS:
                    ataInterruptPending = false;
                    clearAtaInterrupt();
                    return ataStatus;
                case ATA_ALTSTATUS:
                    return ataStatus;
                default:
                    return 0;
            }
        }

        private void WriteAta(uint offset, uint value, int size)
        {
            uint ataOff = ToAtaOffset(offset);

            if (ataOff == ATA_DATA)
            {
                WritePioData(value, size);
                return;
            }

            WriteAta8(ataOff, (byte)value);
            if (size >= 1) WriteAta8(ataOff + 1, (byte)(value >> 8));
            if (size >= 2)
            {
                WriteAta8(ataOff + 2, (byte)(value >> 16));
                WriteAta8(ataOff + 3, (byte)(value >> 24));
            }
        }

        private void WriteAta8(uint ataOff, byte value)
        {
            switch (ataOff)
            {
                case ATA_DATA:
                    WritePioDataByte(value);
                    return;
                case ATA_FEATURES:
                    ataFeatures = value;
                    return;
                case ATA_SECCOUNT:
                    ataSecCount = value;
                    return;
                case ATA_LBA_LOW:
                    ataLbaLow = value;
                    return;
                case ATA_LBA_MID:
                    ataLbaMid = value;
                    return;
                case ATA_LBA_HIGH:
                    ataLbaHigh = value;
                    return;
                case ATA_DEVICE:
                    ataDevice = value;
                    return;
                case ATA_COMMAND:
                    ExecuteAtaCommand(value);
                    return;
                case ATA_CONTROL:
                    byte previous = ataControl;
                    ataControl = value;
                    if ((value & 0x04) != 0)
                    {
                        ClearPio();
                        ataStatus = ATA_STAT_BSY;
                        ataInterruptPending = false;
                        clearAtaInterrupt();
                    }
                    else if ((previous & 0x04) != 0)
                    {
                        ResetIdleState();
                        ataControl = value;
                        ataError = 1;
                    }
                    if ((value & 2) != 0) clearAtaInterrupt();
                    else if (ataInterruptPending) raiseAtaInterrupt();
                    return;
            }
        }

        private void ExecuteAtaCommand(byte cmd)
        {
            if ((ataDevice & 0x10) != 0 || (ataControl & 4) != 0)
            {
                if (DEBUG_HDD)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkGray,
                        $"[HDD] Command 0x{cmd:X2} {AtaCommandName(cmd)} ignored ({((ataDevice & 0x10) != 0 ? "device 1 selected" : "SRST held")})");
                return;
            }
            PreAtaCommand();

            if (!Present)
            {
                if (DEBUG_HDD)
                    ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[HDD] Command 0x{cmd:X2} {AtaCommandName(cmd)} -> ABORT (no drive attached)");
                AbortAtaCommand();
                return;
            }

            // Reads and writes print from BeginSectorTransfer with their LBA and count.
            if (DEBUG_HDD && cmd is not (ATA_CMD_READ_SECTORS or 0xC8 or ATA_CMD_WRITE_SECTORS or 0xCA))
                ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[HDD] Command 0x{cmd:X2} {AtaCommandName(cmd)}");

            switch (cmd)
            {
                case ATA_CMD_DEVICE_RESET:
                case ATA_CMD_EXECUTE_DEVICE_DIAGNOSTIC:
                    ataError = 0x01;
                    ataStatus = ATA_STAT_DRDY;
                    ClearPio();
                    RaiseInterrupt();
                    return;

                case ATA_CMD_IDENTIFY_DEVICE:
                    BuildIdentifyDevice();
                    BeginPioRead(HddSectorSize);
                    RaiseInterrupt();
                    return;

                case ATA_CMD_IDENTIFY_PACKET_DEVICE:
                    AbortAtaCommand();
                    return;

                case 0x8E: // SCE IDENTIFY DRIVE is separate from ATA IDENTIFY DEVICE.
                    if (ataFeatures != 0xEC) { AbortAtaCommand(); return; }
                    Array.Clear(pioBuffer);
                    "Sony Computer Entertainment Inc.\0"u8.CopyTo(pioBuffer);
                    "SCPH-20401"u8.CopyTo(pioBuffer.AsSpan(0x20));
                    "  40"u8.CopyTo(pioBuffer.AsSpan(0x30));
                    pioBuffer[0x43] = 1;
                    BeginPioRead(512);
                    RaiseInterrupt();
                    return;

                case ATA_CMD_READ_SECTORS:
                case 0xC8: // READ DMA
                    BeginSectorTransfer(false, cmd == 0xC8);
                    return;

                case ATA_CMD_WRITE_SECTORS:
                case 0xCA: // WRITE DMA
                    BeginSectorTransfer(true, cmd == 0xCA);
                    return;

                case ATA_CMD_FLUSH_CACHE:
                case ATA_CMD_STANDBY_IMMEDIATE:
                    if (!FlushStorage()) { AbortAtaCommand(); return; }
                    ataStatus = ATA_STAT_DRDY;
                    RaiseInterrupt();
                    return;

                case 0xB0: // SMART: health and enable/disable commands, not fabricated data pages.
                    if (ataLbaMid != 0x4F || ataLbaHigh != 0xC2 ||
                        ataFeatures is not (0xD2 or 0xD3 or 0xD8 or 0xD9 or 0xDA))
                    { AbortAtaCommand(); return; }
                    ataStatus = ATA_STAT_DRDY;
                    RaiseInterrupt();
                    return;

                case ATA_CMD_SET_FEATURES:
                case ATA_CMD_IDLE_IMMEDIATE:
                case 0xE3: // IDLE timer
                case ATA_CMD_CHECK_POWER_MODE:
                case ATA_CMD_RECALIBRATE:
                    ataError = 0;
                    ataStatus = ATA_STAT_DRDY;
                    ClearPio();
                    if (cmd == ATA_CMD_CHECK_POWER_MODE) ataSecCount = 0xFF;
                    RaiseInterrupt();
                    return;

                case ATA_CMD_READ_SECTORS_EXT:
                case ATA_CMD_WRITE_SECTORS_EXT:
                default:
                    if (DEBUG_HDD)
                        ConsoleOutput.PrintLine(ConsoleColor.DarkGray, $"[HDD] Command 0x{cmd:X2} -> ABORT (not supported)");
                    AbortAtaCommand();
                    return;
            }
        }

        private void PreAtaCommand()
        {
            // A new command also ends any transfer the guest abandoned mid-way.
            ReleaseStorage();
            ataInterruptPending = false;
            clearAtaInterrupt();
            ataStatus = (byte)(ATA_STAT_BSY | (Present ? ATA_STAT_DRDY : 0));
            ataError = 0;
            ClearPio();
        }

        private void AbortAtaCommand()
        {
            ataError = ATA_ERR_ABRT;
            ataStatus = Present ? (byte)(ATA_STAT_DRDY | ATA_STAT_ERR) : ATA_STAT_ERR;
            ClearPio();
            RaiseInterrupt();
        }

        private void RaiseInterrupt()
        {
            ataInterruptPending = true;
            if ((ataControl & 2) == 0) raiseAtaInterrupt();
        }

        private static string AtaCommandName(byte cmd) => cmd switch
        {
            0x08 => "DEVICE RESET",
            0x10 => "RECALIBRATE",
            0x20 => "READ SECTORS",
            0x24 => "READ SECTORS EXT",
            0x25 => "READ DMA EXT",
            0x30 => "WRITE SECTORS",
            0x34 => "WRITE SECTORS EXT",
            0x35 => "WRITE DMA EXT",
            0x8E => "SCE IDENTIFY DRIVE",
            0x90 => "EXECUTE DEVICE DIAGNOSTIC",
            0xA1 => "IDENTIFY PACKET DEVICE",
            0xB0 => "SMART",
            0xC8 => "READ DMA",
            0xCA => "WRITE DMA",
            0xE0 => "STANDBY IMMEDIATE",
            0xE1 => "IDLE IMMEDIATE",
            0xE3 => "IDLE",
            0xE5 => "CHECK POWER MODE",
            0xE7 => "FLUSH CACHE",
            0xEC => "IDENTIFY DEVICE",
            0xEF => "SET FEATURES",
            _ => "(unknown)"
        };

        private void StorageError(Exception error)
        {
            Console.Error.WriteLine($"[HDD] Storage operation failed: {error.Message}");
            AbortAtaCommand();
        }

        internal bool FlushStorage()
        {
            if (directoryDrive != null && !directoryDrive.Flush()) return false;
            hddImageStream?.Flush(true);
            return true;
        }

        private void BeginSectorTransfer(bool write, bool dma)
        {
            uint lba = CurrentLba28();
            uint count = ataSecCount == 0 ? 256u : ataSecCount;
            bool outOfRange = (ataDevice & 0x40) == 0 || (ulong)lba + count > hddTotalSectors;
            if (DEBUG_HDD && (write ? DEBUG_HDD_WRITE : DEBUG_HDD_READ))
            {
                string where = directoryDrive != null ? directoryDrive.DescribeSector(lba) : "image";
                ConsoleOutput.PrintLine(write ? ConsoleColor.DarkYellow : ConsoleColor.DarkCyan,
                    $"[HDD] {(write ? "Write" : "Read")} {(dma ? "DMA" : "PIO")} lba=0x{lba:X7} sectors={count} {where}" +
                    (outOfRange ? " -> IDNF (out of range)" : ""));
            }
            if (outOfRange)
            {
                ataError = ATA_ERR_IDNF;
                ataStatus = ATA_STAT_DRDY | ATA_STAT_ERR;
                RaiseInterrupt();
                return;
            }
            sectorsRemaining = count;
            sectorTransfer = true;
            dmaTransfer = dma;
            writeTransfer = write;
            if (write) BeginSectorWrite(lba);
            else BeginSectorRead(lba);
        }

        private void CompleteSector()
        {
            if (!sectorTransfer)
            {
                ClearPio();
                ataStatus = ATA_STAT_DRDY;
                return;
            }
            bool write = writeTransfer, dma = dmaTransfer;
            uint nextLba = pioWriteLba + 1;
            sectorsRemaining--;
            ataSecCount = (byte)sectorsRemaining;
            ataLbaLow = (byte)nextLba;
            ataLbaMid = (byte)(nextLba >> 8);
            ataLbaHigh = (byte)(nextLba >> 16);
            ataDevice = (byte)(((uint)ataDevice & 0xF0u) | ((nextLba >> 24) & 15));
            if (sectorsRemaining == 0)
            {
                // Transfer finished: close the host files it read from.
                ReleaseStorage();
                ClearPio();
                ataStatus = ATA_STAT_DRDY;
                if (write || dma) RaiseInterrupt();
            }
            else if (write)
            {
                BeginSectorWrite(nextLba);
                if (!dma) RaiseInterrupt();
            }
            else BeginSectorRead(nextLba);
        }

        public uint TransferDma(Span<byte> buffer, bool write)
        {
            if (!DmaActive || write != writeTransfer) return 0;
            int copied = 0;
            try
            {
                while (copied < buffer.Length && DmaActive)
                {
                    int count = Math.Min(buffer.Length - copied, 512 - pioIndex);
                    if (write) buffer.Slice(copied, count).CopyTo(pioBuffer.AsSpan(pioIndex));
                    else pioBuffer.AsSpan(pioIndex, count).CopyTo(buffer[copied..]);
                    copied += count;
                    pioIndex += count;
                    if (pioIndex == 512)
                    {
                        if (write) WriteHddSector(pioWriteLba, pioBuffer);
                        CompleteSector();
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StorageError(ex); }
            return (uint)copied;
        }

        private void BeginPioRead(int length)
        {
            pioIndex = 0;
            pioLength = length;
            pioReadActive = true;
            pioWriteActive = false;
            ataStatus = ATA_STAT_DRDY | ATA_STAT_DRQ;
        }

        private void BeginSectorRead(uint lba)
        {
            Array.Clear(pioBuffer, 0, pioBuffer.Length);

            if (lba >= hddTotalSectors)
            {
                ataError = ATA_ERR_IDNF;
                ataStatus = ATA_STAT_DRDY | ATA_STAT_ERR;
                RaiseInterrupt();
                return;
            }

            ReadHddSector(lba, pioBuffer);
            BeginPioRead(HddSectorSize);
            pioWriteLba = lba;
            if (!dmaTransfer) RaiseInterrupt();
        }

        private void BeginSectorWrite(uint lba)
        {
            if (lba >= hddTotalSectors)
            {
                ataError = ATA_ERR_IDNF;
                ataStatus = ATA_STAT_DRDY | ATA_STAT_ERR;
                RaiseInterrupt();
                return;
            }

            Array.Clear(pioBuffer, 0, pioBuffer.Length);
            pioIndex = 0;
            pioLength = HddSectorSize;
            pioReadActive = false;
            pioWriteActive = true;
            pioWriteLba = lba;
            ataStatus = ATA_STAT_DRDY | ATA_STAT_DRQ;
            // The initial PIO write DRQ does not interrupt; CompleteSector signals subsequent blocks.
        }

        private byte ReadPioDataByte()
        {
            if (dmaTransfer || !pioReadActive || pioIndex >= pioLength)
                return 0xFF;

            byte b = pioBuffer[pioIndex++];
            if (pioIndex >= pioLength)
            {
                CompleteSector();
            }

            return b;
        }

        private uint ReadPioData(int size)
        {
            uint value = ReadPioDataByte();
            if (size >= 1)
                value |= (uint)ReadPioDataByte() << 8;
            if (size >= 2)
            {
                value |= (uint)ReadPioDataByte() << 16;
                value |= (uint)ReadPioDataByte() << 24;
            }
            return value;
        }

        private void WritePioDataByte(byte value)
        {
            if (dmaTransfer || !pioWriteActive || pioIndex >= pioLength)
                return;

            pioBuffer[pioIndex++] = value;
            if (pioIndex >= pioLength)
            {
                WriteHddSector(pioWriteLba, pioBuffer);
                CompleteSector();
            }
        }

        private void WritePioData(uint value, int size)
        {
            WritePioDataByte((byte)value);
            if (size >= 1)
                WritePioDataByte((byte)(value >> 8));
            if (size >= 2)
            {
                WritePioDataByte((byte)(value >> 16));
                WritePioDataByte((byte)(value >> 24));
            }
        }

        private void ClearPio()
        {
            pioIndex = 0;
            pioLength = 0;
            pioReadActive = false;
            pioWriteActive = false;
            pioWriteLba = 0;
            sectorsRemaining = 0;
            sectorTransfer = dmaTransfer = writeTransfer = false;
        }

        private uint CurrentLba28()
        {
            return ((uint)(ataDevice & 0x0F) << 24) |
                   ((uint)ataLbaHigh << 16) |
                   ((uint)ataLbaMid << 8) |
                   ataLbaLow;
        }

        private void BuildIdentifyDevice()
        {
            Array.Clear(pioBuffer, 0, pioBuffer.Length);

            void W(int word, ushort value)
            {
                int i = word * 2;
                pioBuffer[i] = (byte)value;
                pioBuffer[i + 1] = (byte)(value >> 8);
            }

            void AtaString(int startWord, int wordCount, string text)
            {
                string s = (text ?? string.Empty).PadRight(wordCount * 2).Substring(0, wordCount * 2);
                for (int i = 0; i < wordCount; i++)
                {
                    pioBuffer[(startWord + i) * 2] = (byte)s[i * 2 + 1];
                    pioBuffer[(startWord + i) * 2 + 1] = (byte)s[i * 2];
                }
            }

            W(0, 0x0040);
            W(1, 16383);
            W(3, 16);
            W(6, 63);
            AtaString(10, 10, "PS2EMU0000000001");
            AtaString(23, 4, "1.00");
            AtaString(27, 20, "PS2 DEV9 HDD");
            W(47, 0x8001);
            W(49, 0x0F00);
            W(53, 0x0007);
            W(60, (ushort)(hddTotalSectors & 0xFFFF));
            W(61, (ushort)(hddTotalSectors >> 16));
            W(63, 0x0007);
            W(64, 0x0003);
            W(80, 0x007E);
            W(82, 0x0021); // SMART and write cache; no unimplemented security/packet commands.
            W(83, 0x4000);
            W(84, 0x4000);
            W(85, 0x0021);
            W(86, 0x0000);
            W(87, 0x4000);
            W(88, 0x003F);
        }

        private void ReadHddSector(uint lba, byte[] destination)
        {
            Array.Clear(destination, 0, HddSectorSize);

            if (!string.IsNullOrEmpty(hddDirectoryPath))
            {
                directoryDrive?.Read(lba, destination);
                return;
            }

            if (!string.IsNullOrEmpty(hddImagePath))
            {
                long pos = (long)lba * HddSectorSize;
                if (pos >= ImageStream.Length)
                    return;

                ImageStream.Position = pos;
                int read = 0;
                while (read < HddSectorSize)
                {
                    int got = ImageStream.Read(destination, read, HddSectorSize - read);
                    if (got == 0)
                        break;
                    read += got;
                }
                return;
            }

            if (sectors.TryGetValue(lba, out byte[]? data))
                NativeHelpers.CopyUnmanaged(data, 0u, destination, 0u, (uint)Math.Min(HddSectorSize, data.Length));
        }

        private void WriteHddSector(uint lba, byte[] source)
        {
            if (!string.IsNullOrEmpty(hddDirectoryPath))
            {
                directoryDrive?.Write(lba, source);
                return;
            }

            if (!string.IsNullOrEmpty(hddImagePath))
            {
                ImageStream.Position = (long)lba * HddSectorSize;
                ImageStream.Write(source, 0, HddSectorSize);
                return;
            }

            byte[] data = new byte[HddSectorSize];
            NativeHelpers.CopyUnmanaged(source, 0u, data, 0u, HddSectorSize);
            sectors[lba] = data;
        }

        // Ends an operation: closes the image and every file the folder drive opened.
        private void ReleaseStorage()
        {
            directoryDrive?.ReleaseHostFiles();
            hddImageStream?.Dispose();
            hddImageStream = null;
        }

        private void CloseHddImage()
        {
            try
            {
                if (!FlushStorage()) Console.Error.WriteLine("[HDD] The directory catalog could not be committed; raw writes remain in its shadows.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"[HDD] Cannot flush drive: {ex.Message}");
            }
            directoryDrive?.Dispose();
            directoryDrive = null;
            hddImageStream?.Dispose();
            hddImageStream = null;
        }

        private static uint ToAtaOffset(uint offset)
        {
            if (offset >= ATA_SPEED_BASE && offset < ATA_SPEED_BASE + 0x20u)
                return offset - ATA_SPEED_BASE;

            if (offset >= ATA_EXPANSION_BASE && offset < ATA_EXPANSION_BASE + 0x20u)
                return offset - ATA_EXPANSION_BASE;

            uint raw = (offset - ATA_BASE) & 0xFFu;
            return raw switch
            {
                0x00u => ATA_DATA,
                0x01u => ATA_ERROR,
                0x02u => ATA_SECCOUNT,
                0x03u => ATA_LBA_LOW,
                0x04u => ATA_LBA_MID,
                0x05u => ATA_LBA_HIGH,
                0x06u => ATA_DEVICE,
                0x07u => ATA_STATUS,
                0x0Eu => ATA_CONTROL,
                _ => raw
            };
        }

        private static uint ExtractBySize(uint raw, int size)
        {
            if (size == 0)
                return raw & 0xFFu;
            if (size == 1)
                return raw & 0xFFFFu;
            return raw;
        }
    }
}
}
