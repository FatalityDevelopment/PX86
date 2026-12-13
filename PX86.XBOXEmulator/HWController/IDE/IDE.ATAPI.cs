namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class IDE
    {
        private int packetLimit, packetOffset, packetLength;
        private bool packetRead;
        private readonly byte[] lastPacket = new byte[12], failedPacket = new byte[12];
        private uint packetCommands, packetFailures;
        private readonly uint[] packetOpcodes = new uint[256], rejectedOpcodes = new uint[256];
        private readonly byte[] packetHistory = new byte[32 * 12], packetHistorySense = new byte[32 * 3];
        private string PacketDiagnostics()
        {
            var text = new System.Text.StringBuilder();
            text.Append("\nATAPI opcodes (total/rejected):");
            for (int i = 0; i < 256; i++)
                if (packetOpcodes[i] != 0) text.Append($" {i:X2}:{packetOpcodes[i]}/{rejectedOpcodes[i]}");
            uint first = packetCommands > 32 ? packetCommands - 32 : 0;
            for (uint i = first; i < packetCommands; i++)
            {
                int slot = (int)(i & 31);
                text.Append($"\n  #{i + 1} {Convert.ToHexString(packetHistory.AsSpan(slot * 12, 12))} sense={Convert.ToHexString(packetHistorySense.AsSpan(slot * 3, 3))}");
            }
            return text.ToString();
        }
        private byte failedSense, failedAsc, failedAscq;
        private uint PacketBE(int offset, int bytes)
        {
            uint result = 0;
            for (int i = 0; i < bytes; i++) result = result << 8 | buffer[offset + i];
            return result;
        }
        private void SetBE(int offset, uint value, int bytes)
        {
            for (int i = 0; i < bytes; i++) buffer[offset + i] = (byte)(value >> (8 * (bytes - i - 1)));
        }
        private void SetTOCAddress(int offset, uint address, bool msf)
        {
            if (!msf) { SetBE(offset, address, 4); return; }
            ulong frames = (ulong)address + 150;
            buffer[offset] = 0;
            buffer[offset + 1] = (byte)(frames / 4500);
            buffer[offset + 2] = (byte)(frames / 75 % 60);
            buffer[offset + 3] = (byte)(frames % 75);
        }
        private void PacketError(Drive d, byte key, byte asc, byte ascq = 0)
        {
            d.SenseKey = key; d.Asc = asc; d.Ascq = ascq;
            lastPacket.CopyTo(failedPacket, 0); packetFailures++;
            failedSense = key; failedAsc = asc; failedAscq = ascq;
            rejectedOpcodes[lastPacket[0]]++;
            int slot = (int)((packetCommands - 1) & 31) * 3;
            packetHistorySense[slot] = key; packetHistorySense[slot + 1] = asc; packetHistorySense[slot + 2] = ascq;
            Abort(d, (byte)(key << 4));
        }
        private bool MediaReady(Drive d)
        {
            if (d.SenseKey == 6) { PacketError(d, 6, d.Asc, d.Ascq); return false; }
            if (dvd == null || smc.TrayOpen) { ResetDVDSecurity(); PacketError(d, 2, 0x3A); return false; }
            return true;
        }
        private void Packet(Drive d)
        {
            int size;
            uint address, count;
            packetRead = false;
            buffer.AsSpan(0, 12).CopyTo(lastPacket);
            packetOpcodes[lastPacket[0]]++;
            int slot = (int)(packetCommands & 31);
            lastPacket.CopyTo(packetHistory, slot * 12);
            Array.Clear(packetHistorySense, slot * 3, 3);
            packetCommands++;
            switch (buffer[0])
            {
                case 0x00: // TEST UNIT READY
                    if (MediaReady(d)) Complete(d); return;
                case 0x03: // REQUEST SENSE
                    size = Math.Min((int)buffer[4], 18);
                    Array.Clear(buffer, 0, 18);
                    buffer[0] = 0x70; buffer[2] = d.SenseKey; buffer[7] = 10;
                    buffer[12] = d.Asc; buffer[13] = d.Ascq;
                    d.SenseKey = d.Asc = d.Ascq = 0; break;
                case 0x12: // INQUIRY
                    if ((buffer[1] & 1) != 0 || buffer[2] != 0) { PacketError(d, 5, 0x24); return; }
                    size = Math.Min((int)buffer[4], 36);
                    Array.Clear(buffer, 0, 36);
                    buffer[0] = 5; buffer[1] = 0x80; buffer[2] = 0; buffer[3] = 0x21; buffer[4] = 31;
                    "PX86    "u8.CopyTo(buffer.AsSpan(8));
                    "Virtual DVD-ROM "u8.CopyTo(buffer.AsSpan(16));
                    "1.00"u8.CopyTo(buffer.AsSpan(32)); break;
                case 0x1B: // START STOP UNIT: eject removable media, close empty tray
                    if ((buffer[4] & 3) == 2)
                    {
                        if (preventRemoval) { PacketError(d, 5, 0x53, 2); return; }
                        ResetDVDSecurity();
                        smc.Write(0x0C, 0);
                        d.SenseKey = 6; d.Asc = 0x28; d.Ascq = 0;
                    }
                    else if ((buffer[4] & 3) == 3) smc.Write(0x0C, 1);
                    Complete(d); return;
                case 0x1E: // PREVENT/ALLOW MEDIUM REMOVAL
                    if ((buffer[4] & 3) > 1) { PacketError(d, 5, 0x24); return; }
                    preventRemoval = (buffer[4] & 1) != 0; Complete(d); return;
                case 0x25: // READ CAPACITY
                    if (!MediaReady(d)) return;
                    size = 8; SetBE(0, DVDCapacity - 1, 4); SetBE(4, 2048, 4); break;
                case 0x28: case 0xA8: // READ(10), READ(12)
                    if (!MediaReady(d)) return;
                    address = PacketBE(2, 4); count = buffer[0] == 0x28 ? PacketBE(7, 2) : PacketBE(6, 4);
                    if ((ulong)address + count > DVDCapacity || count > int.MaxValue) { PacketError(d, 5, 0x21); return; }
                    if (count == 0) { Complete(d); return; }
                    lba = address; sectors = (int)count; packetRead = true;
                    if ((d.Features & 1) != 0) { dma = true; writing = false; operation = 6; d.Count = 2; d.Status = Ready | DRQ; return; }
                    PacketSector(d); return;
                case 0x43: // READ TOC, format zero (one data track and lead-out)
                    if (!MediaReady(d)) return;
                    if ((buffer[2] & 15) != 0 || buffer[6] > 1 && buffer[6] != 0xAA)
                    { PacketError(d, 5, 0x24); return; }
                    bool msf = (buffer[1] & 2) != 0;
                    bool leadOut = buffer[6] == 0xAA;
                    size = Math.Min((int)PacketBE(7, 2), leadOut ? 12 : 20);
                    Array.Clear(buffer, 0, 20); buffer[1] = (byte)(leadOut ? 10 : 18); buffer[2] = buffer[3] = 1;
                    buffer[5] = 0x14; buffer[6] = leadOut ? (byte)0xAA : (byte)1;
                    if (leadOut) SetTOCAddress(8, DVDCapacity, msf);
                    else
                    {
                        SetTOCAddress(8, 0, msf);
                        buffer[13] = 0x14; buffer[14] = 0xAA;
                        SetTOCAddress(16, DVDCapacity, msf);
                    }
                    break;
                case 0x46: // GET CONFIGURATION: virtual read-only DVD profile
                    uint feature = PacketBE(2, 2);
                    int requestType = buffer[1] & 3;
                    if (requestType == 3) { PacketError(d, 5, 0x24); return; }
                    size = (int)PacketBE(7, 2);
                    bool present = dvd != null && !smc.TrayOpen;
                    Array.Clear(buffer, 0, 20);
                    SetBE(6, present ? 0x10u : 0u, 2);
                    int response = 8;
                    if (feature == 0)
                    {
                        buffer[10] = 3; buffer[11] = 4;
                        SetBE(12, 0x10, 2); buffer[14] = present ? (byte)1 : (byte)0;
                        response = 16;
                    }
                    SetBE(0, (uint)(response - 4), 4); size = Math.Min(size, response); break;
                case 0x51: // READ DISC INFORMATION: closed, single-session read-only medium
                    if (!MediaReady(d)) return;
                    if ((buffer[1] & 7) != 0) { PacketError(d, 5, 0x24); return; }
                    size = Math.Min((int)PacketBE(7, 2), 34);
                    Array.Clear(buffer, 0, 34); SetBE(0, 32, 2);
                    buffer[2] = 0x0E; buffer[3] = buffer[4] = buffer[5] = buffer[6] = 1;
                    break;
                case 0xAD: // READ DVD STRUCTURE: logical single-layer DVD-ROM geometry
                    if (!MediaReady(d)) return;
                    if (buffer[7] == 0 && buffer[6] == 0xFE && PacketBE(2, 4) == 0xFF02FDFF)
                    {
                        if (dvdSecurity == null)
                        {
                            // A logical ISO has no physical challenge record. Keep the
                            // actual ATAPI error; optionally adapt the verified kernel's
                            // logical media classification, not the authentication protocol.
                            if (dvdIsXbox && !ram.LogicalDVDActive)
                                logicalDVDResult = !LogicalDVDCompatibility ? "disabled" : !dvdBootXbe
                                    ? "no valid default.xbe" : ram.EnableLogicalDVD();
                            PacketError(d, 5, 0x6F, 1); return;
                        }
                        size = Math.Min((int)PacketBE(8, 2), 1636);
                        Array.Clear(buffer, 0, 1636); SetBE(0, 1634, 2);
                        dvdSecurity.AsSpan(0, 1632).CopyTo(buffer.AsSpan(4));
                        break;
                    }
                    if (buffer[7] != 0 || buffer[6] != 0 || PacketBE(2, 4) != 0)
                    { PacketError(d, 5, 0x24); return; }
                    size = Math.Min((int)PacketBE(8, 2), 2052);
                    Array.Clear(buffer, 0, 2052); SetBE(0, 2050, 2);
                    buffer[4] = dvdIsXbox && (dvdSecurity == null || dvdPartition == 1) ? (byte)0xD1 : (byte)1; // XGD1 or DVD-ROM book type/version
                    buffer[5] = 0x0F; buffer[6] = 1; // read-only, single layer
                    SetBE(8, 0x30000, 4);
                    SetBE(12, 0x30000 + DVDCapacity - 1, 4);
                    if (dvdSecurity != null && dvdPartition == 1)
                        dvdSecurity.AsSpan(0, 16).CopyTo(buffer.AsSpan(4));
                    break;
                case 0x55: // MODE SELECT(10), Xbox authentication page
                    if (!MediaReady(d)) return;
                    size = (int)PacketBE(7, 2);
                    if ((buffer[1] & ~0x10) != 0 || size < 28 || size > buffer.Length || dvdSecurity == null)
                    { PacketError(d, 5, 0x24); return; }
                    packetOffset = 0; packetLength = size;
                    if ((d.Features & 1) != 0)
                    { dma = true; writing = true; operation = 8; length = size; d.Count = 0; d.Status = Ready | DRQ; return; }
                    PacketSelectPhase(d); return;
                case 0x5A: // MODE SENSE(10)
                    int page = buffer[2] & 0x3F, pageControl = buffer[2] >> 6;
                    if (buffer[3] != 0 || pageControl != 0 && pageControl != 2 || page is not (0x2A or 0x3E or 0x3F))
                    { PacketError(d, 5, 0x24); return; }
                    // Reflect the mounted image and the actual authentication state.
                    int modeLength = page == 0x3F ? 48 : 28;
                    size = Math.Min((int)PacketBE(7, 2), modeLength);
                    Array.Clear(buffer, 0, modeLength); buffer[1] = (byte)(modeLength - 2);
                    buffer[3] = 0x80; // write protected
                    if (page == 0x3E)
                    {
                        WriteSecurityPage(8);
                    }
                    else
                    {
                        buffer[8] = 0x2A; buffer[9] = 18;
                        buffer[10] = 8; // DVD-ROM read capability
                        buffer[14] = 0x29; // tray, eject, lock capability
                        if (preventRemoval) buffer[14] |= 2;
                        if (page == 0x3F)
                        {
                            WriteSecurityPage(28);
                        }
                    }
                    break;
                default: PacketError(d, 5, 0x20); return; // unsupported CDB
            }
            if (size == 0) { Complete(d); return; }
            packetOffset = 0; packetLength = size;
            if ((d.Features & 1) != 0) { dma = true; writing = false; operation = 7; length = size; d.Count = 2; d.Status = Ready | DRQ; return; }
            PacketPhase(d);
        }
        private bool preventRemoval;
        private void PacketSector(Drive d)
        {
            if (!ReadMedia(true, lba * 2048L, 2048)) { PacketError(d, 3, 0x11); return; }
            packetOffset = 0; packetLength = 2048;
            PacketPhase(d);
        }
        private void PacketPhase(Drive d)
        {
            int size = Math.Min(packetLength - packetOffset, packetLimit);
            d.CylinderLow = (byte)size; d.CylinderHigh = (byte)(size >> 8);
            d.Count = 2; // data phase: C/D=0, I/O=1
            DRQPhase(d, packetOffset + size, false, 6, true);
            position = packetOffset;
        }
        private void PacketNext(Drive d)
        {
            packetOffset = position;
            if (packetOffset < packetLength) { PacketPhase(d); return; }
            if (packetRead && --sectors > 0) { lba++; PacketSector(d); return; }
            Complete(d);
        }
    }
}
