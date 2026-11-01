using PX86;
namespace PX86.PS2Emulator
{
    internal static class EmulatedTiming
    {
        public const ulong EeCyclesPerSecond = PX86.PS2Emulator.HWController.CycleClock.EE_CLOCK;
        public const ulong IopCyclesPerSecond = PX86.PS2Emulator.HWController.CycleClock.IOP_CLOCK;
        public const ulong CdvdRtcCrystalHz = PX86.PS2Emulator.HWController.CycleClock.CDVD_CLOCK;
        public const ulong GsCyclesPerSecond = PX86.PS2Emulator.HWController.CycleClock.GS_CLOCK;
        public const ulong Spu2CyclesPerSecond = PX86.PS2Emulator.HWController.CycleClock.SPU2_CLOCK;
        public const ulong Spu2SamplesPerSecond = PX86.PS2Emulator.HWController.CycleClock.SPU2_SAMPLE_CLOCK;
        public const ulong HostClockTicksPerSecond = PX86.PS2Emulator.HWController.CycleClock.HOST_CLOCK;

        public const ulong NtscScanlinesPerFrame = PX86.PS2Emulator.HWController.CycleClock.NTSC_SCANLINES_PER_FRAME;
        public const ulong NtscVisibleScanlines = PX86.PS2Emulator.HWController.CycleClock.NTSC_VISIBLE_SCANLINES;
        public const ulong FramesPerSecond = PX86.PS2Emulator.HWController.CycleClock.NTSC_FRAMES_PER_SECOND;
        public const ulong FieldsPerFrame = PX86.PS2Emulator.HWController.CycleClock.NTSC_FIELDS_PER_FRAME;
        public const ulong EeCyclesPerFrame = PX86.PS2Emulator.HWController.CycleClock.EE_CYCLES_PER_FRAME;
        public const ulong EeCyclesPerScanline = PX86.PS2Emulator.HWController.CycleClock.EE_CYCLES_PER_SCANLINE;
        public const ulong EeCyclesPerField = PX86.PS2Emulator.HWController.CycleClock.EE_CYCLES_PER_FIELD;
        public const ulong NtscVisibleScanlinesPerField = PX86.PS2Emulator.HWController.CycleClock.NTSC_VISIBLE_SCANLINES_PER_FIELD;
        public const ulong EeCyclesPerVisibleField = PX86.PS2Emulator.HWController.CycleClock.EE_CYCLES_PER_VISIBLE_FIELD;
        public const ulong GsCyclesPerFrame = PX86.PS2Emulator.HWController.CycleClock.GS_CYCLES_PER_FRAME;
        public const ulong GsCyclesPerScanline = PX86.PS2Emulator.HWController.CycleClock.GS_CYCLES_PER_SCANLINE;
        public const ulong GsCyclesPerField = PX86.PS2Emulator.HWController.CycleClock.GS_CYCLES_PER_FIELD;

        public const ulong IopCyclesPerEeCycleNumerator = PX86.PS2Emulator.HWController.CycleClock.IOP_CYCLES_PER_EE_CYCLE_NUMERATOR;
        public const ulong IopCyclesPerEeCycleDenominator = PX86.PS2Emulator.HWController.CycleClock.IOP_CYCLES_PER_EE_CYCLE_DENOMINATOR;
    }
}
