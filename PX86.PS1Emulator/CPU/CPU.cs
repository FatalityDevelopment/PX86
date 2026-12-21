using System.Runtime.InteropServices;
using GeometryProcessor = PX86.PS1Emulator.GTE.GTE;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU : IDisposable
    {
        public readonly GeometryProcessor gte;

        public CPU(GeometryProcessor gte)
        {
            instance = this;
            this.gte = gte;
        }

        public void Init()
        {
            if (__cpuHandle.IsAllocated)
                return;
            __cpuHandle = GCHandle.Alloc(RAM.CPU_REGISTERS, GCHandleType.Pinned);
            uint* p = (uint*)__cpuHandle.AddrOfPinnedObject();
            GPr = (Register32*)p;
            p += 33;
            HIloSA = (Register32*)p;
            p += 3;
            CPr = p;
            runState = (RuntimeState*)NativeMemory.AllocZeroed((nuint)sizeof(RuntimeState));
            InitializeExecTable();
            Reset();
        }

        public void Reset()
        {
            *runState = default;
            Array.Clear(RAM.CPU_REGISTERS);
            PerformanceCounter = 0;
            new Span<R3000A.ICacheEntry>(CPU_RAM_Cache, MemoryLayout.ICACHE_ENTRIES).Clear();
            new Span<XCacheEntry>(CPU_RAM_XCache, MemoryLayout.ICACHE_ENTRIES).Clear();
            InitICache();
            FlushRegisters();
            Position = unchecked((int)0xBFC00000u);
        }

        public void ExecPS1(EXE exe)
        {
            exe.Load((byte*)RAM.MainRAM);
            int first = (int)((exe.LoadAddress & 0x1FFFFFFF) >> 2);
            int end = first + (int)(exe.LoadSize >> 2);
            for (int i = first; i < end; i++)
                InvalidateICacheWrite(i);
            if (exe.BssSize != 0)
            {
                first = (int)((exe.BssAddress & 0x1FFFFFFF) >> 2);
                end = first + (int)(exe.BssSize >> 2);
                for (int i = first; i < end; i++)
                    InvalidateICacheWrite(i);
            }

            // New execution context, not a return to the interrupted BIOS bootstrap.
            GPr[0].u32 = 0;
            GPr[4].u32 = 1;
            GPr[5].u32 = 0;
            GPr[28].u32 = exe.GP;
            GPr[29].u32 = exe.Stack;
            GPr[30].u32 = exe.Stack;
            GPr[31].u32 = 0;
            // POST can return from inside a delay slot before RunX retires it.
            // Discard the entire previous execution context, retaining only the
            // debugger setting and cache statistics. Position rebinds both
            // current and pending execution mappings to the executable.
            bool breakOnException = runState->BreakOnException;
            int cacheCounter = runState->cacheCounter;
            int recacheCounter = runState->recacheCounter;
            *runState = default;
            runState->BreakOnException = breakOnException;
            runState->cacheCounter = cacheCounter;
            runState->recacheCounter = recacheCounter;

            // Enter the game in kernel mode with ordinary RAM accesses.
            // Keep the initialized BIOS interrupt enable/mask state: this
            // handoff does not execute the BIOS EnterCriticalSection routine.
            CPr[12] &= ~0x00010002u;
            CPr[13] &= ~0xC000007Cu;
            Position = unchecked((int)exe.EntryPoint);
        }

        public void Dispose()
        {
            tlb.Dispose();
            if (__cpuHandle.IsAllocated)
                __cpuHandle.Free();
            NativeMemory.Free(runState);
            runState = null;
            GPr = HIloSA = null;
            CPr = null;
        }
    }
}
