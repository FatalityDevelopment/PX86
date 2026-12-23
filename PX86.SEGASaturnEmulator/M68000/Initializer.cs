using System.Runtime.InteropServices;
using ISA = PX86.M68000;
using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.M68000
{
    public unsafe partial class M68000
    {
        public void Init()
        {
            if (registerPin.IsAllocated)
                return;
            registerPin = GCHandle.Alloc(RAM.M68000_REGISTERS, GCHandleType.Pinned);
            GPr = (Register*)registerPin.AddrOfPinnedObject();
            SR = (ushort*)(GPr + 19);
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();
            ICache = (ISA.ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.M68000_ICACHE);
            XCache = (delegate* managed<M68000, ref ISA.ICacheEntry, int>*)(UnifiedMemory.Base + MemoryLayout.M68000_XCACHE);

        }

        public int Reset()
        {
            Array.Clear(RAM.M68000_REGISTERS);
            *runState = default;
            // The sound CPU's reset (SMPC SNDON) leaves the breakpoint cache set.
            BreakpointResume = null;
            BusBusyClocks = 0;
            new Span<nint>(XCache, MemoryLayout.M68000_ICACHE_ENTRIES).Clear();

            *SR = S | I;
            Stopped = false;
            LastError = string.Empty;

            int result = tlb.TLB_Read(0, 32, out uint stack);
            if (result < 0)
                return result;
            result = tlb.TLB_Read(4, 32, out uint address);
            if (result < 0)
                return result;
            GPr[A7].u32 = stack;
            GPr[SSP].u32 = stack;
            Position = address;
            return 0;
        }
    }
}
