using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace PX86.XBOXEmulator.HWController
{
    // MCPX primary compatibility-mode IDE channel: HDD master, DVD slave.
    public sealed partial class IDE
    {
        private sealed class Drive
        {
            internal byte Error, Features, Count, Sector, CylinderLow, CylinderHigh, Head, Status;
            internal bool IRQ, Locked, SecurityEnabled, Frozen, WriteCache;
            internal byte TransferMode;
            internal uint Heads = 16, SectorsPerTrack = 63;
            internal byte SenseKey, Asc, Ascq;
            internal readonly byte[] Password = new byte[32];
            internal void SaveState(BinaryWriter w)
            {
                w.Write(Error);
                w.Write(Features);
                w.Write(Count);
                w.Write(Sector);
                w.Write(CylinderLow);
                w.Write(CylinderHigh);
                w.Write(Head);
                w.Write(Status);
                w.Write(TransferMode);
                w.Write(SenseKey);
                w.Write(Asc);
                w.Write(Ascq);
                w.Write(IRQ);
                w.Write(Locked);
                w.Write(SecurityEnabled);
                w.Write(Frozen);
                w.Write(WriteCache);
                w.Write(Heads);
                w.Write(SectorsPerTrack);
                w.Write(Password);
            }
            internal void LoadState(BinaryReader r)
            {
                Error = r.ReadByte();
                Features = r.ReadByte();
                Count = r.ReadByte();
                Sector = r.ReadByte();
                CylinderLow = r.ReadByte();
                CylinderHigh = r.ReadByte();
                Head = r.ReadByte();
                Status = r.ReadByte();
                TransferMode = r.ReadByte();
                SenseKey = r.ReadByte();
                Asc = r.ReadByte();
                Ascq = r.ReadByte();
                IRQ = r.ReadBoolean();
                Locked = r.ReadBoolean();
                SecurityEnabled = r.ReadBoolean();
                Frozen = r.ReadBoolean();
                WriteCache = r.ReadBoolean();
                Heads = r.ReadUInt32();
                SectorsPerTrack = r.ReadUInt32();
                r.BaseStream.ReadExactly(Password);
            }
        }
        private readonly PIC pic;
        private readonly Memory.RAM ram;
        private readonly CPU.CPU cpu;
        private readonly PCI pci;
        private readonly SMC smc;
        private readonly Drive[] drives = [new Drive(), new Drive()];
        private readonly byte[] buffer = new byte[65536];
        private FileStream? hdd, dvd;
        private FatxFolderDisk? folderDisk;
        private nint hddHandle, dvdHandle;
        private long hddLength, dvdLength, dvdOffset;
        private bool dvdIsXbox;
        private bool dvdBootXbe;
        public bool LogicalDVDCompatibility { get; set; } = true;
        private string logicalDVDResult = "not requested";
        private long dvdGameOffset, dvdGameLength, dvdVideoLength;
        private int selected, transferDrive, position, length, remaining, sectors, operation;
        private uint lba;
        private byte control, command, bmCommand, bmStatus;
        private uint prdAddress;
        private bool line, dma, writing;
        private uint hddIdentifyCount, hddUnlockCount;
        private ushort firstHddSecurity, lastHddSecurity;
        private bool unlockedFromLocked;
        private const byte Busy = 0x80, Ready = 0x40, Seek = 0x10, DRQ = 8, Err = 1;
        private const string HDDModel = "PX86 Virtual ATA Disk", HDDSerial = "PX86HDD0000000000001";
        public string LastError { get; private set; } = string.Empty;
        internal string ReadDebugState() => $"IDE device={selected} status={drives[selected].Status:X2} error={drives[selected].Error:X2} command={command:X2} control={control:X2} " +
            $"HDD={Present(0)} locked={drives[0].Locked} DVD={(dvd != null)} IRQ14={line} LBA={lba:X8} remaining={remaining} " +
            $"BM={bmCommand:X2}/{bmStatus:X2} PRD={prdAddress:X8} DVD offset={dvdOffset:X} sectors={DVDCapacity:X}\n" +
            $"ATA security enabled={drives[0].SecurityEnabled} identify={hddIdentifyCount} first128={firstHddSecurity:X4} last128={lastHddSecurity:X4} unlocks={hddUnlockCount} unlockedFromLocked={unlockedFromLocked}\n" +
            $"ATAPI packets={packetCommands} failed={packetFailures} last={Convert.ToHexString(lastPacket)} failedCDB={Convert.ToHexString(failedPacket)} sense={failedSense:X2}/{failedAsc:X2}/{failedAscq:X2}" + $"\n  DVD security {(dvdSecurity == null ? (dvdIsXbox ? "not embedded in ISO" : "not XGD") : "embedded in ISO")} partition={dvdPartition} auth={dvdAuth} challenges={dvdVerified:X8}" + $"\n  ISO boot compatibility {logicalDVDResult}; default.xbe={dvdBootXbe}" + PacketDiagnostics();
        internal string ReadDiscMetrics() => $"  DVD present {dvd != null} XDVDFS {dvdIsXbox} tray open {smc.TrayOpen} sectors {DVDCapacity} offset {dvdOffset:X} packets {packetCommands} failed {packetFailures}\n  last CDB {Convert.ToHexString(lastPacket)} failed {Convert.ToHexString(failedPacket)} sense {failedSense:X2}/{failedAsc:X2}/{failedAscq:X2}" + $"\n  DVD security {(dvdSecurity == null ? (dvdIsXbox ? "not embedded in ISO" : "not XGD") : "embedded in ISO")} partition={dvdPartition} auth={dvdAuth} challenges={dvdVerified:X8}" + $"\n  ISO boot compatibility {logicalDVDResult}; default.xbe={dvdBootXbe}" + PacketDiagnostics();
        internal long DVDImageOffset => dvdOffset;
        internal uint DVDSectors => DVDCapacity;
        public IDE(PIC pic, Memory.RAM ram, CPU.CPU cpu, PCI pci, SMC smc) { this.pic = pic; this.ram = ram; this.cpu = cpu; this.pci = pci; this.smc = smc; }
        private bool Present(int device) => device == 1 || hdd != null || folderDisk != null;
        private uint Capacity => (uint)Math.Min(hddLength / 512, 0x0FFFFFFF);
        private uint DVDCapacity => (uint)Math.Min(dvdLength / 2048, uint.MaxValue);
        public int Attach(string hddPath, string dvdPath, byte[] eeprom, byte revision, bool folderMode = false)
        {
            if (Close() < 0) return -2;
            LastError = string.Empty;
            try
            {
                if (hddPath.Length != 0)
                {
                    if (EEPROM.ReadKey(eeprom, revision, out byte[] key) < 0)
                    { Close(); LastError = "Xbox HDD cannot derive its security password from the EEPROM."; return -2; }
                    if (folderMode)
                    {
                        folderDisk = new FatxFolderDisk(hddPath);
                        hddLength = FatxFolderDisk.Length;
                    }
                    else
                    {
                        hdd = new FileStream(hddPath, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, 1);
                        if (hdd.Length < 512 || (hdd.Length & 511) != 0 || hdd.Length / 512 > 0x0FFFFFFF)
                        { Close(); LastError = "Xbox HDD must be a raw, sector-aligned ATA image (28-bit LBA)."; return -2; }
                        hddLength = hdd.Length; hddHandle = hdd.SafeFileHandle.DangerousGetHandle();
                    }
                    Array.Clear(drives[0].Password);
                    HMACSHA1.HashData(key, Encoding.ASCII.GetBytes(HDDModel + HDDSerial)).CopyTo(drives[0].Password, 0);
                    drives[0].SecurityEnabled = drives[0].Locked = true;
                }
                if (dvdPath.Length != 0 && MountDVD(dvdPath) < 0) { Close(); return -2; }
                Reset(); return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { Close(); LastError = "Xbox IDE media open failed: " + failure.Message; return -2; }
        }
        // XISO is a partition image. Full XGD1 dumps have the same volume
        // descriptor at sector 32 relative to their game partition. Select
        // the backing extent once, not per ATA request. Non-XDVDFS DVD media
        // remains a normal sector-zero image.
        private static long GamePartitionOffset(FileStream stream, out bool xbox)
        {
            xbox = false;
            ReadOnlySpan<byte> magic = "MICROSOFT*XBOX*MEDIA"u8;
            Span<byte> signature = stackalloc byte[20];
            const long descriptor = 32L * 2048, gamePartition = 0x18300000L;
            if (stream.Length >= descriptor + 2048)
            {
                stream.Position = descriptor;
                stream.ReadExactly(signature);
                if (signature.SequenceEqual(magic)) { xbox = true; return 0; }
            }
            if (stream.Length >= gamePartition + descriptor + 2048)
            {
                stream.Position = gamePartition + descriptor;
                stream.ReadExactly(signature);
                if (signature.SequenceEqual(magic)) { xbox = true; return gamePartition; }
            }
            return 0;
        }

        public int MountDVD(string path, bool eject = false)
        {
            FileStream? next = null;
            long nextOffset = 0;
            bool nextXbox = false;
            try
            {
                if (path.Length != 0)
                {
                    next = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
                    if (next.Length < 2048 || (next.Length & 2047) != 0)
                    { next.Dispose(); LastError = "Xbox DVD image is not sector aligned."; return -2; }
                    nextOffset = GamePartitionOffset(next, out nextXbox);
                }
                byte[]? challenges = null;
                byte[]? security = nextXbox ? LoadSecuritySector(next!, nextOffset, out challenges) : null;
                bool bootXbe = nextXbox && HasBootXbe(next!, nextOffset);
                long videoLength = nextXbox && nextOffset != 0 && security != null
                    ? VideoPartitionLength(next!, nextOffset) : 0;
                if (videoLength == 0) { security = null; challenges = null; }
                if (transferDrive == 1 && (remaining != 0 || length != 0 || dma)) Abort(drives[1]);
                if (eject) smc.Write(0x0C, 0);
                dvd?.Dispose(); dvd = next;
                dvdOffset = nextOffset; dvdIsXbox = nextXbox; dvdBootXbe = bootXbe;
                dvdGameOffset = nextOffset; dvdGameLength = (dvd?.Length ?? 0) - nextOffset;
                dvdVideoLength = videoLength;
                dvdSecurity = security; dvdChallenges = challenges;
                ResetDVDSecurity();
                dvdHandle = dvd == null ? 0 : dvd.SafeFileHandle.DangerousGetHandle();
                smc.SetTrayMedia(dvd != null);
                if (eject) smc.Write(0x0C, 1);
                drives[1].SenseKey = 6; drives[1].Asc = 0x28; drives[1].Ascq = 0;
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { next?.Dispose(); LastError = "Xbox DVD mount failed: " + failure.Message; return -2; }
        }
        public int Close(bool flush = true, bool durable = true)
        {
            // A failed folder writeback must not discard its pending sector data.
            if (folderDisk != null)
            {
                if (flush && !FlushMedia(durable || !drives[0].WriteCache, closing: true)) return -2;
                folderDisk.Dispose(); folderDisk = null;
            }
            int result = 0;
            try { hdd?.Dispose(); }
            catch (IOException failure) { LastError = "Xbox HDD close failed: " + failure.Message; result = -2; }
            try { dvd?.Dispose(); }
            catch (IOException failure) { LastError = "Xbox DVD close failed: " + failure.Message; result = -2; }
            hdd = dvd = null;
            hddHandle = dvdHandle = 0; hddLength = dvdLength = dvdOffset = 0; dvdIsXbox = dvdBootXbe = false;
            dvdSecurity = dvdChallenges = null; dvdGameOffset = dvdGameLength = dvdVideoLength = 0;
            ResetDVDSecurity();
            smc.SetTrayMedia(false);
            drives[0].SecurityEnabled = drives[0].Locked = drives[0].Frozen = false;
            Array.Clear(drives[0].Password);
            Reset();
            return result;
        }
        public void Reset(bool cold = true)
        {
            if (cold && folderDisk != null)
                try { folderDisk.AttachCaches(); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                { LastError = "Xbox FATX cache remount failed: " + failure.Message; }
            ram.RestoreLogicalDVD();
            logicalDVDResult = "not requested";
            selected = transferDrive = position = length = remaining = sectors = operation = 0;
            control = command = bmCommand = bmStatus = 0; prdAddress = lba = 0;
            dma = writing = false;
            hddIdentifyCount = hddUnlockCount = 0;
            firstHddSecurity = lastHddSecurity = 0; unlockedFromLocked = false;
            packetCommands = packetFailures = 0;
            Array.Clear(packetOpcodes); Array.Clear(rejectedOpcodes);
            Array.Clear(lastPacket); Array.Clear(failedPacket);
            failedSense = failedAsc = failedAscq = 0;
            // This is the hardware reset path; ATA SRST is handled by port 3F6.
            drives[0].Locked = drives[0].SecurityEnabled;
            drives[0].Frozen = false;
            if (cold)
            {
                preventRemoval = false;
                ResetDVDSecurity();
                drives[1].SenseKey = drives[1].Asc = drives[1].Ascq = 0;
            }
            for (int i = 0; i < 2; i++) Signature(i);
            line = false; pic.SetIRQ(14, false);
        }
        private void Signature(int index)
        {
            Drive d = drives[index];
            d.Error = 1; d.Features = 0; d.Count = d.Sector = 1; d.Head = (byte)(0xA0 | (index << 4));
            d.CylinderLow = index == 1 ? (byte)0x14 : (byte)0;
            d.CylinderHigh = index == 1 ? (byte)0xEB : (byte)0;
            d.Status = Present(index) ? (index == 0 ? (byte)(Ready | Seek) : (byte)0) : (byte)0;
            d.IRQ = false; d.TransferMode = 0; d.WriteCache = true; d.Heads = 16; d.SectorsPerTrack = 63;
        }
        private void Interrupt(Drive d)
        {
            d.IRQ = true; bmStatus |= 4; line = (control & 2) == 0 && (drives[0].IRQ || drives[1].IRQ); pic.SetIRQ(14, line);
        }
        private void Complete(Drive d, bool irq = true)
        {
            position = length = remaining = operation = 0; dma = writing = false;
            d.Status = Ready | Seek; d.Error = 0;
            if (ReferenceEquals(d, drives[1])) d.Count = 3;
            if (irq) Interrupt(d);
        }
        private void Abort(Drive d, byte error = 4)
        {
            position = length = remaining = operation = 0; dma = writing = false;
            d.Error = error; d.Status = Ready | Err;
            if (ReferenceEquals(d, drives[1])) d.Count = 3;
            Interrupt(d);
        }
        private void DRQPhase(Drive d, int size, bool toDevice, int next, bool irq)
        {
            position = 0; length = size; operation = next; writing = toDevice;
            d.Status = Ready | Seek | DRQ;
            if (irq) Interrupt(d);
        }
        public int Read(ushort port, int width, out uint value)
        {
            value = 0;
            Drive d = drives[selected];
            if (port == 0x3F6 && width == 8) { value = d.Status; return 0; }
            if (port == 0x3F7 && width == 8) { value = 0xFF; return 0; } // no drive-address register on MCPX
            if (port == 0x1F0 && width is 16 or 32)
            {
                if (selected != transferDrive || (d.Status & DRQ) == 0 || writing) { value = width == 16 ? 0xFFFFu : uint.MaxValue; return 0; }
                for (int i = 0; i < width / 8; i++)
                    if (position < length) value |= (uint)buffer[position++] << (i * 8);
                if (position >= length) FinishData(d);
                return 0;
            }
            if (width != 8) return -2;
            switch (port)
            {
                case 0x1F1: value = d.Error; return 0;
                case 0x1F2: value = d.Count; return 0;
                case 0x1F3: value = d.Sector; return 0;
                case 0x1F4: value = d.CylinderLow; return 0;
                case 0x1F5: value = d.CylinderHigh; return 0;
                case 0x1F6: value = d.Head; return 0;
                case 0x1F7: value = d.Status; d.IRQ = false; line = (control & 2) == 0 && (drives[0].IRQ || drives[1].IRQ); pic.SetIRQ(14, line); return 0;
                default: return -2;
            }
        }
        public int Write(ushort port, int width, uint value)
        {
            if (port == 0x3F6 && width == 8)
            {
                byte old = control; control = (byte)(value & 6);
                if ((control & 4) != 0 && (old & 4) == 0)
                {
                    remaining = position = length = operation = 0; dma = writing = false;
                    bmStatus &= 0xFE;
                    for (int i = 0; i < 2; i++) { drives[i].Status = Busy; drives[i].IRQ = false; }
                }
                else if ((control & 4) == 0 && (old & 4) != 0)
                {
                    for (int i = 0; i < 2; i++) Signature(i);
                    selected = 0;
                }
                line = (control & 2) == 0 && (drives[0].IRQ || drives[1].IRQ); pic.SetIRQ(14, line); return 0;
            }
            if (port == 0x3F7 && width == 8) return 0; // read-only drive-address location
            Drive d = drives[selected];
            if (port == 0x1F0 && width is 16 or 32)
            {
                if (selected != transferDrive || (d.Status & DRQ) == 0 || !writing) return 0;
                for (int i = 0; i < width / 8; i++)
                    if (position < length) buffer[position++] = (byte)(value >> (i * 8));
                if (position >= length) FinishData(d);
                return 0;
            }
            if (width != 8) return -2;
            byte v = (byte)value;
            switch (port)
            {
                case 0x1F1: d.Features = v; return 0;
                case 0x1F2: d.Count = v; return 0;
                case 0x1F3: d.Sector = v; return 0;
                case 0x1F4: d.CylinderLow = v; return 0;
                case 0x1F5: d.CylinderHigh = v; return 0;
                case 0x1F6:
                    if ((d.Status & (Busy | DRQ)) != 0) return 0;
                    selected = (v >> 4) & 1; drives[selected].Head = (byte)(v | 0xA0); return 0;
                case 0x1F7:
                    if ((control & 4) != 0 || (d.Status & Busy) != 0 || !Present(selected)) return 0;
                    d.IRQ = false; line = (control & 2) == 0 && (drives[0].IRQ || drives[1].IRQ); pic.SetIRQ(14, line);
                    command = v; transferDrive = selected; operation = 0; position = length = 0;
                    dma = writing = false; d.Status = Busy; remaining = 733; // one microsecond at 733 MHz
                    return 0;
                default: return -2;
            }
        }
        public void Advance(int cycles)
        {
            // The SMBus SMC may eject the disc independently of ATAPI.
            if (ram.LogicalDVDActive && smc.TrayOpen)
            { ram.RestoreLogicalDVD(); logicalDVDResult = "tray open"; }
            if (remaining != 0)
            {
                remaining -= cycles;
                if (remaining <= 0) { remaining = 0; Execute(drives[transferDrive]); }
            }
            if (dma && (bmCommand & 1) != 0)
            {
                if ((pci.IDECommand & 4) != 0) RunDMA(drives[transferDrive]);
                else DMAError(drives[transferDrive]);
            }
        }
        private void Word(int word, uint value)
        { buffer[word * 2] = (byte)value; buffer[word * 2 + 1] = (byte)(value >> 8); }
        private void Text(int word, int count, string value)
        {
            string padded = value.PadRight(count * 2);
            for (int i = 0; i < count; i++) Word(word + i, (uint)(padded[i * 2] << 8 | padded[i * 2 + 1]));
        }
        private void Identify(Drive d, bool packet)
        {
            Array.Clear(buffer, 0, 512);
            Word(0, packet ? 0x8580u : 0x0040u);
            if (!packet)
            {
                Word(1, Math.Min(Capacity / (16 * 63), 16383)); Word(3, 16); Word(6, 63);
                Word(47, 0x8000); Word(53, 3); Word(54, Math.Min(Capacity / (d.Heads * d.SectorsPerTrack), 16383));
                Word(55, d.Heads); Word(56, d.SectorsPerTrack); Word(57, Capacity); Word(58, Capacity >> 16);
                Word(59, 0); Word(60, Capacity); Word(61, Capacity >> 16);
                Word(82, 0x22); Word(83, 0x4000); Word(84, 0x4000);
                Word(85, (d.SecurityEnabled ? 2u : 0u) | (d.WriteCache ? 0x20u : 0u)); Word(87, 0x4000);
                Word(128, (uint)(0x101 | (d.SecurityEnabled ? 2 : 0) | (d.Locked ? 4 : 0) | (d.Frozen ? 8 : 0)));
                lastHddSecurity = (ushort)(buffer[256] | buffer[257] << 8);
                if (hddIdentifyCount++ == 0) firstHddSecurity = lastHddSecurity;
            }
            Text(10, 10, packet ? "PX86DVD0000000000001" : HDDSerial);
            Text(23, 4, "1.00"); Text(27, 20, packet ? "PX86 Virtual ATAPI DVD-ROM" : HDDModel);
            Word(49, 0x0300); Word(53, 7);
            Word(63, (uint)(7 | ((d.TransferMode & 0xF8) == 0x20 ? 0x100 << (d.TransferMode & 7) : 0)));
            Word(64, 3); Word(80, 0x1E);
            Word(88, (uint)(7 | ((d.TransferMode & 0xF8) == 0x40 ? 0x100 << (d.TransferMode & 7) : 0)));
            buffer[510] = 0xA5; int sum = 0; for (int i = 0; i < 511; i++) sum += buffer[i]; buffer[511] = unchecked((byte)-sum);
            DRQPhase(d, 512, false, 1, true);
        }
        private uint Address(Drive d) => (d.Head & 0x40) != 0
            ? ((uint)(d.Head & 15) << 24) | ((uint)d.CylinderHigh << 16) | ((uint)d.CylinderLow << 8) | d.Sector
            : ((uint)(d.CylinderHigh << 8 | d.CylinderLow) * d.Heads + (uint)(d.Head & 15)) * d.SectorsPerTrack + (uint)(d.Sector - 1);
        private void NextSector(Drive d)
        {
            lba++; sectors--; d.Count--;
            if ((d.Head & 0x40) != 0)
            { d.Sector = (byte)lba; d.CylinderLow = (byte)(lba >> 8); d.CylinderHigh = (byte)(lba >> 16); d.Head = (byte)((d.Head & 0xF0) | (lba >> 24 & 15)); }
            else
            { uint c = lba / (d.Heads * d.SectorsPerTrack); d.Sector = (byte)(lba % d.SectorsPerTrack + 1); d.CylinderLow = (byte)c; d.CylinderHigh = (byte)(c >> 8); d.Head = (byte)((d.Head & 0xF0) | (lba / d.SectorsPerTrack % d.Heads)); }
        }
        private void StartATA(Drive d, bool write, bool busMaster)
        {
            lba = Address(d); sectors = d.Count == 0 ? 256 : d.Count;
            if ((d.Head & 0x40) == 0 && (d.Sector == 0 || d.Sector > d.SectorsPerTrack || (d.Head & 15) >= d.Heads)) { Abort(d, 0x10); return; }
            if (d.Locked || (ulong)lba + (uint)sectors > Capacity) { Abort(d, d.Locked ? (byte)4 : (byte)0x10); return; }
            if (busMaster) { dma = true; writing = write; operation = write ? 4 : 3; d.Status = Ready | Seek | DRQ; return; }
            if (write) DRQPhase(d, 512, true, 4, false);
            else ReadATA(d);
        }
        private void ReadATA(Drive d)
        {
            if (!ReadMedia(false, lba * 512L, 512)) { Abort(d, 0x40); return; }
            DRQPhase(d, 512, false, 3, true);
        }
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int SetFilePointerEx(nint file, long offset, out long position, uint method);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern unsafe int ReadFile(nint file, byte* data, uint size, out uint read, nint overlapped);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern unsafe int WriteFile(nint file, byte* data, uint size, out uint written, nint overlapped);
        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int FlushFileBuffers(nint file);
        private bool MediaError()
        {
            LastError = "Xbox IDE host I/O failed: " + Marshal.GetLastPInvokeError();
            return false;
        }
        private unsafe bool ReadMedia(bool packet, long offset, int size)
        {
            if (!packet && folderDisk != null)
            {
                try { folderDisk.Read(offset, buffer.AsSpan(0, size)); return true; }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { LastError = "Xbox FATX read failed: " + failure.Message; return false; }
            }
            nint handle = packet ? dvdHandle : hddHandle;
            long capacity = packet ? dvdLength : hddLength;
            if (handle == 0 || offset < 0 || size < 0 || size > buffer.Length || offset > capacity - size) return false;
            if (SetFilePointerEx(handle, offset + (packet ? dvdOffset : 0), out _, 0) == 0) return MediaError();
            fixed (byte* data = buffer)
            {
                if (ReadFile(handle, data, (uint)size, out uint read, 0) == 0) return MediaError();
                return read == (uint)size;
            }
        }
        private unsafe bool WriteMedia(long offset, int size)
        {
            if (folderDisk != null)
            {
                try { folderDisk.Write(offset, buffer.AsSpan(0, size)); }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                { LastError = "Xbox FATX write failed: " + failure.Message; return false; }
                return drives[0].WriteCache || FlushMedia();
            }
            if (hddHandle == 0 || offset < 0 || size < 0 || size > buffer.Length || offset > hddLength - size) return false;
            if (SetFilePointerEx(hddHandle, offset, out _, 0) == 0) return MediaError();
            fixed (byte* data = buffer)
            {
                if (WriteFile(hddHandle, data, (uint)size, out uint written, 0) == 0) return MediaError();
                if (written != (uint)size) return false;
            }
            return drives[0].WriteCache || FlushMedia();
        }
        private bool FlushMedia(bool durable = true, bool closing = false)
        {
            if (folderDisk == null) return hddHandle == 0 || FlushFileBuffers(hddHandle) != 0 || MediaError();
            try { folderDisk.Flush(durable, closing); return true; }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { LastError = "Xbox FATX writeback failed: " + failure.Message; return false; }
        }
        private void Execute(Drive d)
        {
            bool packet = transferDrive == 1;
            switch (command)
            {
                case 0x08 when packet: Signature(1); return; // ATAPI device reset
                case 0x90: Signature(0); Signature(1); Complete(d); d.Error = 1; return;
                case 0xEC when !packet: Identify(d, false); return;
                case 0xA1 when packet: Identify(d, true); return;
                case 0xEC when packet: Signature(1); Abort(d); return;
                case 0xA0 when packet:
                    packetLimit = d.CylinderLow | d.CylinderHigh << 8;
                    if (packetLimit == 0) packetLimit = 0x10000;
                    packetLimit = Math.Max(2, Math.Min(packetLimit & ~1, 0xFFFE));
                    d.Count = 1; // command phase: C/D=1, I/O=0
                    DRQPhase(d, 12, true, 2, false); return;
                case 0x20 or 0x21 when !packet: StartATA(d, false, false); return;
                case 0x30 or 0x31 when !packet: StartATA(d, true, false); return;
                case 0xC8 or 0xC9 when !packet: StartATA(d, false, true); return;
                case 0xCA or 0xCB when !packet: StartATA(d, true, true); return;
                case 0x40 or 0x41 when !packet:
                    lba = Address(d); sectors = d.Count == 0 ? 256 : d.Count;
                    if (d.Locked || (ulong)lba + (uint)sectors > Capacity) Abort(d); else Complete(d); return;
                case 0xEF:
                    switch (d.Features)
                    {
                        case 3 when (d.Count is 0 or 1 or >= 8 and <= 12 or >= 0x20 and <= 0x22 or >= 0x40 and <= 0x42): d.TransferMode = d.Count; Complete(d); return;
                        case 2 when !packet: d.WriteCache = true; Complete(d); return;
                        case 0x82 when !packet:
                            if (FlushMedia()) { d.WriteCache = false; Complete(d); } else Abort(d, 0x40);
                            return;
                        default: Abort(d); return;
                    }
                case 0x91 when !packet:
                    if (d.Count == 0) { Abort(d); return; }
                    d.Heads = (uint)(d.Head & 15) + 1; d.SectorsPerTrack = d.Count; Complete(d); return;
                case 0xE5 when !packet: d.Count = 0xFF; Complete(d); return;
                case 0xE7 when !packet:
                    if (FlushMedia()) Complete(d); else Abort(d, 0x40); return;
                case 0xF2 when !packet && d.SecurityEnabled && !d.Frozen: DRQPhase(d, 512, true, 5, false); return;
                case 0xF5 when !packet: d.Frozen = true; Complete(d); return;
                default: Abort(d); return; // unsupported commands signal ATA ABRT, not a fabricated success
            }
        }
        private void FinishData(Drive d)
        {
            switch (operation)
            {
                case 1: Complete(d, false); return;
                case 2: Packet(d); return;
                case 3: NextSector(d); if (sectors == 0) Complete(d, false); else ReadATA(d); return;
                case 4:
                    if (!WriteMedia(lba * 512L, 512)) { Abort(d, 0x40); return; }
                    NextSector(d);
                    if (sectors == 0) Complete(d); else DRQPhase(d, 512, true, 4, true);
                    return;
                case 5:
                    if (buffer[0] != 0 || !CryptographicOperations.FixedTimeEquals(buffer.AsSpan(2, 32), d.Password)) Abort(d);
                    else { unlockedFromLocked |= d.Locked; hddUnlockCount++; d.Locked = false; Complete(d); } return;
                case 6: PacketNext(d); return;
                case 7: Complete(d); return;
                case 8: PacketSelectNext(d); return;
            }
        }
    }
}
