using System;

namespace PX86.PS2Emulator.GS
{
    internal class Video
    {
        private readonly Action vblankStart;
        private readonly Action vblankEnd;
        private readonly Action hblankStart;
        private readonly Action hblankEnd;
        private readonly Action gsVsync;

        private int cyclesPerScanline;

        // GS vertical timing is field-based. NTSC is 525 scanlines per two-field
        // frame, so fields alternate 262/263 lines. PAL similarly alternates
        // 312/313 from 625 lines. VBLANK/CSR.FIELD therefore run at 59.94/50 Hz,
        // not at the 29.97/25 Hz complete-frame rate.
        private int fullFrameScanlines;
        private int fullVisibleScanlines;
        private int totalScanlines;
        private int visibleScanlines;
        private int fieldPhase;

        private int cycleInScanline;
        private int scanline;
        private bool inVBlank;
        private bool frameReady;
        private bool gsVsyncPending;
        private ulong vblankStartCount;
        private ulong absoluteScanline;
        private bool palMode;

        public bool InVBlank => inVBlank;
        public bool FrameReady => frameReady;
        public int Scanline => scanline;
        public ulong VBlankStartCount => vblankStartCount;
        public bool IsPalMode => palMode;
        public HWController.CycleVideoMode Mode => palMode ? HWController.CycleVideoMode.PAL : HWController.CycleVideoMode.NTSC;

        // Informational only. Execution is never wall-clock limited by this value.
        public ulong RefreshRateHz => HWController.CycleClock.VideoRefreshHz(Mode);
        public double RefreshScale => HWController.CycleClock.VideoRefreshScale(Mode);
        public double NominalFieldRateHz => RefreshRateHz;

        public Video(Action onVBlankStart, Action onVBlankEnd, Action onHBlankStart = null, Action onHBlankEnd = null, Action onGsVsync = null)
        {
            vblankStart = onVBlankStart;
            vblankEnd = onVBlankEnd;
            hblankStart = onHBlankStart;
            hblankEnd = onHBlankEnd;
            gsVsync = onGsVsync;

            SetNtscDefaults();
        }

        // The vblank count runs for as long as the console does: a program's own GS reset keeps it.
        public void Reset(bool coldBoot)
        {
            SetNtscDefaults();

            cycleInScanline = 0;
            scanline = 0;
            fieldPhase = 0;
            ConfigureCurrentField();
            inVBlank = false;
            frameReady = false;
            gsVsyncPending = false;
            if (coldBoot)
                vblankStartCount = 0;
            absoluteScanline = 0;
        }

        public void Tick() => Advance(1);

        internal void WriteState(System.IO.BinaryWriter writer)
        {
            writer.Write(cyclesPerScanline);
            writer.Write(fullFrameScanlines); writer.Write(fullVisibleScanlines);
            writer.Write(totalScanlines); writer.Write(visibleScanlines); writer.Write(fieldPhase);
            writer.Write(cycleInScanline); writer.Write(scanline);
            writer.Write(inVBlank); writer.Write(frameReady); writer.Write(gsVsyncPending);
            writer.Write(vblankStartCount); writer.Write(absoluteScanline); writer.Write(palMode);
        }

        internal void ReadState(System.IO.BinaryReader reader)
        {
            cyclesPerScanline = reader.ReadInt32();
            fullFrameScanlines = reader.ReadInt32(); fullVisibleScanlines = reader.ReadInt32();
            totalScanlines = reader.ReadInt32(); visibleScanlines = reader.ReadInt32(); fieldPhase = reader.ReadInt32();
            cycleInScanline = reader.ReadInt32(); scanline = reader.ReadInt32();
            inVBlank = reader.ReadBoolean(); frameReady = reader.ReadBoolean(); gsVsyncPending = reader.ReadBoolean();
            vblankStartCount = reader.ReadUInt64(); absoluteScanline = reader.ReadUInt64(); palMode = reader.ReadBoolean();
        }

        // Bulk EE-cycle advance with exact scanline/field edge emission. There is no
        // host-time sleep, limiter, or pacing here: emulated EE cycles alone drive GS
        // HBLANK and VBLANK.
        public void Advance(int cycles)
        {
            if (cycles <= 0)
                return;

            

            long totalCycles = (long)cycleInScanline + cycles;
            if (totalCycles < cyclesPerScanline)
            {
                cycleInScanline = (int)totalCycles;
                return;
            }
            int crossedScanlines = (int)(totalCycles / cyclesPerScanline);
            cycleInScanline = (int)(totalCycles % cyclesPerScanline);

            for (int i = 0; i < crossedScanlines; i++)
                AdvanceScanline();
        }

