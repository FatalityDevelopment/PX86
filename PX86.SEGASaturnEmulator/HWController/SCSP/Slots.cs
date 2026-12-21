using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SCSP
    {
        private const int Attack = 0, Decay1 = 1, Decay2 = 2, Release = 3;

        // Sound generator state per slot. The programmed parameters are read from
        // the slot registers at the sample that uses them, as the hardware does.
        private readonly ushort[] currentAddress = new ushort[32];
        private readonly uint[] phaseFraction = new uint[32];
        private readonly bool[] inLoop = new bool[32];
        private readonly bool[] loopReverse = new bool[32];
        private readonly bool[] waveAccess = new bool[32];
        private readonly byte[] envelopePhase = new byte[32];
        private readonly int[] envelopeLevel = new int[32];
        private readonly byte[] lfoCounter = new byte[32];
        private readonly ushort[] lfoTimer = new ushort[32];
        private readonly ushort[] soundStackDelay = new ushort[4];
        private int soundStackDelayIndex;
        private bool keyExecute;
        private uint lfsr;
        private uint globalCounter;
        private ushort slotMonitor;

        private static readonly ushort[] sourceBitXor = [0x0000, 0x7FFF, 0x8000, 0xFFFF];
        // DISDL/DIPAN and EFSDL/EFPAN in 1.14 fixed point, indexed by (level << 5 | pan) * 2 + side.
        private static readonly short[] panVolume = BuildPanVolume();

        private static short[] BuildPanVolume()
        {
            short[] table = new short[256 * 2];
            for (int level = 0; level < 8; level++)
            for (int pan = 0; pan < 32; pan++)
            {
                int full = level == 0 ? 0 : 0x80 << level;
                int attenuated = full >> ((pan & 15) >> 1);
                if ((pan & 1) != 0)
                    attenuated -= attenuated >> 2;
                if ((pan & 15) == 15)
                    attenuated = 0;
                int index = (level << 5 | pan) * 2;
                int side = (pan >> 4) & 1;
                table[index + side] = (short)attenuated;
                table[index + (side ^ 1)] = (short)full;
            }
            return table;
        }

        private void ResetSlots()
        {
            Array.Clear(currentAddress);
            Array.Clear(phaseFraction);
            Array.Clear(inLoop);
            Array.Clear(loopReverse);
            Array.Clear(waveAccess);
            Array.Fill(envelopePhase, (byte)Release);
            Array.Fill(envelopeLevel, 0x3FF);
            Array.Clear(lfoCounter);
            Array.Fill(lfoTimer, (ushort)1);
            Array.Clear(soundStackDelay);
            soundStackDelayIndex = 0;
            keyExecute = false;
            lfsr = 1;
            globalCounter = 0;
            slotMonitor = 0;
        }

        private int KeyRateScale(int b)
        {
            int krs = (registers[b + 5] >> 10) & 15;
            if (krs == 15)
                return 0;
            int octave = (((registers[b + 8] >> 11) & 15) ^ 8) - 8;
            return Math.Clamp(krs + octave, 0, 15);
        }

        private int EnvelopeRate(int b, int phase) => phase switch
        {
            Attack => registers[b + 4] & 31,
            Decay1 => (registers[b + 4] >> 6) & 31,
            Decay2 => (registers[b + 4] >> 11) & 31,
            _ => registers[b + 5] & 31
        };

        // The envelope generator steps on sample counts selected by the effective
        // rate. Attack approaches zero attenuation exponentially; the decay and
        // release phases add a fixed step.
        private void RunEnvelope(int slot, int b, int keyScale, uint sampleCounter, uint sampleCounterChange)
        {
            int phase = envelopePhase[slot];
            int level = envelopeLevel[slot];
            int rateNoScale = EnvelopeRate(b, phase);
            int rate = Math.Min(0x1F, keyScale + rateNoScale);
            int wait = (0x18 - Math.Min(0x18, rate)) >> 1;
            int shiftAdjust = rate < 0x18 ? rate & 1 : 0;
            bool clock = rateNoScale != 0 &&
                (((sampleCounterChange | (sampleCounterChange >> shiftAdjust)) >> (wait + shiftAdjust)) & 1) != 0;
            if (phase == Attack && rateNoScale + keyScale >= 0x20)
                clock = false;
            if (clock)
            {
                int increment = phase == Attack ? ~level : 16;
                int limited = Math.Max(0x18, Math.Min(0x1E, rate));
                int shift = ((0x20 - limited) >> 1) + (limited & 1 & (int)(sampleCounter >> (wait + 1)));
                envelopeLevel[slot] = Math.Clamp(level + (increment >> shift), 0, 0x3FF);
            }
            // Phase transitions compare the level from before this sample's step.
            if (phase == Decay1)
            {
                if ((level >> 5) == ((registers[b + 5] >> 5) & 31))
                    envelopePhase[slot] = Decay2;
            }
            else if (phase == Attack)
            {
                bool loopLink = (registers[b + 5] & 0x4000) != 0;
                if (loopLink ? inLoop[slot] : level == 0)
                    envelopePhase[slot] = Decay1;
            }
        }

        // LSA/LEA are compared with the 16-bit sample counter before the sample is fetched.
        private void RunLoop(int slot, int b)
        {
            int mode = (registers[b] >> 5) & 3;
            ushort loopStart = registers[b + 2];
            ushort loopEnd = registers[b + 3];
            if (!inLoop[slot])
            {
                if ((ushort)(currentAddress[slot] + 1) > loopStart)
                {
                    if (mode == 2)
                    {
                        currentAddress[slot] = (ushort)(currentAddress[slot] - (loopStart + loopEnd));
                        loopReverse[slot] = true;
                    }
                    inLoop[slot] = true;
                }
                return;
            }
            bool reverse = loopReverse[slot];
            ushort address = (ushort)(1 + (reverse ? ~currentAddress[slot] : currentAddress[slot]));
            ushort compare = reverse && (mode & 2) != 0 ? loopStart : loopEnd;
            if (!(reverse ^ (address > compare)))
                return;
            if (mode == 0)
                waveAccess[slot] = false;
            if (mode == 3)
            {
                loopReverse[slot] = !reverse;
                if (!reverse)
                    currentAddress[slot] = (ushort)(currentAddress[slot] - (loopEnd << 1));
                else
                    currentAddress[slot] = (ushort)(currentAddress[slot] + (loopStart << 1));
            }
            else if (reverse && (mode & 2) == 0)
                currentAddress[slot] = (ushort)(currentAddress[slot] + loopEnd - loopStart);
            else
                currentAddress[slot] = (ushort)(currentAddress[slot] + loopStart - loopEnd);
        }

        private void RunLFO(int slot, int b)
        {
            int lfo = registers[b + 9];
            if (--lfoTimer[slot] == 0)
            {
                lfoCounter[slot]++;
                int frequency = (lfo >> 10) & 31;
                lfoTimer[slot] = (ushort)((((8 - (frequency & 3)) << 7) >> (frequency >> 2)) - 4);
            }
            if ((lfo & 0x8000) != 0)
                lfoCounter[slot] = 0;
        }

        private int AmplitudeLFO(int slot, int lfo)
        {
            int depth = lfo & 7;
            if (depth == 0)
                return 0;
            int counter = lfoCounter[slot];
            int wave = ((lfo >> 3) & 3) switch
            {
                0 => counter & 0xFE,
                1 => ((sbyte)counter >> 7) & 0xFE,
                2 => ((counter ^ ((sbyte)counter >> 7)) << 1) & 0xFF,
                _ => (int)(lfsr & 0xFE)
            };
            return wave >> (7 - depth);
        }

        private int PitchLFO(int slot, int lfo, int frequency)
        {
            int depth = (lfo >> 5) & 7;
            if (depth == 0)
                return 0;
            int counter = lfoCounter[slot];
            int wave = ((lfo >> 8) & 3) switch
            {
                0 => (sbyte)(counter & 0xFE),
                1 => (sbyte)((counter & 0x80) != 0 ? 0x80 : 0x7E),
                2 => (sbyte)((((counter & 0x3F) ^ ((counter & 0x40) != 0 ? 0x3F : 0) ^ ((counter & 0x80) != 0 ? 0x7F : 0)) << 1) & 0xFF),
                _ => (sbyte)(lfsr & 0xFE)
            };
            wave >>= 7 - depth;
            return ((0x40 ^ (frequency >> 4)) * wave) >> 6;
        }

        // Short waveform mode (PITCH bit 15) wraps the sample offset at the lowest
        // set bit of LEA bits 7-10.
        private uint ShortWaveMask(int b)
        {
            int loopEnd = registers[b + 3] & 0x780;
            if ((registers[b + 8] & 0x8000) == 0 || loopEnd == 0)
                return uint.MaxValue;
            return (1u << System.Numerics.BitOperations.TrailingZeroCount(loopEnd)) - 1;
        }

        // The waveform bus spans 1 MiB; addresses past the 512 KiB of sound RAM read zero.
        private static int ReadWave8(uint address) =>
            address < RAM.SIZE_SCSP_RAM ? (sbyte)RAM.SCSP_RAM[address] << 8 : 0;

        private static int ReadWave16(uint wordAddress)
        {
            uint address = wordAddress << 1;
            return address < RAM.SIZE_SCSP_RAM ? (short)(RAM.SCSP_RAM[address] << 8 | RAM.SCSP_RAM[address + 1]) : 0;
        }

        // Generates all 32 slots for one sample and returns the summed direct and
        // effect outputs before MVOL.
        private void RunSlots(uint sampleCounter, out int left, out int right)
        {
            uint sampleCounterChange = (sampleCounter ^ (sampleCounter - 1)) & (sampleCounter ^ 1);
            int monitored = registers[0x408 / 2] >> 11;
            uint silent = 0;
            left = right = 0;

            // Envelope, key execution and loop handling.
            for (int slot = 0; slot < 32; slot++)
            {
                int b = slot * 16;
                bool bypass = (registers[b + 5] & 0x8000) != 0;
                bool keyBit = (registers[b] & 0x800) != 0;
                waveAccess[slot] &= envelopeLevel[slot] < 0x3C0 || bypass;
                // A released slot at full attenuation has nothing for its EG to do
                // and no wave access; only its loop counter, LFO and stack slot run.
                if (envelopePhase[slot] == Release && envelopeLevel[slot] == 0x3FF && !bypass && !(keyExecute && keyBit))
                {
                    if (((registers[b] >> 7) & 3) != 1 && ((registers[b] >> 9) & 3) == 0)
                        silent |= 1u << slot;
                    RunLoop(slot, b);
                    continue;
                }
                int keyScale = KeyRateScale(b);
                RunEnvelope(slot, b, keyScale, sampleCounter, sampleCounterChange);
                if (keyExecute && (envelopePhase[slot] == Release) == keyBit)
                {
                    if (keyBit)
                    {
                        phaseFraction[slot] = 0;
                        currentAddress[slot] = 0;
                        inLoop[slot] = false;
                        loopReverse[slot] = false;
                        waveAccess[slot] = true;
                        envelopePhase[slot] = Attack;
                        envelopeLevel[slot] = (registers[b + 4] & 31) + keyScale >= 0x20 ? 0 : 0x280;
                    }
                    else
                        envelopePhase[slot] = Release;
                }
                RunLoop(slot, b);
            }

            // Waveform fetch, modulation, level, sound stack and mixing.
            for (int slot = 0; slot < 32; slot++)
            {
                int b = slot * 16;
                int control = registers[b];
                int monitor;
                int sample = 0;
                if ((silent & (1u << slot)) != 0)
                {
                    monitor = Release << 5 | 0x3FF >> 5;
                    RunLFO(slot, b);
                    lfsr = (lfsr >> 1) | (((lfsr >> 5) ^ lfsr) & 1) << 16;
                }
                else
                {
                    int source = (control >> 7) & 3;
                    ushort sourceXor = sourceBitXor[(control >> 9) & 3];
                    int pitch = registers[b + 8];
                    int lfo = registers[b + 9];
                    int frequency = pitch & 0x7FF;
                    monitor = 0;
                    if (source == 1)
                        sample = (ushort)(lfsr << 8);
                    sample = (short)(sample ^ sourceXor);
                    if (waveAccess[slot])
                    {
                        uint fraction = phaseFraction[slot];
                        ushort address = currentAddress[slot];
                        if (loopReverse[slot])
                        {
                            fraction = ~fraction;
                            address = (ushort)~address;
                        }
                        monitor |= (address >> 12) << 7;
                        int modulation = registers[b + 7];
                        int depth = modulation >> 12;
                        uint modulator = 0;
                        if (depth > 4)
                        {
                            modulator = (uint)((short)registers[0x300 + (int)((globalCounter + (uint)((modulation >> 6) & 63)) & 63)] +
                                (short)registers[0x300 + (int)((globalCounter + (uint)(modulation & 63)) & 63)]);
                            modulator = ((modulator << 6) >> (16 - depth)) & ~1u;
                        }
                        int next = (slot + 1) & 31;
                        uint tap = modulator + ((fraction >> 8) & 0x3F);
                        uint nextTap = modulator + (((phaseFraction[next] >> 8) ^ (loopReverse[next] ? 0x3Fu : 0)) & 0x3F);
                        int offset0 = (int)(tap >> 6) << 21 >> 21;
                        int offset1 = (int)(nextTap >> 6) << 21 >> 21;
                        int interpolation = (int)(tap & 0x3F);
                        uint start = (uint)((control & 15) << 16 | registers[b + 1]);
                        uint shortWave = ShortWaveMask(b);
                        int first, second;
                        if ((control & 0x10) != 0)
                        {
                            first = ReadWave8((start + ((uint)(offset0 + address) & shortWave)) & 0xFFFFF);
                            second = ReadWave8((start + ((uint)(offset1 + (ushort)(address + 1)) & shortWave)) & 0xFFFFF);
                        }
                        else
                        {
                            first = ReadWave16(((start >> 1) + ((uint)(offset0 + address) & shortWave)) & 0x7FFFF);
                            second = ReadWave16(((start >> 1) + ((uint)(offset1 + (ushort)(address + 1)) & shortWave)) & 0x7FFFF);
                        }
                        // Source-bit inversion applies to each tap before interpolation.
                        first = (short)(first ^ sourceXor);
                        second = (short)(second ^ sourceXor);
                        if (source == 0)
                            sample = (short)((first * (0x40 - interpolation) + second * interpolation) >> 6);
                        int octave = (pitch >> 11) & 15;
                        phaseFraction[slot] += (uint)((((0x400 ^ frequency) + PitchLFO(slot, lfo, frequency)) << (octave ^ 8)) >> 4);
                        currentAddress[slot] += (ushort)(phaseFraction[slot] >> 14);
                        phaseFraction[slot] &= 0x3FFF;
                    }
                    RunLFO(slot, b);
                    lfsr = (lfsr >> 1) | (((lfsr >> 5) ^ lfsr) & 1) << 16;

                    int phase = envelopePhase[slot];
                    bool hold = phase == Attack && (registers[b + 4] & 0x20) != 0;
                    int attenuation = hold || (registers[b + 5] & 0x8000) != 0 ? 0 : envelopeLevel[slot];
                    monitor |= phase << 5 | attenuation >> 5;
                    int volume = registers[b + 6];
                    if ((volume & 0x100) == 0)
                    {
                        attenuation = Math.Min(0x3FF, attenuation + ((volume & 255) << 2) + AmplitudeLFO(slot, lfo));
                        sample = (short)(sample * ((attenuation & 0x3F) ^ 0x7F) >> ((attenuation >> 6) + 7));
                    }
                }

                // Slot outputs enter the sound stack four slot intervals later.
                if ((registers[(int)((globalCounter - 4) & 31) * 16 + 6] & 0x200) == 0)
                    registers[0x300 + (int)((globalCounter - 4) & 63)] = soundStackDelay[soundStackDelayIndex];
                soundStackDelay[soundStackDelayIndex] = (ushort)sample;
                soundStackDelayIndex = (soundStackDelayIndex + 1) & 3;

                if (slot == monitored)
                    slotMonitor = (ushort)monitor;

                if ((silent & (1u << slot)) == 0)
                {
                    int send = registers[b + 10];
                    if ((send & 7) != 0)
                    {
                        ref int mix = ref mixInputs[(send >> 3) & 15];
                        mix = (int)(((uint)mix + ((uint)(sample << 4) >> (7 - (send & 7)))) & 0xFFFFF);
                    }
                    int direct = (registers[b + 11] >> 8) * 2;
                    left += sample * panVolume[direct] >> 14;
                    right += sample * panVolume[direct + 1] >> 14;
                }

                int effect = (slot & 16) != 0 ? ((slot & 14) != 0 ? 0 : (slot & 1) == 0 ? externalLeft : externalRight)
                    : (short)registers[0x760 + slot];
                if (effect != 0)
                {
                    int send = (registers[b + 11] & 255) * 2;
                    left += effect * panVolume[send] >> 14;
                    right += effect * panVolume[send + 1] >> 14;
                }
                globalCounter++;
            }
            keyExecute = false;
        }
    }
}
