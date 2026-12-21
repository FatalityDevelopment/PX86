using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // AICA sound generator: 64 slots of 16-bit PCM, 8-bit PCM or 4-bit ADPCM with
    // the YMF292-family envelope and LFO, direct level/pan, master volume and the
    // CD-DA external inputs. Slot registers sit at slot * 0x80, little-endian words.
    public sealed unsafe partial class AICA
    {
        public const int SampleRate = 44100;
        private const int Attack = 0, Decay1 = 1, Decay2 = 2, Release = 3;

        public Action<short, short>? AudioOutput;

        // Sound generator state per slot.
        private readonly uint[] currentAddress = new uint[64];
        private readonly uint[] phaseFraction = new uint[64];
        private readonly byte[] envelopePhase = new byte[64];
        private readonly int[] envelopeLevel = new int[64];
        private readonly byte[] lfoCounter = new byte[64];
        private readonly ushort[] lfoTimer = new ushort[64];
        // ADPCM decoder: the sample at the current address and the step size, plus
        // the state captured at the loop start for looped (PCMS 2) playback.
        private readonly int[] adpcmSample = new int[64];
        private readonly int[] adpcmStep = new int[64];
        private readonly int[] loopSample = new int[64];
        private readonly int[] loopStep = new int[64];
        private readonly bool[] loopSaved = new bool[64];
        // LP: the slot passed its loop end (read and cleared through the monitor).
        private readonly bool[] loopEnd = new bool[64];
        // Filter envelope (FLV0..FLV4, 13-bit cutoff) and the 2-pole low-pass history.
        private readonly byte[] filterPhase = new byte[64];
        private readonly int[] filterLevel = new int[64];
        private readonly int[] filterHistory1 = new int[64];
        private readonly int[] filterHistory2 = new int[64];
        private bool keyExecute;
        private uint lfsr = 1;
        private uint sampleCounter;
        private ulong samplePhase;
        // Metrics (not machine state): output samples and voices sounding at the last sample.
        internal long SamplesOut;
        internal int ActiveVoices;

        private static readonly int[] AdpcmDiff = [1, 3, 5, 7, 9, 11, 13, 15, -1, -3, -5, -7, -9, -11, -13, -15];
        private static readonly int[] AdpcmScale = [230, 230, 230, 230, 307, 409, 512, 614];
        // Filter resonance Q: -3 dB to +20.25 dB in 0.75 dB steps, as the feedback term
        // of the 2-pole low-pass in 1.13 fixed point (Q 4 = 0 dB, no resonance).
        private static readonly int[] FilterResonance = new int[32];
        // DISDL/EFSDL (4 bits) and DIPAN/EFPAN (5 bits) in 1.14 fixed point,
        // indexed by (level << 5 | pan) * 2 + side; 3 dB per step.
        private static readonly short[] PanVolume = new short[16 * 32 * 2];

        static AICA()
        {
            for (int level = 0; level < 16; level++)
            for (int pan = 0; pan < 32; pan++)
            {
                double full = level == 0 ? 0 : 0x4000 * Math.Pow(2, -(15 - level) / 2.0);
                double attenuated = (pan & 15) == 15 ? 0 : full * Math.Pow(2, -(pan & 15) / 2.0);
                int index = (level << 5 | pan) * 2;
                int side = (pan >> 4) & 1;
                PanVolume[index + side] = (short)Math.Round(attenuated);
                PanVolume[index + (side ^ 1)] = (short)Math.Round(full);
            }
            for (int q = 0; q < 32; q++)
                FilterResonance[q] = (int)Math.Round(8192 * (1 - Math.Pow(10, -(q * 0.75 - 3) / 20)));
        }

        private void ResetSlots()
        {
            Array.Clear(currentAddress);
            Array.Clear(phaseFraction);
            Array.Fill(envelopePhase, (byte)Release);
            Array.Fill(envelopeLevel, 0x3FF);
            Array.Clear(lfoCounter);
            Array.Fill(lfoTimer, (ushort)1);
            Array.Clear(adpcmSample);
            Array.Fill(adpcmStep, 127);
            Array.Clear(loopSample);
            Array.Fill(loopStep, 127);
            Array.Clear(loopSaved);
            Array.Clear(loopEnd);
            Array.Fill(filterPhase, (byte)Release);
            Array.Clear(filterLevel);
            Array.Clear(filterHistory1);
            Array.Clear(filterHistory2);
            keyExecute = false;
            lfsr = 1;
            sampleCounter = 0;
            samplePhase = 0;
        }

        private static int DecodeAdpcm(uint startAddress, uint address, int previous, int step, out int nextStep)
        {
            uint nibbleAddress = (startAddress + (address >> 1)) & 0x1FFFFF;
            int nibble = (WaveRam[nibbleAddress] >> (int)((address & 1) * 4)) & 15;
            nextStep = Math.Clamp(step * AdpcmScale[nibble & 7] >> 8, 127, 24576);
            return Math.Clamp(previous + step * AdpcmDiff[nibble] / 8, -32768, 32767);
        }

        // Lookahead and playback must use the same predictor at a loop boundary.
        // PCMS 2 restores the loop state, while streaming ADPCM continues decoding.
        private int NextAdpcm(int slot, uint startAddress, uint address, bool restoreLoop, out int nextStep)
        {
            if (restoreLoop)
            {
                if (address == 0)
                    return DecodeAdpcm(startAddress, 0, 0, 127, out nextStep);
                if (loopSaved[slot])
                {
                    nextStep = loopStep[slot];
                    return loopSample[slot];
                }
            }
            return DecodeAdpcm(startAddress, address, adpcmSample[slot], adpcmStep[slot], out nextStep);
        }

        // One 44.1 kHz output sample: key execution, envelopes, waveform fetch,
        // levels and the mix with the external (CD-DA) inputs.
        private void RunSample()
        {
            byte[] r = registers;
            uint counter = ++sampleCounter;
            uint counterChange = (counter ^ (counter - 1)) & (counter ^ 1);
            bool mono = (r[0x2801] & 0x80) != 0;
            int left = 0, right = 0;
            int voices = 0;

            // CD-DA on the external inputs EXTS0 (left) and EXTS1 (right).
            hw.gdrom.ReadCDDA(out short cdLeft, out short cdRight);
            // The effects program consumes the previous sample's MIXS bank.
            if (dspRunning)
            {
                RunEffects(cdLeft, cdRight);
                Array.Clear(mixInputs);
            }

            for (int slot = 0; slot < 64; slot++)
            {
                int b = slot * 0x80;
                int control = r[b] | r[b + 1] << 8;
                bool keyBit = (control & 0x4000) != 0;

                // Key on/off when KYONEX was written.
                if (keyExecute && (envelopePhase[slot] == Release) == keyBit)
                {
                    if (keyBit)
                    {
                        int ar = (r[b + 0x10] | r[b + 0x11] << 8) & 31;
                        int krsOn = ((r[b + 0x14] | r[b + 0x15] << 8) >> 10) & 15;
                        int octaveOn = ((((r[b + 0x18] | r[b + 0x19] << 8) >> 11) & 15) ^ 8) - 8;
                        int keyScaleOn = krsOn == 15 ? 0 : Math.Clamp(krsOn + octaveOn, 0, 15);
                        currentAddress[slot] = 0;
                        phaseFraction[slot] = 0;
                        envelopePhase[slot] = Attack;
                        envelopeLevel[slot] = ar + keyScaleOn >= 0x20 ? 0 : 0x280;
                        loopEnd[slot] = false;
                        loopSaved[slot] = false;
                        filterPhase[slot] = Attack;
                        filterLevel[slot] = r[b + 0x2C] | (r[b + 0x2D] & 0x1F) << 8;
                        filterHistory1[slot] = filterHistory2[slot] = 0;
                        adpcmStep[slot] = 127;
                        adpcmSample[slot] = 0;
                        if (((control >> 7) & 3) >= 2)
                            adpcmSample[slot] = DecodeAdpcm((uint)((control & 0x7F) << 16 | r[b + 4] | r[b + 5] << 8),
                                0, 0, 127, out adpcmStep[slot]);
                    }
                    else
                    {
                        envelopePhase[slot] = Release;
                        filterPhase[slot] = Release;
                    }
                }

                if (envelopePhase[slot] == Release && envelopeLevel[slot] == 0x3FF)
                    continue;
                voices++;

                int envelopeRates = r[b + 0x10] | r[b + 0x11] << 8;
                int decay = r[b + 0x14] | r[b + 0x15] << 8;
                int pitch = r[b + 0x18] | r[b + 0x19] << 8;
                int lfo = r[b + 0x1C] | r[b + 0x1D] << 8;
                int octave = (((pitch >> 11) & 15) ^ 8) - 8;
                int krs = (decay >> 10) & 15;
                int keyScale = krs == 15 ? 0 : Math.Clamp(krs + octave, 0, 15);

                //---------------------------------------------------------------- Envelope
                {
                    int phase = envelopePhase[slot];
                    int level = envelopeLevel[slot];
                    int rateNoScale = phase switch
                    {
                        Attack => envelopeRates & 31,
                        Decay1 => (envelopeRates >> 6) & 31,
                        Decay2 => (envelopeRates >> 11) & 31,
                        _ => decay & 31
                    };
                    int rate = Math.Min(0x1F, keyScale + rateNoScale);
                    int wait = (0x18 - Math.Min(0x18, rate)) >> 1;
                    int shiftAdjust = rate < 0x18 ? rate & 1 : 0;
                    bool clock = rateNoScale != 0 &&
                        (((counterChange | (counterChange >> shiftAdjust)) >> (wait + shiftAdjust)) & 1) != 0;
                    if (phase == Attack && rateNoScale + keyScale >= 0x20)
                        clock = false;
                    if (clock)
                    {
                        int increment = phase == Attack ? ~level : 16;
                        int limited = Math.Max(0x18, Math.Min(0x1E, rate));
                        int shift = ((0x20 - limited) >> 1) + (limited & 1 & (int)(counter >> (wait + 1)));
                        envelopeLevel[slot] = Math.Clamp(level + (increment >> shift), 0, 0x3FF);
                    }
                    // Phase transitions compare the level from before this sample's step.
                    if (phase == Decay1)
                    {
                        if ((level >> 5) == ((decay >> 5) & 31))
                            envelopePhase[slot] = Decay2;
                    }
                    else if (phase == Attack)
                    {
                        bool loopLink = (decay & 0x4000) != 0;
                        if (loopLink ? loopSaved[slot] || currentAddress[slot] >= (uint)(r[b + 8] | r[b + 9] << 8) : level == 0)
                            envelopePhase[slot] = Decay1;
                    }
                }

                //---------------------------------------------------------------- Filter envelope
                // FLV0 -> FLV1 at FAR, -> FLV2 at FD1R, -> FLV3 at FD2R; key off -> FLV4 at FRR.
                // Rates are clocked as the amplitude envelope's, over the 13-bit cutoff range.
                {
                    int phase = filterPhase[slot];
                    int filterRates1 = r[b + 0x40] | r[b + 0x41] << 8, filterRates2 = r[b + 0x44] | r[b + 0x45] << 8;
                    int rateNoScale = phase switch
                    {
                        Attack => (filterRates1 >> 8) & 31,
                        Decay1 => filterRates1 & 31,
                        Decay2 => (filterRates2 >> 8) & 31,
                        _ => filterRates2 & 31
                    };
                    int targetRegister = b + 0x30 + phase * 4;
                    int target = r[targetRegister] | (r[targetRegister + 1] & 0x1F) << 8;
                    int level = filterLevel[slot];
                    int rate = Math.Min(0x1F, keyScale + rateNoScale);
                    int wait = (0x18 - Math.Min(0x18, rate)) >> 1;
                    int shiftAdjust = rate < 0x18 ? rate & 1 : 0;
                    if (rateNoScale != 0 && level != target &&
                        (((counterChange | (counterChange >> shiftAdjust)) >> (wait + shiftAdjust)) & 1) != 0)
                    {
                        int limited = Math.Max(0x18, Math.Min(0x1E, rate));
                        int step = (16 >> (((0x20 - limited) >> 1) + (limited & 1 & (int)(counter >> (wait + 1))))) << 3;
                        level = level < target ? Math.Min(target, level + step) : Math.Max(target, level - step);
                        filterLevel[slot] = level;
                    }
                    if (level == target && phase < Decay2)
                        filterPhase[slot] = (byte)(phase + 1);
                }

                //---------------------------------------------------------------- LFO
                if (--lfoTimer[slot] == 0)
                {
                    lfoCounter[slot]++;
                    int frequency = (lfo >> 10) & 31;
                    lfoTimer[slot] = (ushort)((((8 - (frequency & 3)) << 7) >> (frequency >> 2)) - 4);
                }
                if ((lfo & 0x8000) != 0)
                    lfoCounter[slot] = 0;
                int lfoValue = lfoCounter[slot];
                int pitchLfo = 0;
                int pitchDepth = (lfo >> 5) & 7;
                if (pitchDepth != 0)
                {
                    int wave = ((lfo >> 8) & 3) switch
                    {
                        0 => (sbyte)(lfoValue & 0xFE),
                        1 => (sbyte)((lfoValue & 0x80) != 0 ? 0x80 : 0x7E),
                        2 => (sbyte)((((lfoValue & 0x3F) ^ ((lfoValue & 0x40) != 0 ? 0x3F : 0) ^ ((lfoValue & 0x80) != 0 ? 0x7F : 0)) << 1) & 0xFF),
                        _ => (sbyte)(lfsr & 0xFE)
                    };
                    wave >>= 7 - pitchDepth;
                    pitchLfo = ((0x40 ^ ((pitch & 0x3FF) >> 4)) * wave) >> 6;
                }
                int amplitudeLfo = 0;
                int amplitudeDepth = lfo & 7;
                if (amplitudeDepth != 0)
                {
                    int wave = ((lfo >> 3) & 3) switch
                    {
                        0 => lfoValue & 0xFE,
                        1 => ((sbyte)lfoValue >> 7) & 0xFE,
                        2 => ((lfoValue ^ ((sbyte)lfoValue >> 7)) << 1) & 0xFF,
                        _ => (int)(lfsr & 0xFE)
                    };
                    amplitudeLfo = wave >> (7 - amplitudeDepth);
                }
                lfsr = (lfsr >> 1) | (((lfsr >> 5) ^ lfsr) & 1) << 16;

                //---------------------------------------------------------------- Waveform
                int format = (control >> 7) & 3;
                uint startAddress = (uint)((control & 0x7F) << 16 | r[b + 4] | r[b + 5] << 8);
                uint loopStart = (uint)(r[b + 8] | r[b + 9] << 8);
                uint loopEndAddress = (uint)(r[b + 0xC] | r[b + 0xD] << 8);
                bool loop = (control & 0x200) != 0;
                uint address = currentAddress[slot];
                int interpolation = (int)(phaseFraction[slot] >> 8) & 0x3F;
                bool atEnd = address + 1 >= loopEndAddress;
                uint next = atEnd && loop ? loopStart : address + 1;
                bool silenceNext = atEnd && !loop;
                int sample;
                if (format == 0)
                {
                    // 16-bit PCM with linear interpolation toward the next sample.
                    uint a0 = (startAddress + address * 2) & 0x1FFFFE;
                    uint a1 = (startAddress + next * 2) & 0x1FFFFE;
                    int first = (short)(WaveRam[a0] | WaveRam[a0 + 1] << 8);
                    int second = silenceNext ? 0 : (short)(WaveRam[a1] | WaveRam[a1 + 1] << 8);
                    sample = (first * (0x40 - interpolation) + second * interpolation) >> 6;
                }
                else if (format == 1)
                {
                    // 8-bit PCM.
                    int first = (sbyte)WaveRam[(startAddress + address) & 0x1FFFFF] << 8;
                    int second = silenceNext ? 0 : (sbyte)WaveRam[(startAddress + next) & 0x1FFFFF] << 8;
                    sample = (first * (0x40 - interpolation) + second * interpolation) >> 6;
                }
                else
                {
                    sample = adpcmSample[slot];
                    // Preview the next nibble without advancing the predictor. A one-shot
                    // ends in silence, even if another sound follows it in wave RAM.
                    if (interpolation != 0)
                    {
                        int second = silenceNext ? 0 :
                            NextAdpcm(slot, startAddress, next, atEnd && format == 2, out _);
                        sample += (second - sample) * interpolation >> 6;
                    }
                }
                if ((control & 0x400) != 0)
                    sample = (short)(lfsr << 8); // SSCTL: noise

                // Resonant 2-pole low-pass at the filter envelope's cutoff (LPOFF bypasses it).
                if ((r[b + 0x28] & 0x20) == 0)
                {
                    int cutoff = filterLevel[slot];
                    int resonance = FilterResonance[r[b + 0x28] & 31];
                    int filtered = (cutoff * sample + (0x2000 - cutoff + resonance) * filterHistory1[slot] - resonance * filterHistory2[slot]) >> 13;
                    filtered = Math.Clamp(filtered, -32768, 32767);
                    filterHistory2[slot] = filterHistory1[slot];
                    filterHistory1[slot] = filtered;
                    sample = filtered;
                }

                // Apply this sample's level before reaching LEA can silence the slot.
                int attenuation = Math.Min(0x3FF, envelopeLevel[slot] + (r[b + 0x29] << 2) + amplitudeLfo);
                sample = sample * ((attenuation & 0x3F) ^ 0x7F) >> ((attenuation >> 6) + 7);

                // Advance the playback address; loop or stop at LEA.
                phaseFraction[slot] += (uint)((((0x400 ^ (pitch & 0x3FF)) + pitchLfo) << (octave + 8)) >> 4);
                uint steps = phaseFraction[slot] >> 14;
                phaseFraction[slot] &= 0x3FFF;
                for (uint k = 0; k < steps; k++)
                {
                    address++;
                    bool reachedEnd = address >= loopEndAddress;
                    if (reachedEnd)
                    {
                        loopEnd[slot] = true;
                        if (!loop)
                        {
                            // One-shot end: the slot falls silent and drops its KYONB, so the next
                            // KYONEX, for any slot, does not start it again.
                            r[b + 1] &= 0xBF;
                            envelopePhase[slot] = Release;
                            envelopeLevel[slot] = 0x3FF;
                            address = loopEndAddress;
                            break;
                        }
                        address = loopStart + (address - loopEndAddress);
                    }
                    if (format >= 2)
                    {
                        adpcmSample[slot] = NextAdpcm(slot, startAddress, address, reachedEnd && format == 2, out adpcmStep[slot]);
                        if (address == loopStart && !loopSaved[slot])
                        {
                            loopSample[slot] = adpcmSample[slot];
                            loopStep[slot] = adpcmStep[slot];
                            loopSaved[slot] = true;
                        }
                    }
                    else if (address == loopStart)
                        loopSaved[slot] = true;
                }
                currentAddress[slot] = address;

                //---------------------------------------------------------------- Mix
                int direct = r[b + 0x24] | r[b + 0x25] << 8;
                int index = (((direct >> 8) & 15) << 5 | (mono ? 0 : direct & 31)) * 2;
                left += sample * PanVolume[index] >> 14;
                right += sample * PanVolume[index + 1] >> 14;
                // DSP send: ISEL selects the MIXS input, IMXL its level (3 dB steps).
                int send = r[b + 0x20];
                if (dspRunning && (send & 0xF0) != 0)
                {
                    ref int mix = ref mixInputs[send & 15];
                    // Keep four fractional bits for MIXS. Shifting before multiplying
                    // would overflow a signed 32-bit product on loud sends.
                    int contribution = sample * PanVolume[(send >> 4) << 6] >> 10;
                    mix = (mix + contribution) & 0xFFFFF;
                }
            }

            // Effect outputs EFREG 0-15 through EFSDL/EFPAN.
            if (dspRunning)
            {
                for (int k = 0; k < 16; k++)
                {
                    int effect = (short)(r[0x4580 + k * 4] | r[0x4581 + k * 4] << 8);
                    int control = r[0x2000 + k * 4] | r[0x2001 + k * 4] << 8;
                    if (effect == 0 || (control & 0xF00) == 0) continue;
                    int index = (((control >> 8) & 15) << 5 | (mono ? 0 : control & 31)) * 2;
                    left += effect * PanVolume[index] >> 14;
                    right += effect * PanVolume[index + 1] >> 14;
                }
            }
            keyExecute = false;
            ActiveVoices = voices;
            SamplesOut++;

            // CD-DA direct mix through the EXTS EFSDL/EFPAN levels.
            if (cdLeft != 0 || cdRight != 0)
            {
                int exts0 = r[0x2040] | r[0x2041] << 8, exts1 = r[0x2044] | r[0x2045] << 8;
                int index0 = (((exts0 >> 8) & 15) << 5 | (mono ? 0 : exts0 & 31)) * 2;
                int index1 = (((exts1 >> 8) & 15) << 5 | (mono ? 0 : exts1 & 31)) * 2;
                left += (cdLeft * PanVolume[index0] >> 14) + (cdRight * PanVolume[index1] >> 14);
                right += (cdLeft * PanVolume[index0 + 1] >> 14) + (cdRight * PanVolume[index1 + 1] >> 14);
            }

            // Master volume (MVOL, 3 dB per step).
            int master = r[0x2800] & 15;
            int masterVolume = PanVolume[(master << 5) * 2];
            left = (int)((long)left * masterVolume >> 14);
            right = (int)((long)right * masterVolume >> 14);

            // Sample-interval interrupt (bit 10).
            scipd |= 0x400;
            mcipd |= 0x400;
            if ((scieb & 0x400) != 0) UpdateArmInterrupt();
            if ((mcieb & 0x400) != 0) hw.holly.SetExternal(Holly.EXT_AICA, true);

            AudioOutput?.Invoke((short)Math.Clamp(left, short.MinValue, short.MaxValue),
                (short)Math.Clamp(right, short.MinValue, short.MaxValue));
        }
    }
}
