namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class APU
    {
        public const uint MMIO_SIZE = 0x80000;
        private readonly CPU.CPU cpu;
        private readonly Memory.RAM ram;
        private readonly PIC pic;
        // Only explicitly decoded register addresses have storage. Unmapped offsets fail.
        private readonly uint[] registers = new uint[0x5000 / 4];
        private uint interruptStatus;
        private ulong framePhase;
        private uint sampleCount;
        private ulong metricVPFrames, metricVPNonzero, metricVPClipped;
        private double metricVPPreclipPeak;
        private int metricVPPeakBin, metricVPPeakSample;
        private int metricVPVoices, metricVPPeak;
        private readonly ulong[] metricFIFOBytes = new ulong[2], metricFIFONonzero = new ulong[2];
        internal string ReadClippingMetrics() => $"  VP clipping words {metricVPClipped} preclip peak {metricVPPreclipPeak:0} bin {metricVPPeakBin} sample {metricVPPeakSample}";
        internal string ReadAudioMetrics()
        {
            string text = $"VP frames {metricVPFrames} nonzero words {metricVPNonzero} peak {metricVPPeak} voices {metricVPVoices}\n" +
                $"  SE {registers[0x2000 / 4]:X8} FE {registers[0x1100 / 4]:X8} IRQ {Pending:X8}\n" +
                $"GP FIFO0 bytes {metricFIFOBytes[0]} nonzero bytes {metricFIFONonzero[0]} cursor {registers[0x302C / 4] & 0xFFFFFF:X6}\n" +
                $"EP FIFO0 bytes {metricFIFOBytes[1]} nonzero bytes {metricFIFONonzero[1]} cursor {registers[0x402C / 4] & 0xFFFFFF:X6}";
            metricVPFrames = metricVPNonzero = metricVPClipped = 0; metricVPPreclipPeak = 0; metricVPPeakBin = metricVPPeakSample = 0;
            metricVPPeak = metricVPVoices = 0;
            Array.Clear(metricFIFOBytes); Array.Clear(metricFIFONonzero);
            return text;
        }
        public string LastError { get; private set; } = string.Empty;
        private uint Pending => interruptStatus | ((registers[0x1100 / 4] & 0xE0) == 0xE0 ? 0x10u : 0u);
        public bool IRQ => (registers[0x1004 / 4] & 1) != 0 &&
            (Pending & registers[0x1004 / 4] & ~1u) != 0;
        public APU(Memory.RAM memory, CPU.CPU processor, PIC controller) { ram = memory; cpu = processor; pic = controller; gp = new(this,true); ep = new(this,false); }
        // The ACI plays the PCM ring the GP/EP DSPs write (AC97.MonitorWrite).
        internal AC97? Output;

        public void Reset()
        {
            Array.Clear(registers);
            interruptStatus = sampleCount = 0; framePhase = 0;
            metricVPFrames = metricVPNonzero = metricVPClipped = 0; metricVPPreclipPeak = 0; metricVPPeakBin = metricVPPeakSample = 0; metricVPVoices = metricVPPeak = 0;
            Array.Clear(metricFIFOBytes); Array.Clear(metricFIFONonzero);
            LastError = string.Empty;
            ResetVP(); ResetDSP();
            // Empty voice lists use the hardware's invalid-handle sentinel.
            for (int offset = 0x2054; offset <= 0x2074; offset += 4)
                registers[offset / 4] = 0xFFFF;
            pic.SetInterrupt(PIC.IRQ.APU, false);
        }
        private static bool Register(uint offset)
        {
            // Documented front-end/synth registers, plus configuration latches
            // observed in the retail kernel. Undocumented configuration fields
            // are retained but their electrical effects are not characterized.
            switch (offset)
            {
                case 0x1004: case 0x1100: case 0x1104: case 0x1108:
                case 0x1110: case 0x1118: case 0x111C: case 0x1124:
                case 0x112C: case 0x1130: case 0x1138: case 0x1140:
                case 0x1144: case 0x1148: case 0x1150: case 0x1154:
                case 0x1158: case 0x115C: case 0x1324: case 0x1334:
                case 0x1500: case 0x1504: case 0x1508: case 0x150C: case 0x1510:
                case 0x2000: case 0x2008: case 0x2010: case 0x2014:
                case 0x2018: case 0x201C: case 0x2020: case 0x2024:
                case 0x2028: case 0x202C: case 0x2030: case 0x2034:
                case 0x2038: case 0x203C: case 0x2040: case 0x2044:
                case 0x2048: case 0x204C: case 0x2054: case 0x2058:
                case 0x205C: case 0x2060: case 0x2064: case 0x2068:
                case 0x206C: case 0x2070: case 0x2074:
                case 0x20D4: case 0x20D8: case 0x20DC: case 0x20E0:
                    return true;
                case >= 0x3024 and <= 0x307C: case >= 0x4024 and <= 0x407C:
                    return (offset & 15) is 4 or 8 or 12;
                default: return false;
            }
        }
        public int Read(uint offset, int width, out uint value)
        {
            LastError = string.Empty;
            value = 0;
            if (width != 32)
            {
                if (width is not (8 or 16) || (offset & ((uint)(width / 8) - 1)) != 0) return -2;
                uint aligned = offset & ~3u;
                switch (aligned)
                {
                    case 0x1000: value = Pending | (IRQ ? 1u : 0u); break;
                    case 0x1300: value = decodedMethod; break;
                    case 0x1304: value = decodedParameter; break;
                    case 0x200C: value = sampleCount; break;
                    default:
                        if (!Register(aligned)) return -2;
                        value = registers[aligned / 4]; break;
                }
                value = (value >> (int)((offset & 3) * 8)) & (width == 8 ? 0xFFu : 0xFFFFu);
                return 0;
            }
            if ((offset & 3) != 0) return -2;
            switch (offset)
            {
                case 0x1000: value = Pending | (IRQ ? 1u : 0u); return 0;
                case 0x1300: value = decodedMethod; return 0;
                case 0x1304: value = decodedParameter; return 0;
                case 0x200C: value = sampleCount; return 0;
                case 0x20010:
                    // The command engine progresses independently of the synth frame clock.
                    // Service queued methods before exposing FIFO space to a polling CPU.
                    if (queued != 0 && (registers[0x1100 / 4] & 0xE0) == 0 && Advance(0) < 0) return -2;
                    value = (uint)(32 - queued) * 4; return 0;
                case >= 0x30000 and < 0x40000: return ReadDSP(gp, offset - 0x30000, out value);
                case >= 0x50000 and < 0x60000: return ReadDSP(ep, offset - 0x50000, out value);
                default:
                    if (!Register(offset)) return -2;
                    value = registers[offset / 4]; return 0;
            }
        }
        public int Write(uint offset, int width, uint value)
        {
            LastError = string.Empty;
            if (width != 32 || (offset & 3) != 0) return -2;
            switch (offset)
            {
                case 0x1000: interruptStatus &= ~(value & ~1u); pic.SetInterrupt(PIC.IRQ.APU, IRQ); return 0;
                case 0x200C: sampleCount = value; return 0;
                case 0x1334:
                    // Front-end memory data uses the programmed physical address.
                    if (WriteRAM(registers[0x1324 / 4], value) < 0) return -2;
                    registers[offset / 4] = value; return 0;
                case >= 0x20000 and < 0x30000: return Enqueue(offset - 0x20000, value);
                case >= 0x30000 and < 0x40000: return WriteDSP(gp, offset - 0x30000, value);
                case >= 0x50000 and < 0x60000: return WriteDSP(ep, offset - 0x50000, value);
                default:
                    if (!Register(offset)) return -2;
                    registers[offset / 4] = value;
                    if (offset is 0x1004 or 0x1100) pic.SetInterrupt(PIC.IRQ.APU, IRQ);
                    return 0;
            }
        }
        private unsafe int WriteRAM(ulong address, uint value)
        {
            if (address > Memory.RAM.SIZE_RAM - 4 || (address & 3) != 0) return -2;
            return cpu.memory.Load((uint)address, (byte*)&value, 4);
        }
        public int Advance(int cycles)
        {
            // Frame-ready is a hardware signal, not processor execution.
            // The next main-loop EP slice observes it; zero-cycle MMIO service
            // must not move the signal across a scheduler boundary.
            if (cycles != 0) StartPendingEP();
            // Front-end methods do not require the synth sample counter to be enabled.
            if ((registers[0x1100 / 4] & 0xE0) == 0)
            {
                while (queued != 0)
                {
                    uint method = methods[head], value = parameters[head];
                    decodedMethod = method; decodedParameter = value;
                    if (Method(method, value) < 0)
                    {
                        LastError = $"Xbox MCPX APU VP method unavailable: {method:X4} value={value:X8}.";
                        return -2;
                    }
                    head = (head + 1) & 31; queued--;
                }
            }

            // 48 kHz / 32 samples per frame, CPU clock 2,200,000,000 / 3 Hz.
            // No wall-clock pacing and no fake completed audio frames.
            if ((registers[0x2000 / 4] & 0x18) != 0)
            {
                // The synth clock keeps running while the front end waits for the
                // guest to service an idle-voice trap. The hardware handler answers
                // within one frame period, so the frames that came due meanwhile
                // are mixed once the guest resumes, not dropped (a dropped frame is
                // a 32-sample hole in the output). At most two frames are kept.
                framePhase = Math.Min(framePhase + (ulong)cycles * 4500, 2 * 2200000000UL + 2199999999UL);
                if ((registers[0x1100 / 4] & 0xE0) != 0) return 0;
                ulong frames = framePhase / 2200000000;
                framePhase %= 2200000000;
                while (frames != 0)
                {
                    int result = MixFrame();
                    if (result < 0) return -2;
                    // A trapped FE cannot consume more methods or synth frames
                    // until the guest services the idle voice and resumes it.
                    if (result != 0) { framePhase += frames * 2200000000; break; }
                    gp.StartFrame();
                    if ((epFrame++ & 7) == 0 && ep.Running) epFramePending = true;
                    // XGSCNT is the running 48 kHz sample clock (DirectSoundGetSampleTime),
                    // a full 32-bit count; A/V sync and timed stream starts read it.
                    sampleCount += 32;
                    frames--;
                }
            }
            return 0;
        }
    }
}
