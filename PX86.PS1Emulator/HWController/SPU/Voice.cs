using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class SPU
    {
        private struct Voice
        {
            public int Address, Phase, Position, Sample, Hist1, Hist2, EnvelopeCounter;
            public int Flags;
            public fixed short Decoded[31];
        }

        private const int FirstBlock = 0x100;
        private const int BlockDecoded = 0x200;
        private const int RepeatLocked = 0x400;

        private static readonly int[] F0 = [0, 60, 115, 98, 122];
        private static readonly int[] F1 = [0, 0, -52, -55, -60];

        private static readonly short[] Gauss = new short[]
        {
            -1, -1, -1, -1, -1, -1, -1, -1,
            -1, -1, -1, -1, -1, -1, -1, -1,
            0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0000, 0x0001,
            0x0001, 0x0001, 0x0001, 0x0002, 0x0002, 0x0002, 0x0003, 0x0003,
            0x0003, 0x0004, 0x0004, 0x0005, 0x0005, 0x0006, 0x0007, 0x0007,
            0x0008, 0x0009, 0x0009, 0x000A, 0x000B, 0x000C, 0x000D, 0x000E,
            0x000F, 0x0010, 0x0011, 0x0012, 0x0013, 0x0015, 0x0016, 0x0018,
            0x0019, 0x001B, 0x001C, 0x001E, 0x0020, 0x0021, 0x0023, 0x0025,
            0x0027, 0x0029, 0x002C, 0x002E, 0x0030, 0x0033, 0x0035, 0x0038,
            0x003A, 0x003D, 0x0040, 0x0043, 0x0046, 0x0049, 0x004D, 0x0050,
            0x0054, 0x0057, 0x005B, 0x005F, 0x0063, 0x0067, 0x006B, 0x006F,
            0x0074, 0x0078, 0x007D, 0x0082, 0x0087, 0x008C, 0x0091, 0x0096,
            0x009C, 0x00A1, 0x00A7, 0x00AD, 0x00B3, 0x00BA, 0x00C0, 0x00C7,
            0x00CD, 0x00D4, 0x00DB, 0x00E3, 0x00EA, 0x00F2, 0x00FA, 0x0101,
            0x010A, 0x0112, 0x011B, 0x0123, 0x012C, 0x0135, 0x013F, 0x0148,
            0x0152, 0x015C, 0x0166, 0x0171, 0x017B, 0x0186, 0x0191, 0x019C,
            0x01A8, 0x01B4, 0x01C0, 0x01CC, 0x01D9, 0x01E5, 0x01F2, 0x0200,
            0x020D, 0x021B, 0x0229, 0x0237, 0x0246, 0x0255, 0x0264, 0x0273,
            0x0283, 0x0293, 0x02A3, 0x02B4, 0x02C4, 0x02D6, 0x02E7, 0x02F9,
            0x030B, 0x031D, 0x0330, 0x0343, 0x0356, 0x036A, 0x037E, 0x0392,
            0x03A7, 0x03BC, 0x03D1, 0x03E7, 0x03FC, 0x0413, 0x042A, 0x0441,
            0x0458, 0x0470, 0x0488, 0x04A0, 0x04B9, 0x04D2, 0x04EC, 0x0506,
            0x0520, 0x053B, 0x0556, 0x0572, 0x058E, 0x05AA, 0x05C7, 0x05E4,
            0x0601, 0x061F, 0x063E, 0x065C, 0x067C, 0x069B, 0x06BB, 0x06DC,
            0x06FD, 0x071E, 0x0740, 0x0762, 0x0784, 0x07A7, 0x07CB, 0x07EF,
            0x0813, 0x0838, 0x085D, 0x0883, 0x08A9, 0x08D0, 0x08F7, 0x091E,
            0x0946, 0x096F, 0x0998, 0x09C1, 0x09EB, 0x0A16, 0x0A40, 0x0A6C,
            0x0A98, 0x0AC4, 0x0AF1, 0x0B1E, 0x0B4C, 0x0B7A, 0x0BA9, 0x0BD8,
            0x0C07, 0x0C38, 0x0C68, 0x0C99, 0x0CCB, 0x0CFD, 0x0D30, 0x0D63,
            0x0D97, 0x0DCB, 0x0E00, 0x0E35, 0x0E6B, 0x0EA1, 0x0ED7, 0x0F0F,
            0x0F46, 0x0F7F, 0x0FB7, 0x0FF1, 0x102A, 0x1065, 0x109F, 0x10DB,
            0x1116, 0x1153, 0x118F, 0x11CD, 0x120B, 0x1249, 0x1288, 0x12C7,
            0x1307, 0x1347, 0x1388, 0x13C9, 0x140B, 0x144D, 0x1490, 0x14D4,
            0x1517, 0x155C, 0x15A0, 0x15E6, 0x162C, 0x1672, 0x16B9, 0x1700,
            0x1747, 0x1790, 0x17D8, 0x1821, 0x186B, 0x18B5, 0x1900, 0x194B,
            0x1996, 0x19E2, 0x1A2E, 0x1A7B, 0x1AC8, 0x1B16, 0x1B64, 0x1BB3,
            0x1C02, 0x1C51, 0x1CA1, 0x1CF1, 0x1D42, 0x1D93, 0x1DE5, 0x1E37,
            0x1E89, 0x1EDC, 0x1F2F, 0x1F82, 0x1FD6, 0x202A, 0x207F, 0x20D4,
            0x2129, 0x217F, 0x21D5, 0x222C, 0x2282, 0x22DA, 0x2331, 0x2389,
            0x23E1, 0x2439, 0x2492, 0x24EB, 0x2545, 0x259E, 0x25F8, 0x2653,
            0x26AD, 0x2708, 0x2763, 0x27BE, 0x281A, 0x2876, 0x28D2, 0x292E,
            0x298B, 0x29E7, 0x2A44, 0x2AA1, 0x2AFF, 0x2B5C, 0x2BBA, 0x2C18,
            0x2C76, 0x2CD4, 0x2D33, 0x2D91, 0x2DF0, 0x2E4F, 0x2EAE, 0x2F0D,
            0x2F6C, 0x2FCC, 0x302B, 0x308B, 0x30EA, 0x314A, 0x31AA, 0x3209,
            0x3269, 0x32C9, 0x3329, 0x3389, 0x33E9, 0x3449, 0x34A9, 0x3509,
            0x3569, 0x35C9, 0x3629, 0x3689, 0x36E8, 0x3748, 0x37A8, 0x3807,
            0x3867, 0x38C6, 0x3926, 0x3985, 0x39E4, 0x3A43, 0x3AA2, 0x3B00,
            0x3B5F, 0x3BBD, 0x3C1B, 0x3C79, 0x3CD7, 0x3D35, 0x3D92, 0x3DEF,
            0x3E4C, 0x3EA9, 0x3F05, 0x3F62, 0x3FBD, 0x4019, 0x4074, 0x40D0,
            0x412A, 0x4185, 0x41DF, 0x4239, 0x4292, 0x42EB, 0x4344, 0x439C,
            0x43F4, 0x444C, 0x44A3, 0x44FA, 0x4550, 0x45A6, 0x45FC, 0x4651,
            0x46A6, 0x46FA, 0x474E, 0x47A1, 0x47F4, 0x4846, 0x4898, 0x48E9,
            0x493A, 0x498A, 0x49D9, 0x4A29, 0x4A77, 0x4AC5, 0x4B13, 0x4B5F,
            0x4BAC, 0x4BF7, 0x4C42, 0x4C8D, 0x4CD7, 0x4D20, 0x4D68, 0x4DB0,
            0x4DF7, 0x4E3E, 0x4E84, 0x4EC9, 0x4F0E, 0x4F52, 0x4F95, 0x4FD7,
            0x5019, 0x505A, 0x509A, 0x50DA, 0x5118, 0x5156, 0x5194, 0x51D0,
            0x520C, 0x5247, 0x5281, 0x52BA, 0x52F3, 0x532A, 0x5361, 0x5397,
            0x53CC, 0x5401, 0x5434, 0x5467, 0x5499, 0x54CA, 0x54FA, 0x5529,
            0x5558, 0x5585, 0x55B2, 0x55DE, 0x5609, 0x5632, 0x565B, 0x5684,
            0x56AB, 0x56D1, 0x56F6, 0x571B, 0x573E, 0x5761, 0x5782, 0x57A3,
            0x57C3, 0x57E2, 0x57FF, 0x581C, 0x5838, 0x5853, 0x586D, 0x5886,
            0x589E, 0x58B5, 0x58CB, 0x58E0, 0x58F4, 0x5907, 0x5919, 0x592A,
            0x593A, 0x5949, 0x5958, 0x5965, 0x5971, 0x597C, 0x5986, 0x598F,
            0x5997, 0x599E, 0x59A4, 0x59A9, 0x59AD, 0x59B0, 0x59B2, 0x59B3
        };

        private void Mix(ushort* regs, ushort* ram, Voice* voices, int cdLeft, int cdRight)
        {
            uint end = (uint)regs[0xD9C >> 1] | ((uint)regs[0xD9E >> 1] << 16);
            uint modulation = (uint)regs[0xD90 >> 1] | ((uint)regs[0xD92 >> 1] << 16);
            int left = 0, right = 0, previous = 0;
            uint echo = (uint)regs[0xD98 >> 1] | ((uint)regs[0xD9A >> 1] << 16);
            int wetLeft = 0, wetRight = 0;
            int control = regs[0xDAA >> 1];
            uint noise = (uint)regs[0xD94 >> 1] | ((uint)regs[0xD96 >> 1] << 16);
            AdvanceNoise(control);
            // Capture runs continuously, including when a captured voice is silent.
            ram[(0x800 + captureAddress) >> 1] = 0;
            ram[(0xC00 + captureAddress) >> 1] = 0;

            for (int i = 0; i < 24; i++)
            {
                ushort* r = regs + (0xC00 >> 1) + i * 8;
                Voice* v = voices + i;
                uint mask = 1u << i;
                ushort* current = regs + (0xE00 >> 1) + i * 2;
                int volumeL = AdvanceVolume(r[0], current, ref volumeCounters[i * 2]);
                int volumeR = AdvanceVolume(r[1], current + 1, ref volumeCounters[i * 2 + 1]);

                if ((keyOff & mask) != 0 && v->Phase is > 0 and < 4)
                {
                    v->Phase = 4;
                    v->EnvelopeCounter = 0;
                }
                if ((keyOn & mask) != 0)
                {
                    *v = default;
                    v->Phase = 1;
                    v->Address = r[3] << 3;
                    v->Sample = 28;
                    v->Flags = FirstBlock;
                    r[6] = 0;
                    end &= ~mask;
                }

                // An inactive ADSR envelope mutes output, not the ADPCM address counter.
                //--------------------------------------------------------------- ADPCM block fetch / looping
                while (v->Sample >= 28)
                {
                    if ((v->Flags & 1) != 0)
                    {
                        end |= mask;
                        v->Address = r[7] << 3;
                        if ((v->Flags & 2) == 0)
                        {
                            v->Phase = 0;
                            r[6] = 0;
                        }
                    }

                    int address = v->Address;
                    byte* bytes = (byte*)ram;
                    int header = bytes[address];
                    // Once playback has left the first block, software can
                    // override the repeat address until the next key-on.
                    int flags = v->Flags & ~0xFF;
                    if ((flags & BlockDecoded) != 0)
                        flags &= ~FirstBlock;
                    v->Flags = flags | BlockDecoded | bytes[(address + 1) & 0x7FFFF];
                    if ((v->Flags & (RepeatLocked | 4)) == 4)
                        r[7] = (ushort)(address >> 3);

                    if ((control & 0x8040) == 0x8040 && (regs[0xDAE >> 1] & 0x40) == 0 && ((address >> 3) == regs[0xDA4 >> 1] || (((address + 8) & 0x7FFFF) >> 3) == regs[0xDA4 >> 1]))
                    {
                        regs[0xDAE >> 1] |= 0x40;
                        RAM.HW_REGS[0x70 >> 2] |= 0x200;
                    }

                    int shift = header & 15;
                    if (shift > 12)
                        shift = 9;
                    int filter = Math.Min((header >> 4) & 7, 4);
                    v->Decoded[0] = v->Decoded[28];
                    v->Decoded[1] = v->Decoded[29];
                    v->Decoded[2] = v->Decoded[30];
                    for (int j = 0; j < 28; j++)
                    {
                        int nibble = (bytes[(address + 2 + (j >> 1)) & 0x7FFFF] >> ((j & 1) * 4)) & 15;
                        int sample = (short)(nibble << 12) >> shift;
                        sample += (v->Hist1 * F0[filter] + v->Hist2 * F1[filter] + 32) >> 6;
                        sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
                        v->Hist2 = v->Hist1;
                        v->Hist1 = sample;
                        v->Decoded[j + 3] = (short)sample;
                    }
                    v->Address = (address + 16) & 0x7FFFF;
                    v->Sample -= 28;
                }

                //--------------------------------------------------------------- Gaussian interpolation / pitch
                int fraction = (v->Position >> 4) & 255;
                int n = v->Sample;
                int pitch = r[2];
                if (i != 0 && (modulation & mask) != 0)
                    pitch = (((short)pitch * (previous + 0x8000)) >> 15) & 0xFFFF;
                v->Position += Math.Min(pitch, 0x4000);
                v->Sample += v->Position >> 12;
                v->Position &= 0xFFF;

                if (v->Phase == 0)
                {
                    previous = 0;
                    continue;
                }

                int pcm = (Gauss[255 - fraction] * v->Decoded[n] >> 15) +
                    (Gauss[511 - fraction] * v->Decoded[n + 1] >> 15) +
                    (Gauss[256 + fraction] * v->Decoded[n + 2] >> 15) +
                    (Gauss[fraction] * v->Decoded[n + 3] >> 15);
                if ((noise & mask) != 0)
                    pcm = (short)noiseLevel;

                //--------------------------------------------------------------- ADSR (ported SPU2 envelope rates)
                int shiftRate = 0, step = 0, target = 0;
                bool exponential = false, decreasing = false;
                switch (v->Phase)
                {
                    case 1:
                        shiftRate = (r[4] >> 10) & 31;
                        step = 7 - ((r[4] >> 8) & 3);
                        exponential = (r[4] & 0x8000) != 0;
                        target = 0x7FFF;
                        break;
                    case 2:
                        shiftRate = (r[4] >> 4) & 15;
                        step = -8;
                        exponential = decreasing = true;
                        target = Math.Min(0x7FFF, ((r[4] & 15) + 1) << 11);
                        break;
                    case 3:
                        shiftRate = (r[5] >> 8) & 31;
                        decreasing = (r[5] & 0x4000) != 0;
                        exponential = (r[5] & 0x8000) != 0;
                        step = decreasing ? -8 + ((r[5] >> 6) & 3) : 7 - ((r[5] >> 6) & 3);
                        break;
                    case 4:
                        shiftRate = r[5] & 31;
                        step = -8;
                        decreasing = true;
                        exponential = (r[5] & 32) != 0;
                        break;
                }

                int level = r[6] & 0x7FFF;
                int increment = 0x8000 >> Math.Max(0, shiftRate - 11);
                step <<= Math.Max(0, 11 - shiftRate);
                if (exponential && decreasing)
                    step = (step * level) >> 15;
                else if (exponential && level > 0x6000)
                {
                    if (shiftRate < 10) step >>= 2;
                    else if (shiftRate == 10) { step >>= 1; increment >>= 1; }
                    else increment >>= 2;
                }

                bool hold = v->Phase switch
                {
                    1 => (r[4] & 0x7F00) == 0x7F00,
                    3 => (r[5] & 0x1FC0) == 0x1FC0,
                    4 => (r[5] & 31) == 31,
                    _ => false
                };
                if (!hold) v->EnvelopeCounter += Math.Max(1, increment);
                if (!hold && v->EnvelopeCounter >= 0x8000)
                {
                    v->EnvelopeCounter = 0;
                    level = Math.Clamp(level + step, 0, 0x7FFF);
                    r[6] = (ushort)level;
                    if (v->Phase == 1 && level >= target || v->Phase == 2 && level <= target)
                        v->Phase++;
                    else if (v->Phase == 4 && level == 0)
                        v->Phase = 0;
                }

                //--------------------------------------------------------------- Per voice volume / mixing
                previous = Math.Clamp((Math.Clamp(pcm, short.MinValue, short.MaxValue) * level) >> 15, short.MinValue, short.MaxValue);
                int voiceLeft = (previous * volumeL) >> 15;
                int voiceRight = (previous * volumeR) >> 15;
                left += voiceLeft;
                right += voiceRight;
                if ((echo & mask) != 0)
                {
                    wetLeft += voiceLeft;
                    wetRight += voiceRight;
                }
                if (i == 1)
                    ram[(0x800 + captureAddress) >> 1] = (ushort)previous;
                if (i == 3)
                    ram[(0xC00 + captureAddress) >> 1] = (ushort)previous;
            }

            if (SystemMetrics.Enabled && (keyOn | keyOff) != 0)
            {
                KeyOnCount += (uint)System.Numerics.BitOperations.PopCount(keyOn);
                KeyOffCount += (uint)System.Numerics.BitOperations.PopCount(keyOff);
            }
            keyOn = keyOff = 0;
            regs[0xD9C >> 1] = (ushort)end;
            regs[0xD9E >> 1] = (ushort)(end >> 16);
            ram[captureAddress >> 1] = (ushort)cdLeft;
            ram[(0x400 + captureAddress) >> 1] = (ushort)cdRight;
            if ((control & 0x8040) == 0x8040 && (regs[0xDAE >> 1] & 0x40) == 0 &&
                (regs[0xDAC >> 1] & 0xC) != 0 && (regs[0xDA4 >> 1] & 0x7F) == (captureAddress >> 3) && regs[0xDA4 >> 1] < 0x200)
            {
                regs[0xDAE >> 1] |= 0x40;
                RAM.HW_REGS[0x70 >> 2] |= 0x200;
            }
            captureAddress = (captureAddress + 2) & 0x3FF;

            if ((control & 0xC000) != 0xC000)
                left = right = wetLeft = wetRight = 0;

            if ((control & 1) != 0)
            {
                int inputLeft = (cdLeft * (short)regs[0xDB0 >> 1]) >> 15;
                int inputRight = (cdRight * (short)regs[0xDB2 >> 1]) >> 15;
                left += inputLeft;
                right += inputRight;
                if ((control & 4) != 0)
                {
                    wetLeft += inputLeft;
                    wetRight += inputRight;
                }
            }

            ProcessReverb(regs, ram, wetLeft, wetRight, out int reverbLeft, out int reverbRight);
            left += reverbLeft;
            right += reverbRight;

            int mainLeft = AdvanceVolume(regs[0xD80 >> 1], regs + (0xDB8 >> 1), ref volumeCounters[48]);
            int mainRight = AdvanceVolume(regs[0xD82 >> 1], regs + (0xDBA >> 1), ref volumeCounters[49]);
            left = (Math.Clamp(left, short.MinValue, short.MaxValue) * mainLeft) >> 15;
            right = (Math.Clamp(right, short.MinValue, short.MaxValue) * mainRight) >> 15;
            GameConsole.Audio.Push((short)Math.Clamp(left, short.MinValue, short.MaxValue), (short)Math.Clamp(right, short.MinValue, short.MaxValue));
        }
    }
}
