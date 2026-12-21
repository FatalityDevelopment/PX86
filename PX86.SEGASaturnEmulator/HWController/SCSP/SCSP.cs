using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    // Saturn Custom Sound Processor (YMF292). Registers occupy the CPU-visible
    // 4 KiB window: slot registers, common control registers, the sound stack,
    // DSP coefficients/addresses/program and the DSP work buffers.
    public sealed partial class SCSP
    {
        private readonly SCU scu;
        private readonly CDBlock cdBlock;
        private short externalLeft, externalRight;
        private readonly ushort[] registers = new ushort[0x800];
        private readonly byte[] timerCounter = new byte[3];
        private readonly byte[] timerControl = new byte[3];
        private readonly int[] timerReload = new int[3];
        private long samplePhase;
        private bool mainInterrupt;
        private uint audioSamples, clippedSamples;
        private int outputPeak, voicePeak;
        internal string AudioMetrics => $"SCSP PCM={audioSamples} CLIP={clippedSamples} OUT={outputPeak} DSP={(dspRunning ? 1 : 0)} VOICES={voicePeak}";
        internal string TimerMetrics => $"SCSP TIM={timerControl[0]:X1}:{timerCounter[0]:X2}/{timerControl[1]:X1}:{timerCounter[1]:X2}/{timerControl[2]:X1}:{timerCounter[2]:X2} IPL={InterruptLevel} MON={slotMonitor:X4}";
        public const int SampleRate = 44100;
        internal int CyclesUntilSample(uint clock) => (int)Math.Max(1, (clock - samplePhase + SampleRate - 1) / SampleRate);
        internal uint SoundPending => registers[0x420 / 2];
        internal uint MainPending => registers[0x42C / 2];
        internal uint SoundEnable => registers[0x41E / 2];
        internal uint MainEnable => registers[0x42A / 2];
        internal uint MixerControl => registers[0x400 / 2];
        public string Error = string.Empty;
        public Action<short, short>? AudioOutput;
        public SCSP(SCU controller, CDBlock cd) { scu = controller; cdBlock = cd; }

        public void Reset()
        {
            Array.Clear(registers);
            Array.Clear(timerCounter);
            Array.Clear(timerControl);
            Array.Fill(timerReload, -1);
            ResetSlots();
            ResetEffects();
            ResetMIDI();
            samplePhase = 0;
            mainInterrupt = false;
            externalLeft = externalRight = 0;
            Error = string.Empty;
            audioSamples = clippedSamples = 0;
            outputPeak = voicePeak = 0;
        }

        // Sound CPU interrupt level. SCIPD bits 8-10 share the level of bit 7.
        public int InterruptLevel
        {
            get
            {
                int pending = registers[0x420 / 2] & registers[0x41E / 2];
                if ((pending & ~0xFF) != 0)
                    pending = (pending & 0xFF) | 0x80;
                int level0 = registers[0x424 / 2] & pending;
                int level1 = registers[0x426 / 2] & pending;
                int level2 = registers[0x428 / 2] & pending;
                int level = 0;
                if (level2 != 0)
                {
                    level |= 4;
                    level1 &= level2;
                    level0 &= level2;
                }
                if (level1 != 0)
                {
                    level |= 2;
                    level0 &= level1;
                }
                if (level0 != 0)
                    level |= 1;
                return level;
            }
        }

        // The main-CPU interrupt is a level the SCU latches on its rising edge.
        private void UpdateMainInterrupt()
        {
            bool asserted = (registers[0x42C / 2] & registers[0x42A / 2]) != 0;
            if (asserted && !mainInterrupt)
                scu.RaiseInterrupt(6);
            mainInterrupt = asserted;
        }

        private void RaisePending(int bits)
        {
            registers[0x420 / 2] |= (ushort)bits;
            registers[0x42C / 2] |= (ushort)bits;
            UpdateMainInterrupt();
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (address >= 0x1000)
                return -2;
            if (bits == 32)
            {
                if ((address & 1) != 0 || address > 0xFFC)
                    return -2;
                value = ReadWord(address, 0xFFFF) << 16 | ReadWord(address + 2, 0xFFFF);
                return 0;
            }
            if (bits == 16)
            {
                if ((address & 1) != 0)
                    return -2;
                value = ReadWord(address, 0xFFFF);
                return 0;
            }
            if (bits != 8)
                return -2;
            int shift = (address & 1) == 0 ? 8 : 0;
            value = (ReadWord(address & ~1u, 0xFFu << shift) >> shift) & 255;
            return 0;
        }

        // lanes selects the byte lanes of a byte access; read side effects apply
        // only to the lane that carries them.
        private uint ReadWord(uint address, uint lanes)
        {
            if (address < 0x400)
                return registers[address >> 1];
            if (address < 0x430)
            {
                switch (address)
                {
                    case 0x404:
                        return (uint)midiFlags << 8 | ((lanes & 0xFF) != 0 ? ReadMIDIInput() : 0u);
                    case 0x408:
                        return slotMonitor;
                    case 0x416:
                        return (uint)(registers[0x416 / 2] & 0x7000);
                    case 0x41E:
                    case 0x420:
                    case 0x42C:
                        return registers[address >> 1];
                    default:
                        // MVOL, RBP/RBL, MOBUF, MSLC, DMA addresses, timers, SCIRE,
                        // SCILV, MCIEB and MCIRE are write-only.
                        return 0;
                }
            }
            if (address >= 0x600 && address < 0x680)
                return registers[address >> 1];
            if (address >= 0x700 && address < 0x7C0)
                return registers[address >> 1];
            if (address >= 0x800 && address < 0xE80)
                return registers[address >> 1];
            if (address < 0xEC0 && address >= 0xE80)
            {
                int mixed = mixInputs[(address - 0xE80) >> 2];
                return (address & 2) == 0 ? (uint)(mixed & 15) : (uint)(mixed >> 4) & 0xFFFF;
            }
            if (address >= 0xEC0 && address < 0xEE0)
                return registers[address >> 1];
            if (address == 0xEE0)
                return (ushort)externalLeft;
            if (address == 0xEE2)
                return (ushort)externalRight;
            return 0;
        }

        public int Write(uint address, int bits, uint value)
        {
            if (address >= 0x1000)
                return -2;
            if (bits == 32)
            {
                if ((address & 1) != 0 || address > 0xFFC)
                    return -2;
                int result = WriteWord(address, value >> 16, 0xFFFF);
                return result < 0 ? result : WriteWord(address + 2, value & 0xFFFF, 0xFFFF);
            }
            if (bits == 16)
            {
                if ((address & 1) != 0)
                    return -2;
                return WriteWord(address, value & 0xFFFF, 0xFFFF);
            }
            if (bits != 8)
                return -2;
            int shift = (address & 1) == 0 ? 8 : 0;
            return WriteWord(address & ~1u, (value & 255) << shift, 0xFFu << shift);
        }

        // data holds the written bits in their lane positions; lanes selects them.
        private int WriteWord(uint address, uint data, uint lanes)
        {
            ref ushort reg = ref registers[address >> 1];
            ushort merged = (ushort)((reg & ~lanes) | (data & lanes));
            if (address < 0x400)
            {
                switch ((address >> 1) & 15)
                {
                    case 0:
                        // KYONEX applies the KYONB bits of all slots at the next sample.
                        keyExecute |= (merged & 0x1000) != 0;
                        reg = (ushort)(merged & 0x0FFF);
                        break;
                    case 6:
                        reg = (ushort)(merged & 0x0FFF);
                        break;
                    case 10:
                        reg = (ushort)(merged & 0x00FF);
                        break;
                    case 12:
                    case 13:
                    case 14:
                    case 15:
                        reg = 0;
                        break;
                    default:
                        reg = merged;
                        break;
                }
                return 0;
            }
            if (address < 0x430)
            {
                switch (address)
                {
                    case 0x400:
                        reg = (ushort)(merged & 0x030F);
                        break;
                    case 0x402:
                        reg = (ushort)(merged & 0x01FF);
                        break;
                    case 0x406:
                        if ((lanes & 0xFF) != 0)
                            WriteMIDIOutput();
                        break;
                    case 0x408:
                        reg = (ushort)(merged & 0xF800);
                        break;
                    case 0x412:
                    case 0x414:
                        reg = (ushort)(merged & 0xFFFE);
                        break;
                    case 0x416:
                        reg = (ushort)(merged & 0x7FFE);
                        if ((reg & 0x1000) != 0)
                            return RunDMA();
                        break;
                    case 0x418:
                    case 0x41A:
                    case 0x41C:
                    {
                        // The prescaler runs continuously; a reload is taken on its next tick.
                        int timer = (int)(address - 0x418) >> 1;
                        reg = merged;
                        timerControl[timer] = (byte)((merged >> 8) & 7);
                        if ((lanes & 0xFF) != 0)
                            timerReload[timer] = (int)(data & 0xFF);
                        break;
                    }
                    case 0x41E:
                        reg = (ushort)(merged & 0x07FF);
                        break;
                    case 0x420:
                        reg |= (ushort)(data & lanes & 0x20);
                        break;
                    case 0x422:
                        registers[0x420 / 2] &= (ushort)~(data & lanes);
                        break;
                    case 0x424:
                    case 0x426:
                    case 0x428:
                        reg = (ushort)(merged & 0x00FF);
                        break;
                    case 0x42A:
                        reg = (ushort)(merged & 0x07FF);
                        UpdateMainInterrupt();
                        break;
                    case 0x42C:
                        reg |= (ushort)(data & lanes & 0x20);
                        UpdateMainInterrupt();
                        break;
                    case 0x42E:
                        registers[0x42C / 2] &= (ushort)~(data & lanes);
                        UpdateMainInterrupt();
                        break;
                }
                return 0;
            }
            if (address >= 0x600 && address < 0x680)
                reg = merged;
            else if (address >= 0x700 && address < 0x780)
                reg = (ushort)(merged & 0xFFF8);
            else if (address >= 0x780 && address < 0x7C0)
                reg = merged;
            else if (address >= 0x800 && address < 0xC00)
            {
                reg = merged;
                dspRunning = true;
            }
            else if (address >= 0xC00 && address < 0xE80)
                // TEMP and MEMS low words hold bits 0-7 of a 24-bit value.
                reg = (address & 2) == 0 ? (ushort)(merged & 0xFF) : merged;
            else if (address >= 0xE80 && address < 0xEC0)
            {
                // MIXS holds 20 bits: bits 0-3 in the low word, bits 4-19 in the high word.
                ref int mixed = ref mixInputs[(address - 0xE80) >> 2];
                bool low = (address & 2) == 0;
                uint old = low ? (uint)(mixed & 15) : (uint)(mixed >> 4) & 0xFFFF;
                uint written = (old & ~lanes) | (data & lanes);
                mixed = low ? (mixed & 0xFFFF0) | (int)(written & 15) : (mixed & 15) | (int)(written << 4);
            }
            else if (address >= 0xEC0 && address < 0xEE0)
                reg = merged;
            return 0;
        }

        public int Advance(int cycles, uint clock)
        {
            samplePhase += (long)cycles * SampleRate;
            while (samplePhase >= clock)
            {
                samplePhase -= clock;
                RunSample();
            }
            return 0;
        }

        private void RunSample()
        {
            uint sampleCounter = globalCounter >> 5;
            RunMIDI();
            int pending = 0x400;
            for (int i = 0; i < 3; i++)
            {
                if ((sampleCounter & ((1u << timerControl[i]) - 1)) != 0)
                    continue;
                if (timerReload[i] >= 0)
                {
                    timerCounter[i] = (byte)timerReload[i];
                    timerReload[i] = -1;
                }
                else
                    timerCounter[i]++;
                if (timerCounter[i] == 0xFF)
                    pending |= 0x40 << i;
            }
            RaisePending(pending);
            cdBlock.ReadCDDA(out externalLeft, out externalRight);
            if (dspRunning)
                RunEffects();
            Array.Clear(mixInputs);
            RunSlots(sampleCounter, out int left, out int right);

            int voices = 0;
            for (int slot = 0; slot < 32; slot++)
                if (envelopePhase[slot] != Release || envelopeLevel[slot] != 0x3FF)
                    voices++;
            voicePeak = Math.Max(voicePeak, voices);

            int master = registers[0x400 / 2] & 15;
            int masterVolume = master == 0 ? 0 : 2 << (master >> 1);
            if ((master & 1) == 0)
                masterVolume -= masterVolume >> 2;
            left = left * masterVolume >> 8;
            right = right * masterVolume >> 8;
            audioSamples++;
            outputPeak = Math.Max(outputPeak, Math.Max(Math.Abs(left), Math.Abs(right)));
            if (left < short.MinValue || left > short.MaxValue || right < short.MinValue || right > short.MaxValue)
                clippedSamples++;
            AudioOutput?.Invoke((short)Math.Clamp(left, short.MinValue, short.MaxValue),
                (short)Math.Clamp(right, short.MinValue, short.MaxValue));
        }
    }
}
