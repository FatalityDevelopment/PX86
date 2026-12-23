using System;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.HWController
{
    // SNES S-DSP Gaussian interpolation coefficients.
    // Reference: Shay Green's snes_spc implementation.
    // Coefficients reproduce the original S-DSP hardware behavior.

    // SPC700 DSP: BRR decode, eight voices, envelopes, pitch/noise modulation and echo.
    // Register values belong to APUPorts. ARAM remains byte-backed and authoritative.
    public sealed unsafe partial class DSP
    {
        private const int OutputPeriod = 32;
        private static readonly int[] Rates =
        {
            0, 2048, 1536, 1280, 1024, 768, 640, 512,
            384, 320, 256, 192, 160, 128, 96, 80,
            64, 48, 40, 32, 24, 20, 16, 12,
            10, 8, 6, 5, 4, 3, 2, 1
        };

        private static readonly short[] Gaussian =
        {
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
            1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 1, 2, 2, 2, 2, 2,
            2, 2, 3, 3, 3, 3, 3, 4, 4, 4, 4, 4, 5, 5, 5, 5,
            6, 6, 6, 6, 7, 7, 7, 8, 8, 8, 9, 9, 9, 10, 10, 10,
            11, 11, 11, 12, 12, 13, 13, 14, 14, 15, 15, 15, 16, 16, 17, 17,
            18, 19, 19, 20, 20, 21, 21, 22, 23, 23, 24, 24, 25, 26, 27, 27,
            28, 29, 29, 30, 31, 32, 32, 33, 34, 35, 36, 36, 37, 38, 39, 40,
            41, 42, 43, 44, 45, 46, 47, 48, 49, 50, 51, 52, 53, 54, 55, 56,
            58, 59, 60, 61, 62, 64, 65, 66, 67, 69, 70, 71, 73, 74, 76, 77,
            78, 80, 81, 83, 84, 86, 87, 89, 90, 92, 94, 95, 97, 99, 100, 102,
            104, 106, 107, 109, 111, 113, 115, 117, 118, 120, 122, 124, 126, 128, 130, 132,
            134, 137, 139, 141, 143, 145, 147, 150, 152, 154, 156, 159, 161, 163, 166, 168,
            171, 173, 175, 178, 180, 183, 186, 188, 191, 193, 196, 199, 201, 204, 207, 210,
            212, 215, 218, 221, 224, 227, 230, 233, 236, 239, 242, 245, 248, 251, 254, 257,
            260, 263, 267, 270, 273, 276, 280, 283, 286, 290, 293, 297, 300, 304, 307, 311,
            314, 318, 321, 325, 328, 332, 336, 339, 343, 347, 351, 354, 358, 362, 366, 370,
            374, 378, 381, 385, 389, 393, 397, 401, 405, 410, 414, 418, 422, 426, 430, 434,
            439, 443, 447, 451, 456, 460, 464, 469, 473, 477, 482, 486, 491, 495, 499, 504,
            508, 513, 517, 522, 527, 531, 536, 540, 545, 550, 554, 559, 563, 568, 573, 577,
            582, 587, 592, 596, 601, 606, 611, 615, 620, 625, 630, 635, 640, 644, 649, 654,
            659, 664, 669, 674, 678, 683, 688, 693, 698, 703, 708, 713, 718, 723, 728, 732,
            737, 742, 747, 752, 757, 762, 767, 772, 777, 782, 787, 792, 797, 802, 806, 811,
            816, 821, 826, 831, 836, 841, 846, 851, 855, 860, 865, 870, 875, 880, 884, 889,
            894, 899, 904, 908, 913, 918, 923, 927, 932, 937, 941, 946, 951, 955, 960, 965,
            969, 974, 978, 983, 988, 992, 997, 1001, 1005, 1010, 1014, 1019, 1023, 1027, 1032, 1036,
            1040, 1045, 1049, 1053, 1057, 1061, 1066, 1070, 1074, 1078, 1082, 1086, 1090, 1094, 1098, 1102,
            1106, 1109, 1113, 1117, 1121, 1125, 1128, 1132, 1136, 1139, 1143, 1146, 1150, 1153, 1157, 1160,
            1164, 1167, 1170, 1174, 1177, 1180, 1183, 1186, 1190, 1193, 1196, 1199, 1202, 1205, 1207, 1210,
            1213, 1216, 1219, 1221, 1224, 1227, 1229, 1232, 1234, 1237, 1239, 1241, 1244, 1246, 1248, 1251,
            1253, 1255, 1257, 1259, 1261, 1263, 1265, 1267, 1269, 1270, 1272, 1274, 1275, 1277, 1279, 1280,
            1282, 1283, 1284, 1286, 1287, 1288, 1290, 1291, 1292, 1293, 1294, 1295, 1296, 1297, 1297, 1298,
            1299, 1300, 1300, 1301, 1302, 1302, 1303, 1303, 1303, 1304, 1304, 1304, 1304, 1304, 1305, 1305
        };

        private sealed class Voice
        {
            public readonly short[] decoded = new short[16];
            public int channel;
            public int address;
            public int loop;
            public int index;
            public int pitch;
            public int sampleBefore3;
            public int previous;
            public int previous2;
            public int envelope;
            public int hiddenEnvelope;
            public int phase;
            public int stage;
            public int header;
            public bool enabled;
            public int keyDelay;
            public short sampleBefore;
            public short sampleBefore2;
            public bool decodedOnce;
        }

        private readonly Voice[] voices = new Voice[8];
        private readonly int[] echoLeft = new int[8];
        private readonly int[] echoRight = new int[8];
        private readonly APUPorts ports;
        private readonly AudioSystem output = GameConsole.Audio;
        private int cycleRemainder;
        private int noise = 0x4000;

        private int dspCounter;
        private int echoPosition;
        private int echoLength;
        private byte pendingKeyOn;
        private bool keyPhase;
        public int Volume = 100;

        public DSP(APUPorts ports)
        {
            this.ports = ports;
            for (int i = 0; i < voices.Length; i++)
                voices[i] = new Voice { channel = i };
        }

        public void Reset()
        {
            foreach (Voice voice in voices)
            {
                voice.enabled = false;
                voice.envelope = 0;
                voice.hiddenEnvelope = 0;
                voice.phase = 0;
                voice.index = 16;
                voice.header = 0;
                voice.previous = 0;
                voice.previous2 = 0;
                voice.stage = 0;
                voice.keyDelay = 0;
                voice.sampleBefore = 0;
                voice.sampleBefore2 = 0;
                voice.sampleBefore3 = 0;
                voice.decodedOnce = false;
            }

            cycleRemainder = 0;
            noise = 0x4000;

            dspCounter = 0;
            echoPosition = 0;
            echoLength = 0;
            pendingKeyOn = 0;
            keyPhase = false;
            Array.Clear(echoLeft);
            Array.Clear(echoRight);
            Array.Clear(ports.DSPRegisters);
            ports.DSPRegisters[0x6C] = 0xE0;
            output.Clear();
        }

        private static int Clamp16(int sample)
        {
            return Math.Clamp(sample, -32768, 32767);
        }

        public void QueueKeyOn(byte value)
        {
            ports.DSPRegisters[0x4C] = value;
            pendingKeyOn = value;
        }

        private void KeyOn(int channel)
        {
            Voice voice = voices[channel];
            int baseReg = channel << 4;
            int directory = (ports.DSPRegisters[0x5D] << 8) + (ports.DSPRegisters[baseReg + 4] << 2);
            if (Debugger.MemoryWatches.AramActive) Debugger.MemoryWatches.Dsp(directory, 4, false, 0);
            voice.address = RAM.ARAM[directory & 0xFFFF] | RAM.ARAM[(directory + 1) & 0xFFFF] << 8;
            voice.loop = RAM.ARAM[(directory + 2) & 0xFFFF] | RAM.ARAM[(directory + 3) & 0xFFFF] << 8;
            voice.index = 16;
            voice.phase = 0;
            // A newly keyed voice must not inherit the previous BRR end flag.
            voice.header = 0;
            voice.previous = 0;
            voice.previous2 = 0;
            voice.envelope = 0;
            voice.hiddenEnvelope = 0;
            voice.stage = 1;
            voice.keyDelay = 5;
            voice.sampleBefore = 0;
            voice.sampleBefore2 = 0;
            voice.sampleBefore3 = 0;
            voice.decodedOnce = false;
            voice.enabled = true;
            ports.DSPRegisters[0x7C] &= (byte)~(1 << channel);
        }

        private void Decode(Voice voice)
        {
            if (voice.decodedOnce)
            {
                voice.sampleBefore3 = voice.decoded[13];
                voice.sampleBefore2 = voice.decoded[14];
                voice.sampleBefore = voice.decoded[15];
            }

            int address = voice.address;
            if (Debugger.MemoryWatches.AramActive) Debugger.MemoryWatches.Dsp(address, 9, false, 0);
            int header = RAM.ARAM[address & 0xFFFF];
            int shift = header >> 4;
            int filter = (header >> 2) & 3;
            voice.header = header;

            for (int i = 0; i < 16; i++)
            {
                byte packed = RAM.ARAM[(address + 1 + (i >> 1)) & 0xFFFF];
                int nibble = (i & 1) == 0 ? packed >> 4 : packed & 15;
                if ((nibble & 8) != 0)
                    nibble -= 16;

                int sample = shift <= 12 ? (nibble << shift) >> 1 : nibble < 0 ? -2048 : 0;
                switch (filter)
                {
                    case 1:
                        sample += (voice.previous >> 1) + ((-voice.previous) >> 5);
                        break;
                    case 2:
                        sample += voice.previous - (voice.previous2 >> 1)
                            + ((voice.previous2 >> 1) >> 4) + ((-3 * voice.previous) >> 6);
                        break;
                    case 3:
                        sample += voice.previous - (voice.previous2 >> 1)
                            + ((-13 * voice.previous) >> 7) + ((3 * (voice.previous2 >> 1)) >> 4);
                        break;
                }

                sample = Clamp16(sample);
                sample = (short)(sample << 1);
                voice.decoded[i] = (short)sample;
                voice.previous2 = voice.previous;
                voice.previous = sample;
            }

            voice.index = 0;
            voice.decodedOnce = true;
            voice.address = (address + 9) & 0xFFFF;
        }

        private int Sample(Voice voice)
        {
            if (voice.index >= 16)
            {
                int advance = voice.index - 16;
                if ((voice.header & 1) != 0)
                {
                    ports.DSPRegisters[0x7C] |= (byte)(1 << voice.channel);
                    if ((voice.header & 2) == 0)
                    {
                        voice.enabled = false;
                        return 0;
                    }

                    voice.address = voice.loop;
                }

                Decode(voice);
                voice.index = advance;
            }

            int index = voice.index;
            int first = index >= 3 ? voice.decoded[index - 3]
                : index == 2 ? voice.sampleBefore : index == 1 ? voice.sampleBefore2 : voice.sampleBefore3;
            int second = index >= 2 ? voice.decoded[index - 2]
                : index == 1 ? voice.sampleBefore : voice.sampleBefore2;
            int third = index >= 1 ? voice.decoded[index - 1] : voice.sampleBefore;
            int fourth = voice.decoded[index];
            int offset = (voice.phase >> 4) & 255;
            int result = (Gaussian[255 - offset] * first) >> 11;
            result += (Gaussian[511 - offset] * second) >> 11;
            result += (Gaussian[256 + offset] * third) >> 11;
            result = (short)result;
            result += (Gaussian[offset] * fourth) >> 11;
            result = Clamp16(result) & ~1;
            voice.phase += voice.pitch;
            voice.index += voice.phase >> 12;
            voice.phase &= 0xFFF;
            return result;
        }

        private bool RateEvent(int rate)
        {
            if (rate == 0) return false;
            int offset = rate >= 30 ? 0 : rate % 3 == 2 ? 1040 : rate % 3 == 0 ? 536 : 0;
            return (dspCounter + offset) % Rates[rate] == 0;
        }

        private void Envelope(Voice voice, int channel)
        {
            if (voice.stage == 4)
            {
                voice.envelope = Math.Max(0, voice.envelope - 8);
                return;
            }
            int offset = channel << 4;
            int adsr = ports.DSPRegisters[offset + 5];
            int parameters = ports.DSPRegisters[offset + 6];
            int envelope = voice.envelope;
            int rate;
            if ((adsr & 0x80) != 0)
            {
                if (voice.stage == 1)
                {
                    rate = (adsr & 15) * 2 + 1;
                    envelope += rate == 31 ? 1024 : 32;
                }
                else
                {
                    envelope--;
                    envelope -= envelope >> 8;
                    rate = voice.stage == 2 ? ((adsr >> 4) & 7) * 2 + 16 : parameters & 31;
                }
            }
            else
            {
                parameters = ports.DSPRegisters[offset + 7];
                int mode = parameters >> 5;
                rate = mode < 4 ? 31 : parameters & 31;
                switch (mode)
                {
                    case < 4: envelope = parameters << 4; break;
                    case 4: envelope -= 32; break;
                    case 5: envelope--; envelope -= envelope >> 8; break;
                    case 6: envelope += 32; break;
                    case 7: envelope += voice.hiddenEnvelope >= 0x600 ? 8 : 32; break;
                }
            }
            if (voice.stage == 2 && (envelope >> 8) == (parameters >> 5))
                voice.stage = 3;
            voice.hiddenEnvelope = envelope;
            if ((uint)envelope > 0x7FF)
            {
                envelope = Math.Clamp(envelope, 0, 0x7FF);
                if (voice.stage == 1) voice.stage = 2;
            }
            if (RateEvent(rate)) voice.envelope = envelope;
        }
        public void Advance(long cycles)
        {
            cycleRemainder += (int)cycles;
            while (cycleRemainder >= OutputPeriod)
            {
                cycleRemainder -= OutputPeriod;
                RenderSample();
            }
        }

        private void RenderSample()
        {
            dspCounter = dspCounter == 0 ? 30719 : dspCounter - 1;
            byte[] r = ports.DSPRegisters;
            keyPhase = !keyPhase;
            int kon = keyPhase ? pendingKeyOn : 0;
            int kof = r[0x5C];
            if (keyPhase) pendingKeyOn = 0;

            for (int i = 0; i < 8; i++)
            {
                if ((r[0x6C] & 0x80) != 0)
                {
                    voices[i].envelope = 0;
                    voices[i].stage = 4;
                    voices[i].keyDelay = 0;
                }
                if (keyPhase && (kof & (1 << i)) != 0)
                {
                    if (voices[i].enabled)
                        voices[i].stage = 4;
                }
                if ((kon & (1 << i)) != 0)
                {
                    KeyOn(i);
                }
            }

            if (RateEvent(r[0x6C] & 31))
            {
    
                noise = (noise >> 1) | (((noise ^ (noise >> 1)) & 1) << 14);
            }

            int dryL = 0;
            int dryR = 0;
            int echoInputL = 0;
            int echoInputR = 0;
            int previous = 0;

            for (int i = 0; i < 8; i++)
            {
                Voice voice = voices[i];
                if (!voice.enabled)
                {
                    previous = 0;
                    continue;
                }

                if (voice.keyDelay > 0)
                {
                    voice.keyDelay--;
                    r[(i << 4) + 8] = 0;
                    r[(i << 4) + 9] = 0;
                    previous = 0;
                    continue;
                }

                int offset = i << 4;
                int pitch = (r[offset + 2] | (r[offset + 3] << 8)) & 0x3FFF;
                if (i != 0 && (r[0x2D] & (1 << i)) != 0)
                    pitch = pitch * ((previous >> 5) + 0x400) >> 10;
                voice.pitch = Math.Clamp(pitch, 0, 0x3FFF);

                Envelope(voice, i);
                int sample = Sample(voice);
                if ((r[0x3D] & (1 << i)) != 0) sample = (short)(noise << 1);
                previous = (sample * voice.envelope >> 11) & ~1;
                r[offset + 8] = (byte)(voice.envelope >> 4);
                r[offset + 9] = (byte)(previous >> 8);

                int left = previous * (sbyte)r[offset] >> 7;
                int right = previous * (sbyte)r[offset + 1] >> 7;
                dryL = Clamp16(dryL + left);
                dryR = Clamp16(dryR + right);

                if ((r[0x4D] & (1 << i)) != 0)
                {
                    echoInputL = Clamp16(echoInputL + left);
                    echoInputR = Clamp16(echoInputR + right);
                }

                if (!voice.enabled)
                    r[0x7C] |= (byte)(1 << i);
            }

            int echoL = 0;
            int echoR = 0;
            if (echoPosition == 0) echoLength = Math.Max(1, (r[0x7D] & 15) * 512);

            int baseAddress = r[0x6D] << 8;
            int address = (baseAddress + echoPosition * 4) & 0xFFFF;
            if (Debugger.MemoryWatches.AramActive) Debugger.MemoryWatches.Dsp(address, 4, false, 0);
            int inputL = (short)(RAM.ARAM[address] | RAM.ARAM[(address + 1) & 0xFFFF] << 8);
            int inputR = (short)(RAM.ARAM[(address + 2) & 0xFFFF] | RAM.ARAM[(address + 3) & 0xFFFF] << 8);

            for (int i = 7; i > 0; i--)
            {
                echoLeft[i] = echoLeft[i - 1];
                echoRight[i] = echoRight[i - 1];
            }

            echoLeft[0] = inputL >> 1;
            echoRight[0] = inputR >> 1;
            for (int i = 0; i < 8; i++)
            {
                int coefficient = (sbyte)r[(i << 4) + 15];
                if (i == 7) { echoL = (short)echoL; echoR = (short)echoR; }
                echoL += (short)(echoLeft[7 - i] * coefficient >> 6);
                echoR += (short)(echoRight[7 - i] * coefficient >> 6);
            }

            echoL = Clamp16(echoL) & ~1;
            echoR = Clamp16(echoR) & ~1;

            if ((r[0x6C] & 0x20) == 0)
            {
                int feedbackL = Clamp16(echoInputL + (short)(echoL * (sbyte)r[0x0D] >> 7)) & ~1;
                int feedbackR = Clamp16(echoInputR + (short)(echoR * (sbyte)r[0x0D] >> 7)) & ~1;
                if (Debugger.MemoryWatches.AramActive) Debugger.MemoryWatches.Dsp(address, 4, true, (uint)((ushort)feedbackL | feedbackR << 16));
                RAM.ARAM[address] = (byte)feedbackL;
                RAM.ARAM[(address + 1) & 0xFFFF] = (byte)(feedbackL >> 8);
                RAM.ARAM[(address + 2) & 0xFFFF] = (byte)feedbackR;
                RAM.ARAM[(address + 3) & 0xFFFF] = (byte)(feedbackR >> 8);
            }

            echoPosition++;
            if (echoPosition >= echoLength)
                echoPosition = 0;

            int outputL = Clamp16((short)(dryL * (sbyte)r[0x0C] >> 7) + (short)(echoL * (sbyte)r[0x2C] >> 7));
            int outputR = Clamp16((short)(dryR * (sbyte)r[0x1C] >> 7) + (short)(echoR * (sbyte)r[0x3C] >> 7));
            if ((r[0x6C] & 0x40) != 0)
            {
                outputL = 0;
                outputR = 0;
            }

            outputL = outputL * Volume / 100;
            outputR = outputR * Volume / 100;
            output.Push((short)Clamp16(outputL), (short)Clamp16(outputR));
        }

    }
}
