using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.HWController
{
    public static partial class HWController
    {
        public static Processor Gekko = null!;
        public static DSP.DSP Dsp = null!;
        public static GX.GCVulkan? gx;

        public static void Init(Processor processor, DSP.DSP signalProcessor)
        {
            Gekko = processor;
            Dsp = signalProcessor;
            gx = null;
            EXI.RTC = unchecked((uint)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 946684800));
        }

        public static void Reset()
        {
            Array.Clear(Memory.RAM.ARAM);
            Array.Clear(Memory.RAM.DSP_IRAM);
            Array.Clear(Memory.RAM.DSP_DRAM);
            PI.Reset();
            CP.Reset();
            PE.Reset();
            Dsp.Reset();
            DSPInterface.Reset();
            DI.Reset();
            EXI.Reset();
            VI.Reset();
            MI.Reset();
            AI.Reset();
            SI.Reset();
        }
    }
}
