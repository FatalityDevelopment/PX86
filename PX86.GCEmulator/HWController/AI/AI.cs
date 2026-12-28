using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static partial class AI
    {
        public static ulong SampleCycles;
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, CONTROL, 4);
            RAM.HW_REGS[CONTROL] = 0x42; // Streaming 48 kHz, DSP DMA 32 kHz, stopped.
            SampleCycles = 0;
            ResetMusic();
            PI.ClearInterrupt(PI.IRQ.AI);
        }

        public static int WriteControl(uint value)
        {
            uint previous = RAM.HW_REGS[CONTROL];
            uint control = (value & 0x57) | (previous & ~value & 8);
            RAM.HW_REGS[CONTROL] = control;
            if (((previous ^ control) & 0x40) != 0)
            {
                // Preserve fractional progress through the DMA burst when its
                // sample clock changes. Streaming's counter has its own phase.
                ulong oldPeriod = (previous & 0x40) != 0 ? 15174UL : 10116UL;
                ulong newPeriod = (control & 0x40) != 0 ? 15174UL : 10116UL;
                DSPInterface.AudioCycles = DSPInterface.AudioCycles * newPeriod / oldPeriod;
            }
            if ((value & 0x20) != 0)
            {
                RAM.HW_REGS[SAMPLE_COUNT] = 0;
                SampleCycles = 0;
            }
            else if (((previous ^ control) & 3) != 0)
                SampleCycles = 0;
            if ((control & 0x0C) == 0x0C)
                PI.SetInterrupt(PI.IRQ.AI);
            else
                PI.ClearInterrupt(PI.IRQ.AI);
            return ((previous ^ control) & 0x40) != 0 ? DSPInterface.SynchronizeAudioOutput() : 0;
        }

        public static int Advance(ulong cycles)
        {
            uint control = RAM.HW_REGS[CONTROL];
            if ((control & 1) == 0) return 0;

            // The GameCube's audio divider is 1124, not the Wii's 1125.
            // 486 MHz / (9 * 1124) gives the actual nominal-48-kHz sample clock.
            ulong period = (control & 2) != 0 ? 10116UL : 15174UL;
            if (SampleCycles + cycles < period) { SampleCycles += cycles; return 0; }
            ulong samples = cycles / period;
            SampleCycles += cycles % period;
            samples += SampleCycles / period;
            SampleCycles %= period;
            if (samples == 0) return 0;

            uint previous = RAM.HW_REGS[SAMPLE_COUNT];
            RAM.HW_REGS[SAMPLE_COUNT] = unchecked(previous + (uint)samples);
            ulong distance = unchecked(RAM.HW_REGS[INTERRUPT_TIMING] - previous);
            if (distance == 0) distance = 0x100000000;
            if ((control & 0x10) == 0 && samples >= distance)
            {
                RAM.HW_REGS[CONTROL] |= 8;
                if ((control & 4) != 0)
                    PI.SetInterrupt(PI.IRQ.AI);
            }
            return DI.Streaming ? PlayMusic(samples) : 0;
        }
    }
}
