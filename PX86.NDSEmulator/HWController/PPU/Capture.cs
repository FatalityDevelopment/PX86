using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        private bool captureActive;
        private int captureFailure;
        internal PPUVulkan? CaptureRenderer;
        public string CaptureError = string.Empty;

        // Renders the queued composited capture lines into VRAM.
        internal int FlushCapture()
        {
            if (captureFailure < 0 || CaptureRenderer == null) return captureFailure;
            int result = CaptureRenderer.FlushCapture();
            if (result < 0)
            {
                captureFailure = result;
                CaptureError = $"DISPCAPCNT={*(uint*)(RAM.ARM9_HW_REGS + 0x64):X8}; {CaptureRenderer.ErrorContext}";
            }
            return result;
        }

        private int CaptureVRAMLine(byte* registers, int scanline, TLB? tlb)
        {
            if (!captureActive) return 0;
            if (captureFailure < 0) return captureFailure;
            uint control = *(uint*)(registers + 0x64);
            // The active frame is latched at line zero, independently of the live enable bit.
            int size = (int)((control >> 20) & 3);
            int height = size == 1 ? 64 : size == 3 ? 192 : 128;
            if (scanline >= height) return 0;
            int width = size == 0 ? 128 : 256;
            uint display = *(uint*)registers;
            int sourceBank = (int)((display >> 18) & 3);
            int destBank = (int)((control >> 16) & 3);
            if ((registers[0x240 + destBank] & 0x87) != 0x80) return 0;
            int destOffset = (int)((control >> 18) & 3) * 0x8000;
            int to = ((destOffset >> 1) + scanline * width) & 0xFFFF;
            byte* vram = RAM.VRAM;
            fixed (byte* frame = FrameState)
            {
                ushort* dst = (ushort*)(vram + destBank * 0x20000);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.DeviceAccess((byte*)(dst + to), Math.Min(width, 0x10000 - to) * 2, true);
                if ((control & 0x60000000) == 0x20000000)
                {
                    if ((control & 0x02000000) != 0)
                    {
                        ushort* src = (ushort*)(frame + DisplayFIFOOffset) + scanline * ScreenWidth;
                        for (int x = 0; x < width; x++) dst[(to + x) & 0xFFFF] = src[x];
                    }
                    else
                    {
                        bool mapped = (registers[0x240 + sourceBank] & 0x87) == 0x80;
                        int sourceOffset = ((display >> 16) & 3) == 2 ? 0 : (int)((control >> 26) & 3) * 0x8000;
                        ushort* src = (ushort*)(vram + sourceBank * 0x20000);
                        int from = ((sourceOffset >> 1) + scanline * 256) & 0xFFFF;
                        for (int x = 0; x < width; x++) dst[(to + x) & 0xFFFF] = mapped ? src[(from + x) & 0xFFFF] : (ushort)0;
                    }
                    return 0;
                }
                if (CaptureRenderer == null || tlb == null)
                {
                    CaptureError = $"NDS display capture requires Vulkan: DISPCAPCNT={control:X8}, line={scanline}.";
                    return -2;
                }
                // Lines are queued until the capture window ends, unless source B
                // reads a FIFO row that LCDC display reuses after this line.
                bool flush = scanline == height - 1 ||
                    ((control & 0x60000000) != 0 && (control & 0x02000000) != 0 && ((display >> 16) & 3) == 2);
                int result = CaptureRenderer.CaptureLine(scanline, dst, to, width, control, flush, tlb);
                if (result < 0) CaptureError = $"DISPCAPCNT={control:X8}, line={scanline}; {CaptureRenderer.ErrorContext}";
                return result;
            }
        }
    }
}
