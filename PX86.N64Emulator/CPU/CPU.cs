using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU : IDisposable
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        public const int CriticalError = -96;
        public const int BreakPointOperation = -4;
        public const int UnknownBreakPointOperation = -5;
        public const int DATA = 32, FETCH = 33;
        public const int BadVAddr = 8, Status = 12, Cause = 13, EPC = 14;
        public const int AddressLoad = 4, AddressStore = 5, Syscall = 8;
        public const int Breakpoint = 9, InstructionModeViolation = 10, Overflow = 12, Trap = 13;
        public const int TLBModification = 1, TLBLoad = 2, TLBStore = 3;
        public const int CoprocessorUnusable = 11, FloatingPoint = 15;
        public const int Index = 0, Random = 1, EntryLo0 = 2, EntryLo1 = 3;
        public const int Context = 4, PageMask = 5, Wired = 6, Count = 9;
        public const int EntryHi = 10, Compare = 11, PRId = 15, Config = 16;
        public const int LLAddr = 17, XContext = 20, ErrorEPC = 30;

        public readonly Bus bus;
        public readonly TLB tlb;
        public Register* GPr;
        public readonly ulong[] FPU_REGISTERS = new ulong[32];
        public Register* HIlo;
        public ulong* CPr;
        public RuntimeState* runState;
        public delegate* managed<CPU, ref VR4300.ICacheEntry, int>[] ExecTable = null!;
        // The recompiler's native loop (JITx86_VR4300.InitializeX86Chain): RunX's contract.
        public delegate* unmanaged<long, long> RunX86Chain;
        public string LastError = string.Empty;
        // The decoded instruction cache, shared by the interpreter and the recompiler and
        // by every virtual alias of the code. Like the IOP's RAM and ROM0 caches it is one
        // linear native array per executable memory region, indexed by the region's word
        // index -- RDRAM (8 MiB) and the SP memories (DMEM, IMEM) -- never moved or freed,
        // so the emitted code addresses its entries directly. ICachePages views them a
        // 4 KiB physical page at a time (1024 64-byte entries); a page outside the regions
        // is allocated on its first fetch.
        public const int ICachePageCount = 1 << 17;
        public const int RDRAMICacheEntries = (int)(RAM.RDRAMSize >> 2);
        public const int SPICacheEntries = 0x2000 >> 2;
        public const uint SPPhysicalBase = 0x04000000;
        // RDRAM's entries and then the SP memories' in one allocation, so one region index
        // (the code-valid map's and the owner lists') addresses either.
        public const int CodeICacheEntries = RDRAMICacheEntries + SPICacheEntries;
        internal readonly VR4300.ICacheEntry* CodeICache =
            (VR4300.ICacheEntry*)(UnifiedMemory.Base + MemoryLayout.VR4300_ICACHE);
        internal VR4300.ICacheEntry* RDRAMICache => CodeICache;
        // The breakpoint cache, by the code cache's index; read only while any is set (by the
        // interpreter, and by the recompiler, which compiles around a marked word).
        internal readonly BreakpointEntry* Breakpoints = (BreakpointEntry*)(UnifiedMemory.Base + MemoryLayout.VR4300_BREAKPOINTS);
        internal int BreakpointCount;
        // The breakpoint this CPU paused at (null = none): arriving there again on resume runs its
        // opcode instead of pausing again.
        internal BreakpointEntry* BreakpointResume;
        internal VR4300.ICacheEntry* SPICache => CodeICache + RDRAMICacheEntries;
        internal readonly VR4300.ICacheEntry** ICachePages;
        // Currently selected executable page. Translation and cache selection occur
        // only when execution moves to another page or its mapping changes.
        private GCHandle registerPin;

        // The decoded entries of a physical page.
        internal VR4300.ICacheEntry* ICachePage(uint physical)
        {
            VR4300.ICacheEntry* page = ICachePages[physical >> 12];
            if (page == null)
            {
                page = (VR4300.ICacheEntry*)NativeMemory.AllocZeroed(1024, (nuint)sizeof(VR4300.ICacheEntry));
                ICachePages[physical >> 12] = page;
            }
            return page;
        }

        public void InvalidateInstructionCache()
        {
            // The code regions' entries as one block, its pages traded for new ones: only what a
            // game decodes takes RAM. Then the pages allocated outside them.
            UnifiedMemory.Clear(CodeICache, (nuint)CodeICacheEntries * (nuint)sizeof(VR4300.ICacheEntry));
            for (int i = 0; i < ICachePageCount; i++)
                if (ICachePages[i] != null && (nuint)(ICachePages[i] - CodeICache) >= CodeICacheEntries)
                    NativeMemory.Clear(ICachePages[i], 1024 * (nuint)sizeof(VR4300.ICacheEntry));
            runState->ExecRAM = null;
            runState->ExecCache = null;
            // The cleared entries held the owner lists and block heads.
            JITx86_VR4300.ResetJitMetadata();
        }

        internal static readonly ulong[] CP0WriteMasks =
        [
            0x8000003f, 0, 0x03ffffff, 0x03ffffff,
            0xffffffffff800000, 0x01ffe000, 0x3f, 0,
            0, 0xffffffff, 0xc00000ffffffe0ff, 0xffffffff,
            0xff57ffff, 0x300, ulong.MaxValue, 0,
            0x0f00800f, 0xffffffff, 0xfffffffb, 0xf,
            0xfffffffe00000000, 0, 0, 0,
            0, 0, 0xff, 0,
            0x0fffffc0, 0, ulong.MaxValue, 0
        ];

        public CPU(Bus memory)
        {
            bus = memory;
            ICachePages = (VR4300.ICacheEntry**)NativeMemory.AllocZeroed(ICachePageCount, (nuint)sizeof(nint));
            for (int i = 0; i < RDRAMICacheEntries / 1024; i++)
                ICachePages[i] = RDRAMICache + i * 1024;
            for (int i = 0; i < SPICacheEntries / 1024; i++)
                ICachePages[(SPPhysicalBase >> 12) + i] = SPICache + i * 1024;
            tlb = new TLB(this);
        }

        public void Dispose()
        {
            bus.mi.Unlink();
            if (runState != null)
                NativeMemory.Free(runState);
            if (registerPin.IsAllocated)
                registerPin.Free();

            runState = null;
            GPr = null;
            HIlo = null;
            CPr = null;
        }
    }
}
