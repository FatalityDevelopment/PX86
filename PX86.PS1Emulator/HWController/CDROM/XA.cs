namespace PX86.PS1Emulator.HWController
{
    public sealed partial class CDROM
    {
        // CD decoder output at the native SPU sample rate, on the emulation thread.
        private const int XACapacity = 32768;
        private readonly short[] xaLeft = new short[XACapacity];
        private readonly short[] xaRight = new short[XACapacity];
        private readonly short[] xaRingLeft = new short[32];
        private readonly short[] xaRingRight = new short[32];
        private readonly short[] xaBlockLeft = new short[28];
        private readonly short[] xaBlockRight = new short[28];
        private int xaRead, xaCount, xaPosition, xaSixStep;
        private int xaL1, xaL2, xaR1, xaR2;
        private static readonly int[] XAFilter0 = [0, 60, 115, 98];
        private static readonly int[] XAFilter1 = [0, 0, -52, -55];

        // Measured XA interpolation coefficients documented by PSX-SPX.
        // Rows are consecutive history taps, columns are the seven output phases.
        private static readonly short[,] XATaps =
        {
            {0,0,0,0,-0x1,0x2,-0x5},
            {0,0,0,-0x1,0x3,-0x8,0x11},
            {0,0,-0x1,0x3,-0x8,0x10,-0x23},
            {0,-0x2,0x3,-0x8,0x11,-0x23,0x46},
            {0,0,-0x2,0x6,-0x10,0x2B,-0x17},
            {-0x2,0x3,-0x5,0x5,0xA,0x1A,-0x44},
            {0xA,-0x13,0x1F,-0x1B,0x6B,-0xEB,0x15B},
            {-0x22,0x3C,-0x4A,0xA6,-0x16D,0x27B,-0x347},
            {0x41,-0x4B,0xB3,-0x1A8,0x350,-0x548,0x80E},
            {-0x54,0xA2,-0x192,0x372,-0x623,0xAFA,-0x1249},
            {0x34,-0xE3,0x2B1,-0x5BF,0xBCD,-0x16FA,0x3C07},
            {0x9,0x132,-0x39E,0x9B8,-0x1780,0x53E0,0x53E0},
            {-0x10A,-0x43,0x4F8,-0x11B4,0x6794,0x3C07,-0x16FA},
            {0x400,-0x267,-0x5A6,0x74BB,0x234C,-0x1249,0xAFA},
            {-0xA78,0xC9D,0x7939,0xC9D,-0xA78,0x80E,-0x548},
            {0x234C,0x74BB,-0x5A6,-0x267,0x400,-0x347,0x27B},
            {0x6794,-0x11B4,0x4F8,-0x43,-0x10A,0x15B,-0xEB},
            {-0x1780,0x9B8,-0x39E,0x132,0x9,-0x44,0x1A},
            {0xBCD,-0x5BF,0x2B1,-0xE3,0x34,-0x17,0x2B},
            {-0x623,0x372,-0x192,0xA2,-0x54,0x46,-0x23},
            {0x350,-0x1A8,0xB3,-0x4B,0x41,-0x23,0x10},
            {-0x16D,0xA6,-0x4A,0x3C,-0x22,0x11,-0x8},
            {0x6B,-0x1B,0x1F,-0x13,0xA,-0x5,0x2},
            {0xA,0x5,-0x5,0x3,-0x1,0,0},
            {-0x10,0x6,-0x2,0,0,0,0},
            {0x11,-0x8,0x3,-0x2,0x1,0,0},
            {-0x8,0x3,-0x1,0,0,0,0},
            {0x3,-0x1,0,0,0,0,0},
            {-0x1,0,0,0,0,0,0}
        };

        private void ResetXA()
        {
            xaRead = xaCount = xaPosition = xaSixStep = 0;
            xaL1 = xaL2 = xaR1 = xaR2 = 0;
            Array.Clear(xaRingLeft);
            Array.Clear(xaRingRight);
        }

        private void DecodeXA(byte[] data)
        {
            int coding = data[19];
            bool stereo = (coding & 1) != 0;
            bool halfRate = (coding & 4) != 0;
            bool eightBit = (coding & 0x10) != 0;
            int units = eightBit ? 4 : 8;
            for (int group = 24; group < 24 + 18 * 128; group += 128)
            {
                for (int unit = 0; unit < units; unit += stereo ? 2 : 1)
                {
                    DecodeXAUnit(data, group, unit, eightBit, xaBlockLeft, ref xaL1, ref xaL2);
                    if (stereo)
                        DecodeXAUnit(data, group, unit + 1, eightBit, xaBlockRight, ref xaR1, ref xaR2);
                    for (int i = 0; i < 28; i++)
                    {
                        short l = xaBlockLeft[i], r = stereo ? xaBlockRight[i] : l;
                        PushXA(l, r);
                        // 18.9 kHz is expanded to the 37.8 kHz interpolation input.
                        if (halfRate)
                            PushXA(l, r);
                    }
                }
            }
        }

        private static void DecodeXAUnit(byte[] data, int group, int unit, bool eightBit, short[] block, ref int old, ref int older)
        {
            int header = data[group + 4 + unit];
            int shift = header & 15;
            if (shift > 12) shift = 9;
            int filter = (header >> 4) & 3;
            for (int i = 0; i < 28; i++)
            {
                int address = group + 16 + i * 4;
                int sample = eightBit ? ((sbyte)data[address + unit] << 8) :
                    (short)(((data[address + (unit >> 1)] >> ((unit & 1) * 4)) & 15) << 12);
                sample = (sample >> shift) + ((old * XAFilter0[filter] + older * XAFilter1[filter] + 32) >> 6);
                sample = Math.Clamp(sample, short.MinValue, short.MaxValue);
                older = old;
                old = sample;
                block[i] = (short)sample;
            }
        }

        private void PushXA(short left, short right)
        {
            xaRingLeft[xaPosition] = left;
            xaRingRight[xaPosition] = right;
            xaPosition = (xaPosition + 1) & 31;
            if (++xaSixStep != 6) return;
            xaSixStep = 0;
            for (int phase = 0; phase < 7; phase++)
            {
                int l = 0, r = 0;
                for (int tap = 0; tap < 29; tap++)
                {
                    int pos = (xaPosition - 1 - tap) & 31;
                    int coefficient = XATaps[tap, phase];
                    l += xaRingLeft[pos] * coefficient / 32768;
                    r += xaRingRight[pos] * coefficient / 32768;
                }
                if (xaCount == XACapacity)
                {
                    xaRead = (xaRead + 1) & (XACapacity - 1);
                    xaCount--;
                }
                int write = (xaRead + xaCount++) & (XACapacity - 1);
                xaLeft[write] = (short)Math.Clamp(l, short.MinValue, short.MaxValue);
                xaRight[write] = (short)Math.Clamp(r, short.MinValue, short.MaxValue);
            }
        }

        internal void ReadXASample(out int left, out int right)
        {
            left = right = 0;
            if (xaCount == 0) return;
            int l = xaLeft[xaRead], r = xaRight[xaRead];
            xaRead = (xaRead + 1) & (XACapacity - 1);
            xaCount--;
            if (muted || xaMuted) return;
            left = Math.Clamp((l * (int)(activeAudioVolume & 255) + r * (int)(activeAudioVolume >> 24)) >> 7, short.MinValue, short.MaxValue);
            right = Math.Clamp((l * (int)((activeAudioVolume >> 8) & 255) + r * (int)((activeAudioVolume >> 16) & 255)) >> 7, short.MinValue, short.MaxValue);
        }
    }
}
