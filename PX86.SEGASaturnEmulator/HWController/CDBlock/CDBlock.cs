using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    // Host-side CD block: command/response registers, selectors, sector RAM and DTR.
    public sealed unsafe partial class CDBlock
    {
        private const int BlockCount = 200, SectorBytes = 2352, SelectorCount = 24;
        private const ushort CMOK = 1, DRDY = 2, CSCT = 4, BFUL = 8, PEND = 16, DCHG = 32,
            ESEL = 64, EHST = 128, ECPY = 256, EFLS = 512, SCDQ = 1024, MPED = 2048;
        private readonly DiscImage disc;
        private readonly SCU scu;
        private readonly ushort[] cr = new ushort[4], command = new ushort[4];
        private readonly int[] counts = new int[SelectorCount];
        private readonly int[,] partitions = new int[SelectorCount, BlockCount];
        private readonly int[] fad = new int[BlockCount];
        private readonly bool[] occupied = new bool[BlockCount];
        private readonly int[] rangeStart = new int[SelectorCount], rangeLength = new int[SelectorCount];
        private readonly byte[] mode = new byte[SelectorCount], yes = new byte[SelectorCount], no = new byte[SelectorCount];
        private readonly byte[] toc = new byte[408];
        private readonly byte[] sectorData = new byte[SectorBytes];
        private readonly byte[] filterFile = new byte[SelectorCount], filterChannel = new byte[SelectorCount];
        private readonly ushort[] filterMask = new ushort[SelectorCount], filterValue = new ushort[SelectorCount];
        private readonly int[] transferBlocks = new int[BlockCount];
        private readonly int[] moveDestinations = new int[BlockCount];
        private int copyError;
        private int getLength, putLength, transferBlock, transferByte, searchPart, searchIndex, searchFad;
        private ushort hirq, mask;
        private int delay, free, position, end, connection, lastPartition, actualWords;
        private int playStart, playRepeat, repeatCount;
        private int transferPartition, transferStart, transferCount, transferOffset, transferLength;
        private bool transferTOC, transferDelete, playing, trayOpen;
        private bool transferMetadata, transferPut, fileReading;
        private readonly byte[] metadata = new byte[254 * 12];
        private int scanDirection;
        private int dataSpeed;
        private bool responsePending;
        private ushort lastCommand, lastResponse;
        private int commandCount;
        private readonly ulong[] commandHistory = new ulong[128], responseHistory = new ulong[128];
        private readonly ushort[] historyHIRQ = new ushort[128];
        private readonly string?[] historyData = new string?[128];
        private int historyCount;
        private int lastDataFirstFad, lastDataLastFad, lastDataBytes;
        private string lastDataPrefix = string.Empty;

        private void RecordResponse()
        {
            int i = historyCount++ & 127;
            commandHistory[i] = ((ulong)command[0] << 48) | ((ulong)command[1] << 32) | ((ulong)command[2] << 16) | command[3];
            responseHistory[i] = ((ulong)cr[0] << 48) | ((ulong)cr[1] << 32) | ((ulong)cr[2] << 16) | cr[3];
            historyHIRQ[i] = hirq;
            historyData[i] = (command[0] >> 8) is 0x61 or 0x63 && (cr[0] & 0x8000) == 0 && lastDataBytes != 0
                ? $" FAD={lastDataFirstFad:X6}-{lastDataLastFad:X6} BYTES={lastDataBytes} PREFIX={lastDataPrefix}" : null;
        }

        internal string FaultHistory()
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"CD completed={historyCount} commands={commandCount} FAD={position:X6} sectors={BufferedSectors} HIRQ={hirq:X4} MASK={mask:X4}");
            for (int n = Math.Max(0, historyCount - 128); n < historyCount; n++)
            {
                int i = n & 127;
                text.AppendLine($"CD {n + 1}: {commandHistory[i]:X16} -> {responseHistory[i]:X16} HIRQ={historyHIRQ[i]:X4}{historyData[i]}");
            }
            if (lastDataBytes != 0)
                text.AppendLine($"CD DATA FAD={lastDataFirstFad:X6}-{lastDataLastFad:X6} BYTES={lastDataBytes} PREFIX={lastDataPrefix}");
            return text.ToString();
        }
        private uint hirqReads, crReads, crWrites, ignoredWrites, periodicReports, periodicEvents, responseAcks;
        private bool startupSignature;
        internal string BusMetrics => $"CD IO H={hirqReads} R={crReads} W={crWrites} BLOCK={ignoredWrites} REPORT={periodicReports}/{periodicEvents} ACK={responseAcks} SIG={(startupSignature ? 1 : 0)} PEND={(responsePending ? 1 : 0)} DRIVE={(driveStarting ? 1 : 0)}\nCD CR={cr[0]:X4}/{cr[1]:X4}/{cr[2]:X4}/{cr[3]:X4}";
        internal ushort LastCommand => lastCommand;
        internal ushort LastResponse => lastResponse;
        internal int CommandCount => commandCount;
        internal int PositionFAD => position;
        internal int BufferedSectors => BlockCount - free;
        private ushort discType;
        internal bool AuthenticationComplete { get; private set; }
        internal bool InitializationComplete { get; private set; }
        private long sectorPhase, reportPhase, startupPhase, drivePhase;
        private bool starting, driveStarting, swapClosing;
        private long trayPhase;
        internal ushort InterruptRequest => hirq;
        internal ushort InterruptMask => mask;
        internal ushort CR1 => cr[0];
        internal bool CommandBusy => delay > 0;
        private byte status;
        public string Error = string.Empty;

        public CDBlock(DiscImage image, SCU controller)
        {
            disc = image;
            scu = controller;
        }

        public void Reset()
        {
            Array.Clear(counts);
            Array.Clear(occupied);
            Array.Clear(rangeStart);
            Array.Clear(rangeLength);
            Array.Clear(mode);
            Array.Clear(filterFile);
            Array.Clear(filterChannel);
            Array.Clear(filterMask);
            Array.Clear(filterValue);
            getLength = putLength = transferBlock = transferByte = 0;
            searchPart = 255; searchIndex = 0xFFFF; searchFad = 0xFFFFFF; copyError = 0;
            Array.Fill(no, (byte)255);
            for (int i = 0; i < SelectorCount; i++) yes[i] = (byte)i;
            free = BlockCount;
            hirq = 0;
            starting = true;
            startupPhase = drivePhase = trayPhase = 0;
            swapClosing = false;
            bool hasDisc = disc.Tracks.Count != 0;
            driveStarting = hasDisc;
            mask = 0;
            position = 150;
            end = playStart = position;
            playRepeat = repeatCount = 0;
            connection = lastPartition = 255;
            actualWords = delay = transferStart = transferCount = transferOffset = transferLength = 0;
            transferPartition = -1;
            transferTOC = transferDelete = playing = trayOpen = false;
            transferMetadata = transferPut = fileReading = false;
            scanDirection = 0; dataSpeed = 150;
            ResetFileSystem();
            ResetCDDA();
            sectorPhase = reportPhase = 0;
            responsePending = AuthenticationComplete = InitializationComplete = false;
            startupSignature = true;
            hirqReads = crReads = crWrites = ignoredWrites = periodicReports = periodicEvents = responseAcks = 0;
            lastCommand = lastResponse = 0;
            commandCount = historyCount = 0;
            lastDataFirstFad = lastDataLastFad = lastDataBytes = 0;
            lastDataPrefix = string.Empty;
            discType = 0;
            status = (byte)(driveStarting ? 0 : hasDisc ? 1 : 7);
            cr[0] = 0x0043; cr[1] = 0x4442; cr[2] = 0x4C4F; cr[3] = 0x434B;
            Error = string.Empty;
        }

        internal void MediaChanged(bool eject)
        {
            ResetCDDA();
            if (!eject && !trayOpen)
            {
                // Preserve guest controller state and buffered data on a hot swap.
                return;
            }
            ResetFileSystem();
            AbortPut();
            for (int i = 0; i < SelectorCount; i++) ClearPartition(i, 0, counts[i]);
            transferLength = transferOffset = transferCount = transferStart = 0;
            transferMetadata = transferTOC = transferDelete = false;
            fileReading = playing = false;
            scanDirection = 0;
            sectorPhase = 0;
            discType = 0;
            AuthenticationComplete = false;
            starting = startupSignature = responsePending = false;
            delay = 0;
            trayOpen = eject;
            swapClosing = eject;
            trayPhase = drivePhase = 0;
            driveStarting = !eject && disc.Tracks.Count != 0;
            status = (byte)(eject ? 6 : driveStarting ? 0 : 7);
            Status();
            hirq &= unchecked((ushort)~(DRDY | CSCT | BFUL | PEND));
            Signal(CMOK | DCHG | EFLS | EHST);
        }

        private void Signal(ushort flags)
        {
            ushort previous = (ushort)(hirq & mask);
            hirq |= flags;
            if ((hirq & mask & ~previous) != 0) scu.RaiseInterrupt(16);
        }

        private void Status(bool report = true)
        {
            if (trayOpen) status = 6;
            cr[0] = (ushort)((status | (transferLength > transferOffset ? 0x40 : 0)) << 8);
            cr[1] = 0xFFFF; cr[2] = 0xFFFF; cr[3] = 0xFFFF;
            if (driveStarting || status == 2 || status == 6 || status == 7)
            {
                cr[0] |= 0x00FF;
                return;
            }
            foreach (var track in disc.Tracks)
            {
                if (position - 150 < track.Start || position - 150 >= track.End) continue;
                if (report && status != 4 && status != 5 && !track.Audio) cr[0] |= 0x0080;
                cr[0] |= (ushort)(repeatCount & 0x0F);
                cr[1] = (ushort)((track.Audio ? 0x0100 : 0x4100) | track.Number);
                cr[2] = (ushort)(0x0100 | (position >> 16));
                cr[3] = (ushort)position;
                break;
            }
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            // CS2 CD ports occupy the first 4 KiB of each 32 KiB decode
            // window. The rest is the unpopulated expansion bus.
            if ((address & 0x7000u) != 0)
            {
                switch (bits)
                {
                    case 8: value = 0xFF; return 0;
                    case 16: value = 0xFFFF; return 0;
                    case 32: value = 0xFFFFFFFF; return 0;
                    default: return -2;
                }
            }
            uint offset = address & 0x3Cu;
            if (offset == 0 && (bits == 16 || bits == 32))
            {
                int bytes = bits >> 3;
                if (transferPut || transferOffset + bytes > transferLength) return -2;
                for (int i = 0; i < bytes; i++)
                {
                    int at = transferOffset++;
                    byte data;
                    if (transferMetadata) data = metadata[at];
                    else if (transferTOC) data = toc[at];
                    else
                    {
                        int block = transferBlocks[transferBlock];
                        SectorLayout(block, out int start, out int length);
                        data = RAM.CD_BUFFER[block * SectorBytes + start + transferByte++];
                        if (transferByte == length) { transferByte = 0; transferBlock++; }
                    }
                    value = (value << 8) | data;
                }
                if (transferOffset == transferLength) hirq &= unchecked((ushort)~DRDY);
                return 0;
            }
            if (bits is not (8 or 16 or 32)) return -2;
            switch (offset)
            {
                case 8: hirqReads++; value = hirq; break;
                case 12: value = mask; break;
                case 0x18: case 0x1C: case 0x20: case 0x24:
                    crReads++;
                    value = cr[(offset - 0x18) >> 2];
                    if (offset == 0x24 && (bits != 8 || (address & 1) != 0))
                    {
                        if (!starting && (startupSignature || responsePending))
                        {
                            startupSignature = false;
                            responsePending = false;
                            responseAcks++;
                        }
                    }
                    break;
                default: return -2;
            }
            if (bits == 8) value = (value >> ((address & 1) == 0 ? 8 : 0)) & 255u;
            else if (bits == 32) value |= value << 16;
            return 0;
        }

        public int Write(uint address, int bits, uint value)
        {
            // The register bus is 16-bit. Either halfword of a 4-byte
            // register slot selects the same register, including its mirrors.
            if (bits is not (8 or 16 or 32)) return -2;
            // The disconnected expansion window has no write recipient.
            // Do not alias these writes onto HIRQ or the command registers.
            if ((address & 0x7000u) != 0) return 0;
            uint offset = address & 0x3Cu;
            if (offset == 0 && bits is 16 or 32)
            {
                int bytes = bits >> 3;
                if (!transferPut || transferOffset + bytes > transferLength) return -2;
                for (int i = bytes - 1; i >= 0; i--)
                {
                    int block = transferBlocks[transferBlock];
                    PutLayout(out int putOffset, out int putBytes);
                    RAM.CD_BUFFER[block * SectorBytes + putOffset + transferByte++] = (byte)(value >> (i * 8));
                    transferOffset++;
                    if (transferByte == putBytes)
                    {
                        FinishPutBlock(block);
                        transferByte = 0; transferBlock++;
                    }
                }
                if (transferOffset == transferLength) hirq &= unchecked((ushort)~DRDY);
                return 0;
            }
            uint lanes = 0xFFFFu;
            if (bits == 8)
            {
                int shift = (address & 1) == 0 ? 8 : 0;
                lanes = 255u << shift;
                value = (value & 255u) << shift;
            }
            // In a longword write the low halfword is the final bus cycle.
            uint high = value >> 16;
            value &= lanes;
            switch (offset)
            {
                case 8:
                    if (bits == 32) hirq &= (ushort)high;
                    hirq &= (ushort)(value | ~lanes);
                    if (!starting && (hirq & CMOK) == 0) startupSignature = false;
                    return 0;
                case 12:
                    ushort old = mask;
                    mask = (ushort)((mask & ~lanes) | value);
                    if ((hirq & mask & ~old) != 0) scu.RaiseInterrupt(16);
                    return 0;
                case 0x18: case 0x1C: case 0x20: case 0x24:
                    crWrites++;
                    if (starting || delay != 0) { ignoredWrites++; return 0; }
                    startupSignature = false;
                    int index = (int)((offset - 0x18) >> 2);
                    command[index] = (ushort)((command[index] & ~lanes) | value);
                    if (offset == 0x24 && (bits != 8 || (address & 1) != 0))
                    {
                        hirq &= unchecked((ushort)~CMOK);
                        responsePending = false;
                        lastCommand = command[0];
                        commandCount++;
                        delay = 4096;
                    }
                    return 0;
                default: return -2;
            }
        }

        private void ClearPartition(int part, int start, int count)
        {
            for (int i = start; i < start + count; i++)
            {
                occupied[partitions[part, i]] = false;
                free++;
            }
            for (int i = start + count; i < counts[part]; i++) partitions[part, i - count] = partitions[part, i];
            counts[part] -= count;
            if (free > 0)
            {
                hirq &= unchecked((ushort)~BFUL);
                if (playing && position < end) status = 3;
            }
        }

        private void SetTOC(int index, uint value)
        {
            int at = index * 4;
            toc[at] = (byte)(value >> 24); toc[at + 1] = (byte)(value >> 16);
            toc[at + 2] = (byte)(value >> 8); toc[at + 3] = (byte)value;
        }

        // Restarts the play range from its start while repeats remain; a repeat
        // count of 15 repeats without limit.
        private bool RepeatPlay()
        {
            if (fileReading || repeatCount >= playRepeat) return false;
            if (repeatCount < 14) repeatCount++;
            position = playStart;
            return true;
        }

        private int PositionFromCommand(int raw, bool ending = false)
        {
            if ((raw & 0x800000) != 0) return raw & 0x7FFFFF;
            // Track/index commands carry TNO in bits 15:8, index in bits 7:0.
            // The image exposes one program index per track. End is exclusive.
            int trackNumber = (raw >> 8) & 255;
            if (raw == 0) return ending ? disc.Tracks[^1].End + 150 : disc.Tracks[0].Start + 150;
            if ((raw & 0xFF0000) != 0) return -1;
            foreach (var track in disc.Tracks)
                if (track.Number == trackNumber) return (ending ? track.End : track.Start) + 150;
            return -1;
        }

        private int Execute()
        {
            int opcode = command[0] >> 8, parameter = command[0] & 255;
            int part = command[2] >> 8;
            int start = command[1], count = command[3];
            ushort flags = CMOK;
            Status(opcode is 0x00 or 0x04 or 0x05 or 0x10 or 0x11 or 0x30 or 0x40 or 0x42 or 0x44 or 0x46 or 0x48 or 0x61 or 0x62 or 0x63 or 0x64 or 0x65 or 0x66 or 0x70 or 0x71 or 0x74 or 0x75);
            switch (opcode)
            {
                case 0x00: Status(true); break;
                case 0x01: cr[1] = 0x0002; cr[2] = 0; cr[3] = 0x0100; break;
                case 0x02:
                    if (driveStarting) goto Wait;
                    if (transferLength != 0) goto Reject;
                    if (trayOpen || disc.Tracks.Count == 0) goto Reject;
                    Array.Fill(toc, (byte)255);
                    foreach (var track in disc.Tracks)
                        SetTOC(track.Number - 1, (track.Audio ? 0x01000000u : 0x41000000u) | (uint)(track.Start + 150));
                    var first = disc.Tracks[0]; var last = disc.Tracks[^1];
                    SetTOC(99, (first.Audio ? 0x01000000u : 0x41000000u) | (uint)first.Number << 16);
                    SetTOC(100, (last.Audio ? 0x01000000u : 0x41000000u) | (uint)last.Number << 16);
                    SetTOC(101, (last.Audio ? 0x01000000u : 0x41000000u) | (uint)(last.End + 150));
                    transferTOC = true; transferDelete = transferMetadata = false; transferOffset = 0; transferLength = toc.Length;
                    cr[0] = (ushort)(status << 8 | 0x4000); cr[1] = 204; cr[2] = cr[3] = 0;
                    flags |= DRDY; break;
                case 0x03:
                    if (driveStarting) goto Wait;
                    if (trayOpen || disc.Tracks.Count == 0) goto Reject;
                    // Session zero reports the lead-out FAD. A numbered session reports its start LBA.
                    cr[1] = 0;
                    if (parameter > 1) { cr[2] = cr[3] = 0xFFFF; break; }
                    int sessionAddress = parameter == 0 ? disc.Tracks[^1].End + 150 : disc.Tracks[0].Start;
                    int sessionInfo = parameter == 0 ? 1 : disc.Tracks[0].Number;
                    cr[2] = (ushort)((sessionInfo << 8) | ((sessionAddress >> 16) & 255));
                    cr[3] = (ushort)sessionAddress;
                    break;
                case 0x04:
                    InitializationComplete = true;
                    dataSpeed = (parameter & 0x10) != 0 ? 75 : 150;
                    playing = fileReading = false; scanDirection = 0; ResetCDDA(); position = 150;
                    status = (byte)(trayOpen ? 6 : driveStarting ? 0 : disc.Tracks.Count == 0 ? 7 : 1);
                    if ((parameter & 1) != 0)
                    {
                        AbortPut();
                        ResetFileSystem();
                        transferDelete = transferTOC = transferMetadata = fileReading = false;
                        for (int i = 0; i < SelectorCount; i++) ClearPartition(i, 0, counts[i]);
                        for (int i = 0; i < SelectorCount; i++) { ResetFilter(i); yes[i] = (byte)i; no[i] = 255; }
                        connection = lastPartition = 255; transferLength = transferOffset = 0;
                        getLength = putLength = actualWords = copyError = 0;
                        searchPart = 255; searchIndex = 0xFFFF; searchFad = 0xFFFFFF;
                        flags |= ESEL | EHST | ECPY | EFLS;
                    }
                    Status(); break;
                case 0x05:
                    AbortPut(); ResetFileSystem(); ResetCDDA(); fileReading = false; scanDirection = 0;
                    transferLength = transferOffset = 0; transferMetadata = transferTOC = transferDelete = false;
                    trayOpen = true; playing = driveStarting = false; status = 6; discType = 0; AuthenticationComplete = false; Status(); flags |= DCHG | EFLS; break;
                case 0x06:
                    int words = transferLength == 0 ? 0xFFFFFF : transferOffset / 2;
                    // Get-and-delete discharges the selected range even when the host ends
                    // its transfer early. The word count still reports actual host I/O.
                    if (transferDelete) ClearPartition(transferPartition, transferStart, transferCount);
                    if (transferLength != 0 && !transferTOC && !transferMetadata) flags |= EHST;
                    AbortPut();
                    transferLength = transferOffset = 0; transferDelete = transferTOC = transferMetadata = false;
                    hirq &= unchecked((ushort)~DRDY);
                    cr[0] = (ushort)(status << 8 | words >> 16); cr[1] = (ushort)words; cr[2] = cr[3] = 0;
                    break;
                case 0x10: case 0x11:
                    if (driveStarting) goto Wait;
                    if (trayOpen || disc.Tracks.Count == 0) goto Reject;
                    int request = parameter << 16 | start;
                    if (opcode == 0x10)
                    {
                        // CR3 bits 15:8 are the play mode: bit 7 keeps the pickup moving when the
                        // drive is already playing (only the end changes), bits 3:0 the repeat count
                        // unless bits 6:4 are set. A FAD length is relative to the start position.
                        int playMode = command[2] >> 8;
                        int length = (command[2] & 255) << 16 | count;
                        int requestStart = request == 0xFFFFFF ? playStart | 0x800000 : request;
                        if (length != 0 && length != 0xFFFFFF && ((requestStart ^ length) & 0x800000) != 0) goto Reject;
                        int firstPosition = request == 0xFFFFFF ? playStart : PositionFromCommand(request);
                        if (firstPosition < 150 || firstPosition > disc.Tracks[^1].End + 150) goto Reject;
                        int lastPosition;
                        if (length == 0xFFFFFF) lastPosition = end;
                        else if ((length & 0x800000) != 0) lastPosition = firstPosition + (length & 0x7FFFFF);
                        else { lastPosition = PositionFromCommand(length, true); if (lastPosition < 0) goto Reject; }
                        playStart = firstPosition;
                        end = Math.Min(lastPosition, disc.Tracks[^1].End + 150);
                        if ((playMode & 0x70) == 0) playRepeat = playMode & 0x0F;
                        repeatCount = 0;
                        fileReading = false;
                        if ((playMode & 0x80) != 0 && playing && scanDirection == 0)
                        {
                            Status(); break;
                        }
                        ResetCDDA(); scanDirection = 0;
                        position = firstPosition;
                        playing = true; status = 3; Status(); break;
                    }
                    ResetCDDA(); fileReading = false; scanDirection = 0;
                    if (request == 0)
                    {
                        playing = false;
                        status = 2;
                        position = 150;
                        Status();
                        break;
                    }
                    int next = request == 0xFFFFFF ? position : PositionFromCommand(request);
                    if (next < 150 || next > disc.Tracks[^1].End + 150) goto Reject;
                    position = next;
                    playing = false;
                    status = 1; Status(); break;
                case 0x12:
                    if (driveStarting) goto Wait;
                    if (trayOpen || disc.Tracks.Count == 0 || parameter > 1) goto Reject;
                    ResetCDDA(); fileReading = false; playing = false;
                    scanDirection = parameter == 0 ? 1 : -1;
                    status = 5; cr[0] = (ushort)(status << 8); cr[1] = cr[2] = cr[3] = 0; break;
                case 0x20:
                    if (driveStarting || parameter == 1) goto Wait; // raw R-W subchannel is not present in the image transport
                    if (parameter != 0 || transferLength != 0 || trayOpen || !BuildSubcode()) goto Reject;
                    StartMetadata(10); flags |= DRDY; break;
                case 0x30: if (part >= SelectorCount && part != 255) goto Reject; connection = part; flags |= ESEL; break;
                case 0x31: cr[1] = cr[3] = 0; cr[2] = (ushort)(connection << 8); break;
                case 0x32: cr[1] = cr[3] = 0; cr[2] = (ushort)(lastPartition << 8); break;
                case 0x40:
                    if (part >= SelectorCount) goto Reject;
                    rangeStart[part] = parameter << 16 | start; rangeLength[part] = (command[2] & 255) << 16 | count; flags |= ESEL; break;
                case 0x41:
                    if (part >= SelectorCount) goto Reject;
                    cr[0] = (ushort)(status << 8 | rangeStart[part] >> 16); cr[1] = (ushort)rangeStart[part];
                    cr[2] = (ushort)(part << 8 | rangeLength[part] >> 16); cr[3] = (ushort)rangeLength[part]; break;
                case 0x42:
                    if (part >= SelectorCount) goto Reject;
                    filterChannel[part] = (byte)parameter;
                    filterMask[part] = command[1];
                    filterFile[part] = (byte)command[2];
                    filterValue[part] = command[3];
                    flags |= ESEL; break;
                case 0x43:
                    if (part >= SelectorCount) goto Reject;
                    cr[0] = (ushort)(status << 8 | filterChannel[part]);
                    cr[1] = filterMask[part]; cr[2] = filterFile[part]; cr[3] = filterValue[part];
                    flags |= ESEL; break;
                case 0x44:
                    if (part >= SelectorCount) goto Reject;
                    if ((parameter & 0x80) != 0) ResetFilter(part);
                    else mode[part] = (byte)(parameter & 0x5F);
                    flags |= ESEL; break;
                case 0x45:
                    if (part >= SelectorCount) goto Reject;
                    cr[0] = (ushort)(status << 8 | mode[part]); cr[1] = cr[2] = cr[3] = 0; flags |= ESEL; break;
                case 0x46:
                    if (part >= SelectorCount) goto Reject;
                    if ((parameter & 1) != 0 && (start >> 8) >= SelectorCount && (start >> 8) != 255) goto Reject;
                    if ((parameter & 2) != 0 && (start & 255) >= SelectorCount && (start & 255) != 255) goto Reject;
                    if ((parameter & 1) != 0) yes[part] = (byte)(start >> 8);
                    if ((parameter & 2) != 0) no[part] = (byte)start;
                    flags |= ESEL; break;
                case 0x47:
                    if (part >= SelectorCount) goto Reject;
                    cr[1] = (ushort)(yes[part] << 8 | no[part]); cr[2] = cr[3] = 0; flags |= ESEL; break;
                case 0x48:
                    if (transferLength != 0) goto Reject;
                    if (parameter == 0) { if (part >= SelectorCount) goto Reject; ClearPartition(part, 0, counts[part]); }
                    else
                    {
                        if ((parameter & 3) != 0) goto Reject;
                        for (int i = 0; i < SelectorCount; i++)
                        {
                            if ((parameter & 0x80) != 0) ClearPartition(i, 0, counts[i]);
                            if ((parameter & 0x20) != 0) ResetFilter(i);
                            if ((parameter & 0x08) != 0) yes[i] = (byte)i;
                            if ((parameter & 0x04) != 0) no[i] = 255;
                        }
                        // No MPEG partition output is connected on this hardware.
                        if ((parameter & 0x10) != 0) connection = 255;
                    }
                    flags |= ESEL; break;
                case 0x50: cr[1] = (ushort)free; cr[2] = SelectorCount << 8; cr[3] = BlockCount; break;
                case 0x51: if (part >= SelectorCount) goto Reject; cr[1] = cr[2] = 0; cr[3] = (ushort)counts[part]; break;
                case 0x52: case 0x61: case 0x62: case 0x63: case 0x65: case 0x66:
                    if (part >= SelectorCount || transferLength != 0) goto Reject;
                    if (start == 0xFFFF) start = count == 0xFFFF ? 0 : counts[part] - count;
                    if (count == 0xFFFF) count = counts[part] - start;
                    if (start < 0 || start > counts[part] || count < 0 || count > counts[part] - start) goto Reject;
                    if (opcode == 0x52)
                    {
                        actualWords = 0;
                        for (int i = 0; i < count; i++)
                        {
                            SectorLayout(partitions[part, start + i], out _, out int length);
                            actualWords += length / 2;
                        }
                        flags |= ESEL;
                    }
                    else if (opcode == 0x62) { ClearPartition(part, start, count); flags |= EHST; }
                    else if (opcode is 0x65 or 0x66)
                    {
                        if (parameter >= SelectorCount || count == 0) goto Reject;
                        int needed = 0;
                        for (int i = 0; i < count; i++)
                        {
                            int block = partitions[part, start + i];
                            transferBlocks[i] = block;
                            int destination = Filter(parameter, fad[block], new Span<byte>(RAM.CD_BUFFER + block * SectorBytes, SectorBytes));
                            moveDestinations[i] = destination;
                            if (destination < SelectorCount) needed++;
                        }
                        if (opcode == 0x65 && free < needed) goto Reject;
                        if (opcode == 0x66)
                        {
                            // Remove source entries before appending, including moves to the same partition.
                            for (int i = start + count; i < counts[part]; i++)
                                partitions[part, i - count] = partitions[part, i];
                            counts[part] -= count;
                        }
                        for (int i = 0; i < count; i++)
                        {
                            int block = transferBlocks[i], destination = moveDestinations[i];
                            if (destination >= SelectorCount)
                            {
                                if (opcode == 0x66) { occupied[block] = false; free++; }
                                continue;
                            }
                            if (opcode == 0x65)
                            {
                                int newBlock = Array.IndexOf(occupied, false);
                                new Span<byte>(RAM.CD_BUFFER + block * SectorBytes, SectorBytes).CopyTo(new Span<byte>(RAM.CD_BUFFER + newBlock * SectorBytes, SectorBytes));
                                occupied[newBlock] = true; fad[newBlock] = fad[block]; free--;
                                block = newBlock;
                            }
                            partitions[destination, counts[destination]++] = block;
                        }
                        if (free > 0) hirq &= unchecked((ushort)~BFUL);
                        else flags |= BFUL;
                        copyError = 0;
                        flags |= ECPY;
                    }
                    else
                    {
                        if (count == 0) goto Reject;
                        transferTOC = transferMetadata = false; transferDelete = opcode == 0x63;
                        transferPartition = part; transferStart = start; transferCount = count;
                        transferOffset = transferLength = transferBlock = transferByte = 0;
                        for (int i = 0; i < count; i++)
                        {
                            int block = partitions[part, start + i];
                            transferBlocks[i] = block;
                            SectorLayout(block, out _, out int length);
                            transferLength += length;
                        }
                        lastDataFirstFad = fad[transferBlocks[0]];
                        lastDataLastFad = fad[transferBlocks[count - 1]];
                        lastDataBytes = transferLength;
                        SectorLayout(transferBlocks[0], out int prefixOffset, out int prefixLength);
                        lastDataPrefix = Convert.ToHexString(new Span<byte>(RAM.CD_BUFFER + transferBlocks[0] * SectorBytes + prefixOffset, Math.Min(16, prefixLength)));
                        Status(); flags |= DRDY | EHST;
                    }
                    break;
                case 0x53: cr[0] = (ushort)(status << 8 | actualWords >> 16); cr[1] = (ushort)actualWords; cr[2] = cr[3] = 0; flags |= ESEL; break;
                case 0x54:
                    if (part >= SelectorCount || start >= counts[part]) goto Reject;
                    int sector = partitions[part, start];
                    int sectorFad = fad[sector];
                    cr[0] = (ushort)(status << 8 | sectorFad >> 16); cr[1] = (ushort)sectorFad;
                    int raw = sector * SectorBytes;
                    if (RAM.CD_BUFFER[raw + 15] == 2)
                    {
                        cr[2] = (ushort)(RAM.CD_BUFFER[raw + 16] << 8 | RAM.CD_BUFFER[raw + 17]);
                        cr[3] = (ushort)(RAM.CD_BUFFER[raw + 18] << 8 | RAM.CD_BUFFER[raw + 19]);
                    }
                    else cr[2] = cr[3] = 0;
                    break;
                case 0x55:
                    if (part >= SelectorCount || start >= counts[part]) goto Reject;
                    int target = (command[2] & 255) << 16 | count;
                    searchPart = part; searchIndex = 0xFFFF; searchFad = 0xFFFFFF;
                    for (int i = start; i < counts[part]; i++)
                    {
                        int current = fad[partitions[part, i]];
                        if (current == target) { searchIndex = i; searchFad = current; break; }
                    }
                    flags |= ESEL; break;
                case 0x56:
                    cr[1] = (ushort)searchIndex; cr[2] = (ushort)(searchPart << 8 | searchFad >> 16); cr[3] = (ushort)searchFad; break;
                case 0x60:
                    if (transferLength != 0 || (parameter > 3 && parameter != 255) || ((start >> 8) > 3 && (start >> 8) != 255)) goto Reject;
                    if (parameter != 255) getLength = parameter;
                    if ((start >> 8) != 255) putLength = start >> 8;
                    flags |= ESEL; break;
                case 0x64:
                    if (part >= SelectorCount || transferLength != 0 || count <= 0 || count > free) goto Reject;
                    PutLayout(out _, out int putBytes);
                    transferPartition = part; transferStart = counts[part]; transferCount = count;
                    transferOffset = transferBlock = transferByte = 0; transferLength = putBytes * count;
                    transferPut = true; transferDelete = transferTOC = transferMetadata = false;
                    for (int i = 0; i < count; i++)
                    {
                        int block = Array.IndexOf(occupied, false);
                        occupied[block] = true; free--; transferBlocks[i] = block;
                        new Span<byte>(RAM.CD_BUFFER + block * SectorBytes, SectorBytes).Clear();
                    }
                    if (free == 0) flags |= BFUL;
                    Status(); flags |= DRDY; break;
                case 0x67: cr[0] = (ushort)(status << 8 | copyError); cr[1] = cr[2] = cr[3] = 0; break;
                case 0x70: case 0x71: case 0x72: case 0x73: case 0x74:
                    if (driveStarting) goto Wait;
                    if (trayOpen || disc.Tracks.Count == 0) goto Reject;
                    if (!FileCommand(opcode, parameter, part, start, count, ref flags)) goto Reject;
                    break;
                case 0x75:
                    fileReading = false; playing = false; scanDirection = 0; ResetCDDA();
                    status = (byte)(driveStarting ? 0 : disc.Tracks.Count == 0 ? 7 : 1); Status(); flags |= EFLS; break;
                case 0xE0:
                    if (parameter != 0) goto Reject; // optional MPEG device is absent
                    if (driveStarting) goto Wait;
                    discType = 0;
                    if (!trayOpen && disc.Tracks.Count != 0)
                    {
                        discType = 1;
                        foreach (var track in disc.Tracks)
                        {
                            if (track.Audio) continue;
                            int read = disc.ReadSector(track.Start, sectorData);
                            if (read < 0) { Error = disc.Error; return read; }
                            // Image media has no physical security ring. Classify the
                            // actual system ID; the BIOS still checks the IP/security code.
                            discType = sectorData.AsSpan(0, 16).SequenceEqual("SEGA SEGASATURN "u8) ? (ushort)4 : (ushort)2;
                            break;
                        }
                    }
                    playing = fileReading = false; scanDirection = 0; ResetCDDA();
                    status = (byte)(trayOpen ? 6 : disc.Tracks.Count == 0 ? 7 : 1);
                    AuthenticationComplete = discType == 4;
                    Status(); flags |= EFLS; break;
                case 0xE1:
                    if (parameter != 0) goto Reject;
                    cr[1] = discType; cr[2] = cr[3] = 0; break;
                // The optional MPEG cartridge is not installed. Its commands and
                // undefined command codes are rejected by the guest CD protocol.
                case >= 0x90 and <= 0xAF: case 0xE2: goto Reject;
                default: goto Reject;
            }
            responsePending = true;
            lastResponse = cr[0];
            Signal(flags);
            RecordResponse();
            return 0;
        Wait:
            Status(true);
            cr[0] = (ushort)((cr[0] & 0x0FFF) | 0x8000);
            responsePending = true;
            lastResponse = cr[0];
            Signal(CMOK);
            RecordResponse();
            return 0;
        Reject:
            responsePending = true;
            cr[0] = 0xFF00; cr[1] = cr[2] = cr[3] = 0;
            lastResponse = cr[0];
            Signal(CMOK);
            RecordResponse();
            return 0;
        }

        private void ResetFilter(int part)
        {
            mode[part] = 0;
            rangeStart[part] = rangeLength[part] = 0;
            filterFile[part] = filterChannel[part] = 0;
            filterMask[part] = filterValue[part] = 0;
        }

        private int Filter(int selector, int sectorFad, ReadOnlySpan<byte> data)
        {
            for (int hop = 0; selector < SelectorCount && hop < SelectorCount; hop++)
            {
                int flags = mode[selector];
                bool inRange = (flags & 0x40) == 0 || (sectorFad >= rangeStart[selector] && sectorFad - rangeStart[selector] < rangeLength[selector]);
                bool subheader = true;
                if ((flags & 0x0F) != 0 && data[15] == 2)
                {
                    if ((flags & 1) != 0) subheader &= data[16] == filterFile[selector];
                    if ((flags & 2) != 0) subheader &= data[17] == filterChannel[selector];
                    if ((flags & 4) != 0) subheader &= (data[18] & (filterMask[selector] >> 8)) == (filterValue[selector] >> 8);
                    if ((flags & 8) != 0) subheader &= (data[19] & (filterMask[selector] & 255)) == (filterValue[selector] & 255);
                    if ((flags & 0x10) != 0) subheader = !subheader;
                }
                if (inRange && subheader) return yes[selector];
                selector = no[selector];
            }
            return 255;
        }

        private void SectorLayout(int block, out int offset, out int length)
        {
            switch (getLength)
            {
                case 1: offset = 16; length = 2336; return;
                case 2: offset = 12; length = 2340; return;
                case 3: offset = 0; length = 2352; return;
                default:
                    int address = block * SectorBytes;
                    int sectorMode = RAM.CD_BUFFER[address + 15];
                    offset = sectorMode == 1 ? 16 : 24;
                    length = sectorMode == 2 && (RAM.CD_BUFFER[address + 18] & 0x20) != 0 ? 2324 : 2048;
                    return;
            }
        }

        public int Advance(int cycles, uint clock)
        {
            if (starting)
            {
                // CD controller power-on initialization is independent of SH2 execution.
                startupPhase += (long)cycles * 1000;
                if (startupPhase < (long)clock * 109) return 0;
                starting = false;
                startupSignature = true;
                cr[0] = 0x0043; cr[1] = 0x4442; cr[2] = 0x4C4F; cr[3] = 0x434B;
                reportPhase = 0;
                Signal(CMOK | DCHG | ESEL | EHST | ECPY | EFLS | MPED);
                return 0;
            }
            // Controller initialization and optical drive acquisition are separate.
            // The drive reports BUSY until its initial media acquisition completes.
            if (swapClosing)
            {
                trayPhase += cycles;
                if (trayPhase >= clock)
                {
                    swapClosing = trayOpen = false;
                    driveStarting = disc.Tracks.Count != 0;
                    drivePhase = 0;
                    status = (byte)(driveStarting ? 0 : 7);
                    Signal(DCHG);
                }
            }
            if (driveStarting)
            {
                drivePhase += cycles;
                if (drivePhase >= clock)
                {
                    driveStarting = false;
                    position = disc.Tracks[0].Start + 150;
                    end = position;
                    status = 1;
                }
            }
            if (delay > 0)
            {
                delay -= cycles;
                if (delay <= 0)
                {
                    delay = 0;
                    int result = Execute();
                    if (result < 0) return result;
                }
            }
            // The drive communication clock runs independently of command and
            // response register accesses. Reading CR4 releases the response latch,
            // but must never postpone the next drive communication event.
            reportPhase += (long)cycles * 75;
            while (reportPhase >= clock)
            {
                reportPhase -= clock;
                periodicEvents++;
                if (delay == 0 && !responsePending && !startupSignature)
                {
                    periodicReports++;
                    Status(true);
                    cr[0] |= 0x2000;
                }
                Signal(SCDQ);
            }
            if (scanDirection != 0)
            {
                sectorPhase += (long)cycles * 75;
                while (sectorPhase >= clock)
                {
                    sectorPhase -= clock;
                    position = Math.Clamp(position + scanDirection * 10, disc.Tracks[0].Start + 150, disc.Tracks[^1].End + 149);
                    if (position == disc.Tracks[0].Start + 150 || position == disc.Tracks[^1].End + 149)
                    { scanDirection = 0; status = 1; Signal(PEND); break; }
                }
                return 0;
            }
            if (!playing) return 0;
            bool audioTrack = IsAudioPosition();
            if (!audioTrack && free == 0) return 0;
            sectorPhase += (long)cycles * (audioTrack ? 75 : dataSpeed);
            while (sectorPhase >= clock)
            {
                sectorPhase -= clock;
                if (position >= end && !RepeatPlay())
                {
                    playing = false; status = 1; Signal((ushort)(PEND | (fileReading ? EFLS : 0))); fileReading = false; break;
                }
                bool audio = false;
                foreach (var track in disc.Tracks)
                    if (position - 150 >= track.FileStart && position - 150 < track.End) { audio = track.Audio; break; }
                if (audio)
                {
                    int result = disc.ReadAudioSector(position - 150, sectorData);
                    if (result < 0) { Error = disc.Error; return result; }
                    QueueCDDA(sectorData);
                }
                else if (connection < SelectorCount)
                {
                    int result = disc.ReadRawDataSector(position - 150, sectorData);
                    if (result < 0) { Error = disc.Error; return result; }
                    int part = Filter(connection, position, sectorData);
                    if (part < SelectorCount)
                    {
                        if (free == 0) { status = 1; Signal(BFUL); break; }
                        int block = Array.IndexOf(occupied, false);
                        sectorData.AsSpan().CopyTo(new Span<byte>(RAM.CD_BUFFER + block * SectorBytes, SectorBytes));
                        occupied[block] = true; fad[block] = position;
                        partitions[part, counts[part]++] = block; free--; lastPartition = part;
                        Signal(CSCT);
                    }
                }
                position++;
                if (fileReading && fileUnit != 0 && ++fileUnitPosition == fileUnit)
                { fileUnitPosition = 0; position += fileGap; }
                if (position >= end && !RepeatPlay())
                {
                    playing = false;
                    status = 1;
                    Signal((ushort)(PEND | (fileReading ? EFLS : 0))); fileReading = false;
                    break;
                }
                if (!audio && free == 0)
                {
                    status = 1;
                    Signal(BFUL);
                    break;
                }
                status = 3;
            }
            return 0;
        }
    }
}
