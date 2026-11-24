namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        // ISI cause bits are copied to SRR1; DSI cause bits are written to DSISR.
        // Store faults additionally set DSISR.ST. These describe guest faults,
        // independently of the host's cached translation and instruction tables.
        private const uint FAULT_TRANSLATION = 0x40000000;
        private const uint FAULT_PROTECTION = 0x08000000;
        private const uint FAULT_NO_EXECUTE = 0x10000000;
        private const uint FAULT_STORE = 0x02000000;
    }
}