        private void AdvanceScanline()
        {
            hblankStart?.Invoke();
            hblankEnd?.Invoke();

            absoluteScanline++;
            scanline++;

            if (!inVBlank && scanline >= visibleScanlines)
            {
                inVBlank = true;
                frameReady = true;
                gsVsyncPending = true;
                vblankStartCount++;
                vblankStart?.Invoke();
            }

            if (gsVsyncPending && inVBlank && scanline - visibleScanlines >= GsVsyncDelayScanlines())
                FireGsVsync();

            if (scanline < totalScanlines)
                return;

            if (inVBlank)
            {
                if (gsVsyncPending)
                    FireGsVsync();

                vblankEnd?.Invoke();
            }

            scanline = 0;
            inVBlank = false;
            fieldPhase ^= 1;
            ConfigureCurrentField();
        }

        public bool ConsumeFrameReady()
        {
            if (!frameReady)
                return false;

            frameReady = false;
            return true;
        }

        public void UpdateMode(ulong smode1, ulong smode2, ulong syncv, ulong synch1, ulong synch2)
        {
            uint vtotal = (uint)(syncv & 0x7FFUL);
            palMode = vtotal >= 570;

            if (palMode)
            {
                fullFrameScanlines = 625;
                fullVisibleScanlines = 512;
            }
            else
            {
                fullFrameScanlines = (int)PX86.PS2Emulator.EmulatedTiming.NtscScanlinesPerFrame;
                fullVisibleScanlines = (int)PX86.PS2Emulator.EmulatedTiming.NtscVisibleScanlines;
            }

            cyclesPerScanline = Math.Max(1, (int)PX86.PS2Emulator.EmulatedTiming.EeCyclesPerScanline);
            ConfigureCurrentField();

            if (scanline >= totalScanlines)
                scanline %= totalScanlines;

            // Do NOT recompute inVBlank here. Real hardware doesn't retroactively
            // change the CURRENT instantaneous vblank state just because SMODE1/
            // SMODE2/SYNCV/SYNCH1/SYNCH2 got rewritten (routine display setup, e.g.
            // SMODE2 field/interlace toggling, which games do constantly, not just
            // once at boot) -- a mode change only affects FUTURE scanline timing.
            // This used to silently overwrite inVBlank against the (possibly just-
            // changed) visibleScanlines bound without ever calling vblankStart/
            // vblankEnd, desyncing the flag from the callbacks that are supposed to
            // track it. If that flip landed on inVBlank=false while a real vblank
            // was already in progress, the very next AdvanceScanline() call would
            // see "!inVBlank && scanline >= visibleScanlines" as newly true and fire
            // vblankStart AGAIN for the same physical vblank period -- exactly the
            // "padman: ***vblank overlap***" IOP driver message this was producing.
            if (cycleInScanline >= cyclesPerScanline)
                cycleInScanline %= cyclesPerScanline;
        }

        private void ConfigureCurrentField()
        {
            int firstTotal = fullFrameScanlines >> 1;
            int firstVisible = fullVisibleScanlines >> 1;

            totalScanlines = firstTotal + (fieldPhase != 0 ? (fullFrameScanlines & 1) : 0);
            visibleScanlines = firstVisible + (fieldPhase != 0 ? (fullVisibleScanlines & 1) : 0);

            totalScanlines = Math.Max(1, totalScanlines);
            visibleScanlines = Math.Clamp(visibleScanlines, 1, totalScanlines);
        }

        private int GsVsyncDelayScanlines()
        {
            return palMode ? 3 : 4;
        }

        private void FireGsVsync()
        {
            gsVsyncPending = false;
            gsVsync?.Invoke();
        }

        private void SetNtscDefaults()
        {
            cyclesPerScanline = Math.Max(1, (int)PX86.PS2Emulator.EmulatedTiming.EeCyclesPerScanline);
            fullFrameScanlines = (int)PX86.PS2Emulator.EmulatedTiming.NtscScanlinesPerFrame;
            fullVisibleScanlines = (int)PX86.PS2Emulator.EmulatedTiming.NtscVisibleScanlines;
            palMode = false;
            fieldPhase = 0;
            ConfigureCurrentField();
        }
    }
}
