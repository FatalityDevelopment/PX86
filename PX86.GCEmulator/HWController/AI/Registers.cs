namespace PX86.GCEmulator.HWController
{
    public static partial class AI
    {
        // Word indices in RAM.HW_REGS. Four 32-bit ports at physical
        // 0x0C006C00-0x0C006C0F, normally exposed at effective 0xCC006C00.
        // This counter/interrupt belongs to disc streaming; DSP audio DMA
        // registers and its separate interrupt belong to DSPInterface.
        public const int CONTROL = 0x6C00 / 4;
        public const int VOLUME = 0x6C04 / 4;
        public const int SAMPLE_COUNT = 0x6C08 / 4;
        public const int INTERRUPT_TIMING = 0x6C0C / 4;
    }
}
