using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // GD-ROM drive on the G1 bus: ATA task file with SPI packet commands, PIO and
    // GD-DMA sector transfers, and CD-DA playback into the AICA external inputs.
    public sealed unsafe partial class GDROM
    {
        // Sector number register: drive state (low nibble) and disc format (high nibble).
        public const int StateBusy = 0, StatePause = 1, StateStandby = 2, StatePlay = 3, StateSeek = 4;
        public const int StateScan = 5, StateOpen = 6, StateNoDisc = 7, StateRetry = 8, StateError = 9;
        private const int FormatCDDA = 0, FormatCDROM = 1, FormatXA = 2, FormatGD = 8;
        // GET_SCD audio status.
        private const byte AudioPlaying = 0x11, AudioPaused = 0x12, AudioCompleted = 0x13, AudioNone = 0x15;

        private const byte BSY = 0x80, DRDY = 0x40, DSC = 0x10, DRQ = 0x08, CHECK = 0x01;

        private enum Phase { Idle, Packet, DataIn, DataOut, DmaIn, Busy }

        private readonly HWController hw;
        private readonly DiscImage disc;
        private byte status, error, features, intReason, sectorCount, driveSelect, deviceControl;
        private ushort byteCount;
        private bool intrq;
        private Phase phase;
        private readonly byte[] packet = new byte[12];
        private int packetBytes;
        // PIO transfer buffer (data in: sectors or a reply; data out: SET_MODE data).
        private readonly byte[] buffer = new byte[64 * 2352];
        private int bufferLength, bufferPosition;
        private int senseKey, senseCode;
        private int driveState;
        private int discFormat;
        private ulong packetDue
        {
            get => hw.events.DueAt(HardwareEvent.GdromPacket);
            set => hw.events.Schedule(HardwareEvent.GdromPacket, value);
        }
        // Metrics (not machine state).
        internal long PacketCount, SectorsRead, DmaBytesTotal;

        // REQ_MODE / SET_MODE table: speed, standby time, read flags, retry, drive
        // identification, firmware version and date.
        private readonly byte[] modeData = new byte[32];

        // Sector read in progress (CD_READ).
        private int readFad, readRemaining, readSectorBytes;
        // Data selection (header 8, subheader 4, data 2, other 1) and sector form
        // (0 CD-DA, 1 mode 1, 2 mode 2 form 1, 3 mode 2 form 2, 4 mode 2 formless).
        private int readSelect, readForm;
        private readonly byte[] rawSector = new byte[2352];
        // GD-DMA: the sector being streamed and the pending completion.
        private readonly byte[] sector = new byte[2352];
        private int sectorOffset, sectorLength;
        private uint dmaBytes;
        private ulong dmaDue
        {
            get => hw.events.DueAt(HardwareEvent.GdromDmaEnd);
            set => hw.events.Schedule(HardwareEvent.GdromDmaEnd, value);
        }
        // SB_GDST set while the read packet is still being decoded: the channel is
        // armed and the transfer runs when the drive has the data.
        private bool dmaArmed;

        // CD-DA playback.
        private int playFad, playEnd, playRepeat, playStart;
        private byte audioStatus = AudioNone;
        private readonly byte[] cdda = new byte[2352];
        private int cddaPosition = 2352;

        public GDROM(HWController hw, DiscImage disc)
        {
            this.hw = hw;
            this.disc = disc;
            hw.events.Register(HardwareEvent.GdromDmaEnd, DmaEnd);
            hw.events.Register(HardwareEvent.GdromPacket, ExecutePacket);
        }

        public void Reset()
        {
            status = DRDY | DSC;
            error = features = intReason = sectorCount = driveSelect = deviceControl = 0;
            byteCount = 0;
            intrq = false;
            phase = Phase.Idle;
            packetBytes = 0;
            packetDue = ulong.MaxValue;
            bufferLength = bufferPosition = 0;
            senseKey = senseCode = 0;
            readFad = readRemaining = 0;
            readSectorBytes = 2048;
            readSelect = 2;
            readForm = 1;
            sectorOffset = sectorLength = 0;
            dmaBytes = 0;
            dmaDue = ulong.MaxValue;
            dmaArmed = false;
            playFad = playEnd = playRepeat = playStart = 0;
            audioStatus = AudioNone;
            cddaPosition = cdda.Length;
            Array.Clear(modeData);
            modeData[4] = 0x00; modeData[5] = 0xB4;     // standby time
            modeData[6] = 0x19;                          // read flags
            modeData[9] = 0x08;                          // read retry
            "SE      "u8.CopyTo(modeData.AsSpan(10));
            "Rev 6.43"u8.CopyTo(modeData.AsSpan(18));
            "990408"u8.CopyTo(modeData.AsSpan(26));
            bool present = disc.Tracks.Count != 0;
            driveState = present ? StateStandby : StateNoDisc;
            discFormat = !present ? FormatCDDA : disc.Tracks.Count >= 3 && disc.Tracks[2].Start >= 45000 ? FormatGD : FormatCDROM;
            intrq = false;
            hw.holly.SetExternal(Holly.EXT_GDROM, false);
        }

        // A new disc was mounted while running (lid opened and closed): the drive
        // reports the new media and a pending UNIT ATTENTION / medium changed.
        public void MediaChanged()
        {
            bool present = disc.Tracks.Count != 0;
            driveState = present ? StateStandby : StateNoDisc;
            discFormat = !present ? FormatCDDA : disc.Tracks.Count >= 3 && disc.Tracks[2].Start >= 45000 ? FormatGD : FormatCDROM;
            audioStatus = AudioNone;
            senseKey = 6;
            senseCode = 0x28;
        }

        private const ulong SubcodeFrameCycles = 200_000_000 / 75;

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0x005F7018: value = status; return 0;              // alternate status
                case 0x005F7080:
                {
                    // The data register is the 16-bit ATA data port; other widths move one word.
                    if (phase != Phase.DataIn || bufferPosition >= bufferLength) return 0;
                    value = (uint)(buffer[bufferPosition] | buffer[bufferPosition + 1] << 8);
                    bufferPosition += 2;
                    if (bufferPosition < bufferLength) return 0;
                    // Block drained: the next PIO block of a sector read, or command complete.
                    if (readRemaining > 0) return FillPIO();
                    Finish(true);
                    return 0;
                }
                case 0x005F7084: value = error; return 0;
                case 0x005F7088: value = intReason; return 0;
                case 0x005F708C: value = (uint)(driveState | discFormat << 4); return 0;
                case 0x005F7090: value = (uint)(byteCount & 0xFF); return 0;
                case 0x005F7094: value = (uint)(byteCount >> 8); return 0;
                case 0x005F7098: value = driveSelect; return 0;
                case 0x005F709C:
                    value = status;
                    intrq = false;
                    hw.holly.SetExternal(Holly.EXT_GDROM, false);
                    return 0;
            }
            // The rest of the G1 ATA window decodes no register.
            return hw.Fail($"GD-ROM read {address:X8} ({bits}-bit) is not a drive register.");
        }

        public int Write(uint address, int bits, uint value)
        {
            switch (address)
            {
                case 0x005F7018:
                    deviceControl = (byte)value;
                    if ((value & 4) != 0) Reset(); // SRST
                    else if (intrq) hw.holly.SetExternal(Holly.EXT_GDROM, (deviceControl & 2) == 0);
                    return 0;
                case 0x005F7080:
                {
                    if (phase == Phase.Packet)
                    {
                        packet[packetBytes++] = (byte)value;
                        packet[packetBytes++] = (byte)(value >> 8);
                        if (packetBytes < 12) return 0;
                        phase = Phase.Busy;
                        status = BSY;
                        // Command decode and seek latency. Subcode comes off the spinning disc, 75
                        // frames a second: GET_SCD answers with the next whole one.
                        ulong now = hw.sh4.runState->Cycle;
                        packetDue = packet[0] == 0x40 ? (now / SubcodeFrameCycles + 2) * SubcodeFrameCycles : now + 20_000;
                        return 0;
                    }
                    if (phase == Phase.DataOut)
                    {
                        buffer[bufferPosition++] = (byte)value;
                        buffer[bufferPosition++] = (byte)(value >> 8);
                        if (bufferPosition < bufferLength) return 0;
                        // SET_MODE data received: store it at the requested table offset.
                        int start = packet[2];
                        for (int k = 0; k < bufferLength && start + k < modeData.Length; k++) modeData[start + k] = buffer[k];
                        Finish(true);
                        return 0;
                    }
                    // Outside a packet or data-out phase the drive ignores the data port.
                    return 0;
                }
                case 0x005F7084: features = (byte)value; return 0;
                case 0x005F7088: sectorCount = (byte)value; return 0;
                case 0x005F708C: return 0;
                case 0x005F7090: byteCount = (ushort)((byteCount & 0xFF00) | (value & 0xFF)); return 0;
                case 0x005F7094: byteCount = (ushort)((byteCount & 0x00FF) | (value & 0xFF) << 8); return 0;
                case 0x005F7098: driveSelect = (byte)value; return 0;
                case 0x005F709C:
                {
                    intrq = false;
                    hw.holly.SetExternal(Holly.EXT_GDROM, false);
                    switch ((byte)value)
                    {
                        case 0x00: // NOP: always aborts
                            error = 0x04;
                            status = DRDY | CHECK;
                            intrq = true;
                            if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
                            return 0;
                        case 0x08: // Soft reset
                            Reset();
                            return 0;
                        case 0xA0: // Packet
                            phase = Phase.Packet;
                            packetBytes = 0;
                            status = DRDY | DRQ;
                            intReason = 1; // CoD: expecting the command packet
                            return 0;
                        case 0xEF: // Set features (transfer mode)
                            error = 0;
                            status = DRDY | DSC;
                            intrq = true;
                            if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
                            return 0;
                        case 0xA1: // Identify packet device: 80 bytes of drive identification
                        {
                            Span<byte> id = buffer.AsSpan(0, 0x50);
                            id.Clear();
                            id[0] = 0x00; id[1] = 0xB4; id[2] = 0x19; id[3] = 0x00; id[4] = 0x00; id[5] = 0x08;
                            System.Text.Encoding.ASCII.GetBytes("SE      ").CopyTo(id[8..]);
                            System.Text.Encoding.ASCII.GetBytes("CD-ROM DRIVE    ").CopyTo(id[16..]);
                            System.Text.Encoding.ASCII.GetBytes("6.43").CopyTo(id[32..]);
                            System.Text.Encoding.ASCII.GetBytes("990408  ").CopyTo(id[36..]);
                            SendData(0x50);
                            return 0;
                        }
                    }
                    // Any other ATA command is aborted (ABRT) by the drive.
                    error = 0x04;
                    status = DRDY | CHECK;
                    intrq = true;
                    if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
                    return 0;
                }
            }
            return hw.Fail($"GD-ROM write {address:X8} ({bits}-bit) is not a drive register.");
        }

        // Command complete: status phase with the drive interrupt.
        private void Finish(bool ok)
        {
            phase = Phase.Idle;
            bufferLength = bufferPosition = 0;
            intReason = 3; // CoD | IO
            if (ok)
            {
                error = 0;
                status = DRDY | DSC;
            }
            else
            {
                error = (byte)(senseKey << 4);
                status = DRDY | DSC | CHECK;
            }
            intrq = true;
            if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
        }

        // PIO data-in phase for the first 'length' bytes of the buffer.
        private void SendData(int length)
        {
            bufferLength = length;
            bufferPosition = 0;
            if (length == 0) { Finish(true); return; }
            phase = Phase.DataIn;
            byteCount = (ushort)length;
            intReason = 2; // IO: data to host
            status = DRDY | DRQ;
            intrq = true;
            if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
        }

        // Next PIO block of a sector read: as many sectors as the host's byte
        // count limit allows (at least one), within the transfer buffer.
        private int FillPIO()
        {
            int limit = Math.Max(readSectorBytes, byteCount == 0 ? 0x8000 : byteCount & 0xFFFE);
            int count = Math.Min(readRemaining, Math.Min(limit / readSectorBytes, buffer.Length / readSectorBytes));
            for (int k = 0; k < count; k++)
            {
                Span<byte> target = buffer.AsSpan(k * readSectorBytes, readSectorBytes);
                int result = ReadDiscSector(readFad);
                if (result < 0)
                {
                    // Unrecovered read error.
                    readRemaining = 0;
                    senseKey = 3;
                    senseCode = 0x11;
                    Finish(false);
                    return 0;
                }
                sector.AsSpan(0, readSectorBytes).CopyTo(target);
                SectorsRead++;
                readFad++;
                readRemaining--;
            }
            driveState = StatePause;
            SendData(count * readSectorBytes);
            return 0;
        }

        // One sector at 'fad' into 'sector' in the selected layout (readSectorBytes long).
        private int ReadDiscSector(int fad)
        {
            int lba = fad - 150;
            if (readSelect == 2 && readForm is 1 or 2)
                return disc.ReadSector(lba, sector);
            if (readForm == 0)
                return disc.ReadAudioSector(lba, sector);
            int result = disc.ReadRawDataSector(lba, rawSector);
            if (result < 0) return result;
            if (readSelect == 15)
            {
                rawSector.CopyTo(sector, 0);
                return 0;
            }
            int dataOffset = readForm is 1 or 4 ? 16 : 24;
            int dataLength = readForm switch { 1 => 2048, 2 => 2048, 3 => 2324, _ => 2336 };
            int position = 0;
            if ((readSelect & 8) != 0) { rawSector.AsSpan(12, 4).CopyTo(sector.AsSpan(position)); position += 4; }
            if ((readSelect & 4) != 0 && readForm is 2 or 3) { rawSector.AsSpan(16, 8).CopyTo(sector.AsSpan(position)); position += 8; }
            if ((readSelect & 2) != 0) { rawSector.AsSpan(dataOffset, dataLength).CopyTo(sector.AsSpan(position)); position += dataLength; }
            if ((readSelect & 1) != 0)
            {
                int other = 2352 - dataOffset - dataLength;
                rawSector.AsSpan(dataOffset + dataLength, other).CopyTo(sector.AsSpan(position));
            }
            return 0;
        }

        //================================================================ GD-DMA
        // The host closed the channel: a transfer still waiting for the drive's data does not start.
        internal void DisarmDMA() => dmaArmed = false;

        // SB_GDST start: stream the requested bytes of the pending read into system
        // memory; the end interrupts follow after the transfer time.
        internal int StartDMA()
        {
            Holly holly = hw.holly;
            uint address = holly.gdstar;
            // System memory is written directly; any other root-bus target (wave memory,
            // texture memory) goes through the bus decoder.
            bool systemMemory = (address & 0x1C000000u) == 0x0C000000u;
            // The transfer waits for the drive to request it in the matching direction.
            bool toDrive = holly.gddir == 0;
            if (toDrive ? phase != Phase.DataOut : phase != Phase.DmaIn)
            {
                dmaArmed = true;
                return 0;
            }
            uint length = holly.gdlen;
            uint copied = 0;
            if (toDrive)
            {
                // Data-out phase (SET_MODE table) from system memory.
                copied = (uint)Math.Min((int)length, bufferLength - bufferPosition);
                for (uint k = 0; k < copied; k++)
                    buffer[bufferPosition++] = RAM.Bytes(RAM.MAIN_RAM)[(int)((address + k) & (RAM.SIZE_MAIN_RAM - 1))];
                if (!systemMemory)
                {
                    bufferPosition -= (int)copied;
                    for (uint k = 0; k < copied; k += 4)
                    {
                        if (hw.sh4.tlb.Bus_Read(0xA0000000u | (address + k), 32, out uint word) < 0) return hw.Fail($"GD-DMA read from {address + k:X8} failed.");
                        buffer[bufferPosition++] = (byte)word; buffer[bufferPosition++] = (byte)(word >> 8);
                        buffer[bufferPosition++] = (byte)(word >> 16); buffer[bufferPosition++] = (byte)(word >> 24);
                    }
                }
                if (bufferPosition >= bufferLength)
                {
                    int start = packet[2];
                    for (int k = 0; k < bufferLength && start + k < modeData.Length; k++) modeData[start + k] = buffer[k];
                    Finish(true);
                }
                dmaBytes = copied;
                DmaBytesTotal += copied;
                dmaDue = hw.sh4.runState->Cycle + 2_000 + copied * 16;
                return 0;
            }
            while (copied < length && (sectorOffset < sectorLength || readRemaining > 0))
            {
                if (sectorOffset >= sectorLength)
                {
                    int result = ReadDiscSector(readFad);
                    if (result < 0)
                    {
                        readRemaining = 0;
                        sectorOffset = sectorLength = 0;
                        senseKey = 3;
                        senseCode = 0x11;
                        Finish(false);
                        break;
                    }
                    sectorOffset = 0;
                    sectorLength = readSectorBytes;
                    SectorsRead++;
                    readFad++;
                    readRemaining--;
                }
                int count = (int)Math.Min((uint)(sectorLength - sectorOffset), length - copied);
                if (!systemMemory)
                {
                    fixed (byte* data = &sector[sectorOffset])
                        if (hw.sh4.tlb.WriteBlock(address + copied, data, (uint)count & ~3u) < 0)
                            return hw.Fail($"GD-DMA write to {address + copied:X8} failed.");
                    sectorOffset += count;
                    copied += (uint)count;
                    continue;
                }
                int target = (int)((address + copied) & (RAM.SIZE_MAIN_RAM - 1));
                // System memory is 16 MiB; a run that crosses its end wraps.
                int first = Math.Min(count, RAM.SIZE_MAIN_RAM - target);
                sector.AsSpan(sectorOffset, first).CopyTo(RAM.Bytes(RAM.MAIN_RAM)[target..]);
                hw.sh4.InvalidateCacheRange(TLB.REGION_MAIN_RAM, (uint)target, first);
                if (first < count)
                {
                    sector.AsSpan(sectorOffset + first, count - first).CopyTo(RAM.Bytes(RAM.MAIN_RAM));
                    hw.sh4.InvalidateCacheRange(TLB.REGION_MAIN_RAM, 0, count - first);
                }
                sectorOffset += count;
                copied += (uint)count;
            }
            driveState = StatePause;
            dmaBytes = copied;
            DmaBytesTotal += copied;
            // About 12 MB/s on the G1 bus.
            dmaDue = hw.sh4.runState->Cycle + 2_000 + copied * 16;
            return 0;
        }

        //================================================================ CD-DA
        // One stereo sample of disc audio for the AICA external inputs (EXTS0/1).
        internal void ReadCDDA(out short left, out short right)
        {
            left = right = 0;
            if (driveState != StatePlay || audioStatus != AudioPlaying) return;
            if (cddaPosition >= cdda.Length)
            {
                if (playFad >= playEnd)
                {
                    if (playRepeat == 0)
                    {
                        driveState = StatePause;
                        audioStatus = AudioCompleted;
                        return;
                    }
                    if (playRepeat < 15) playRepeat--;
                    playFad = playStart;
                }
                if (disc.ReadAudioSector(playFad - 150, cdda) < 0) cdda.AsSpan().Clear();
                playFad++;
                cddaPosition = 0;
            }
            left = (short)(cdda[cddaPosition] | cdda[cddaPosition + 1] << 8);
            right = (short)(cdda[cddaPosition + 2] | cdda[cddaPosition + 3] << 8);
            cddaPosition += 4;
        }

        //================================================================ SPI packets
        // The end of a GD-DMA transfer.
        private void DmaEnd(ulong due)
        {
            Holly holly = hw.holly;
            holly.gdstard = holly.gdstar + dmaBytes;
            holly.gdlend = dmaBytes;
            holly.gdst = 0;
            holly.istnrm |= 1u << Holly.IRQ_GDROM_DMA;
            holly.UpdateIRL();
            if (phase == Phase.DmaIn && readRemaining == 0 && sectorOffset >= sectorLength)
                Finish(true);
        }

        // Packet command execution once the decode/seek latency has elapsed.
        private void ExecutePacket(ulong due)
        {
            PacketCount++;
            // A read the host left unfinished ends with the next command.
            readRemaining = 0;
            sectorOffset = sectorLength = 0;
            bool present = disc.Tracks.Count != 0;
            byte op = packet[0];
            // A pending UNIT ATTENTION reports on the next command (except a sense request).
            if (senseKey == 6 && op != 0x13)
            {
                Finish(false);
                return;
            }
            if (!present && op is 0x14 or 0x15 or 0x20 or 0x21 or 0x30 or 0x31)
            {
                senseKey = 2;
                senseCode = 0x3A; // medium not present
                Finish(false);
                return;
            }
            Span<byte> reply = buffer;
            switch (op)
            {
                case 0x00: // TEST_UNIT
                    if (!present) { senseKey = 2; senseCode = 0x3A; Finish(false); return; }
                    Finish(true);
                    return;

                case 0x10: // REQ_STAT
                {
                    int fad = driveState == StatePlay || audioStatus == AudioPaused ? playFad : readFad;
                    int track = 1, control = 4;
                    foreach (DiscImage.Track t in disc.Tracks)
                        if (fad - 150 >= t.Start) { track = t.Number; control = t.Audio ? 0 : 4; }
                    Span<byte> info = stackalloc byte[10];
                    info[0] = (byte)driveState;
                    info[1] = (byte)(discFormat << 4 | (playRepeat & 15));
                    info[2] = (byte)(control << 4 | 1);
                    info[3] = (byte)track;
                    info[4] = 1;
                    info[5] = (byte)(fad >> 16); info[6] = (byte)(fad >> 8); info[7] = (byte)fad;
                    int start = Math.Min((int)packet[2], info.Length);
                    int length = Math.Min((int)packet[4], info.Length - start);
                    info.Slice(start, length).CopyTo(reply);
                    SendData(length);
                    return;
                }

                case 0x11: // REQ_MODE
                {
                    int start = Math.Min((int)packet[2], modeData.Length);
                    int length = Math.Min((int)packet[4], modeData.Length - start);
                    modeData.AsSpan(start, length).CopyTo(reply);
                    SendData(length);
                    return;
                }

                case 0x12: // SET_MODE: the host sends the table bytes
                {
                    int length = Math.Min((int)packet[4], modeData.Length) & ~1;
                    if (length == 0) { Finish(true); return; }
                    phase = Phase.DataOut;
                    bufferLength = length;
                    bufferPosition = 0;
                    byteCount = (ushort)length;
                    intReason = 0; // data to the drive
                    status = DRDY | DRQ;
                    intrq = true;
                    if ((deviceControl & 2) == 0) hw.holly.SetExternal(Holly.EXT_GDROM, true);
                    if (dmaArmed && (features & 1) != 0)
                    {
                        dmaArmed = false;
                        StartDMA();
                    }
                    return;
                }

                case 0x13: // REQ_ERROR
                {
                    Span<byte> sense = stackalloc byte[10];
                    sense[0] = 0xF0;
                    sense[2] = (byte)senseKey;
                    sense[8] = (byte)senseCode;
                    int length = Math.Min((int)packet[4], sense.Length);
                    sense[..length].CopyTo(reply);
                    senseKey = senseCode = 0;
                    SendData(length);
                    return;
                }

                case 0x14: // GET_TOC: area 0 = single density (CD), 1 = high density
                {
                    bool high = (packet[1] & 1) != 0;
                    if (high && discFormat != FormatGD)
                    {
                        senseKey = 5;
                        senseCode = 0x24; // invalid field
                        Finish(false);
                        return;
                    }
                    Span<byte> toc = stackalloc byte[408];
                    toc.Fill(0xFF);
                    int first = 0, last = 0, leadout = 0, lastControl = 4;
                    foreach (DiscImage.Track t in disc.Tracks)
                    {
                        bool inHigh = discFormat == FormatGD && t.Start >= 45000;
                        if (inHigh != high || t.Number < 1 || t.Number > 99) continue;
                        int fad = t.Start + 150;
                        int control = t.Audio ? 0 : 4;
                        int at = (t.Number - 1) * 4;
                        toc[at] = (byte)(control << 4 | 1);
                        toc[at + 1] = (byte)(fad >> 16); toc[at + 2] = (byte)(fad >> 8); toc[at + 3] = (byte)fad;
                        if (first == 0) first = t.Number;
                        last = t.Number;
                        lastControl = control;
                        leadout = t.End + 150;
                    }
                    int firstControl = first == 0 ? 4 : toc[(first - 1) * 4] >> 4;
                    toc[396] = (byte)(firstControl << 4 | 1); toc[397] = (byte)first; toc[398] = 0; toc[399] = 0;
                    toc[400] = (byte)(lastControl << 4 | 1); toc[401] = (byte)last; toc[402] = 0; toc[403] = 0;
                    toc[404] = (byte)(lastControl << 4 | 1);
                    toc[405] = (byte)(leadout >> 16); toc[406] = (byte)(leadout >> 8); toc[407] = (byte)leadout;
                    int length = Math.Min(packet[3] << 8 | packet[4], toc.Length);
                    toc[..length].CopyTo(reply);
                    SendData(length);
                    return;
                }

                case 0x15: // REQ_SES
                {
                    int session = packet[2];
                    int sessions = discFormat == FormatGD ? 2 : 1;
                    Span<byte> info = stackalloc byte[6];
                    info[0] = (byte)driveState;
                    int fad;
                    if (session == 0)
                    {
                        info[2] = (byte)sessions;
                        fad = disc.Tracks[^1].End + 150;
                    }
                    else
                    {
                        // Session 1 starts at track 1; a GD disc's second session at its first high-density track.
                        DiscImage.Track start = disc.Tracks[0];
                        if (session == 2 && sessions == 2)
                            foreach (DiscImage.Track t in disc.Tracks)
                                if (t.Start >= 45000) { start = t; break; }
                        info[2] = (byte)start.Number;
                        fad = start.Start + 150;
                    }
                    info[3] = (byte)(fad >> 16); info[4] = (byte)(fad >> 8); info[5] = (byte)fad;
                    int length = Math.Min((int)packet[4], info.Length);
                    info[..length].CopyTo(reply);
                    SendData(length);
                    return;
                }

                case 0x16: // CD_OPEN: the tray stays loaded
                    Finish(true);
                    return;

                case 0x20: // CD_PLAY
                {
                    int type = packet[1] & 15;
                    if (type == 7)
                    {
                        // Resume from pause.
                        if (audioStatus == AudioPaused) { audioStatus = AudioPlaying; driveState = StatePlay; }
                        Finish(true);
                        return;
                    }
                    int start = packet[2] << 16 | packet[3] << 8 | packet[4];
                    int end = packet[8] << 16 | packet[9] << 8 | packet[10];
                    if (type == 2)
                    {
                        start = packet[2] * 4500 + packet[3] * 75 + packet[4];
                        end = packet[8] * 4500 + packet[9] * 75 + packet[10];
                    }
                    playStart = playFad = start;
                    playEnd = end;
                    playRepeat = packet[6] & 15;
                    cddaPosition = cdda.Length;
                    audioStatus = AudioPlaying;
                    driveState = StatePlay;
                    Finish(true);
                    return;
                }

                case 0x21: // CD_SEEK
                {
                    int type = packet[1] & 15;
                    if (type == 1 || type == 2)
                    {
                        playFad = type == 1 ? packet[2] << 16 | packet[3] << 8 | packet[4] : packet[2] * 4500 + packet[3] * 75 + packet[4];
                        cddaPosition = cdda.Length;
                        audioStatus = AudioPaused;
                        driveState = StatePause;
                    }
                    else if (type == 3)
                    {
                        // Stop.
                        audioStatus = AudioNone;
                        driveState = StateStandby;
                    }
                    else if (type == 4)
                    {
                        // Pause playback.
                        if (audioStatus == AudioPlaying) audioStatus = AudioPaused;
                        driveState = StatePause;
                    }
                    Finish(true);
                    return;
                }

                case 0x22: // CD_SCAN: no fast-forward/rewind position change
                    Finish(true);
                    return;

                case 0x30: // CD_READ
                case 0x31: // CD_READ2
                {
                    int fad = (packet[1] & 1) != 0
                        ? packet[2] * 4500 + packet[3] * 75 + packet[4]
                        : packet[2] << 16 | packet[3] << 8 | packet[4];
                    // CD_READ2 has a 16-bit count, and in its place the sector the next read will want.
                    int count = op == 0x31 ? packet[6] << 8 | packet[7] : packet[8] << 16 | packet[9] << 8 | packet[10];
                    int select = packet[1] >> 4, expected = (packet[1] >> 1) & 7;
                    if (select == 0) select = 2;
                    // Expected type: 1 CD-DA, 2 mode 1, 3 form 1, 4 form 2, 5 formless; 0 from the first sector.
                    int form = expected switch { 1 => 0, 2 => 1, 3 => 2, 4 => 3, 5 => 4, _ => -1 };
                    if (form < 0)
                    {
                        form = 1;
                        foreach (DiscImage.Track t in disc.Tracks)
                            if (fad - 150 >= t.Start && fad - 150 < t.End) form = t.Audio ? 0 : 1;
                        if (form == 1 && disc.ReadRawDataSector(fad - 150, rawSector) >= 0 && rawSector[15] == 2)
                            form = (rawSector[18] & 0x20) != 0 ? 3 : 2;
                    }
                    readSelect = select;
                    readForm = form;
                    if (form == 0 || select == 15) readSectorBytes = 2352;
                    else
                    {
                        int dataLength = form switch { 1 => 2048, 2 => 2048, 3 => 2324, _ => 2336 };
                        int dataOffset = form is 1 or 4 ? 16 : 24;
                        readSectorBytes = ((select & 8) != 0 ? 4 : 0) + ((select & 4) != 0 && form is 2 or 3 ? 8 : 0)
                            + ((select & 2) != 0 ? dataLength : 0) + ((select & 1) != 0 ? 2352 - dataOffset - dataLength : 0);
                    }
                    if (readSectorBytes == 0) { Finish(true); return; }
                    audioStatus = audioStatus == AudioPlaying ? AudioPaused : audioStatus;
                    readFad = fad;
                    readRemaining = count;
                    sectorOffset = sectorLength = 0;
                    driveState = StatePause;
                    if (count == 0) { Finish(true); return; }
                    if ((features & 1) != 0)
                    {
                        // DMA: data is ready; the host starts GD-DMA (SB_GDST).
                        phase = Phase.DmaIn;
                        status = DRDY | DRQ;
                        intReason = 2;
                        if (dmaArmed)
                        {
                            dmaArmed = false;
                            StartDMA();
                        }
                        return;
                    }
                    FillPIO();
                    return;
                }

                case 0x40: // GET_SCD (subcode)
                {
                    int format = packet[1] & 15;
                    int length = format == 0 ? 100 : 14;
                    Span<byte> scd = stackalloc byte[100];
                    scd.Clear();
                    scd[1] = audioStatus;
                    scd[2] = 0; scd[3] = (byte)length;
                    if (format != 0)
                    {
                        int fad = playFad;
                        int track = 1, control = 0, trackStart = 150;
                        foreach (DiscImage.Track t in disc.Tracks)
                            if (fad - 150 >= t.Start) { track = t.Number; control = t.Audio ? 0 : 4; trackStart = t.Start + 150; }
                        int relative = Math.Max(0, fad - trackStart);
                        scd[4] = (byte)(control << 4 | 1);
                        scd[5] = (byte)track;
                        scd[6] = 1;
                        scd[7] = (byte)(relative >> 16); scd[8] = (byte)(relative >> 8); scd[9] = (byte)relative;
                        scd[11] = (byte)(fad >> 16); scd[12] = (byte)(fad >> 8); scd[13] = (byte)fad;
                    }
                    // The status is reported once, then reads as "no status".
                    if (audioStatus == AudioCompleted) audioStatus = AudioNone;
                    length = Math.Min(length, packet[3] << 8 | packet[4]);
                    scd[..length].CopyTo(reply);
                    SendData(length);
                    return;
                }

                case 0x70: // Security unlock of the high-density area
                    Finish(true);
                    return;

                case 0x71: // Security response: one host-sized PIO block
                {
                    // Byte 1 locates the drive's authentication status byte (at byte 1 + n - 2);
                    // its bit 4 reports an authenticated high-density area.
                    int length = Math.Min(byteCount == 0 ? 0x400 : byteCount & 0xFFFE, buffer.Length);
                    reply[..length].Clear();
                    if (length >= 4)
                    {
                        reply[1] = 4;
                        reply[3] = discFormat == FormatGD ? (byte)0x10 : (byte)0;
                    }
                    SendData(length);
                    return;
                }
            }
            // Not a GD-ROM command: CHECK CONDITION, ILLEGAL REQUEST / invalid command code.
            senseKey = 5;
            senseCode = 0x20;
            Finish(false);
        }
    }
}
