using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class CDROM : IDisposable
    {
        private FileStream? disc;
        private CHDImage? chd;
        private CueSheet? cue;
        private readonly Dictionary<string, FileStream> trackFiles = new(StringComparer.OrdinalIgnoreCase);
        private int sectorSize;
        private int sectors;
        private byte discRegion, discType;
        private int lastSector = -1;
        private readonly byte[] sector = new byte[2352];
        private readonly byte[] incomingSector = new byte[2352];
        private readonly byte[] dataFIFO = new byte[2352];
        private readonly byte[] parameters = new byte[16];
        private readonly byte[] response = new byte[16];
        private int parameterCount, responseRead, responseCount;
        private int dataRead, dataEnd, sectorStart, sectorEnd;
        private int index, interruptEnable, interruptFlag;
        private int location, nextSector;
        private byte mode, filterFile, filterChannel;
        private byte command, completion;
        private int scanStep;
        private byte qPoint;
        private bool completionFailed;
        private bool muted;
        private bool playing;
        private bool xaMuted;
        private uint audioVolume, activeAudioVolume;
        private byte soundMapCodingInfo;
        private bool commandPending, reading, motor, locationPending, sectorReady;
        private long commandCycles, sectorCycles, completionCycles, responseDelay;
        public string LastError = string.Empty;
        private long lidOpenCycles;
        private bool shellOpened, lidInterruptPending;
        public bool HasDisc => disc != null || chd != null;
        private bool MediaReady => HasDisc && lidOpenCycles == 0;

        public bool SwapDisc(string path, bool eject)
        {
            if ((path.Length == 0 && !eject) || !SetDisc(path, false)) return false;
            LastError = string.Empty;
            if (!eject) return true;
            // Opening the shell aborts active media work, not the CD controller's
            // interrupt mask, mode, volume or register index.
            commandPending = reading = playing = motor = locationPending = sectorReady = false;
            commandCycles = sectorCycles = completionCycles = responseDelay = 0;
            completion = 0;
            completionFailed = false;
            scanStep = 0;
            parameterCount = dataRead = dataEnd = sectorStart = sectorEnd = 0;
            lastSector = -1;
            location = nextSector = 0;
            ResetXA();
            shellOpened = lidInterruptPending = true;
            lidOpenCycles = HWController.Clock / 2;
            return true;
        }
        public bool DataReady => dataRead < dataEnd;

        internal string DebugState => $"CDROM CMD={command:X2} pending={commandPending} completion={completion:X2} " +
            $"INT={interruptFlag:X2}/{interruptEnable:X2} mode={mode:X2} reading={reading} " +
            $"LBA={lastSector} next={nextSector} target={location} sectorReady={sectorReady} " +
            $"FIFO={dataRead}/{dataEnd} response={responseRead}/{responseCount}";

        public bool SetDisc(string path, bool reset = true)
        {
            if (path.Length == 0)
            {
                Dispose();
                if (reset) Reset();
                return true;
            }
            if (Path.GetExtension(path).Equals(".cue", StringComparison.OrdinalIgnoreCase)) return SetCue(path, reset);
            if (Path.GetExtension(path).Equals(".chd", StringComparison.OrdinalIgnoreCase)) return SetCHD(path, reset);
            FileStream? file = null;
            try
            {
                file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] header = new byte[12];
                int read = file.Read(header, 0, header.Length);
                bool raw = read == 12 && header[0] == 0 && header[11] == 0;
                for (int i = 1; i < 11 && raw; i++)
                    raw = header[i] == 0xFF;
                int size = raw ? 2352 : 2048;
                if (file.Length == 0 || file.Length % size != 0 || file.Length / size > int.MaxValue)
                {
                    file.Dispose();
                    LastError = "Expected a single-track 2352-byte BIN or 2048-byte ISO image.";
                    return false;
                }
                // Sector images do not contain the physical lead-in SCEx signal.
                // Derive the image's region from its actual licence sector, not the BIOS.
                byte region = 0;
                byte type = 0;
                if (size == 2352)
                {
                    file.Position = 15;
                    type = file.ReadByte() == 2 ? (byte)0x20 : (byte)0;
                }

                if (file.Length >= size * 5L)
                {
                    file.Position = 4L * size + (size == 2352 ? (type == 0x20 ? 24 : 16) : 0);
                    byte[] licence = new byte[96];
                    file.ReadExactly(licence);
                    string text = System.Text.Encoding.ASCII.GetString(licence);
                    if (text.Contains("Sony Computer Entertainment Amer", StringComparison.Ordinal))
                        region = (byte)'A';
                    else if (text.Contains("Sony Computer Entertainment Euro", StringComparison.Ordinal))
                        region = (byte)'E';
                    else if (text.Contains("Sony Computer Entertainment Inc.", StringComparison.Ordinal))
                        region = (byte)'I';
                }

                Dispose();
                disc = file;
                discRegion = region;
                discType = type;
                sectorSize = size;
                sectors = (int)(file.Length / size);
                if (reset) Reset();
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                file?.Dispose();
                LastError = e.Message;
                return false;
            }
        }

        public void Reset()
        {
            lidOpenCycles = 0;
            shellOpened = lidInterruptPending = false;
            parameterCount = responseRead = responseCount = dataRead = dataEnd = sectorStart = sectorEnd = 0;
            index = interruptEnable = interruptFlag = location = nextSector = 0;
            lastSector = -1;
            mode = filterFile = filterChannel = command = completion = 0;
            scanStep = 0;
            qPoint = 0;
            completionFailed = false;
            muted = xaMuted = false;
            audioVolume = activeAudioVolume = 0x00800080;
            soundMapCodingInfo = 0;
            commandPending = reading = playing = motor = locationPending = sectorReady = false;
            commandCycles = sectorCycles = completionCycles = responseDelay = 0;
            LastError = string.Empty;
            ResetXA();
            Array.Clear(incomingSector);
            Array.Clear(sector);
            Array.Clear(dataFIFO);
            Array.Clear(parameters);
            Array.Clear(response);
        }

        public void Init()
        {
            Reset();
            interruptEnable = 0x1F;
            mode = 0x20;
            motor = MediaReady;
            RAM.HW_REGS[0x70 >> 2] &= ~4u;
            RAM.HW_REGS[0x74 >> 2] |= 4u;
        }

        public void Dispose()
        {
            chd?.Dispose();
            chd = null;
            disc?.Dispose();
            foreach (var file in trackFiles.Values) file.Dispose();
            trackFiles.Clear();
            cue = null;
            disc = null;
            sectors = sectorSize = 0;
            discRegion = discType = 0;
        }

        public byte Read(int port)
        {
            switch (port)
            {
                case 0:
                    return (byte)(index | (parameterCount == 0 ? 8 : 0) | (parameterCount < 16 ? 16 : 0) |
                        (responseRead < responseCount ? 32 : 0) | (dataRead < dataEnd ? 64 : 0) | (commandPending ? 128 : 0));
                case 1:
                    return responseRead < responseCount ? response[responseRead++] : (byte)0;
                case 2:
                    if (dataRead < dataEnd)
                        return dataFIFO[dataRead++];
                    return dataEnd == 0 ? (byte)0 : dataFIFO[dataEnd - (dataEnd == 2048 ? 8 : 4)];
                case 3:
                    return (byte)(0xE0 | ((index & 1) == 0 ? interruptEnable : interruptFlag));
                default:
                    return 0;
            }
        }

        public int Write(int port, byte value)
        {
            switch (port)
            {
                case 0:
                    index = value & 3;
                    return 0;

                case 1 when index == 0:
                    // The controller has a command latch, not a host fatal error.
                    // A write while BUSYSTS is set replaces the not-yet-executed command.
                    // Hardware behavior in this invalid sequence is not fully predictable.
                    command = value;
                    commandPending = true;
                    commandCycles = 25000;
                    return 0;

                case 2 when index == 0:
                    if (parameterCount < 16)
                        parameters[parameterCount++] = value;
                    return 0;

                case 3 when index == 0:
                {
                    switch (value & 0x80)
                    {
                        case 0:
                            dataRead = dataEnd = 0;
                            break;

                        case 0x80 when sectorReady && dataRead == dataEnd:
                            // BFRD moves the pending sector into the host FIFO.
                            // Later sectors cannot overwrite an accepted request.
                            dataRead = 0;
                            dataEnd = sectorEnd - sectorStart;
                            Buffer.BlockCopy(sector, sectorStart, dataFIFO, 0, dataEnd);
                            sectorReady = false;
                            break;
                    }
                    return 0;
                }

                case 2 when index == 1:
                {
                    int oldEnable = interruptEnable;
                    interruptEnable = value & 31;
                    if ((interruptFlag & oldEnable) == 0 && (interruptFlag & interruptEnable) != 0)
                        RAM.HW_REGS[0x70 >> 2] |= 4;
                    return 0;
                }

                case 3 when index == 1:
                {
                    int pending = interruptFlag;
                    interruptFlag &= ~(value & 31);
                    if (pending != 0 && interruptFlag == 0)
                        responseDelay = 1000; // Minimum measured controller response turnaround.
                    if ((value & 0x40) != 0)
                        parameterCount = 0;
                    return 0;
                }

                //------------------------------- CD audio attenuation registers
                case 1 when index == 2: // CI: sound-map coding information
                    soundMapCodingInfo = (byte)(value & 0x55);
                    return 0;

                case 2 when index == 2: // ATV0: left CD -> left SPU
                    audioVolume = (audioVolume & 0xFFFFFF00u) | value;
                    return 0;

                case 3 when index == 2: // ATV1: left CD -> right SPU
                    audioVolume = (audioVolume & 0xFFFF00FFu) | ((uint)value << 8);
                    return 0;

                case 1 when index == 3: // ATV2: right CD -> right SPU
                    audioVolume = (audioVolume & 0xFF00FFFFu) | ((uint)value << 16);
                    return 0;

                case 2 when index == 3: // ATV3: right CD -> left SPU
                    audioVolume = (audioVolume & 0x00FFFFFFu) | ((uint)value << 24);
                    return 0;

                case 3 when index == 3: // ADPCTL
                    xaMuted = (value & 1) != 0;
                    if ((value & 0x20) != 0)
                        activeAudioVolume = audioVolume;
                    return 0;
            }
            LastError = $"CDROM port {port}, bank {index} write {value:X2} is not implemented.";
            return Processor.NotImplementedYet;
        }

        public unsafe uint ReadDMA()
        {
            if (dataEnd - dataRead >= 4)
            {
                uint value;
                fixed (byte* data = dataFIFO)
                    value = *(uint*)(data + dataRead);
                dataRead += 4;
                return value;
            }

            uint result = Read(2);
            result |= (uint)Read(2) << 8;
            result |= (uint)Read(2) << 16;
            result |= (uint)Read(2) << 24;
            return result;
        }

        public int Advance(long cycles)
        {
            if (lidOpenCycles > 0)
            {
                lidOpenCycles = Math.Max(0, lidOpenCycles - cycles);
                if (lidOpenCycles == 0) motor = HasDisc;
            }
            if (lidInterruptPending && interruptFlag == 0)
            {
                lidInterruptPending = false;
                responseRead = 0;
                responseCount = 2;
                response[0] = 0x11;
                response[1] = 0x08;
                interruptFlag = 5;
                if ((interruptFlag & interruptEnable) != 0) RAM.HW_REGS[0x70 >> 2] |= 4;
                return 0;
            }
            if (commandPending)
                commandCycles -= cycles;
            if (reading)
                sectorCycles -= cycles;
            if (completion != 0)
                completionCycles -= cycles;
            if (interruptFlag != 0)
                return 0;
            if (responseDelay > 0)
            {
                responseDelay -= cycles;
                if (responseDelay > 0)
                    return 0;
            }
            byte status = (byte)((motor ? 2 : 0) | (!MediaReady || shellOpened ? 0x10 : 0) | (playing ? 0x80 : reading ? 0x20 : 0));
            int irq = 0;
            if (!(commandPending && commandCycles <= 0) && !(completion != 0 && completionCycles <= 0) && !(reading && sectorCycles <= 0))
                return 0;
            responseRead = responseCount = 0;
            if (commandPending && commandCycles <= 0)
            {
                commandPending = false;
                response[responseCount++] = status;
                irq = 3;
                // Commands with no parameters reject a nonempty parameter FIFO.
                if (parameterCount != 0 && (command is 0x01 or 0x06 or 0x07 or 0x08 or 0x09 or 0x0A or
                    0x0B or 0x0C or 0x0F or 0x10 or 0x11 or 0x13 or 0x15 or 0x16 or 0x1A or 0x1B))
                {
                    response[0] |= 1;
                    response[responseCount++] = 0x20;
                    irq = 5;
                }
                else switch (command)
                {
                    case 0x01:
                        if (MediaReady) shellOpened = false;
                        break; // Getstat
                    case 0x02: // Setloc (BCD MSF)
                        if (parameterCount != 3 || (parameters[0] & 15) > 9 || (parameters[1] & 15) > 9 || (parameters[2] & 15) > 9 || parameters[1] >= 0x60 || parameters[2] >= 0x75)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x10;
                            break;
                        }
                        location = (((parameters[0] >> 4) * 10 + (parameters[0] & 15)) * 60 + (parameters[1] >> 4) * 10 + (parameters[1] & 15)) * 75 + (parameters[2] >> 4) * 10 + (parameters[2] & 15) - 150;
                        locationPending = true;
                        break;
                    case 0x03: // Play CD-DA, optional BCD track number
                    {
                        int number = parameterCount == 0 ? 0 : FromBcd(parameters[0]);
                        if (!MediaReady || parameterCount > 1 || (parameterCount == 1 && ((parameters[0] & 15) > 9 || number > (cue?.Tracks.Count ?? 1))))
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x10;
                            break;
                        }
                        int target = number != 0 ? (cue?.Tracks[number - 1].Start ?? 0) : locationPending ? location : nextSector;
                        if (target < 0 || target >= sectors)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        nextSector = target;
                        scanStep = 0;
                        lastSector = -1;
                        locationPending = sectorReady = false;
                        ResetXA();
                        reading = playing = motor = true;
                        sectorCycles = HWController.Clock / ((mode & 0x80) != 0 ? 150 : 75);
                        response[0] = 0x82;
                        break;
                    }
                    case 0x04:
                    case 0x05: // CD-DA scan
                        if (parameterCount != 0 || !playing || lastSector < 0)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = parameterCount != 0 ? (byte)0x20 : (byte)0x80;
                            break;
                        }
                        // Seek repeatedly through the audio track rather than resampling PCM.
                        int direction = command == 4 ? 1 : -1;
                        scanStep = Math.Sign(scanStep) == direction ? Math.Clamp(scanStep + direction * 4, -32, 32) : direction * 4;
                        break;
                    case 0x06:
                    case 0x1B: // ReadN / ReadS, data track only
                        if (!MediaReady || (locationPending && (location < 0 || location >= sectors)))
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        if ((mode & 0x20) != 0 && sectorSize != 2352)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        if (locationPending)
                        {
                            nextSector = location;
                            sectorReady = false;
                            ResetXA();
                        }
                        locationPending = false;
                        playing = false;
                        reading = motor = true;
                        sectorCycles = HWController.Clock / ((mode & 0x80) != 0 ? 150 : 75);
                        response[0] = 0x22;
                        break;
                    case 0x07:
                        motor = MediaReady;
                        completion = 0x07;
                        completionCycles = 1000; // Controller response turnaround; spin-up timing is not modeled.
                        break;
                    case 0x08:
                        reading = playing = motor = false;
                        ResetXA();
                        completion = 0x08;
                        completionCycles = (mode & 0x80) != 0 ? 0x18A6076 : 0x0D38ACA;
                        break;
                    case 0x09:
                        reading = playing = false;
                        completion = 0x09;
                        completionCycles = (mode & 0x80) != 0 ? 0x10BD93 : 0x21181C;
                        break;
                    case 0x0A: // Init
                        reading = playing = false;
                        sectorReady = false;
                        dataRead = dataEnd = 0;
                        mode = 0x20;
                        ResetXA();
                        motor = MediaReady;
                        locationPending = false;
                        sectorCycles = 0;
                        response[0] = (byte)((motor ? 2 : 0) | (!MediaReady || shellOpened ? 0x10 : 0));
                        completion = 0x0A;
                        completionCycles = 1000; // Controller response turnaround.
                        break;
                    case 0x0B:
                    case 0x0C: // Mute / Demute
                        muted = command == 0x0B;
                        break;
                    case 0x0D:
                        if (parameterCount != 2)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x20;
                            break;
                        }
                        filterFile = parameters[0];
                        filterChannel = parameters[1];
                        break;
                    case 0x0E:
                        if (parameterCount != 1)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x20;
                            break;
                        }
                        // Ignore bit retains the previous sector size (measured on retail drives).
                        mode = (parameters[0] & 0x10) != 0 ? (byte)((parameters[0] & ~0x20) | (mode & 0x20)) : parameters[0];
                        break;
                    case 0x0F:
                        response[responseCount++] = mode;
                        response[responseCount++] = 0;
                        response[responseCount++] = filterFile;
                        response[responseCount++] = filterChannel;
                        break;
                    case 0x10: // GetlocL: header and subheader of the last sector
                        if (lastSector < 0 || sectorSize != 2352 || playing || (chd != null ? chd.IsAudio(lastSector) : cue?.TrackAt(lastSector).Audio == true))
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        responseCount = 8;
                        Array.Copy(incomingSector, 12, response, 0, responseCount);
                        break;

                    case 0x11: // GetlocP: relative and absolute track position
                    {
                        if (!MediaReady)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }

                        int lba = lastSector < 0 ? nextSector : lastSector;
                        var track = cue?.TrackAt(lba);
                        int relative = Math.Abs(lba - (track?.Start ?? 0));
                        int absolute = lba + 150;
                        response[0] = Bcd(track?.Number ?? 1);
                        response[1] = (byte)(track != null && lba < track.Start ? 0 : 1);
                        response[2] = (byte)(((relative / 4500 / 10) << 4) | (relative / 4500 % 10));
                        response[3] = (byte)(((relative / 75 % 60 / 10) << 4) | (relative / 75 % 60 % 10));
                        response[4] = (byte)(((relative % 75 / 10) << 4) | (relative % 75 % 10));
                        response[5] = (byte)(((absolute / 4500 / 10) << 4) | (absolute / 4500 % 10));
                        response[6] = (byte)(((absolute / 75 % 60 / 10) << 4) | (absolute / 75 % 60 % 10));
                        response[7] = (byte)(((absolute % 75 / 10) << 4) | (absolute % 75 % 10));
                        responseCount = 8;
                        break;
                    }

                    case 0x13: // GetTN: single data track
                        if (!MediaReady)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        response[responseCount++] = 1;
                        response[responseCount++] = Bcd(cue?.Tracks.Count ?? 1);
                        break;
                    case 0x14: // GetTD: track 1 or leadout
                        if (!MediaReady || parameterCount != 1 || (parameters[0] & 15) > 9 || FromBcd(parameters[0]) > (cue?.Tracks.Count ?? 1))
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x10;
                            break;
                        }
                        int frames = (parameters[0] == 0 ? sectors : (cue?.Tracks[FromBcd(parameters[0]) - 1].Start ?? 0)) + 150;
                        int minutes = frames / 4500, seconds = frames / 75 % 60;
                        response[responseCount++] = (byte)((minutes / 10 << 4) | minutes % 10);
                        response[responseCount++] = (byte)((seconds / 10 << 4) | seconds % 10);
                        break;
                    case 0x12: // SetSession (BIN/CUE describes a single session)
                        if (parameterCount != 1 || parameters[0] == 0 || !MediaReady || reading)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = parameterCount != 1 ? (byte)0x20 : parameters[0] == 0 ? (byte)0x10 : (byte)0x80;
                            break;
                        }
                        completion = command;
                        completionFailed = parameters[0] != 1;
                        completionCycles = 1000;
                        break;
                    case 0x15:
                    case 0x16:
                        if (!MediaReady || location < 0 || location >= sectors)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x80;
                            break;
                        }
                        reading = playing = false;
                        motor = true;
                        nextSector = location;
                        lastSector = -1;
                        sectorReady = false;
                        ResetXA();
                        locationPending = false;
                        completion = command;
                        completionCycles = 1000; // Controller response turnaround; seek timing is not modeled.
                        break;
                    case 0x19: // Test
                        if (parameterCount == 0)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x20;
                            break;
                        }

                        switch (parameters[0])
                        {
                            case 0x20: // Get CDROM controller BIOS version
                                if (parameterCount != 1)
                                {
                                    irq = 5;
                                    response[0] |= 1;
                                    response[responseCount++] = 0x20;
                                    break;
                                }

                                // PU-18 CDROM controller (US/EU), 10 Jan 1997, vC2.
                                // This response contains no drive status byte.
                                response[0] = 0x97;
                                response[1] = 0x01;
                                response[2] = 0x10;
                                response[3] = 0xC2;
                                responseCount = 4;
                                break;

                            default:
                                LastError = $"CDROM Test subcommand {parameters[0]:X2} is not implemented.";
                                return Processor.NotImplementedYet;
                        }
                        break;

                    case 0x1C: // Controller reset, retain host interface and mounted disc
                        if (parameterCount != 0)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = 0x20;
                            break;
                        }
                        reading = playing = locationPending = sectorReady = false;
                        lastSector = -1;
                        location = nextSector = dataRead = dataEnd = sectorStart = sectorEnd = 0;
                        scanStep = 0;
                        mode = 0x20;
                        filterFile = filterChannel = completion = 0;
                        motor = MediaReady;
                        muted = false;
                        completionFailed = false;
                        completionCycles = sectorCycles = 0;
                        ResetXA();
                        break;
                    case 0x1D: // GetQ (lead-in TOC)
                        if (parameterCount != 2 || !MediaReady || !motor)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = parameterCount != 2 ? (byte)0x20 : (byte)0x80;
                            break;
                        }
                        qPoint = parameters[1];
                        completion = command;
                        completionFailed = parameters[0] != 1 || !ValidQPoint(qPoint);
                        completionCycles = 1000;
                        break;
                    case 0x1E: // ReadTOC
                        if (parameterCount != 0 || !MediaReady)
                        {
                            irq = 5;
                            response[0] |= 1;
                            response[responseCount++] = parameterCount != 0 ? (byte)0x20 : (byte)0x80;
                            break;
                        }
                        reading = playing = locationPending = sectorReady = false;
                        motor = true;
                        scanStep = 0;
                        lastSector = -1;
                        nextSector = 0;
                        ResetXA();
                        completion = command;
                        completionFailed = false;
                        completionCycles = 1000;
                        break;
                    case 0x1A: // GetID
                        completion = 0x1A;
                        completionCycles = 0x4A00;
                        break;
                    case 0x00:
                    case 0x17:
                    case 0x18:
                    case 0x1F: // VideoCD is not supported by the modeled C2 controller
                    case >= 0x20 and <= 0x4F:
                    case >= 0x60:
                        irq = 5;
                        response[0] = 0x11;
                        response[responseCount++] = 0x40;
                        break;
                    default:
                        LastError = $"CDROM command {command:X2} is not implemented.";
                        return Processor.NotImplementedYet;
                }
                parameterCount = 0;
            }
            else if (completion != 0 && completionCycles <= 0)
            {
                irq = 2;
                response[responseCount++] = status;
                if ((completion is 0x12 or 0x1D) && completionFailed)
                {
                    irq = 5;
                    response[0] |= 1;
                    response[responseCount++] = 0x80;
                }
                else if (completion == 0x1D)
                {
                    ReadLeadInQ();
                }
                else if (completion == 0x1A && !MediaReady)
                {
                    irq = 5;
                    response[0] = (byte)(status | 1);
                    response[responseCount++] = 0x08;
                }
                else if (completion == 0x1A)
                {
                    Array.Clear(response, 0, 8);
                    responseCount = 8;
                    response[2] = discType;

                    switch (discRegion)
                    {
                        case (byte)'A':
                        case (byte)'E':
                        case (byte)'I':
                            response[0] = 2;
                            response[4] = (byte)'S';
                            response[5] = (byte)'C';
                            response[6] = (byte)'E';
                            response[7] = discRegion;
                            motor = true;
                            break;

                        default:
                            irq = 5;
                            response[0] = !MediaReady ? (byte)8 : (byte)0x0A;
                            response[1] = !MediaReady ? (byte)0x40 : (byte)0x80;
                            break;
                    }
                }
                completion = 0;
                completionFailed = false;
                completionCycles = 0;
            }
            else if (reading && sectorCycles <= 0)
            {
                if (nextSector >= sectors || (playing && (mode & 2) != 0 && lastSector >= 0 && cue != null && cue.TrackAt(lastSector).Number != cue.TrackAt(nextSector).Number))
                {
                    if (playing && scanStep > 0 && nextSector >= sectors) motor = false;
                    scanStep = 0;
                    reading = playing = false;
                    irq = 4;
                    response[responseCount++] = (byte)((status & ~0xA2) | (motor ? 2 : 0));
                }
                else
                {
                    try
                    {
                        int result = ReadDiscSector(nextSector);
                        if (result < 0) return result;
                    }
                    catch (IOException e)
                    {
                        LastError = e.Message;
                        return Processor.NotImplementedYet;
                    }
                    int previousSector = lastSector;
                    lastSector = nextSector++;
                    if (playing && scanStep != 0)
                    {
                        nextSector = lastSector + scanStep;
                        if (nextSector < 0)
                        {
                            nextSector = 0;
                            scanStep = 0;
                        }
                    }
                    sectorCycles += HWController.Clock / ((mode & 0x80) != 0 ? 150 : 75);

                    // XA sectors are consumed by the CD decoder, not by the CPU/DMA FIFO.
                    // A skipped or decoded sector must not overwrite pending host data.
                    bool audioTrack = chd != null ? chd.IsAudio(lastSector) : cue?.TrackAt(lastSector).Audio == true;
                    if (playing || audioTrack)
                    {
                        if (playing || (mode & 1) != 0)
                        {
                            if (audioTrack) QueueCDDA();
                            if (playing && (mode & 4) != 0 && (lastSector % 10 == 0 ||
                                (scanStep != 0 && previousSector / 10 != lastSector / 10)))
                            {
                                var track = cue?.TrackAt(lastSector);
                                bool relative = (lastSector / 10 & 1) != 0;
                                int frames = relative ? Math.Abs(lastSector - (track?.Start ?? 0)) : lastSector + 150;
                                response[responseCount++] = 0x82;
                                response[responseCount++] = Bcd(track?.Number ?? 1);
                                response[responseCount++] = (byte)(track != null && lastSector < track.Start ? 0 : 1);
                                response[responseCount++] = Bcd(frames / 4500);
                                response[responseCount++] = (byte)(Bcd(frames / 75 % 60) | (relative ? 0x80 : 0));
                                response[responseCount++] = Bcd(frames % 75);
                                int peak = 0;
                                if (audioTrack)
                                    for (int k = 0; k < 2352; k += 4)
                                        peak = Math.Max(peak, Math.Min(32767, Math.Abs((int)(short)(incomingSector[k] | incomingSector[k + 1] << 8))));
                                response[responseCount++] = (byte)peak;
                                response[responseCount++] = (byte)(peak >> 8);
                                irq = 1;
                            }
                        }
                        else
                        {
                            reading = playing = false;
                            irq = 4;
                            response[responseCount++] = (byte)(status & ~0xA0);
                        }
                        if (irq == 0) return 0;
                        interruptFlag = irq;
                        if ((interruptFlag & interruptEnable) != 0) RAM.HW_REGS[0x70 >> 2] |= 4;
                        return 0;
                    }
                    if (sectorSize == 2352 && incomingSector[15] == 2 && (incomingSector[18] & 0x44) == 0x44)
                    {
                        bool matches = (mode & 8) == 0 || (incomingSector[16] == filterFile && incomingSector[17] == filterChannel);
                        if ((mode & 0x40) != 0 && matches)
                        {
                            DecodeXA(incomingSector);
                            return 0;
                        }
                        if ((mode & 8) != 0)
                            return 0;
                    }

                    if (sectorSize == 2352)
                    {
                        if ((mode & 0x20) != 0)
                        {
                            sectorStart = 12;
                            sectorEnd = 2352;
                        }
                        else if (incomingSector[15] == 1)
                        {
                            sectorStart = 16;
                            sectorEnd = 2064;
                        }
                        else if (incomingSector[15] == 2)
                        {
                            sectorStart = 24;
                            sectorEnd = 2072;
                        }
                        else
                        {
                            LastError = "Unsupported CD sector type.";
                            return Processor.NotImplementedYet;
                        }
                    }
                    else
                    {
                        if ((mode & 0x20) != 0)
                        {
                            reading = false;
                            irq = 5;
                            response[responseCount++] = (byte)((status & ~0x20) | 1);
                            response[responseCount++] = 0x80;
                            interruptFlag = irq;
                            if ((interruptFlag & interruptEnable) != 0) RAM.HW_REGS[0x70 >> 2] |= 4;
                            return 0;
                        }
                        sectorStart = 0;
                        sectorEnd = 2048;
                    }
                    Buffer.BlockCopy(incomingSector, 0, sector, 0, sectorSize);
                    sectorReady = true;
                    irq = 1;
                    response[responseCount++] = status;
                }
            }
            if (irq != 0)
            {
                interruptFlag = irq;
                if ((interruptFlag & interruptEnable) != 0)
                    RAM.HW_REGS[0x70 >> 2] |= 4;
            }
            return 0;
        }
    }
}
