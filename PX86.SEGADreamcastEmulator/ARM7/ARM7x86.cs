namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        // Instructions a block may hold.
        public void Setx86Limit(int limit) => Recompiler.JITx86_ARM7.DefaultLinearScanLimit = limit;

        // The emitted run loop: compiled blocks chained to each other until the clocks are used up,
        // with FIQ entry and mode changes. A block runs to its end: what it ran past the clocks asked
        // for is in the result. Returns the clocks run or a negative error.
        public delegate* unmanaged<long, int> RunX86Chain;
    }
}
