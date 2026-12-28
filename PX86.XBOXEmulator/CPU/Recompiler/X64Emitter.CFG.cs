namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private uint[] cfgAddresses = [];
        private bool[] cfgStarts = [];
        private readonly int[] cfgLabels = new int[JITx86_x86ia32.DefaultLinearScanLimit];
        private readonly int[] cfgPrefixes = new int[JITx86_x86ia32.DefaultLinearScanLimit];
        private int[] cfgFixups = new int[JITx86_x86ia32.DefaultLinearScanLimit * 4];
        private int[] cfgTargets = new int[JITx86_x86ia32.DefaultLinearScanLimit * 4];
        private int cfgCount, cfgFixupCount;
        private uint[]? cfgFlagsLive;

        internal void ConfigureCFG(uint[] addresses, bool[] starts, int count, bool tail, uint[] flagsLive)
        {
            if (tail)
                return;
            cfgFlagsLive = flagsLive;
            cfgAddresses = addresses;
            cfgStarts = starts;
            cfgCount = count;
            Array.Fill(cfgPrefixes, -1, 0, count);
        }

        internal void MarkCFGSection(int index)
        {
            r11SyncedAt = -1;
            if (cfgCount != 0)
            {
                cfgLabels[index] = Position;
                cfgPrefixes[index] = 0;
            }
        }

        // A direct entry to an already emitted instruction may skip the
        // preceding instructions, but must never skip an FP activation or
        // permission check on which subsequent instructions depend.
        internal void MarkCFGInstruction(int index, int prefix)
        {
            r11SyncedAt = -1;
            if (cfgCount == 0 || fpChecked != 0 || fpActivationEmitted) return;
            cfgLabels[index] = Position;
            cfgPrefixes[index] = prefix;
        }
        internal int CFGPrefix(int index) => cfgPrefixes[index];

        // Section index of an in-graph edge target, or -1.
        private int CFGTarget(uint target)
        {
            if (cfgCount == 0) return -1;
            int index = JITx86_x86ia32.IndexOf(target);
            return index >= 0 && cfgStarts[index] ? index : -1;
        }

        // Guest flags must be packed for an in-graph target only if that
        // section reads them before overwriting them.
        private bool CFGFlagsLive(int index) => cfgFlagsLive == null || cfgFlagsLive[index] != 0;

        // The completed section has charged its exact clocks; the charge left
        // the remaining quota in the host flags. A taken in-block edge obeys
        // the same quota as an external transfer: the cold budget exit
        // publishes the target PC, the hot edge jumps straight to its section.
        // A fallthrough edge never tests the quota (see Finish).
        private void CFGEdge(uint target, int index, bool budget)
        {
            if (budget) coldBudget.Add((Jcc(0xE), target)); // JLE
            if (cfgFixupCount == cfgFixups.Length)
            {
                Array.Resize(ref cfgFixups, cfgFixups.Length * 2);
                Array.Resize(ref cfgTargets, cfgTargets.Length * 2);
            }
            cfgTargets[cfgFixupCount] = index;
            cfgFixups[cfgFixupCount++] = Jump();
        }

        internal int CFGSectionAddress(int index) => cfgLabels[index];

        internal void PatchCFG()
        {
            for (int i = 0; i < cfgFixupCount; i++)
                Patch(cfgFixups[i], cfgLabels[cfgTargets[i]]);
        }
    }
}
