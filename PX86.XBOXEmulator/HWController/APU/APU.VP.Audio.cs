using System.Numerics;
using System.Runtime.Intrinsics;

namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class APU
    {
        private readonly uint[] pitchPhase = new uint[256];
        private readonly uint[] streamSegment = new uint[256];
        private readonly uint[] frameVoices = new uint[256];
        private readonly byte[] frameLists = new byte[256];
        private readonly double[] mixBins = new double[32 * 32];
        private readonly uint[] routeBins = new uint[8];
        private readonly double[] routeGain = new double[8];
        private readonly double[] multipassSamples = new double[32];
        private readonly double[] dryLeft = new double[32], dryRight = new double[32], wetLeft = new double[32], wetRight = new double[32];
        // Two state-variable integrator histories per voice/channel. The
        // digital filter is a floating-point model, not a bit-exact MCPX model.
        private readonly double[] filterI1 = new double[256 * 2], filterI2 = new double[256 * 2];
        private readonly double[] filterA1 = new double[2], filterA2 = new double[2], filterA3 = new double[2];

        private void SetLowPass(int channel, uint coefficients, double modulation)
        {
            // FC = 2*sin(pi*frequency/48000), encoded in logarithmic units.
            double fc = Math.Clamp(Math.Pow(2, ((short)coefficients + modulation) / 4096.0), 0.00390625, 1.0);
            double damping = Math.Clamp((coefficients >> 16) / 32768.0, 0.079407, 1.0);
            double g = Math.Tan(Math.Asin(fc * 0.5));
            double a1 = 1.0 / (1.0 + g * (g + damping));
            filterA1[channel] = a1; filterA2[channel] = g * a1; filterA3[channel] = g * g * a1;
        }
        private double LowPass(uint voice, int channel, double input)
        {
            int i = (int)voice * 2 + channel;
            double v3 = input - filterI2[i];
            double v1 = filterA1[channel] * filterI1[i] + filterA2[channel] * v3;
            double v2 = filterI2[i] + filterA2[channel] * filterI1[i] + filterA3[channel] * v3;
            filterI1[i] = 2 * v1 - filterI1[i];
            filterI2[i] = 2 * v2 - filterI2[i];
            return Math.Clamp(v2, -1.0, 1.0);
        }
        private readonly byte[] adpcmBytes = new byte[36 * 2];
        private static readonly int[] adpcmStep = [7,8,9,10,11,12,13,14,16,17,19,21,23,25,28,31,34,37,41,45,50,55,60,66,73,80,88,97,107,118,130,143,157,173,190,209,230,253,279,307,337,371,408,449,494,544,598,658,724,796,876,963,1060,1166,1282,1411,1552,1707,1878,2066,2272,2499,2749,3024,3327,3660,4026,4428,4871,5358,5894,6484,7132,7845,8630,9493,10442,11487,12635,13899,15289,16818,18500,20350,22385,24623,27086,29794,32767];
        private static readonly int[] adpcmIndex = [-1,-1,-1,-1,2,4,6,8];

        private unsafe int ReadRAM(ulong address, int bytes, out uint value)
        {
            value = 0;
            if ((uint)bytes > 4 || address > Memory.RAM.SIZE_RAM - (uint)bytes) return -2;
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess((uint)address, bytes, false);
            fixed (byte* backing = ram.MainRAM)
            {
                byte* p = backing + (int)address;
                value = bytes switch { 1 => *p, 2 => *(ushort*)p, 3 => (uint)*(ushort*)p | (uint)p[2] << 16, 4 => *(uint*)p, _ => 0u };
            }
            return 0;
        }
        // Buffer page last translated, for the voice frame being mixed.
        private ulong voicePage = ulong.MaxValue, voicePhysical;
        private int ReadVoiceData(bool stream, ulong address, int bytes, out uint value)
        {
            value = 0;
            if (stream) return ReadRAM(address, bytes, out value);
            // Buffer offsets are virtual to the VP, translated independently at
            // each 4 KiB boundary. No CPU virtual-address translation is involved.
            if (address + (uint)bytes > 0x100000000ul) return -2;
            if (address >> 12 == voicePage && (address & 4095) + (uint)bytes <= 4096) return ReadRAM(voicePhysical + (address & 4095), bytes, out value);
            for (int i = 0; i < bytes;)
            {
                ulong linear = address + (uint)i;
                ulong entry = (ulong)registers[0x2030 / 4] + (linear >> 12) * 8;
                if (ReadRAM(entry, 4, out uint page) < 0) return -2;
                if (!PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive) { voicePage = linear >> 12; voicePhysical = page & 0xFFFFF000u; }
                int part = Math.Min(bytes - i, 4096 - (int)(linear & 4095));
                if (ReadRAM((page & 0xFFFFF000u) + (linear & 4095), part, out uint data) < 0) return -2;
                value |= data << (i * 8);
                i += part;
            }
            return 0;
        }
        // Block each voice decoded last: its bytes, the samples decoded so far and where decoding stands.
        private readonly byte[] adpcmBlock = new byte[256 * 72];
        private readonly short[] adpcm = new short[256 * 128];
        private readonly int[] adpcmChannels = new int[256], adpcmDecoded = new int[256];
        private readonly int[] adpcmLast = new int[256 * 2], adpcmStepIndex = new int[256 * 2];
        private static readonly int[] adpcmDelta = BuildADPCMDelta();
        private static int[] BuildADPCMDelta()
        {
            var table = new int[adpcmStep.Length * 8];
            for (int i = 0; i < table.Length; i++)
            {
                int step = adpcmStep[i >> 3];
                table[i] = step / 8 + ((i & 1) != 0 ? step / 4 : 0) + ((i & 2) != 0 ? step / 2 : 0) + ((i & 4) != 0 ? step : 0);
            }
            return table;
        }
        private int ReadADPCM(uint voice, bool stream, ulong address, int channels)
        {
            int bytes = channels * 36;
            if (ReadVoiceData(stream, address, 4, out uint word) < 0) return -2;
            ulong physical = stream ? address : voicePhysical + (address & 4095);
            if (!PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive && physical + (uint)bytes <= Memory.RAM.SIZE_RAM &&
                (stream || address >> 12 == voicePage && (address & 4095) + (uint)bytes <= 4096))
                ((ReadOnlySpan<byte>)ram.MainRAM.Slice((int)physical, bytes)).CopyTo(adpcmBytes);
            else
                for (int i = 0; i < bytes; i += 4)
                {
                    if (i != 0 && ReadVoiceData(stream, address + (uint)i, 4, out word) < 0) return -2;
                    for (int n = 0; n < 4; n++) adpcmBytes[i + n] = (byte)(word >> (n * 8));
                }
            Span<byte> block = adpcmBlock.AsSpan((int)voice * 72, bytes);
            if (adpcmChannels[voice] == channels && block.SequenceEqual(adpcmBytes.AsSpan(0, bytes))) return 0;
            adpcmBytes.AsSpan(0, bytes).CopyTo(block);
            adpcmChannels[voice] = channels;
            // Xbox IMA blocks have a four-byte header per channel followed by
            // eight groups of four bytes per channel. The predictor is sample 0.
            for (int ch = 0; ch < channels; ch++)
            {
                int header = ch * 4, slot = (int)voice * 2 + ch;
                int predictor = (short)(block[header] | block[header + 1] << 8);
                // The decoder saturates the step index; a block that is not
                // filled yet (stream data still arriving) must not stop the VP.
                adpcmStepIndex[slot] = Math.Min((int)block[header + 2], adpcmStep.Length - 1);
                adpcmLast[slot] = predictor;
                adpcm[(int)voice * 128 + ch] = (short)predictor;
            }
            adpcmDecoded[voice] = 1;
            return 0;
        }
        // Decodes the voice's block up to and including the given sample.
        private void DecodeADPCM(uint voice, int channels, int last)
        {
            ReadOnlySpan<byte> data = adpcmBlock.AsSpan((int)voice * 72 + 4 * channels, 32 * channels);
            Span<short> samples = adpcm.AsSpan((int)voice * 128, 128);
            int first = adpcmDecoded[voice] - 1;
            for (int ch = 0; ch < channels; ch++)
            {
                int slot = (int)voice * 2 + ch, predictor = adpcmLast[slot], index = adpcmStepIndex[slot];
                for (int n = first; n < last; n++)
                {
                    int code = data[(n / 8 * channels + ch) * 4 + (n & 7) / 2] >> ((n & 1) * 4) & 15;
                    int delta = adpcmDelta[index * 8 + (code & 7)], sign = -(code >> 3);
                    predictor = Math.Clamp(predictor + ((delta ^ sign) - sign), -32768, 32767);
                    index = Math.Clamp(index + adpcmIndex[code & 7], 0, 88);
                    samples[(n + 1) * channels + ch] = (short)predictor;
                }
                adpcmLast[slot] = predictor; adpcmStepIndex[slot] = index;
            }
            adpcmDecoded[voice] = last + 1;
        }
        private int VoiceSample(uint voice, bool stream, ulong address, uint position, uint format, ref uint cachedBlock, out double left, out double right)
        {
            left = right = 0;
            int channels = (format & 0x08000000) != 0 ? 2 : 1;
            int stride = (int)((format >> 16) & 31) + 1;
            int container = (int)(format >> 30), size = (int)(format >> 28 & 3);
            if (container == 2)
            {
                if (stride != channels) return -2;
                uint block = position >> 6;
                if (cachedBlock != block)
                {
                    if (ReadADPCM(voice, stream, address + block * (ulong)(36 * channels), channels) < 0) return -2;
                    cachedBlock = block;
                }
                int i = (int)(position & 63);
                if (i >= adpcmDecoded[voice]) DecodeADPCM(voice, channels, i);
                i = (int)voice * 128 + i * channels;
                left = adpcm[i] / 32768.0;
                right = channels == 2 ? adpcm[i + 1] / 32768.0 : left;
                return 0;
            }
            int containerBytes = 1 << (container == 3 ? 2 : container);
            int sampleBytes = size < 2 ? 1 << size : 4;
            if (stride < channels || sampleBytes > containerBytes) return -2;
            ulong a = address + (ulong)position * (uint)(stride * containerBytes);
            for (int ch = 0; ch < channels; ch++)
            {
                if (ReadVoiceData(stream, a + (uint)(ch * containerBytes), sampleBytes, out uint value) < 0) return -2;
                double sample = size switch
                {
                    0 => ((int)(value & 255) - 128) / 128.0,
                    1 => (short)value / 32768.0,
                    // 24 bits left-justified in the 32-bit container, as the DSP DMA
                    // (format 2) writes them.
                    2 => ((int)value >> 8) / 8388608.0,
                    _ => (int)value / 2147483648.0
                };
                if (ch == 0) left = sample; else right = sample;
            }
            if (channels == 1) right = left;
            return 0;
        }
        private static double Envelope(ref uint stage, ref uint count, ref uint level, uint rates, uint holdDecay, uint release)
        {
            // One envelope count per 32-sample frame, programmed rates in
            // units of sixteen frames. Decay is exponential, not linear.
            uint attack = (rates & 0xFFF) << 4;
            uint hold = (holdDecay >> 12 & 0xFFF) << 4, decay = (holdDecay & 0xFFF) << 4;
            uint sustain = holdDecay >> 24, releaseTime = (release & 0xFFF) << 4;
            for (int transition = 0; transition < 7; transition++)
            {
                switch (stage)
                {
                    // OFF disables modulation; it does not silence an active voice.
                    case 0: count = 0; level = 255; return 1;
                    case 1:
                        level = 0;
                        if (count > 0) { count--; return 0; }
                        stage = 2; count = 0; continue;
                    case 2:
                        if (count >= attack) { level = 255; stage = 3; count = hold; continue; }
                        level = count * 255 / attack; count++; return level / 255.0;
                    case 3:
                        level = 255;
                        if (count > 0) { count--; return 1; }
                        stage = 4; count = decay; continue;
                    case 4:
                        if (count == 0 || decay == 0 || count > decay) { stage = 5; count = 0; continue; }
                        double amplitude = Math.Exp(-7.5 * (decay - count) / decay);
                        if (amplitude <= sustain / 255.0) { stage = 5; count = 0; continue; }
                        level = (uint)Math.Clamp(amplitude * 255, 0, 255); count--; return amplitude;
                    case 5: level = sustain; count = 0; return level / 255.0;
                    case 6:
                        if (count == 0 || releaseTime == 0) { stage = 7; level = 0; return 0; }
                        double fade = Math.Min(count / (double)releaseTime, 1) * level / 255.0;
                        count--; return fade;
                    case 7: count = level = 0; return 0;
                    default: count = level = 0; return 0;
                }
            }
            return 0;
        }
        // Route attenuation 10^(-v/1280) for every 12-bit volume (0xFFF mutes).
        private static readonly double[] routeAttenuation = BuildRouteAttenuation();
        private static double[] BuildRouteAttenuation()
        {
            var table = new double[4096];
            for (int v = 0; v < table.Length; v++) table[v] = Math.Pow(10, -(double)v / 1280.0);
            return table;
        }
        private static ReadOnlySpan<byte> voiceWords => [0, 4, 0x18, 0x20, 0x24, 0x58, 0x5C, 0x7C, 0x34, 8, 12, 16, 20, 0x6C, 0x60, 0x64, 0x68];
        private int VoiceFrame(uint voice, uint list)
        {
            if (VoiceRead(voice, 0x54, out uint state) < 0) return -2;
            if ((state & 0x00200000) == 0 || (state & 0x00040000) != 0 || voiceLocked[voice]) return 0;
            // The first read checked the voice number and the alignment.
            ulong record = (ulong)registers[0x202C / 4] + voice * 128ul;
            if (record + 128 > Memory.RAM.SIZE_RAM) return -2;
            ReadOnlySpan<uint> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(ram.MainRAM.Slice((int)record, 128));
            if (PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceActive)
                foreach (byte offset in voiceWords) PX86.XBOXEmulator.Debugger.MemoryWatches.DeviceAccess((uint)record + offset, 4, false);
            uint bins = words[0 / 4], format = words[4 / 4], misc = words[0x18 / 4], baseAddress = words[0x20 / 4];
            uint loopOffset = words[0x24 / 4], current = words[0x58 / 4], end = words[0x5C / 4], pitchLink = words[0x7C / 4];
            uint counts = words[0x34 / 4], env0 = words[8 / 4], enva = words[12 / 4], env1 = words[16 / 4];
            uint envf = words[20 / 4], release = words[0x6C / 4], volA = words[0x60 / 4], volB = words[0x64 / 4];
            uint volC = words[0x68 / 4];
            bool multipass = (format & 0x00200000) != 0;
            bool stereo = (format & 0x08000000) != 0;
            uint filterMode = (misc >> 16) & 3;
            // The first 64 hardware voices use the HRTF routes independently of their list membership.
            bool spatial = voice < 64;
            // FMODE, 3D voices: 1 DLS2+I3DL2, 2 ParaEQ+I3DL2, 3 I3DL2. 2D voices:
            // 0 bypass, 1 DLS2, 2 ParaEQ, 3 DLS2+ParaEQ (mono) / bypass (stereo).
            // I3DL2 sends are the guest's GP/EP DSP programs. The parametric EQ
            // coefficient format is undocumented: that stage passes the voice
            // through unfiltered (as xemu does) instead of stopping the console.
            bool lowPass = spatial || stereo ? filterMode == 1 : (filterMode & 1) != 0;
            uint hrtfHandle = 0xFFFF;
            if (spatial)
            {
                if (VoiceRead(voice, 0x1C, out hrtfHandle) < 0) return -2;
                hrtfHandle &= 0xFFFF;
                if (hrtfHandle != 0xFFFF && hrtfHandle >= 128) return -2;
                SetHrtf(voice, hrtfHandle);
            }
            uint filterLeft = 0, filterRight = 0;
            if (lowPass && (VoiceRead(voice, 0x74, out filterLeft) < 0 ||
                VoiceRead(voice, 0x78, out filterRight) < 0)) return -2;
            uint ea = state >> 28, ef = state >> 24 & 15;
            uint ec = counts & 0xFFFF, fc = counts >> 16;
            uint el = current >> 24, fl = end >> 24;
            double gain = Envelope(ref ea, ref ec, ref el, env0, enva, release);
            double filterEnvelope = Envelope(ref ef, ref fc, ref fl, env1, envf, misc);
            // FORCE_RELEASE (7) ends the voice, not the envelope modulation.
            // OFF (0) means unity modulation on an active voice, so converting
            // 7 into 0 without clearing ACTIVE resurrects the voice at full gain.
            if (ea == 7) return VoiceOff(voice);
            uint pos = current & 0xFFFFFF, ebo = end & 0xFFFFFF, lbo = loopOffset & 0xFFFFFF;
            bool stream = (format & 0x01000000) != 0, loop = (format & 0x02000000) != 0;
            uint cachedBlock = uint.MaxValue;
            voicePage = ulong.MaxValue;
            ulong address = baseAddress & 0xFFFFFF;
            uint ratio = (uint)Math.Clamp(Math.Round(Math.Pow(2, ((short)(pitchLink >> 16) + (sbyte)(env0 >> 24) * 32 * filterEnvelope) / 4096.0) * 65536), 1, uint.MaxValue);
            uint phase = pitchPhase[voice];
            if (lowPass)
            {
                double modulation = (sbyte)(env1 >> 24) * 32 * filterEnvelope;
                SetLowPass(0, filterLeft, modulation);
                SetLowPass(1, stereo ? filterRight : filterLeft, modulation);
            }
            if (multipass)
            {
                int source = (int)((format >> 16) & 31) * 32;
                // Snapshot all 32 input samples before clearing or writing any
                // destination. A voice may route back into its own source bin.
                Array.Copy(mixBins, source, multipassSamples, 0, 32);
                if ((format & 0x04000000) != 0) Array.Clear(mixBins, source, 32);
            }
            bool done = false, segmentReady = false;
            // Decode the eight routing targets and their 12-bit attenuations.
            uint packed6 = (volA & 15) | ((volB & 15) << 4) | ((volC & 15) << 8);
            uint packed7 = (volA >> 16 & 15) | ((volB >> 16 & 15) << 4) | ((volC >> 16 & 15) << 8);
            for (int output = 0; output < 8; output++)
            {
                uint bin = output switch { < 3 => bins >> (output * 5) & 31, < 6 => bins >> (16 + (output - 3) * 5) & 31, _ => format >> ((output - 6) * 5) & 31 };
                uint volume = output switch { 0 => volA >> 4 & 0xFFF, 1 => volA >> 20, 2 => volB >> 4 & 0xFFF, 3 => volB >> 20, 4 => volC >> 4 & 0xFFF, 5 => volC >> 20, 6 => packed6, _ => packed7 };
                if (spatial && output < 4) bin = hrtfSubmix >> (output * 8) & 31;
                routeBins[output] = bin;
                // Apply the destination mix-bin's programmed headroom here.
                // The voice-format field is not an additional routing shift
                // in the available MCPX reference mixer; do not count it twice.
                uint headroom = spatial && output < 4 ? hrtfHeadroom : submixHeadroom[bin];
                routeGain[output] = volume == 0xFFF ? 0 : gain * routeAttenuation[volume] / (1u << (int)headroom);
            }
            // The interpolation partner decoded for one output sample is the
            // next one's current sample while the source data stays the same.
            uint memoPos = uint.MaxValue; ulong memoAddress = 0; double memoLeft = 0, memoRight = 0;
            int mixed = 0;
            for (int sample = 0; sample < 32 && !done; sample++)
            {
                if (!multipass && stream && !segmentReady)
                {
                    while (!segmentReady)
                    {
                        uint ssl = streamIndex[voice] == 0 ? sslA[voice] : sslB[voice];
                        if (streamSegment[voice] >= (ssl & 255))
                        {
                            if ((format & 0x00800000) != 0) { pos = 0; break; }
                            done = true; break;
                        }
                        ulong entry = (ulong)registers[0x2034 / 4] + ((ulong)(ssl >> 8) + streamSegment[voice]) * 8;
                        if (ReadRAM(entry, 4, out uint start) < 0 || ReadRAM(entry + 4, 4, out uint length) < 0) return -2;
                        if ((length & 0xFFFF) == 0 || (length >> 16 & 3) != (format >> 30) || (length >> 18 & 31) != (format >> 16 & 31) || (length >> 23 & 1) != (format >> 27 & 1))
                        {
                            LastError = $"Xbox MCPX APU VP voice {voice:X4}: stream descriptor does not match the voice. ssl={ssl:X8} index={streamIndex[voice]} segment={streamSegment[voice]} entry={entry:X8} start={start:X8} control={length:X8} format={format:X8}.";
                            return -2;
                        }
                        address = start; ebo = (length & 0xFFFF) - 1;
                        cachedBlock = uint.MaxValue;
                        if (pos <= ebo) { segmentReady = true; break; }
                        // A pitch step may span more than one descriptor.
                        pos -= ebo + 1;
                        streamSegment[voice]++;
                        if (streamSegment[voice] >= (ssl & 255))
                        {
                            if (Notify(2 + voice * 4 + streamIndex[voice], 1, true) < 0) return -2;
                            streamIndex[voice] ^= 1; streamSegment[voice] = 0;
                        }
                    }
                    if (!segmentReady) break;
                }
                double left, right;
                if (multipass) left = right = multipassSamples[sample];
                else
                {
                    if (pos > ebo) return -2;
                    if (pos == memoPos && address == memoAddress) { left = memoLeft; right = memoRight; }
                    else if (VoiceSample(voice, stream, address, pos, format, ref cachedBlock, out left, out right) < 0) return -2;
                    // The fractional pitch accumulator previously selected only
                    // the integer sample, producing staircase distortion.
                    // Do not read outside a streaming descriptor or sample range.
                    if (phase != 0 && (pos < ebo || (!stream && loop && lbo <= ebo)))
                    {
                        uint following = pos < ebo ? pos + 1 : lbo;
                        if (VoiceSample(voice, stream, address, following, format, ref cachedBlock, out double nextLeft, out double nextRight) < 0) return -2;
                        memoPos = following; memoAddress = address; memoLeft = nextLeft; memoRight = nextRight;
                        double fraction = phase / 65536.0;
                        left += (nextLeft - left) * fraction;
                        right += (nextRight - right) * fraction;
                    }
                }
                if (lowPass)
                {
                    left = LowPass(voice, 0, left);
                    right = stereo ? LowPass(voice, 1, right) : left;
                }
                double earLeft = left, earRight = right;
                if (spatial && hrtfHandle != 0xFFFF) HrtfSample(voice, left, right, out earLeft, out earRight);
                dryLeft[sample] = left; dryRight[sample] = right; wetLeft[sample] = earLeft; wetRight[sample] = earRight;
                mixed = sample + 1;
                // Mix-bin input is already at the VP frame rate; it has no
                // guest PCM cursor, sample buffer end, or scatter/gather list.
                if (multipass) continue;
                ulong next = (ulong)phase + ratio;
                phase = (uint)next & 0xFFFF;
                ulong nextPos = (ulong)pos + (next >> 16);
                if (nextPos <= ebo) { pos = (uint)nextPos; continue; }
                if (stream)
                {
                    // Invalidate the local descriptor when advancing to the next segment.
                    uint ssl = streamIndex[voice] == 0 ? sslA[voice] : sslB[voice];
                    streamSegment[voice]++;
                    if (streamSegment[voice] >= (ssl & 255))
                    {
                        if (Notify(2 + voice * 4 + streamIndex[voice], 1, true) < 0) return -2;
                        streamIndex[voice] ^= 1; streamSegment[voice] = 0;
                    }
                    pos = (uint)(nextPos - ebo - 1); cachedBlock = uint.MaxValue; segmentReady = false;
                }
                else if (loop)
                {
                    if (lbo > ebo) return -2;
                    pos = lbo + (uint)((nextPos - ebo - 1) % (ebo - lbo + 1));
                }
                else { pos = ebo; done = true; }
            }
            for (int output = 0; output < 8; output++)
            {
                double level = routeGain[output];
                if (level == 0) continue;
                // The first four 3D routes are the spatial output, front and
                // rear of the left ear, then of the right (HRTF_SUBMIXES names
                // front left, rear left, front right, rear right). The other
                // programmed sends retain their unfiltered source.
                ReadOnlySpan<double> source = (spatial && output < 4 ? (output < 2 ? wetLeft : wetRight) : (output & 1) == 0 ? dryLeft : dryRight).AsSpan(0, mixed);
                Span<double> bin = mixBins.AsSpan((int)routeBins[output] * 32, mixed);
                int i = 0;
                for (; i <= mixed - Vector<double>.Count; i += Vector<double>.Count)
                    (new Vector<double>(bin.Slice(i)) + new Vector<double>(source.Slice(i)) * level).CopyTo(bin.Slice(i));
                for (; i < mixed; i++) bin[i] += source[i] * level;
            }
            pitchPhase[voice] = phase;
            if (VoiceWrite(voice, 0x34, uint.MaxValue, ec | fc << 16) < 0 ||
                VoiceWrite(voice, 0x58, uint.MaxValue, pos | el << 24) < 0 ||
                VoiceWrite(voice, 0x5C, 0xFF000000, fl << 24) < 0 ||
                VoiceWrite(voice, 0x54, 0xFF100000, ea << 28 | ef << 24) < 0) return -2;
            return done ? VoiceOff(voice) : 0;
        }
        private unsafe int MixFrame()
        {
            // Resolve the voice lists before advancing any sample positions.
            // An idle-voice trap suspends this frame before DSP submission;
            // restarting after guest acknowledgement must not mix twice.
            int count = 0;
            for (uint list = 1; list <= 3; list++)
            {
                uint top = 0x2054 + (list - 1) * 12;
                uint voice = registers[top / 4] & 0xFFFF;
                int visited = 0;
                while (voice != 0xFFFF)
                {
                    if (visited++ >= 256 || VoiceRead(voice, 0x7C, out uint link) < 0 ||
                        VoiceRead(voice, 0x54, out uint state) < 0) return -2;
                    uint next = link & 0xFFFF;
                    registers[(top + 4) / 4] = voice;
                    registers[(top + 8) / 4] = next;
                    if ((state & 0x00200000) == 0)
                    {
                        // FETFORCE1.SE2FE_IDLE_VOICE requests a front-end trap.
                        // Keep the list and cursors visible to the guest handler.
                        if ((registers[0x1504 / 4] & 0x8000) != 0)
                        {
                            decodedMethod = 0x8000;
                            decodedParameter = voice;
                            registers[0x1100 / 4] = (registers[0x1100 / 4] & ~0xFE0u) | 0xFE0u;
                            pic.SetInterrupt(PIC.IRQ.APU, IRQ);
                            return 1;
                        }
                    }
                    else
                    {
                        if (count == frameVoices.Length) return -2;
                        frameVoices[count] = voice;
                        frameLists[count++] = (byte)list;
                    }
                    voice = next;
                }
                registers[(top + 4) / 4] = registers[(top + 8) / 4] = 0xFFFF;
            }
            // The VP stalls on a voice the guest has locked (VOICE_LOCK while
            // it rewrites parameters) until it is unlocked; it does not skip
            // it. Skipping left a 32-sample hole per locked frame (up to ~10/s
            // while a stream is updated). Defer the whole frame like a trap: the due frames are
            // kept and mixed once the guest has unlocked the voice.
            for (int i = 0; i < count; i++)
                if (voiceLocked[frameVoices[i]]) return 1;
            // Linked PCM channel pairs have individual buffer bases or stream
            // descriptors but share a frame stride and position. Validate the
            // entire group before mixing: advancing the leading voice first
            // must not cause the follower to start at the next frame.
            uint leader = 0xFFFF;
            for (int i = 0; i < count; i++)
            {
                uint voice = frameVoices[i];
                if (i == 0 || frameLists[i] != frameLists[i - 1]) leader = 0xFFFF;
                if (VoiceRead(voice, 4, out uint format) < 0) return -2;
                if ((format & 0x00400000) == 0) { leader = voice; continue; }
                // For streams VoiceFrame gets the extent from each SSL entry.
                // Leave the channel offsets and completion notifiers per voice.
                bool stream = (format & 0x01000000) != 0;
                uint leaderFormat = 0, leaderPosition = 0;
                if (VoiceRead(voice, 0x58, out uint position) < 0 ||
                    VoiceRead(voice, 0x5C, out uint end) < 0 ||
                    VoiceRead(voice, 0x7C, out uint pitch) < 0) return -2;
                bool compatible = leader != 0xFFFF && (format & 0x00200000) == 0 && (format >> 30) != 2;
                if (compatible)
                {
                    if (VoiceRead(leader, 4, out leaderFormat) < 0 ||
                        VoiceRead(leader, 0x58, out leaderPosition) < 0 ||
                        VoiceRead(leader, 0x5C, out uint leaderEnd) < 0 ||
                        VoiceRead(leader, 0x7C, out uint leaderPitch) < 0 ||
                        VoiceRead(voice, 0x24, out uint loop) < 0 || VoiceRead(leader, 0x24, out uint leaderLoop) < 0 ||
                        VoiceRead(voice, 8, out uint env) < 0 || VoiceRead(leader, 8, out uint leaderEnv) < 0 ||
                        VoiceRead(voice, 0x54, out uint state) < 0 || VoiceRead(leader, 0x54, out uint leaderState) < 0 ||
                        VoiceRead(voice, 0x34, out uint counts) < 0 || VoiceRead(leader, 0x34, out uint leaderCounts) < 0 ||
                        VoiceRead(voice, 0x10, out uint filterEnv) < 0 || VoiceRead(leader, 0x10, out uint leaderFilterEnv) < 0 ||
                        VoiceRead(voice, 0x14, out uint filterRates) < 0 || VoiceRead(leader, 0x14, out uint leaderFilterRates) < 0 ||
                        VoiceRead(voice, 0x18, out uint misc) < 0 || VoiceRead(leader, 0x18, out uint leaderMisc) < 0) return -2;
                    bool sameSourceTiming = stream
                        ? ((format ^ leaderFormat) & 0x00800000) == 0 && streamIndex[voice] == streamIndex[leader] &&
                          streamSegment[voice] == streamSegment[leader] && ((end ^ leaderEnd) & 0xFF000000) == 0
                        : end == leaderEnd && ((loop ^ leaderLoop) & 0xFFFFFF) == 0;
                    compatible = sameSourceTiming && ((format ^ leaderFormat) & 0xF33F0000) == 0 &&
                        ((position ^ leaderPosition) & 0xFFFFFF) == 0 && ((pitch ^ leaderPitch) & 0xFFFF0000) == 0 &&
                        ((env ^ leaderEnv) & 0xFF000000) == 0 && ((state ^ leaderState) & 0x0F040000) == 0 &&
                        filterEnv == leaderFilterEnv && filterRates == leaderFilterRates && ((misc ^ leaderMisc) & 0xFFF) == 0 &&
                        ((counts ^ leaderCounts) & 0xFFFF0000) == 0 && pitchPhase[voice] == pitchPhase[leader] &&
                        voiceLocked[voice] == voiceLocked[leader];
                }
                if (!compatible)
                {
                    LastError = $"Xbox MCPX APU VP voice {voice:X4}: unsupported linked voice configuration. leader={leader:X4} list={frameLists[i]} format={format:X8} position={position:X8} end={end:X8} pitch={pitch:X8} leaderFormat={leaderFormat:X8} leaderPosition={leaderPosition:X8}.";
                    return -2;
                }
            }
            Array.Clear(mixBins);
            for (int i = 0; i < count; i++)
            {
                uint voice = frameVoices[i];
                if (VoiceFrame(voice, frameLists[i]) < 0)
                {
                    if (LastError.Length == 0)
                    {
                        VoiceRead(voice, 4, out uint format);
                        VoiceRead(voice, 0x18, out uint misc);
                        VoiceRead(voice, 0x20, out uint address);
                        VoiceRead(voice, 0x58, out uint pos);
                        VoiceRead(voice, 0x5C, out uint end);
                        LastError = $"Xbox MCPX APU VP voice {voice:X4}: invalid or unsupported sample processing. list={frameLists[i]} format={format:X8} misc={misc:X8} base={address:X8} pos={pos:X8} end={end:X8}.";
                    }
                    return -2;
                }
            }
            bool metrics = SystemMetrics.Enabled;
            int nonzero = 0, peak = 0;
            int first = 0;
            uint* mix = metrics ? null : gp.DataSpan(0, 0x1400, (uint)mixBins.Length);
            if (mix != null)
            {
                // Adding 1.5 * 2^52 rounds to the nearest whole number, ties to even, and leaves it in the low bits.
                var scale = Vector128.Create(8388608.0);
                var bias = Vector128.Create(6755399441055744.0);
                var least = Vector128.Create(-8388608.0);
                var most = Vector128.Create(8388607.0);
                var low = Vector128.Create(0xFFFFFFu);
                fixed (double* bins = mixBins)
                    for (; first < mixBins.Length; first += 4)
                    {
                        var a = Vector128.Min(Vector128.Max(Vector128.Load(bins + first) * scale, least), most) + bias;
                        var b = Vector128.Min(Vector128.Max(Vector128.Load(bins + first + 2) * scale, least), most) + bias;
                        (Vector128.Narrow(Vector128.AsUInt64(a), Vector128.AsUInt64(b)) & low).Store(mix + first);
                    }
            }
            for (int i = first; i < mixBins.Length; i++)
            {
                double scaled = Math.Round(mixBins[i] * 8388608);
                int sample = (int)Math.Clamp(scaled, -8388608, 8388607);
                gp.Write(0, 0x1400 + (uint)i, (uint)sample & 0xFFFFFF);
                if (metrics)
                {
                    if (sample != 0) nonzero++;
                    if (scaled < -8388608 || scaled > 8388607) metricVPClipped++;
                    if (Math.Abs(scaled) > metricVPPreclipPeak)
                    {
                        metricVPPreclipPeak = Math.Abs(scaled);
                        metricVPPeakBin = i / 32; metricVPPeakSample = i % 32;
                    }
                    peak = Math.Max(peak, Math.Abs(sample));
                }
            }
            if (metrics)
            {
                metricVPFrames++;
                metricVPVoices = Math.Max(metricVPVoices, count);
                metricVPNonzero += (uint)nonzero;
                metricVPPeak = Math.Max(metricVPPeak, peak);
            }
            return 0;
        }
    }
}
