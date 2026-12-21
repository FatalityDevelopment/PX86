namespace PX86.SEGADreamcastEmulator.HWController
{
    // Performance counters: PMCR1/2 (0xFF000084/88) select an event, PMCTRnH/L
    // (0xFF100004-0xFF100010) are 48-bit counts. Elapsed time (0x23) counts CPU
    // clocks (the bus-ratio mode increments by the ratio per bus clock, the same
    // total); instructions issued (0x13) and interrupts (0x16) count those events.
    // Cache miss, fill and freeze events never occur: no cache is modelled.
    public sealed unsafe partial class Ccn
    {
        private readonly ushort[] pmcr = new ushort[2];
        // Count held when the event source was last sampled, and that source's value then.
        private readonly ulong[] performanceCount = new ulong[2];
        private readonly ulong[] performanceBase = new ulong[2];

        // Running total of the event PMCR selects (0: an event this machine never has).
        private ulong PerformanceEvents(int ch, ushort control) => (control & 0xC000) != 0xC000 ? 0 : (control & 0x3F) switch
        {
            0x23 => hw.sh4.runState->Cycle,
            0x13 => (ulong)hw.sh4.runState->Count,
            0x16 => hw.sh4.InterruptCount,
            _ => 0
        };

        private ulong PerformanceCount(int ch) =>
            (performanceCount[ch] + PerformanceEvents(ch, pmcr[ch]) - performanceBase[ch]) & 0xFFFFFFFFFFFFul;

        public int ReadPerformanceCounter(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 32 || address < 0xFF100004 || address > 0xFF100010 || (address & 3) != 0)
                return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            int index = (int)((address - 0xFF100004) >> 2);
            ulong count = PerformanceCount(index >> 1);
            value = (index & 1) == 0 ? (uint)(count >> 32) : (uint)count;
            return 0;
        }
        }
}
