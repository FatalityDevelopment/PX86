using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        private readonly CPUIO arm9;
        private readonly CPUIO arm7;
        private readonly DMAC dma9, dma7;
        private int line, dotCycles;
        public readonly Geometry geometry;
        public const int ScanlineCycles = 2130;
        public const int Scanlines = 263;

        public PPU(CPUIO arm9, CPUIO arm7, DMAC dma9, DMAC dma7)
        {
            this.arm9 = arm9;
            this.arm7 = arm7;
            this.dma9 = dma9;
            this.dma7 = dma7;
            geometry = new Geometry(arm9);
        }

        public void Reset()
        {
            line = dotCycles = 0;
            Frames = 0;
            geometry.Reset();
            ResetDisplayFIFO();
            captureActive = false;
            CaptureRenderer?.InvalidateCapture();
            CaptureError = string.Empty;
            Array.Clear(FrameState);
            fixed (byte* registers = RAM.ARM9_HW_REGS) ReloadAffineReferences(registers);
            RAM.ARM9_HW_REGS[4] = RAM.ARM7_HW_REGS[4] = 4;
        }

        public int Advance(int cycles, TLB? tlb = null)
        {
            int previous = dotCycles;
            dotCycles += cycles;
            // Program.cs supplies fixed 64-cycle bus slices (less than one scanline).
            fixed (byte* r9 = RAM.ARM9_HW_REGS, r7 = RAM.ARM7_HW_REGS)
            {
                int fifoResult = AdvanceDisplayFIFO(*(uint*)r9, dotCycles);
                if (fifoResult < 0) return fifoResult;
                ushort* status9 = (ushort*)(r9 + 4);
                ushort* status7 = (ushort*)(r7 + 4);
                if (previous < 1606 && dotCycles >= 1606)
                {
                    *status9 |= 2;
                    if (line < 192)
                    {
                        CaptureScanline(line);
                        int captureResult = CompleteDisplayLine(r9, line, tlb);
                        if (captureResult < 0) return captureResult;
                        AdvanceAffineReferences(r9);
                        dma9.Trigger(2);
                    }
                    if ((*status9 & 0x10) != 0) arm9.Request(1);
                }
                if (previous < 1613 && dotCycles >= 1613)
                {
                    *status7 |= 2;
                    if ((*status7 & 0x10) != 0) arm7.Request(1);
                }
                if (dotCycles < ScanlineCycles) return 0;
                dotCycles -= ScanlineCycles;
                displayPixels = 0;
                if (++line == Scanlines)
                {
                    line = 0;
                    ReloadAffineReferences(r9);
                    captureActive = (*(uint*)(r9 + 0x64) & 0x80000000) != 0;
                }
                fifoResult = AdvanceDisplayFIFO(*(uint*)r9, dotCycles);
                if (fifoResult < 0) return fifoResult;
                *(ushort*)(r9 + 6) = *(ushort*)(r7 + 6) = (ushort)line;
                bool match9 = line == ((*status9 >> 8) | ((*status9 & 0x80) << 1));
                bool match7 = line == ((*status7 >> 8) | ((*status7 & 0x80) << 1));
                bool vblank = line >= 192 && line < 262;
                *status9 = (ushort)((*status9 & ~7) | (vblank ? 1 : 0) | (match9 ? 4 : 0));
                *status7 = (ushort)((*status7 & ~7) | (vblank ? 1 : 0) | (match7 ? 4 : 0));
                if (line == 192)
                {
                    Frames++;
                    displayRead = displayWrite = 0;
                    dma9.CompleteDisplayFIFO();
                    if (captureActive) *(uint*)(r9 + 0x64) &= 0x7FFFFFFF;
                    captureActive = false;
                    dma9.Trigger(1);
                    dma7.Trigger(1);
                    if ((*status9 & 8) != 0) arm9.Request(0);
                    if ((*status7 & 8) != 0) arm7.Request(0);
                }
                if (match9 && (*status9 & 0x20) != 0) arm9.Request(2);
                if (match7 && (*status7 & 0x20) != 0) arm7.Request(2);
            }
            return 0;
        }
    }
}
