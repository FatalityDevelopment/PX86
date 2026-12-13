using Assembly = PX86.DSP56300;
using ICacheEntry = PX86.DSP56300.ICacheEntry;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        private struct XCacheEntry
        {
            public delegate* managed<DSP, ref ICacheEntry, int> Exec;
            public ICacheEntry Instruction;
            public bool Valid;
        }

        private readonly XCacheEntry[] cache = new XCacheEntry[4096];

        private int Fetch(uint address, ref XCacheEntry execution)
        {
            ref ICacheEntry entry = ref execution.Instruction;
            uint extension = address + 1 < (uint)p.Length ? p[address + 1] : 0;
            int result = Assembly.Decode(p[address], extension, ref entry);
            if (result < 0)
                return result;
            if (address + (uint)entry.Width > (uint)p.Length)
                return -2;

            // Resolve the complete execution form only on an instruction-cache miss.
            if (entry.Form > 128)
            {
                int form = entry.Form & 127;
                if (form >= ParallelExecTable.Length)
                    return -2;
                execution.Exec = entry.Index is Assembly.OpIndexes.ASM_NOP or Assembly.OpIndexes.ASM_MOVE
                    ? ParallelMoveTable[form] : ParallelExecTable[form];
            }
            else
                execution.Exec = ExecTable[entry.Index];

            execution.Valid = true;
            return 0;
        }
    }
}
