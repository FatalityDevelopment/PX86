using static PX86.DSP56300;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        public void Reset()
        {
            Array.Clear(x);
            Array.Clear(y);
            Array.Clear(p);
            Array.Clear(cache);
            // Marks survive a guest reset (the cache is cleared only by a launch).
            BreakpointResume = null;
            ResetNative();
            runState = default;
            runState.ResetHeld = true;
            ResetRegisters();
            apu.ResetDMA(this);
        }

        public void SetReset(bool held)
        {
            if (held && !runState.ResetHeld)
            {
                ulong clocks = runState.TotalCycles, retired = runState.RetiredInstructions, polling = runState.PollingCycles;
                runState = default;
                runState.TotalCycles = clocks;
                runState.RetiredInstructions = retired;
                runState.PollingCycles = polling;
                ResetRegisters();
                apu.ResetDMA(this);
            }
            runState.ResetHeld = held;
        }

        private void ResetRegisters()
        {
            Array.Clear(R);
            Array.Clear(stackPC);
            Array.Clear(stackSR);
            for (int i = 0; i < 8; i++)
                R[M0 + i] = 0xFFFFFF;
            // Interrupt priority mask is set at reset. Program memory is not cleared by processor reset.
            R[SR] = 0x300;
            LastError = string.Empty;
        }
    }
}
