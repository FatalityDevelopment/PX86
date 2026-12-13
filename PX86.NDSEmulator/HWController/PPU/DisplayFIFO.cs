namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        private readonly ushort[] displayFIFO = new ushort[16];
        private int displayWrite, displayRead;
        private int displayPixels;

        private void ResetDisplayFIFO()
        {
            Array.Clear(displayFIFO);
            displayWrite = displayRead = displayPixels = 0;
        }

        public void WriteDisplayFIFO(uint data, uint mask)
        {
            if ((mask & 0xFFFF) != 0)
                displayFIFO[displayWrite] = (ushort)((displayFIFO[displayWrite] & ~mask) | (data & mask));
            if ((mask & 0xFFFF0000) != 0)
            {
                uint upperMask = mask >> 16;
                int next = (displayWrite + 1) & 15;
                displayFIFO[next] = (ushort)((displayFIFO[next] & ~upperMask) | ((data >> 16) & upperMask));
                displayWrite = (displayWrite + 2) & 15;
            }
        }

        private ushort ReadDisplayPixel()
        {
            ushort result = displayFIFO[displayRead];
            displayRead = (displayRead + 1) & 15;
            return result;
        }

        // Pixel sampling occurs in the 33 MHz LCD clock domain, one pixel per six cycles.
        // Store the guest's supplied RGB555 data, not host-generated pixels.
        private int AdvanceDisplayFIFO(uint display, int cycles)
        {
            uint capture = 0;
            if (captureActive)
                fixed (byte* r = PX86.NDSEmulator.Memory.RAM.ARM9_HW_REGS) capture = *(uint*)(r + 0x64);
            bool captureFIFO = (capture & 0x02000000) != 0 && (capture & 0x60000000) != 0;
            if ((((display >> 16) & 3) != 3 && !captureFIFO) || line >= ScreenHeight) return 0;
            int end = Math.Min(ScreenWidth, cycles / 6);
            fixed (byte* frame = FrameState)
            {
                ushort* destination = (ushort*)(frame + DisplayFIFOOffset) + line * ScreenWidth;
                while (displayPixels < end)
                {
                    if ((displayPixels & 7) == 0)
                    {
                        int result = dma9.RequestDisplayFIFO();
                        if (result < 0)
                        {
                            CaptureError = $"NDS display FIFO DMA: line={line}, pixel={displayPixels}; {dma9.LastError}";
                            return result;
                        }
                    }
                    int limit = Math.Min(end, (displayPixels + 8) & ~7);
                    while (displayPixels < limit)
                        destination[displayPixels++] = ReadDisplayPixel();
                }
            }
            return 0;
        }
    }
}
