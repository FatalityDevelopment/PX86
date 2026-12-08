namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MDEC
    {
        private static readonly byte[] zigzag =
        [
            0, 1, 8, 16, 9, 2, 3, 10,
            17, 24, 32, 25, 18, 11, 4, 5,
            12, 19, 26, 33, 40, 48, 41, 34,
            27, 20, 13, 6, 7, 14, 21, 28,
            35, 42, 49, 56, 57, 50, 43, 36,
            29, 22, 15, 23, 30, 37, 44, 51,
            58, 59, 52, 45, 38, 31, 39, 46,
            53, 60, 61, 54, 47, 55, 62, 63
        ];

        private void Decode(ushort word)
        {
            int table = Depth >= 2 && block < 2 ? 64 : 0;
            int sample = (short)(word << 6) >> 6;

            //------------------------------------------------------------------- Run length / inverse quantization
            if (coefficient < 0)
            {
                if (word == 0xFE00)
                    return;

                Array.Clear(coefficients);
                coefficient = 0;
                qScale = word >> 10;
                coefficients[0] = Math.Clamp(qScale == 0 ? sample * 2 : sample * quant[table], -1024, 1023);
                return;
            }

            coefficient += (word >> 10) + 1;
            if (coefficient < 64)
            {
                int value = qScale == 0 ? sample * 2 : (sample * quant[table + coefficient] * qScale + 4) / 8;
                coefficients[qScale == 0 ? coefficient : zigzag[coefficient]] = Math.Clamp(value, -1024, 1023);
                return;
            }

            coefficient = -1;

            //------------------------------------------------------------------- Inverse discrete cosine transform
            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    int sum = 0;
                    for (int z = 0; z < 8; z++)
                        sum += coefficients[y + z * 8] * (scale[x + z * 8] >> 3);
                    intermediate[x + y * 8] = (sum + 0xFFF) >> 13;
                }
            }

            for (int y = 0; y < 8; y++)
            {
                for (int x = 0; x < 8; x++)
                {
                    int sum = 0;
                    for (int z = 0; z < 8; z++)
                        sum += intermediate[y + z * 8] * (scale[x + z * 8] >> 3);
                    blocks[block, x + y * 8] = (sum + 0xFFF) >> 13;
                }
            }

            block++;
            if (block != (Depth < 2 ? 1 : 6))
                return;

            //------------------------------------------------------------------- Pixel conversion / output FIFO
            int depth = Depth;
            bool signed = (command & 0x04000000) != 0;
            uint packed = 0;
            int bits = 0;
            int subblocks = depth < 2 ? 1 : 4;

            for (int subblock = 0; subblock < subblocks; subblock++)
            {
                for (int sampleIndex = 0; sampleIndex < 64; sampleIndex++)
                {
                    int x = (sampleIndex & 7) + (subblock & 1) * 8;
                    int y = (sampleIndex >> 3) + (subblock >> 1) * 8;
                    int pixel;
                    int width;
                    if (depth < 2)
                    {
                        int luma = Math.Clamp((blocks[0, x + y * 8] << 23) >> 23, -128, 127);
                        pixel = (byte)(luma + (signed ? 0 : 128));
                        width = depth == 0 ? 4 : 8;
                        if (width == 4)
                            pixel >>= 4;
                    }
                    else
                    {
                        int luma = blocks[2 + (x >> 3) + ((y >> 3) << 1), (x & 7) + (y & 7) * 8];
                        int chroma = (x >> 1) + (y >> 1) * 8;
                        int cr = blocks[0, chroma];
                        int cb = blocks[1, chroma];
                        int bias = signed ? 0 : 128;
                        int r = (byte)(Math.Clamp(luma + ((1436 * cr + 512) >> 10), -128, 127) + bias);
                        int g = (byte)(Math.Clamp(luma - ((352 * cb + 731 * cr + 512) >> 10), -128, 127) + bias);
                        int b = (byte)(Math.Clamp(luma + ((1815 * cb + 512) >> 10), -128, 127) + bias);

                        if (depth == 2)
                        {
                            width = 24;
                            pixel = r | (g << 8) | (b << 16);
                        }
                        else
                        {
                            width = 16;
                            pixel = (r >> 3) | ((g >> 3) << 5) | ((b >> 3) << 10) | ((command & 0x02000000) != 0 ? 0x8000 : 0);
                        }
                    }

                    packed |= (uint)pixel << bits;
                    bits += width;
                    if (bits >= 32)
                    {
                        output.Enqueue(packed);
                        bits -= 32;
                        packed = bits == 0 ? 0 : (uint)pixel >> (width - bits);
                    }
                }
            }

            block = 0;
            // Decode completion is asynchronous to DMA. Approximate the measured
            // hardware block processing latency on the existing CPU clock.
            decodeTicks = 448 * (depth < 2 ? 1 : 6);
        }
    }
}
