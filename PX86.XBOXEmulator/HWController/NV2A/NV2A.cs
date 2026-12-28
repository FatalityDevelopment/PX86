using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.HWController
{
    public sealed unsafe partial class NV2A
    {
        public const uint MMIO_BASE = 0xFD000000;
        public const uint MMIO_SIZE = 0x01000000;
        private readonly RAM ram;
        private readonly PCI pci;
        private readonly PIC pic;
        private readonly SMBus smbus;
        private uint encoderClockRevision;
        private uint interruptEnable, crtcInterruptEnable, framebufferStart;
        private uint pmcEnable, crtcPending, timerPending, timerEnable, timerDivide, timerMultiply, timerAlarm;
        private uint vpll, nvpll, mpll, horizontalTotal, verticalTotal;
        // PBUS/PFB configuration register latches. DRAM electrical timing and
        // training side effects are not modeled by this functional RAM backing.
        private readonly uint[] pbus = new uint[1024];
        private uint straps, pllControl, pmcSoftwareInterrupt;
        private uint generalControl, verticalDisplayEnd, verticalCrtc, verticalSyncStart, verticalSyncEnd;
        private uint horizontalDisplayEnd, horizontalCrtc, horizontalSyncStart, horizontalSyncEnd;
        private int timerAhead;
        // Guest CPU cycles since reset/load: the clock of the GPU completion model.
        internal ulong GuestCycles { get; private set; }
        private ulong timerTicks, timerRemainder, pixelRemainder, displayPosition;
        private ulong timerNumerator, timerDenominator, displayNumerator, displayDenominator, framePixels, blankPixel;
        public ulong VBlankStartCount { get; private set; }
        public ulong ScanoutStartCount { get; private set; }
        private Scanout activeScanout, completedScanout;
        private int activeScanoutStatus = 1, completedScanoutStatus = 1;
        private uint horizontalValidStart, horizontalValidEnd, verticalValidStart, verticalValidEnd;
        private byte crtcIndex;
        private readonly byte[] crtc = new byte[256];
        private bool startWritten, widthWritten, heightWritten;
        public NV2A(RAM memory, PCI bus, PIC controller, SMBus smbus) { ram = memory; pci = bus; pic = controller; this.smbus = smbus; BuildStateWords(); }
        internal string ReadDebugState() =>
            $"NV2A PMC={pmcEnable:X8}/{interruptEnable:X8} PTIMER={timerTicks:X14} ratio={timerMultiply}/{timerDivide} pending={timerPending:X8}/{timerEnable:X8} " +
            $"PCRTC={crtcPending:X8}/{crtcInterruptEnable:X8} FB={framebufferStart:X8} PLL={nvpll:X8}/{vpll:X8} " +
            $"FP total={horizontalTotal}/{verticalTotal} valid={horizontalValidStart}-{horizontalValidEnd}/{verticalValidStart}-{verticalValidEnd} " +
            $"configured={startWritten}/{widthWritten}/{heightWritten} displayRatio={displayNumerator}/{displayDenominator} IRQ={IRQ} RAMDAC6A0={((ramdac[0x6A0 / 4] & ~0x10u) | ((ramdac[0x6A0 / 4] & 1u) << 4)):X8}\n" +
            $"NV2A VGA CRTC={Convert.ToHexString(crtc, 0, 0x29)} SEQ1={sequencer[1]:X2} attributeDisplay={attributeDisplayEnabled}";

        internal bool IRQ => (interruptEnable & 1) != 0 && ((crtcPending & crtcInterruptEnable) != 0 || (timerPending & timerEnable) != 0 || FIFOInterrupt != 0 || GraphInterrupt != 0)
            || (interruptEnable & 2) != 0 && pmcSoftwareInterrupt != 0;
        public void Reset()
        {
            interruptEnable = crtcInterruptEnable = framebufferStart = 0;
            pmcEnable = crtcPending = timerPending = timerEnable = timerDivide = timerMultiply = timerAlarm = 0;
            mpll = horizontalTotal = verticalTotal = 0;
            // Retail NV2A reference model power-on PLL coefficients; PTIMER
            // starts with a unity numerator/denominator, before BIOS programming.
            nvpll = 0x00011C01; vpll = 0x0003C20D;
            timerDivide = timerMultiply = 1;
            timerAhead = 0;
            timerTicks = timerRemainder = pixelRemainder = displayPosition = VBlankStartCount = ScanoutStartCount = 0;
            timerNumerator = timerDenominator = displayNumerator = displayDenominator = framePixels = blankPixel = 0;
            encoderClockRevision = smbus.EncoderClockRevision;
            horizontalValidStart = horizontalValidEnd = verticalValidStart = verticalValidEnd = 0;
            ResetVGA();
            activeScanout = completedScanout = default;
            activeScanoutStatus = completedScanoutStatus = 1;
            startWritten = widthWritten = heightWritten = false;
            Array.Clear(pbus); ResetPFB();
            straps = pllControl = pmcSoftwareInterrupt = 0;
            generalControl = verticalDisplayEnd = verticalCrtc = verticalSyncStart = verticalSyncEnd = 0;
            horizontalDisplayEnd = horizontalCrtc = horizontalSyncStart = horizontalSyncEnd = 0;
            ResetVideo();
            ResetFIFO();
            UpdateTimer();
            pic.SetInterrupt(PIC.IRQ.GPU, false);
        }

        // Clock ratios are derived from guest register programming, not host time.
        public void Advance(int cycles)
        {
            // A worker-generated interrupt event is delivered on the console thread.
            PublishDMAWrites();
            if (Volatile.Read(ref fifoInterruptEvent) != 0 && Interlocked.Exchange(ref fifoInterruptEvent, 0) != 0)
            {
                pic.SetInterrupt(PIC.IRQ.GPU, IRQ);
            }
            if (cycles > 0) GuestCycles += (ulong)cycles;
            AdvanceTimer(cycles - timerAhead);
            timerAhead = 0;
            AdvanceFIFO(cycles);
            if (encoderClockRevision != smbus.EncoderClockRevision) UpdateDisplay();
            if (displayNumerator != 0)
            {
                ulong scaled = pixelRemainder + (ulong)cycles * displayNumerator;
                ulong pixels = scaled / displayDenominator;
                pixelRemainder = scaled % displayDenominator;
                ulong distance = (blankPixel + framePixels - displayPosition) % framePixels;
                if (distance == 0) distance = framePixels;
                ulong position = displayPosition + pixels;
                ulong starts = position / framePixels;
                if (pixels >= distance)
                {
                    // Present the field that just finished, not the next backbuffer
                    // selected by the guest in its VBlank handler. If a large advance
                    // crossed another active start before the last blank, the current
                    // register values apply (no guest register writes within Advance).
                    ulong lastBlank = distance + ((pixels - distance) / framePixels) * framePixels;
                    if (lastBlank >= framePixels - displayPosition)
                        activeScanoutStatus = GetScanout(out activeScanout);
                    completedScanout = activeScanout;
                    completedScanoutStatus = activeScanoutStatus;
                    VBlankStartCount += 1 + (pixels - distance) / framePixels;
                    if ((crtcPending & 1) == 0) { crtcPending |= 1; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); }
                }
                if (starts != 0)
                {
                    activeScanoutStatus = GetScanout(out activeScanout);
                    ScanoutStartCount += starts;
                }
                displayPosition = position % framePixels;
            }
        }
        internal void SynchronizeTimer(uint offset, int elapsed)
        {
            if (elapsed <= timerAhead || (offset & ~3u) is not
                (0x000100 or 0x000140 or 0x000200 or 0x009100 or 0x009140 or
                 0x009200 or 0x009210 or 0x009400 or 0x009410 or 0x009420 or 0x680500)) return;
            AdvanceTimer(elapsed - timerAhead);
            timerAhead = elapsed;
        }
        private void AdvanceTimer(int cycles)
        {
            if (cycles <= 0) return;
            if (timerNumerator != 0)
            {
                ulong scaled = timerRemainder + (ulong)cycles * timerNumerator;
                ulong ticks = scaled / timerDenominator;
                timerRemainder = scaled % timerDenominator;
                ulong distance = (((ulong)timerAlarm >> 5) - timerTicks) & 0x7FFFFFF;
                if (ticks != 0 && (distance == 0 ? 0x8000000UL : distance) <= ticks && (timerPending & 1) == 0) { timerPending |= 1; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); }
                timerTicks = (timerTicks + ticks) & 0x00FFFFFFFFFFFFFFUL;
            }
        }
        // Recompute only on register writes. NV2A PLL reference is 16 2/3 MHz
        // on the modeled retail hardware; CPU clock is 733 1/3 MHz (ratio 44).
        private void UpdateTimer()
        {
            uint m = nvpll & 255, n = (nvpll >> 8) & 255, p = (nvpll >> 16) & 7;
            timerNumerator = timerDenominator = timerRemainder = 0;
            // 0x9200 is the hardware numerator (divisor of the core clock),
            // 0x9210 its denominator (multiplier). PMC bit 16 is not a PTIMER gate.
            if (m == 0 || n == 0 || timerDivide == 0 || timerMultiply == 0) return;
            timerNumerator = (ulong)n * timerMultiply;
            timerDenominator = (44UL * m << (int)p) * timerDivide;
        }
        private void UpdateDisplay()
        {
            encoderClockRevision = smbus.EncoderClockRevision;
            ulong numerator = 0, denominator = 0, pixels = 0, blank = 0;
            // Use the board's external pixel clock when the encoder is driving
            // CLKO. Before encoder setup retain the internal programmable clock.
            // Progressive scan only; external sync/interlaced fields are not yet modeled.
            if (horizontalTotal != 0 && verticalTotal != 0 && horizontalTotal <= 8191 && verticalTotal <= 8191 &&
                widthWritten && heightWritten && horizontalValidEnd < horizontalTotal && verticalValidEnd < verticalTotal)
            {
                pixels = ((ulong)horizontalTotal + 1) * ((ulong)verticalTotal + 1);
                blank = ((ulong)horizontalTotal + 1) * ((ulong)verticalValidEnd + 1);
                if (!smbus.EncoderClock(out numerator, out denominator))
                {
                    uint m = vpll & 255, n = (vpll >> 8) & 255, p = (vpll >> 16) & 7;
                    if (m != 0 && n != 0) { numerator = n; denominator = 44UL * m << (int)p; }
                }
            }
            if (displayNumerator != numerator || displayDenominator != denominator || framePixels != pixels)
            {
                pixelRemainder = 0;
                displayPosition = pixels == 0 ? 0 : displayPosition % pixels;
            }
            displayNumerator = numerator; displayDenominator = denominator;
            framePixels = pixels; blankPixel = blank;
        }

        // Only register behavior implemented by this device is exposed.
        // Timing/status sources that need the guest clock do not return fake ready bits.
        public int Read(uint offset, int width, out uint value)
        {
            value = 0;
            if (offset is >= 0x001800 and <= 0x0018FF)
                return pci.ReadConfig(0x10000 + offset - 0x1800, width, out value);
            if (offset is >= 0x601000 and < 0x602000 || offset is >= 0x0C0000 and < 0x0C1000 || offset is >= 0x681000 and < 0x682000)
                return ReadVGA(offset, width, out value);
            int shift = (int)(offset & 3) * 8;
            uint mask;
            switch (width)
            {
                case 8: mask = 0xFF; break;
                case 16 when shift <= 16: mask = 0xFFFF; break;
                case 32 when shift == 0: mask = uint.MaxValue; break;
                default: return -2;
            }
            offset &= ~3u;
            int status;
            if (offset is >= 0x002000 and < 0x004000) status = ReadFIFO(offset - 0x2000, out value);
            else if (offset is >= 0x008000 and < 0x009000) status = ReadVideo(offset - 0x8000, out value);
            else if (offset is >= 0x100000 and < 0x101000) status = ReadPFB(offset - 0x100000, out value);
            else if (offset is >= 0x400000 and < 0x402000) status = ReadPGRAPH(offset - 0x400000, out value);
            else if (offset is >= 0x700000 and < 0x800000) status = ReadPRAMIN(offset - 0x700000, out value);
            else if (offset is >= 0x800000 and < 0xA00000) status = ReadUSER(offset - 0x800000, out value);
            else status = 1;
            if (status != 1) { value = (value >> shift) & mask; return status; }
            switch (offset)
            {
                case 0x0010B0: case 0x0010B4: case 0x0010B8: case 0x0010BC:
                case 0x0010C4: case 0x0010C8: case 0x0010CC: case 0x0010D4:
                case 0x0010D8: case 0x0010DC: case 0x0010E8:
                // Existing boot configuration bank, including 121C/1224. The
                // electrical behavior of these two offsets is not documented;
                // the functional model retains their programmed values only.
                case >= 0x001210 and <= 0x001250: case 0x001264:
                    value = pbus[(offset - 0x1000) >> 2]; break;
                case 0x101000: value = straps; break;
                case 0x68050C: value = pllControl; break;
                case 0x000000: value = 0x02A000A1; break; // PMC_BOOT_0
                case 0x000100: value = ((crtcPending & crtcInterruptEnable) != 0 ? 0x01000000u : 0) |
                    ((timerPending & timerEnable) != 0 ? 0x00100000u : 0) | FIFOInterrupt | GraphInterrupt | pmcSoftwareInterrupt; break;
                case 0x000140: value = interruptEnable; break;
                case 0x000200: value = pmcEnable; break;
                case 0x009100: value = timerPending; break;
                case 0x009140: value = timerEnable; break;
                case 0x009200: value = timerDivide; break;
                case 0x009210: value = timerMultiply; break;
                case 0x009400: value = (uint)(timerTicks << 5); break;
                case 0x009410: value = (uint)(timerTicks >> 27); break;
                case 0x009420: value = timerAlarm; break;
                case 0x600100: value = crtcPending; break;
                case 0x680500: value = nvpll; break;
                case 0x680504: value = mpll; break;
                case 0x680508: value = vpll; break;
                case 0x680600: value = generalControl; break;
                case 0x680800: value = verticalDisplayEnd; break;
                case 0x680808: value = verticalCrtc; break;
                case 0x68080C: value = verticalSyncStart; break;
                case 0x680810: value = verticalSyncEnd; break;
                case 0x680820: value = horizontalDisplayEnd; break;
                case 0x680828: value = horizontalCrtc; break;
                case 0x68082C: value = horizontalSyncStart; break;
                case 0x680830: value = horizontalSyncEnd; break;
                case 0x680804: value = verticalTotal; break;
                case 0x680824: value = horizontalTotal; break;
                case 0x600140: value = crtcInterruptEnable; break;
                case 0x600800: value = framebufferStart; break; // PCRTC_START
                case 0x600804: value = crtcConfig; break;
                case 0x600808: value = displayNumerator == 0 ? 0 : (uint)(displayPosition / ((ulong)horizontalTotal + 1)); break;
                case 0x6806A0:
                    // The retail display-mode sequence toggles bit 0, then on
                    // the next mode set waits for bit 4 to equal bit 0.
                    // Functional model: no pending physical mode-switch delay;
                    // acknowledge the applied selector. Exact NV2A latency unknown.
                    value = (ramdac[0x6A0 / 4] & ~0x10u) | ((ramdac[0x6A0 / 4] & 1u) << 4); break;
                case 0x680630: case 0x680680: case 0x680684: case 0x680688: case 0x68068C: case 0x680690:
                case 0x680848: case 0x68084C: case 0x680880:
                case 0x680898: case 0x68089C: case 0x6808C0: case 0x6808C4:
                    value = ramdac[(offset - 0x680000) >> 2]; break;
                case 0x680814: value = verticalValidStart; break;
                case 0x680818: value = verticalValidEnd; break;
                case 0x680834: value = horizontalValidStart; break;
                case 0x680838: value = horizontalValidEnd; break;
                default: return -2;
            }
            value = (value >> shift) & mask;
            return 0;
        }
        public int Write(uint offset, int width, uint value)
        {
            if (offset is >= 0x001800 and <= 0x0018FF)
                return pci.WriteConfig(0x10000 + offset - 0x1800, width, value);
            if (offset is >= 0x601000 and < 0x602000 || offset is >= 0x0C0000 and < 0x0C1000 || offset is >= 0x681000 and < 0x682000)
                return WriteVGA(offset, width, value);
            int shift = (int)(offset & 3) * 8;
            uint mask;
            switch (width)
            {
                case 8: mask = 0xFFu << shift; break;
                case 16 when shift <= 16: mask = 0xFFFFu << shift; break;
                case 32 when shift == 0: mask = uint.MaxValue; break;
                default: return -2;
            }
            value = (value << shift) & mask;
            offset &= ~3u;
            if (offset is >= 0x002000 and < 0x004000) return WriteFIFO(offset - 0x2000, mask, value);
            if (offset is >= 0x008000 and < 0x009000) return WriteVideo(offset - 0x8000, mask, value);
            if (offset is >= 0x100000 and < 0x101000) return WritePFB(offset - 0x100000, mask, value);
            if (offset is >= 0x400000 and < 0x402000) return WritePGRAPH(offset - 0x400000, mask, value);
            if (offset is >= 0x700000 and < 0x800000) return WritePRAMIN(offset - 0x700000, mask, value);
            if (offset is >= 0x800000 and < 0xA00000) return WriteUSER(offset - 0x800000, mask, value);
            switch (offset)
            {
                case 0x0010B0: case 0x0010B4: case 0x0010B8: case 0x0010BC:
                case 0x0010C4: case 0x0010C8: case 0x0010CC: case 0x0010D4:
                case 0x0010D8: case 0x0010DC: case 0x0010E8:
                // Existing boot configuration bank, including 121C/1224. The
                // electrical behavior of these two offsets is not documented;
                // the functional model retains their programmed values only.
                case >= 0x001210 and <= 0x001250: case 0x001264:
                    pbus[(offset - 0x1000) >> 2] = (pbus[(offset - 0x1000) >> 2] & ~mask) | value; return 0;
                case 0x101000: straps = (straps & ~mask) | value; return 0;
                case 0x68050C: pllControl = (pllControl & ~mask) | value; return 0;
                case 0x000100: pmcSoftwareInterrupt = ((pmcSoftwareInterrupt & ~mask) | value) & 0x80000000; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x000140: interruptEnable = ((interruptEnable & ~mask) | value) & 3; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x000200:
                    lock (fifoLock) { pmcEnable = (pmcEnable & ~mask) | value; ScheduleFIFO(); }
                    return 0;
                case 0x009100: timerPending &= ~(value & 1); pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x009140: timerEnable = ((timerEnable & ~mask) | value) & 1; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x009200: timerDivide = ((timerDivide & ~mask) | value) & 0xFFFF; UpdateTimer(); return 0;
                case 0x009210: timerMultiply = ((timerMultiply & ~mask) | value) & 0xFFFF; UpdateTimer(); return 0;
                case 0x009400: timerTicks = (timerTicks & ~((ulong)mask >> 5)) | (value >> 5); return 0;
                case 0x009410: timerTicks = (timerTicks & ~((ulong)(mask & 0x1FFFFFFF) << 27)) | ((ulong)(value & 0x1FFFFFFF) << 27); return 0;
                case 0x009420: timerAlarm = ((timerAlarm & ~mask) | value) & 0xFFFFFFE0; return 0;
                case 0x600100: crtcPending &= ~(value & 1); pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x680500: nvpll = (nvpll & ~mask) | value; fifoClockRemainder = 0; UpdateTimer(); return 0;
                case 0x680504: mpll = (mpll & ~mask) | value; return 0;
                case 0x680508: vpll = (vpll & ~mask) | value; UpdateDisplay(); return 0;
                case 0x680600: generalControl = (generalControl & ~mask) | value; return 0;
                case 0x680800: verticalDisplayEnd = (verticalDisplayEnd & ~mask) | value; return 0;
                case 0x680808: verticalCrtc = (verticalCrtc & ~mask) | value; return 0;
                case 0x68080C: verticalSyncStart = (verticalSyncStart & ~mask) | value; return 0;
                case 0x680810: verticalSyncEnd = (verticalSyncEnd & ~mask) | value; return 0;
                case 0x680820: horizontalDisplayEnd = (horizontalDisplayEnd & ~mask) | value; return 0;
                case 0x680828: horizontalCrtc = (horizontalCrtc & ~mask) | value; return 0;
                case 0x68082C: horizontalSyncStart = (horizontalSyncStart & ~mask) | value; return 0;
                case 0x680830: horizontalSyncEnd = (horizontalSyncEnd & ~mask) | value; return 0;
                case 0x680804: verticalTotal = (verticalTotal & ~mask) | value; UpdateDisplay(); return 0;
                case 0x680824: horizontalTotal = (horizontalTotal & ~mask) | value; UpdateDisplay(); return 0;
                case 0x600140: crtcInterruptEnable = ((crtcInterruptEnable & ~mask) | value) & 1; pic.SetInterrupt(PIC.IRQ.GPU, IRQ); return 0;
                case 0x600804: crtcConfig = (crtcConfig & ~mask) | value; return 0;
                case 0x6806A0:
                    // Bit 4 is readback of the applied selector, not a second
                    // guest-programmable bit. Keep other existing latch bits.
                    ramdac[0x6A0 / 4] = ((ramdac[0x6A0 / 4] & ~mask) | value) & ~0x10u; return 0;
                case 0x680630: case 0x680680: case 0x680684: case 0x680688: case 0x68068C: case 0x680690:
                case 0x680848: case 0x68084C: case 0x680880:
                case 0x680898: case 0x68089C: case 0x6808C0: case 0x6808C4:
                    ramdac[(offset - 0x680000) >> 2] = (ramdac[(offset - 0x680000) >> 2] & ~mask) | value; return 0;
                case 0x600800: framebufferStart = ((framebufferStart & ~mask) | value) & 0x07FFFFFF; startWritten = true; return 0;
                case 0x680814: verticalValidStart = (verticalValidStart & ~mask) | value; return 0;
                case 0x680818: verticalValidEnd = (verticalValidEnd & ~mask) | value; heightWritten = true; UpdateDisplay(); return 0;
                case 0x680834: horizontalValidStart = (horizontalValidStart & ~mask) | value; return 0;
                case 0x680838: horizontalValidEnd = (horizontalValidEnd & ~mask) | value; widthWritten = true; UpdateDisplay(); return 0;
                default: return -2;
            }
        }

        // The completed field remains associated with the address latched at its
        // active-raster start, even if the guest programs the next display address.
        internal int GetCompletedScanout(out Scanout frame)
        {
            frame = completedScanout;
            return completedScanoutStatus;
        }

        // Validated scanout descriptor at the console-thread active-raster boundary.
        public struct Scanout
        {
            public uint Address;
            public int Width, Height, Pitch, BytesPerPixel;
        }
        public int GetScanout(out Scanout frame)
        {
            frame = default;
            if (!startWritten || !widthWritten || !heightWritten || (sequencer[1] & 0x20) != 0 || !attributeDisplayEnabled) return 1;
            if (horizontalValidStart != 0 || verticalValidStart != 0) return -2;
            uint width = horizontalValidEnd + 1, height = verticalValidEnd + 1;
            if (width == 0 || height == 0 || width > 4096 || height > 4096) return -2;
            int depth = crtc[0x28] & 3;
            int bytes = depth == 3 ? 4 : depth == 2 ? 2 : 0;
            // Depth 0 (VGA) is what a mode change passes through between its
            // steps: no frame-buffer scanout this field, not a fault.
            if (bytes == 0) return 1;
            int pitch = ((crtc[0x19] & 0xE0) << 3 | (crtc[0x25] & 0x20) << 6 | crtc[0x13]) * 8;
            if (pitch < width * bytes || (framebufferStart & (uint)(bytes - 1)) != 0) return -2;
            ulong end = (ulong)framebufferStart + (ulong)(height - 1) * (uint)pitch + width * (uint)bytes;
            if (end > RAM.SIZE_RAM) return -2;
            frame.Address = framebufferStart; frame.Width = (int)width; frame.Height = (int)height;
            frame.Pitch = pitch; frame.BytesPerPixel = bytes;
            return 0;
        }
    }
}
