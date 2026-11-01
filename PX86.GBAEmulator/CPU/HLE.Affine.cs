namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        private static int AffineSine(int angle)
        {
            // BIOS angles have eight significant bits and use signed 1.14
            // sine values. Quantize before multiplying the 8.8 scale factors.
            return (int)(Math.Sin((angle & 255) * (Math.PI / 128)) * 16384);
        }

        private int BackgroundAffineHLE()
        {
            uint source = GPr[0].u32;
            uint destination = GPr[1].u32;
            uint count = GPr[2].u32;

            for (uint index = 0; index < count; index++)
            {
                int originX = (int)HLERead(source, 32);
                int originY = (int)HLERead(source + 4, 32);
                int screenX = (short)HLERead(source + 8, 16);
                int screenY = (short)HLERead(source + 10, 16);
                int scaleX = (short)HLERead(source + 12, 16);
                int scaleY = (short)HLERead(source + 14, 16);
                int angle = (int)(HLERead(source + 16, 16) >> 8);
                int sine = AffineSine(angle);
                int cosine = AffineSine(angle + 64);
                int pa = scaleX * cosine >> 14;
                int pb = -(scaleX * sine >> 14);
                int pc = scaleY * sine >> 14;
                int pd = scaleY * cosine >> 14;

                HLEWrite(destination, (uint)pa, 16);
                HLEWrite(destination + 2, (uint)pb, 16);
                HLEWrite(destination + 4, (uint)pc, 16);
                HLEWrite(destination + 6, (uint)pd, 16);
                HLEWrite(destination + 8, (uint)(originX - pa * screenX - pb * screenY), 32);
                HLEWrite(destination + 12, (uint)(originY - pc * screenX - pd * screenY), 32);
                source += 20;
                destination += 16;
            }

            return 0;
        }

        private int ObjectAffineHLE()
        {
            uint source = GPr[0].u32;
            uint destination = GPr[1].u32;
            uint count = GPr[2].u32;
            uint stride = GPr[3].u32;

            for (uint index = 0; index < count; index++)
            {
                int scaleX = (short)HLERead(source, 16);
                int scaleY = (short)HLERead(source + 2, 16);
                int angle = (int)(HLERead(source + 4, 16) >> 8);
                int sine = AffineSine(angle);
                int cosine = AffineSine(angle + 64);

                HLEWrite(destination, (uint)(scaleX * cosine >> 14), 16);
                HLEWrite(destination + stride, (uint)-(scaleX * sine >> 14), 16);
                HLEWrite(destination + stride * 2, (uint)(scaleY * sine >> 14), 16);
                HLEWrite(destination + stride * 3, (uint)(scaleY * cosine >> 14), 16);
                source += 8;
                destination += stride * 4;
            }

            return 0;
        }
    }
}
