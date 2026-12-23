using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class DSPInterface
    {
        // Active ARAM bus transfer. Addresses/count are bytes, aligned to one
        // 32-byte burst; the deadline is measured in 486-MHz Gekko cycles.
        public static ulong ARAMRemainingCycles;
        public static uint ARAMMainAddress;
        public static uint ARAMAddress;
        public static uint ARAMCount;
        public static uint ARAMDirection;
        public static uint ARAMMode;        // Sample-end latch. Writing YN2 restarts processed accelerator reads.
        public static byte AcceleratorStopped;
        public static ulong AudioCycles;
        public static ulong AudioStartCycles;
        public static uint AudioAddress;
        public static uint AudioBlocks;
        public static Action<short, short>? Output;
        // MMIO write handlers configure the endpoint; the scheduler never polls it.
        public static Func<int, int>? ConfigureAudio;

        public static int SynchronizeAudioOutput()
        {
            if ((RAM.HW_REGS[AUDIO_CONTROL] & 0x8000) == 0) return 0;
            int rate = (RAM.HW_REGS[AI.CONTROL] & 0x40) != 0 ? 32028 : 48043;
            return ConfigureAudio?.Invoke(rate) ?? 0;
        }
        public static string LastError = string.Empty;
        public static void Reset()
        {
            Array.Clear(RAM.HW_REGS, MAIL_TO_DSP, 0x40 / 4);
            Array.Clear(RAM.DSP_HW_REGS);
            RAM.HW_REGS[CONTROL] = 0x0804;
            RAM.HW_REGS[AR_MODE] = 1;
            ARAMRemainingCycles = 0;
            ARAMMainAddress = 0;
            ARAMAddress = 0;
            ARAMCount = 0;
            ARAMDirection = 0;
            ARAMMode = 0;
            AcceleratorStopped = 0;
            AudioCycles = 0;
            AudioStartCycles = 0;
            AudioAddress = 0;
            AudioBlocks = 0;
            LastError = string.Empty;
            PI.ClearInterrupt(PI.IRQ.DSP);
        }

        public static void WriteControl(ushort value)
        {
            uint previous = RAM.HW_REGS[CONTROL];
            // Pending sources are W1C; enables and DSP control are writable.
            // ARAM busy is owned by DMA, not by the CPU's control write.
            RAM.HW_REGS[CONTROL] = (previous & 0x02A8 & ~(uint)(value & 0xA8)) | (uint)(value & 0x0956);
            if ((value & 1) != 0)
            {
                RAM.HW_REGS[AUDIO_CONTROL] = 0;
                AudioCycles = 0;
                AudioStartCycles = 0;
                HWController.Dsp.SetExecutionAddress(0x8000);
                HWController.Dsp.R[8] = HWController.Dsp.R[9] = HWController.Dsp.R[10] = HWController.Dsp.R[11] = 0xFFFF;
            }

            // INIT falling edge boots the 512-word initialization program.
            // Gekko words and DSP words both use host numeric order.
            if ((previous & 0x800) != 0 && (value & 0x800) == 0)
            {
                RAM.ResolveGpuWrites(0x01000000, 1024);
                if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device(0x01000000, 1024, false);
                for (int index = 0; index < 512; index++)
                {
                    uint word = RAM.MAIN_RAM[0x01000000 / 4 + index / 2];
                    RAM.DSP_IRAM[index] = (ushort)(word >> ((index & 1) == 0 ? 16 : 0));
                }
                DSP.JITx86_DSP.InvalidateInstructionWrite(HWController.Dsp, 0, 0, 512);
                HWController.Dsp.SetExecutionAddress(0);
            }

            uint control = RAM.HW_REGS[CONTROL];
            if (((control >> 1) & control & 0xA8) != 0)
                PI.SetInterrupt(PI.IRQ.DSP);
            else
                PI.ClearInterrupt(PI.IRQ.DSP);
        }
    }
}
