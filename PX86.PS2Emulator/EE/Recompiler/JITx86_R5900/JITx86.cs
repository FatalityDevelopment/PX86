using PX86;
using PX86.PS2Emulator.Memory;
using MacroAsm = global::PX86.MacroAsm;
using System;
using System.Collections.Generic;
using System.Text;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.IO;

using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    // Public front-end. This class compiles only. Native execution uses ICache[head].x86DelegatePtr; managed delegates are compatibility wrappers.
    public static unsafe partial class JITx86
    {
        // ===================================================================
        //  TUNING / DIAGNOSTIC SWITCHES -- edit these directly and rebuild.
        // ===================================================================

        // Maximum JAL callee inline depth.
        //   0 = no inlining at all. A direct JAL emits its link + delay slot and
        //       exits to the dispatcher at the callee, like any terminal control
        //       transfer. Slowest, but removes the whole inline system from play.
        //   1 = leaf calls only: inline a call from the main body, never a call
        //       made from inside an already-inlined callee.
        //   8 = full depth (structural maximum -- one footer return slot per depth).
        public static int MaxJalInlineDepth = 8;

        // Retain a direct J found INSIDE an inlined JAL callee body.
        //   true  = the J is a continuation: J + delay slot are retained, the edge is
        //           recorded on the delay slot, and the walk keeps scanning at the
        //           target (path joins resolve to the existing label).
        //   false = the callee stays inlined up to the J, then that path terminates:
        //           delay slot, then a terminal exit to the J target, which the
        //           dispatcher compiles through its own normal block path.
        // A J whose target is an already-inlined footer is ALWAYS a terminal exit and is
        // not affected by this switch -- footer labels are CALL-only.
        public static bool RetainInlinedJumpsInJalBodies = true;


        // Cumulative compile-time diagnostic: number of memory instructions emitted as
        // a resolved-base reuse after an earlier access through the same unchanged base.
        // The first resolving access does not count. Public/resettable for benchmarking.
        public static long MemoryBaseReuseCompileCount;

        // ===================================================================
        [StructLayout(LayoutKind.Sequential)]
        public unsafe struct EEJitContext
        {
            public Register128* GPrPtr;
            public Register128* HIloSAPtr;
            public Register128* HIloSA1Ptr;
            public uint* CPrPtr;
            public RegisterFloat* FPrPtr;
            public RegisterFloat* FCrPtr;
            public RegisterFloat* FAccPtr;
            public RuntimeState* RunStatePtr;
            public PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* Vu0RegistersPtr;
        }

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        public delegate int BlockDelegateX86();

        private sealed class TraceRowBuffer
        {
            private readonly int[] items = new int[8192];
            internal int Count;
            internal int this[int index] => items[index];
            internal void Clear() => Count = 0;
            internal void Add(int value)
            {
                if (Count == items.Length)
                    throw new InvalidOperationException("EE trace fixed row buffer exhausted.");
                items[Count++] = value;
            }
        }

        private sealed class TraceIndexSet
        {
            private const int Capacity = 8192;
            private readonly HashSet<int> present = new HashSet<int>(Capacity);
            internal void Clear() => present.Clear();
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool Add(int value)
            {
                if (value < 0) return false;
                if (!present.Contains(value) && present.Count == Capacity)
                    throw new InvalidOperationException("EE trace fixed index-set exhausted.");
                return present.Add(value);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal bool Contains(int value) => value >= 0 && present.Contains(value);
        }

        [ThreadStatic] private static TraceRowBuffer _traceRows;
        [ThreadStatic] private static TraceIndexSet _traceJittedSet;
        [ThreadStatic] private static TraceIndexSet _traceRowSet;
        [ThreadStatic] private static StringBuilder _traceBuilder;
        [ThreadStatic] private static StringBuilder _traceOpBuilder;

        private const int RuntimeOpcodeTableSize = 2048;
        private const byte RuntimeOpConditionalBranch = 1 << 0;
        private const byte RuntimeOpDelaySlotOwner = 1 << 1;
        private const byte RuntimeOpCannotJit = 1 << 3;

        private const byte AlwaysTakenNone = 0;
        private const byte AlwaysTakenSameRegisters = 1;
        private const byte AlwaysTakenRsZero = 2;

        private const byte DelayTerminalNone = 0;
        private const byte DelayTerminalBreak = 1;
        private const byte DelayTerminalSyscall = 2;
        private const byte DelayTerminalEret = 3;

        private static readonly byte[] RuntimeOpcodeFlags = BuildRuntimeOpcodeFlags();
        private static readonly byte[] AlwaysTakenBranchKinds = BuildAlwaysTakenBranchKinds();
        private static readonly byte[] DelayTerminalKinds = BuildDelayTerminalKinds();
        private static readonly bool[] RuntimeMacroConditionalBranches = BuildRuntimeMacroConditionalBranches();

        private static byte[] BuildRuntimeOpcodeFlags()
        {
            byte[] table = new byte[RuntimeOpcodeTableSize];
            SetRuntimeOpcodeFlags(table, RuntimeOpConditionalBranch | RuntimeOpDelaySlotOwner,
                R5900.OpIndexes.ASM_BEQ, R5900.OpIndexes.ASM_BEQL, R5900.OpIndexes.ASM_BNE, R5900.OpIndexes.ASM_BNEL,
                R5900.OpIndexes.ASM_BGTZ, R5900.OpIndexes.ASM_BGTZL, R5900.OpIndexes.ASM_BLEZ, R5900.OpIndexes.ASM_BLEZL,
                R5900.OpIndexes.ASM_BGEZ, R5900.OpIndexes.ASM_BGEZL, R5900.OpIndexes.ASM_BGEZAL, R5900.OpIndexes.ASM_BGEZALL,
                R5900.OpIndexes.ASM_BLTZ, R5900.OpIndexes.ASM_BLTZL, R5900.OpIndexes.ASM_BLTZAL, R5900.OpIndexes.ASM_BLTZALL,
                R5900.OpIndexes.ASM_BC0F, R5900.OpIndexes.ASM_BC0FL, R5900.OpIndexes.ASM_BC0T, R5900.OpIndexes.ASM_BC0TL,
                R5900.OpIndexes.ASM_BC1F, R5900.OpIndexes.ASM_BC1FL, R5900.OpIndexes.ASM_BC1T, R5900.OpIndexes.ASM_BC1TL);
            SetRuntimeOpcodeFlags(table, RuntimeOpDelaySlotOwner,
                R5900.OpIndexes.ASM_J, R5900.OpIndexes.ASM_JAL, R5900.OpIndexes.ASM_JR, R5900.OpIndexes.ASM_JALR);
            SetRuntimeOpcodeFlags(table, RuntimeOpCannotJit,
                R5900.OpIndexes.ASM_TLBP, R5900.OpIndexes.ASM_TLBR, R5900.OpIndexes.ASM_TLBWI, R5900.OpIndexes.ASM_TLBWR);
            return table;
        }

        private static byte[] BuildAlwaysTakenBranchKinds()
        {
            byte[] table = new byte[RuntimeOpcodeTableSize];
            SetRuntimeOpcodeKinds(table, AlwaysTakenSameRegisters,
                R5900.OpIndexes.ASM_BEQ, R5900.OpIndexes.ASM_BEQL);
            SetRuntimeOpcodeKinds(table, AlwaysTakenRsZero,
                R5900.OpIndexes.ASM_BGEZ, R5900.OpIndexes.ASM_BGEZL, R5900.OpIndexes.ASM_BGEZAL, R5900.OpIndexes.ASM_BGEZALL,
                R5900.OpIndexes.ASM_BLEZ, R5900.OpIndexes.ASM_BLEZL);
            return table;
        }

        private static byte[] BuildDelayTerminalKinds()
        {
            byte[] table = new byte[RuntimeOpcodeTableSize];
            SetRuntimeOpcodeKinds(table, DelayTerminalBreak, R5900.OpIndexes.ASM_BREAK);
            SetRuntimeOpcodeKinds(table, DelayTerminalSyscall, R5900.OpIndexes.ASM_SYSCALL);
            SetRuntimeOpcodeKinds(table, DelayTerminalEret, R5900.OpIndexes.ASM_ERET);
            return table;
        }

        private static void SetRuntimeOpcodeKinds(byte[] table, byte kind, params int[] opcodes)
        {
            for (int i = 0; i < opcodes.Length; i++)
            {
                int opcode = opcodes[i];
                if ((uint)opcode < (uint)table.Length)
                    table[opcode] = kind;
            }
        }

        private static void SetRuntimeOpcodeFlags(byte[] table, byte flags, params int[] opcodes)
        {
            for (int i = 0; i < opcodes.Length; i++)
            {
                int opcode = opcodes[i];
                if ((uint)opcode < (uint)table.Length)
                    table[opcode] |= flags;
            }
        }

        private static bool[] BuildRuntimeMacroConditionalBranches()
        {
            bool[] table = new bool[RuntimeOpcodeTableSize];
            table[global::PX86.OpIndexes.ASM_MACRO_BC2F] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2FL] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2T] = true;
            table[global::PX86.OpIndexes.ASM_MACRO_BC2TL] = true;
            return table;
        }

        // Native block metadata offsets are resolved once by managed code at type initialization.
        // Generated code then uses raw offsets only; there is no runtime helper call in the native path.
        internal static readonly int ICacheEntrySize = sizeof(JitICacheEntry);
        internal static readonly int ICacheCacheValidOffset = OffsetOfCacheValid();
        internal static readonly int ICachePageMayHoldCodeOffset = (int)System.Runtime.InteropServices.Marshal.OffsetOf<JitICacheEntry>(nameof(JitICacheEntry.pageMayHoldCode));

        // The same per-page "a valid code entry has been here" mark, dense: one byte per
        // 4 KB guest page (word index >> 10; main and expansion RAM share it, which only
        // ever sends a store to the exact per-word test). The chain stores' code test reads
        // it RBP-relative -- 8 KB that stay cached -- instead of each page's first 80-byte
        // ICache entry, a cache line and a host TLB page of its own per page stored to.
        internal const int CodePageCount = 8192;
        internal static byte* CodePageTable;
        // The same mark per 64-byte line (16 words, index >> 4): set wherever a word's
        // cacheValid is set (MarkCodePage), never cleared. A store into a code page whose
        // line was never marked has no valid word to test (EmitFastStoreInvalidation).
        internal const int CodeLineCount = CodePageCount * 64;
        internal static byte* CodeLineTable;

        // Every table emitted code has been given (a later VU0 register file out of reach of
        // the current one gets a new table): each mark goes to all of them.
        private static readonly IntPtr[] CodePageTables = new IntPtr[8];
        private static int CodePageTableCount;

        // VU0's code-page area (allocated once with its RuntimeState, beside its register
        // file), taken up on first need -- the register file is bound after the code-cached
        // RAMs -- and seeded from the marks the pages already carry. Nothing is allocated
        // here. Out of reach of the register base, the stores keep their per-page test.
        private static void EnsureCodePageTable()
        {
            if (NativeVu0Registers == 0)
                return;
            byte* t = PX86.PS2Emulator.VU.VU0.VU0.instance != null ? PX86.PS2Emulator.VU.VU0.VU0.instance.CodePageArea : null;
            if (t == null || t == CodePageTable || CodePageTableCount == CodePageTables.Length)
                return;
            long nd = (long)t - (long)NativeVu0Registers;
            if (!InNearReach(nd))
                return;
            if (CodePageTable != null)
                for (int i = 0; i < CodePageCount; i++)
                    t[i] |= CodePageTable[i];
            if (_ee != null)
            {
                if (_ee.EE_RAM_JitCache != null)
                    for (int w = 0; w < (int)(PX86.PS2Emulator.Memory.RAM.SIZE_EE / 4); w += 1024)
                        if (_ee.EE_RAM_JitCache[w].pageMayHoldCode != 0) t[(w >> 10) & (CodePageCount - 1)] = 1;
                if (_ee.EE_EXPANSION_JitCache != null)
                    for (int w = 0; w < (int)(PX86.PS2Emulator.Memory.RAM.SIZE_EE_EXPANSION_RAM / 4); w += 1024)
                        if (_ee.EE_EXPANSION_JitCache[w].pageMayHoldCode != 0) t[(w >> 10) & (CodePageCount - 1)] = 1;
            }
            CodePageTables[CodePageTableCount++] = (IntPtr)t;
            CodePageTable = t;
        }

        // The table's displacement from VU0's register file, when it is within reach of one.
        internal static bool CodePageTableNear(out int disp)
        {
            EnsureCodePageTable();
            long d = (long)CodePageTable - (long)NativeVu0Registers;
            if (CodePageTable != null && NativeVu0Registers != 0 && InNearReach(d))
            {
                disp = (int)d;
                return true;
            }
            disp = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void MarkCodePage(ref JitICacheEntry pageFirst, int index)
        {
            pageFirst.pageMayHoldCode = 1;
            uint page = ((uint)index >> 10) & (CodePageCount - 1);
            for (int i = 0; i < CodePageTableCount; i++)
                ((byte*)CodePageTables[i])[page] = 1;
            if (CodeLineTable != null)
                CodeLineTable[((uint)index >> 4) & (CodeLineCount - 1)] = 1;
            Instructions.EE.ClearStorePagesForCode(page);
        }
        internal static readonly int ICacheIsBlockHeadOffset = OffsetOfIsBlockHead();
        internal static readonly int ICacheBlockOwnersOffset = OffsetOfBlockOwners();
        internal static readonly int ICacheOwnerCountOffset = OffsetOfOwnerCount();


        private static int OffsetOfCacheValid()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.cacheValid - (byte*)&v);
        }

        private static int OffsetOfIsBlockHead()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.isBlockHead - (byte*)&v);
        }

        private static int OffsetOfBlockOwners()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.blockOwners - (byte*)&v);
        }

        private static int OffsetOfOwnerCount()
        {
            JitICacheEntry v = default;
            return (int)((byte*)&v.ownerCount - (byte*)&v);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* GetVu0RegistersPointer(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            // The EE JIT context owns the stable native-visible register pointers.
            // Never manufacture a persistent pointer into VectorUnit0's managed object.
            if (cpuEE == null || cpuEE.x86CtxPtr == null)
                return null;
            return cpuEE.x86CtxPtr->Vu0RegistersPtr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static IntPtr GetVu0RegistersIntPtr(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            return (IntPtr)GetVu0RegistersPointer(cpuEE);
        }

        public static int DefaultLinearScanLimit = 2048;



        // No memory base reuse: every access goes through its page's table entry (or resolves its
        // MapEntry), so a debugger memory watch (Debugger.MemoryWatches) sees every access to a
        // watched page. A reused base's range check spans its whole region, and the one-lookup
        // load/store tables made it no faster (measured 2026-12-21: GoW II +3%, Ratchet +3% with
        // it off).
        private static void ApplyMemoryBaseReusePolicy(X64RegPlan p)
        {
            p.MemoryResolveCacheMask = 0;
            p.DirectMemoryReuseMask = 0;
            p.DirectMemorySeedMask = 0;
        }

        // Optional block trace logger. Disabled by default.
        // Output format mirrors BlockJIT trace style: scanned column + retained x86-JIT column.
        // When enabled, trace is appended directly to dumps\JITx86_blockJit_trace.txt unless TraceLogPath is changed.
        public static bool EnableTraceLog;
        public static string TraceLogPath = Path.Combine("dumps", "JITx86_blockJit_trace.txt");
        private static readonly object _traceWriteLock = new object();
        private static int _traceBestMips;
        private static int _traceBestNative;
        private static int _traceWorstMips;
        private static int _traceWorstNative;
        private static long _traceTotalMips;
        private static long _traceTotalNative;
        private static int _traceCompiledBlocks;

        private static global::PX86.PS2Emulator.EE.EE _ee = null!;
        // Direct unmanaged entry points. These avoid reverse-P/Invoke delegate thunks
        // and Marshal.GetFunctionPointerForDelegate on every native helper call.
        internal static ulong NativeEeRamMem8;
        internal static ulong NativeEeRamMem16;
        internal static ulong NativeEeRamMem32;
        internal static ulong NativeEeRamMem64;
        internal static ulong NativeEeRom0Mem32;
        internal static ulong NativeEeScratchMem8;
        internal static ulong NativeEeScratchMem16;
        internal static ulong NativeEeScratchMem32;
        internal static ulong NativeEeScratchMem64;
        // TLB.MapEntry is a 20-byte explicit union: all backing pointer views
        // share offset 12. Native emitters use its actual sizeof for indexing.
        internal const int TlbMapEntryVBaseOffset = 0;
        internal const int TlbMapEntrySizeOffset = 4;
        internal const int TlbMapEntryRamTypeOffset = 8;
        internal const int TlbMapEntryMem8Offset = 12;
        internal const int TlbMapEntryMem16Offset = 12;
        internal const int TlbMapEntryMem32Offset = 12;
        internal const int TlbMapEntryICacheOffset = 20;
        internal const int TlbMapEntryWatchSlotOffset = 28;
        internal const int TlbMapEntryMem64Offset = 12;
        internal static readonly int TlbMapEntrySize = sizeof(PX86.PS2Emulator.Memory.TLB.MapEntry);

        // Page index -> byte offset of its MapEntry: a shift for a power-of-two entry.
        internal static void EmitScaleTlbMapIndex(X64Emitter x, X64Reg index)
        {
            if ((TlbMapEntrySize & (TlbMapEntrySize - 1)) == 0)
                x.Shl64Imm(index, (byte)System.Numerics.BitOperations.Log2((uint)TlbMapEntrySize));
            else
                x.Imul64RegImm32(index, TlbMapEntrySize);
        }
        private static GCHandle _vu0DataMemHandle;
        private static GCHandle _vu0I32Handle;
        private static GCHandle _vu0BoolHandle;
        // Compiled blocks embed absolute addresses into these pinned arrays. If a VU0
        // backing array is replaced, the old pin must remain alive until every block
        // compiled against it has been destroyed. Freeing it here makes those blocks
        // write through stale GC addresses and corrupts the managed heap.
        private static readonly List<GCHandle> _retiredVu0Pins = new List<GCHandle>();
        private static uint[] _vu0DataMemArray;
        private static int[] _vu0I32Array;
        private static byte[] _vu0BoolArray;
        internal static readonly int EEJitContextGPrPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("GPrPtr");
        internal static readonly int EEJitContextHIloSAPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("HIloSAPtr");
        internal static readonly int EEJitContextHIloSA1PtrOffset = (int)Marshal.OffsetOf<EEJitContext>("HIloSA1Ptr");
        internal static readonly int EEJitContextCPrPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("CPrPtr");
        internal static readonly int EEJitContextFPrPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("FPrPtr");
        internal static readonly int EEJitContextFCrPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("FCrPtr");
        internal static readonly int EEJitContextFAccPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("FAccPtr");
        internal static readonly int EEJitContextRunStatePtrOffset = (int)Marshal.OffsetOf<EEJitContext>("RunStatePtr");
        internal static readonly int EEJitContextVu0RegistersPtrOffset = (int)Marshal.OffsetOf<EEJitContext>("Vu0RegistersPtr");

        // RAM.CPU_REGISTERS_VU0 / VU0.VectorUnit_Registers fixed byte layout.
        // One authoritative backing base is held in RBP in both standalone and chain modes.
        private const int Vu0RegistersVFOffset = 0;
        private const int Vu0RegistersVIOffset = 512;
        private const int Vu0RegistersACCOffset = 544;
        private const int Vu0RegistersIOffset = 560;
        private const int Vu0RegistersIRawOffset = 564;
        private const int Vu0RegistersQOffset = 568;
        private const int Vu0RegistersPOffset = 572;
        private const int Vu0RegistersROffset = 576;
        private const int Vu0RegistersStatusOffset = 580;
        private const int Vu0RegistersMacOffset = 584;
        private const int Vu0RegistersClipOffset = 588;
        private const int Vu0RegistersPositionOffset = 592;
        private const int Vu0RegistersTpcOffset = 596;
        private const int Vu0RegistersCmsar0Offset = 600;
        private const int Vu0RegistersFbrstOffset = 604;
        private const int Vu0RegistersVpuStatOffset = 608;
        private const int Vu0RegistersCmsar1Offset = 612;
        private const int Vu0RegistersTopOffset = 616;
        private const int Vu0RegistersItopOffset = 618;
        private const int Vu0RegistersMacFlagPipeOffset = 620;
        private const int Vu0RegistersStatusFlagPipeOffset = 636;
        private const int Vu0RegistersFlagReadyCycleOffset = 656;
        private const int Vu0RegistersClipFlagPipeOffset = 688;
        private const int Vu0RegistersClipReadyCycleOffset = 704;
        private const int Vu0RegistersNextFlagWriteOffset = 736;
        private const int Vu0RegistersNextClipWriteOffset = 740;
        internal const int Vu0RegistersFlagCycleOffset = 744;
        internal const int Vu0RegistersCop2ConditionOffset = 752;
        internal const int Vu0RegistersVu1ControlOffset = 756;
        internal const int Vu0RegistersVu1StartAddressOffset = 760;
        internal const int Vu0RegistersMBitBreakOffset = 764;
        internal const int Vu0RegistersCommittedMacOffset = 768;
        internal const int Vu0RegistersCommittedStatusOffset = 772;
        internal const int Vu0RegistersCommittedClipOffset = 776;
        internal const int Vu0RegistersCommittedFlagReadyOffset = 784;
        internal const int Vu0RegistersCommittedClipReadyOffset = 792;
        internal const int RunStateSliceCycleBudgetOffset = 0x50;
        private const int Vu0RegistersSize = 800;
        internal static ulong NativeVu0Registers;
        internal static ulong NativeVu0VF;
        internal static ulong NativeVu0VI;
        internal static ulong NativeVu0DataMem;
        internal static ulong NativeVu1Registers;
        internal static ulong NativeVu0ACC;
        internal static ulong NativeVu0Position;
        internal static ulong NativeVu0I;
        internal static ulong NativeVu0IRaw;
        internal static ulong NativeVu0Q;
        internal static ulong NativeVu0P;
        internal static ulong NativeVu0R;
        internal static ulong NativeVu0Status;
        internal static ulong NativeVu0Mac;
        internal static ulong NativeVu0Clip;
        internal static ulong NativeVu0Fbrst;
        internal static ulong NativeVu0Cmsar0;
        internal static ulong NativeVu0VpuStat;
        internal static ulong NativeVu0QBusyCycles;
        internal static ulong NativeVu0PBusyCycles;
        internal static ulong NativeVu0NextFlagWrite;
        internal static ulong NativeVu0NextClipWrite;
        internal static ulong NativeVu0FlagCycle;
        internal static ulong NativeVu0MacFlagPipe;
        internal static ulong NativeVu0StatusFlagPipe;
        internal static ulong NativeVu0FlagReadyCycle;
        internal static ulong NativeVu0ClipFlagPipe;
        internal static ulong NativeVu0ClipReadyCycle;
        internal static ulong NativeVu0Running;
        internal static ulong NativeVu0Stalled;
        // Each unit's own clock. What a unit owes the EE is the modular distance from it to
        // CP0 COUNT, which is why there is no longer a counter anywhere for the EE to keep.
        internal static ulong NativeVu0Count;
        internal static ulong NativeVu1Running;
        internal static ulong NativeVu1Count;
        internal static ulong NativeVu0MacSignLookup;
        internal static ulong NativeVu0MacZeroLookup;
        internal static ulong NativeVu0MacStatusLookup;
        internal static ulong NativeVu0MacCombinedLookup;
        internal static ulong NativeVu0MacStatusCombinedLookup;
        internal static ulong NativeVu0MacUnderOverLookup;
        internal static ulong NativeVu0ClipBitsLookup;
        internal static ulong NativeVu0DestMaskLookup;
        // Whether a displacement off a table's base register reaches: 32 signed bits, less
        // room for the index added to it (Vu0NearMemory holds the tables within this).
        internal const long NearReach = 0x78000000;
        internal static bool InNearReach(long displacement) => displacement > -NearReach && displacement < NearReach;

        internal static ulong NativeVu0PackedClampConstants;
        // The FMAC macros' constants just below the register file (Vu0NearMemory keeps
        // that space free): a one-byte displacement off RBP in every macro add.
        internal const int Vu0NearExponent = -0x40, Vu0NearMinusOne = -0x30, Vu0NearShiftMax = -0x20, Vu0NearZero = -0x10,
            Vu0NearOne = -0x50;


        private static readonly int[] Vu0PackedClampConstants =
        {
            0x7F800000, 0x7F800000, 0x7F800000, 0x7F800000,
            unchecked((int)0x80000000u), unchecked((int)0x80000000u), unchecked((int)0x80000000u), unchecked((int)0x80000000u),
            0x7F7FFFFF, 0x7F7FFFFF, 0x7F7FFFFF, 0x7F7FFFFF,
            0, 0, 0, 0x3F800000,
            0x00800000, 0x00800000, 0x00800000, 0x00800000,
            // FMAC adder alignment (EmitVu0AlignAddends): 24 << 23 at +80, -1.0f at +96.
            0x0C000000, 0x0C000000, 0x0C000000, 0x0C000000,
            unchecked((int)0xBF800000u), unchecked((int)0xBF800000u), unchecked((int)0xBF800000u), unchecked((int)0xBF800000u),
            // AlignAddendsAvx: 23 << 23 at +112, zero at +128.
            0x0B800000, 0x0B800000, 0x0B800000, 0x0B800000,
            0, 0, 0, 0
        };

        private static readonly int[] Vu0DestMaskLookup = BuildVu0DestMaskLookup();

        private static int[] BuildVu0DestMaskLookup()
        {
            int[] masks = new int[16 * 4];
            for (int dest = 0; dest < 16; dest++)
            {
                masks[(dest << 2) + 0] = (dest & 0x8) != 0 ? -1 : 0;
                masks[(dest << 2) + 1] = (dest & 0x4) != 0 ? -1 : 0;
                masks[(dest << 2) + 2] = (dest & 0x2) != 0 ? -1 : 0;
                masks[(dest << 2) + 3] = (dest & 0x1) != 0 ? -1 : 0;
            }
            return masks;
        }

        public static void SetVu0RegistersPointer(PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* registers)
        {
            if (_ee != null && _ee.x86CtxPtr != null)
                _ee.x86CtxPtr->Vu0RegistersPtr = registers;

            ulong baseRegisters = (ulong)registers;
            NativeVu0Registers = baseRegisters;
            for (int lane = 0; lane < 4; lane++)
            {
                ((uint*)((byte*)registers + Vu0NearExponent))[lane] = 0x7F800000;
                ((float*)((byte*)registers + Vu0NearMinusOne))[lane] = -1.0f;
                ((uint*)((byte*)registers + Vu0NearShiftMax))[lane] = 23u << 23;
                ((uint*)((byte*)registers + Vu0NearZero))[lane] = 0;
                ((float*)((byte*)registers + Vu0NearOne))[lane] = 1.0f;
            }
            NativeVu0VF = baseRegisters + (ulong)Vu0RegistersVFOffset;
            NativeVu0VI = baseRegisters + (ulong)Vu0RegistersVIOffset;
            NativeVu0ACC = baseRegisters + (ulong)Vu0RegistersACCOffset;
            NativeVu0I = baseRegisters + (ulong)Vu0RegistersIOffset;
            NativeVu0IRaw = baseRegisters + (ulong)Vu0RegistersIRawOffset;
            NativeVu0Q = baseRegisters + (ulong)Vu0RegistersQOffset;
            NativeVu0P = baseRegisters + (ulong)Vu0RegistersPOffset;
            NativeVu0R = baseRegisters + (ulong)Vu0RegistersROffset;
            NativeVu0Status = baseRegisters + (ulong)Vu0RegistersStatusOffset;
            NativeVu0Mac = baseRegisters + (ulong)Vu0RegistersMacOffset;
            NativeVu0Clip = baseRegisters + (ulong)Vu0RegistersClipOffset;
            NativeVu0Position = baseRegisters + (ulong)Vu0RegistersPositionOffset;
            NativeVu0Fbrst = baseRegisters + (ulong)Vu0RegistersFbrstOffset;
            NativeVu0Cmsar0 = baseRegisters + (ulong)Vu0RegistersCmsar0Offset;
            NativeVu0VpuStat = baseRegisters + (ulong)Vu0RegistersVpuStatOffset;
            NativeVu0NextFlagWrite = baseRegisters + (ulong)Vu0RegistersNextFlagWriteOffset;
            NativeVu0NextClipWrite = baseRegisters + (ulong)Vu0RegistersNextClipWriteOffset;
            NativeVu0FlagCycle = baseRegisters + (ulong)Vu0RegistersFlagCycleOffset;
            NativeVu0MacFlagPipe = baseRegisters + (ulong)Vu0RegistersMacFlagPipeOffset;
            NativeVu0StatusFlagPipe = baseRegisters + (ulong)Vu0RegistersStatusFlagPipeOffset;
            NativeVu0FlagReadyCycle = baseRegisters + (ulong)Vu0RegistersFlagReadyCycleOffset;
            NativeVu0ClipFlagPipe = baseRegisters + (ulong)Vu0RegistersClipFlagPipeOffset;
            NativeVu0ClipReadyCycle = baseRegisters + (ulong)Vu0RegistersClipReadyCycleOffset;
        }

        private static readonly byte[] Vu0MacSignLookup =
        {
            0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0,
            0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0
        };

        private static readonly byte[] Vu0MacZeroLookup =
        {
            0x00, 0x08, 0x04, 0x0C, 0x02, 0x0A, 0x06, 0x0E,
            0x01, 0x09, 0x05, 0x0D, 0x03, 0x0B, 0x07, 0x0F
        };


        private static readonly byte[] Vu0MacCombinedLookup =
        {
            0x00, 0x80, 0x40, 0xC0, 0x20, 0xA0, 0x60, 0xE0, 0x10, 0x90, 0x50, 0xD0, 0x30, 0xB0, 0x70, 0xF0,
            0x08, 0x88, 0x48, 0xC8, 0x28, 0xA8, 0x68, 0xE8, 0x18, 0x98, 0x58, 0xD8, 0x38, 0xB8, 0x78, 0xF8,
            0x04, 0x84, 0x44, 0xC4, 0x24, 0xA4, 0x64, 0xE4, 0x14, 0x94, 0x54, 0xD4, 0x34, 0xB4, 0x74, 0xF4,
            0x0C, 0x8C, 0x4C, 0xCC, 0x2C, 0xAC, 0x6C, 0xEC, 0x1C, 0x9C, 0x5C, 0xDC, 0x3C, 0xBC, 0x7C, 0xFC,
            0x02, 0x82, 0x42, 0xC2, 0x22, 0xA2, 0x62, 0xE2, 0x12, 0x92, 0x52, 0xD2, 0x32, 0xB2, 0x72, 0xF2,
            0x0A, 0x8A, 0x4A, 0xCA, 0x2A, 0xAA, 0x6A, 0xEA, 0x1A, 0x9A, 0x5A, 0xDA, 0x3A, 0xBA, 0x7A, 0xFA,
            0x06, 0x86, 0x46, 0xC6, 0x26, 0xA6, 0x66, 0xE6, 0x16, 0x96, 0x56, 0xD6, 0x36, 0xB6, 0x76, 0xF6,
            0x0E, 0x8E, 0x4E, 0xCE, 0x2E, 0xAE, 0x6E, 0xEE, 0x1E, 0x9E, 0x5E, 0xDE, 0x3E, 0xBE, 0x7E, 0xFE,
            0x01, 0x81, 0x41, 0xC1, 0x21, 0xA1, 0x61, 0xE1, 0x11, 0x91, 0x51, 0xD1, 0x31, 0xB1, 0x71, 0xF1,
            0x09, 0x89, 0x49, 0xC9, 0x29, 0xA9, 0x69, 0xE9, 0x19, 0x99, 0x59, 0xD9, 0x39, 0xB9, 0x79, 0xF9,
            0x05, 0x85, 0x45, 0xC5, 0x25, 0xA5, 0x65, 0xE5, 0x15, 0x95, 0x55, 0xD5, 0x35, 0xB5, 0x75, 0xF5,
            0x0D, 0x8D, 0x4D, 0xCD, 0x2D, 0xAD, 0x6D, 0xED, 0x1D, 0x9D, 0x5D, 0xDD, 0x3D, 0xBD, 0x7D, 0xFD,
            0x03, 0x83, 0x43, 0xC3, 0x23, 0xA3, 0x63, 0xE3, 0x13, 0x93, 0x53, 0xD3, 0x33, 0xB3, 0x73, 0xF3,
            0x0B, 0x8B, 0x4B, 0xCB, 0x2B, 0xAB, 0x6B, 0xEB, 0x1B, 0x9B, 0x5B, 0xDB, 0x3B, 0xBB, 0x7B, 0xFB,
            0x07, 0x87, 0x47, 0xC7, 0x27, 0xA7, 0x67, 0xE7, 0x17, 0x97, 0x57, 0xD7, 0x37, 0xB7, 0x77, 0xF7,
            0x0F, 0x8F, 0x4F, 0xCF, 0x2F, 0xAF, 0x6F, 0xEF, 0x1F, 0x9F, 0x5F, 0xDF, 0x3F, 0xBF, 0x7F, 0xFF
        };

        // VCLIP branchless reduction: index bits 0..2 are +X/+Y/+Z compare results;
        // bits 3..5 are -X/-Y/-Z compare results.  The value is the architectural
        // interleaved clip-bit layout (+X,-X,+Y,-Y,+Z,-Z).
        private static readonly byte[] Vu0ClipBitsLookup = BuildVu0ClipBitsLookup();

        private static byte[] BuildVu0ClipBitsLookup()
        {
            byte[] table = new byte[64];
            for (int i = 0; i < 64; i++)
            {
                int p = i & 7;
                int n = (i >> 3) & 7;
                table[i] = (byte)(
                    ((p & 1) != 0 ? 0x01 : 0) | ((n & 1) != 0 ? 0x02 : 0) |
                    ((p & 2) != 0 ? 0x04 : 0) | ((n & 2) != 0 ? 0x08 : 0) |
                    ((p & 4) != 0 ? 0x10 : 0) | ((n & 4) != 0 ? 0x20 : 0));
            }
            return table;
        }

        // One indexed dword load returns both values used by the hot vector-macro tail:
        // bits 0..7 = MAC, bits 8..15 = STATUS contribution.  This removes the second
        // lookup and pointer materialization previously emitted by every arithmetic macro.
        private static readonly ulong[] Vu0MacStatusCombinedLookup = BuildVu0MacStatusCombinedLookup();

        private static ulong[] BuildVu0MacStatusCombinedLookup()
        {
            ulong[] table = new ulong[256];
            for (int i = 0; i < 256; i++)
            {
                byte mac = Vu0MacCombinedLookup[i];
                int groupBits = (mac & 0x0F) != 0 ? 1 : 0;
                if ((mac & 0xF0) != 0) groupBits |= 2;
                byte status = (byte)(groupBits | (groupBits << 6));
                table[i] = (ulong)(uint)mac | ((ulong)(uint)status << 32);
            }
            return table;
        }

        private static readonly ulong[] Vu0MacUnderOverLookup = BuildVu0MacUnderOverLookup();

        private static ulong[] BuildVu0MacUnderOverLookup()
        {
            ulong[] table = new ulong[256];
            for (int i = 0; i < 256; i++)
            {
                int over = i & 0x0F;
                int under = (i >> 4) & 0x0F;
                uint mac = 0;
                for (int lane = 0; lane < 4; lane++)
                {
                    if ((over & (1 << lane)) != 0) mac |= 0x1000u << (3 - lane);
                    if ((under & (1 << lane)) != 0) mac |= 0x0101u << (3 - lane);
                }
                uint group = 0;
                if (under != 0) group |= 0x5;
                if (over != 0) group |= 0x8;
                uint status = group | (group << 6);
                table[i] = mac | ((ulong)status << 32);
            }
            return table;
        }

        // Compact status contribution lookup for the common VU0 macro path that only
        // produces sign/zero MAC bits.  It preserves the old emitted logic exactly:
        // status = (oldStatus & 0x0FF0) | groupBits | (groupBits << 6), where
        // groupBits bit0 = any zero lane, bit1 = any sign lane.
        private static readonly byte[] Vu0MacStatusLookup =
        {
            0x00, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41, 0x41,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3,
            0x82, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3, 0xC3
        };

        // The lookups' copies in VU0's near range, made once: the emitted code's operands.
        private static readonly ulong vu0MacSignLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacSignLookup);
        private static readonly ulong vu0MacZeroLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacZeroLookup);
        private static readonly ulong vu0MacStatusLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacStatusLookup);
        private static readonly ulong vu0MacCombinedLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacCombinedLookup);
        private static readonly ulong vu0MacStatusCombinedLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacStatusCombinedLookup);
        private static readonly ulong vu0MacUnderOverLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0MacUnderOverLookup);
        private static readonly ulong vu0ClipBitsLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0ClipBitsLookup);
        private static readonly ulong vu0DestMaskLookupNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0DestMaskLookup);
        private static readonly ulong vu0PackedClampConstantsNear = PX86.PS2Emulator.Memory.Vu0NearMemory.Copy(Vu0PackedClampConstants);









        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint ClampVu0FloatBitsNative(uint bits)
        {
            uint exp = bits & 0x7F800000u;
            uint sign = bits & 0x80000000u;
            if (exp == 0u)
                return sign;
            if (exp == 0x7F800000u)
                return sign | 0x7F7FFFFFu;
            return bits;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static float FloatFromBitsNative(uint bits)
        {
            return BitConverter.Int32BitsToSingle(unchecked((int)bits));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint BitsFromFloatNative(float value)
        {
            return BitConverter.SingleToUInt32Bits(value);
        }

        private static void CommitVu0MacStatusNative(uint mac)
        {
            uint* macPtr = (uint*)NativeVu0Mac;
            uint* statusPtr = (uint*)NativeVu0Status;
            uint* nextPtr = (uint*)NativeVu0NextFlagWrite;
            uint* macPipe = (uint*)NativeVu0MacFlagPipe;
            uint* statusPipe = (uint*)NativeVu0StatusFlagPipe;
            long* readyPipe = (long*)NativeVu0FlagReadyCycle;
            long* flagCycle = (long*)NativeVu0FlagCycle;

            *macPtr = mac;
            uint group = 0;
            if ((mac & 0x0Fu) != 0) group |= 1u;
            if ((mac & 0xF0u) != 0) group |= 2u;
            uint status = (*statusPtr & 0x0FF0u) | group | (group << 6);
            *statusPtr = status;

            uint slot = *nextPtr & 3u;
            macPipe[slot] = mac;
            statusPipe[slot] = status;
            readyPipe[slot] = *flagCycle + 4;
            *nextPtr = (slot + 1u) & 3u;
        }

        private static void PublishVu0ClipNative(uint clip)
        {
            uint* clipPtr = (uint*)NativeVu0Clip;
            uint* nextPtr = (uint*)NativeVu0NextClipWrite;
            uint* clipPipe = (uint*)NativeVu0ClipFlagPipe;
            long* readyPipe = (long*)NativeVu0ClipReadyCycle;
            long* flagCycle = (long*)NativeVu0FlagCycle;

            *clipPtr = clip;
            uint slot = *nextPtr & 3u;
            clipPipe[slot] = clip;
            readyPipe[slot] = *flagCycle + 4;
            *nextPtr = (slot + 1u) & 3u;
        }

        public static void InitializeEE(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            _ee = cpuEE;
            if (cpuEE != null && cpuEE.x86CtxPtr != null)
                cpuEE.x86CtxPtr->RunStatePtr = cpuEE.runState;
            ResetTraceStats();
            X86NativeHelpers.Initialize();
            BuildNativeFastMemoryPointers(cpuEE);
            BuildNativeVu0Pointers(cpuEE);
            if (cpuEE != null && cpuEE.EE_RAM_JitCache != null)
                Instructions.EE.BindCodeCachedRams(cpuEE);
            InitializeX86Chain(cpuEE);
        }

        private static void BuildNativeVu0Pointers(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            if (cpuEE == null || cpuEE.VectorUnit0 == null)
                return;

            NativeVu0Registers = 0;
            NativeVu0ACC = 0;
            NativeVu0Position = 0;
            NativeVu0I = 0;
            NativeVu0IRaw = 0;
            NativeVu0Q = 0;
            NativeVu0P = 0;
            NativeVu0R = 0;
            NativeVu0Status = 0;
            NativeVu0Mac = 0;
            NativeVu0Clip = 0;
            NativeVu0Fbrst = 0;
            NativeVu0Cmsar0 = 0;
            NativeVu0VpuStat = 0;
            NativeVu0QBusyCycles = 0;
            NativeVu0PBusyCycles = 0;
            NativeVu0NextFlagWrite = 0;
            NativeVu0NextClipWrite = 0;
            NativeVu0FlagCycle = 0;
            NativeVu0MacFlagPipe = 0;
            NativeVu0StatusFlagPipe = 0;
            NativeVu0FlagReadyCycle = 0;
            NativeVu0ClipFlagPipe = 0;
            NativeVu0ClipReadyCycle = 0;
            NativeVu0Running = 0;
            NativeVu0Count = 0;
            NativeVu1Running = 0;
            NativeVu1Count = 0;
            NativeVu0Stalled = 0;
            NativeVu0MacSignLookup = 0;
            NativeVu0MacZeroLookup = 0;
            NativeVu0MacStatusLookup = 0;
            NativeVu0MacCombinedLookup = 0;
            NativeVu0MacStatusCombinedLookup = 0;
            NativeVu0MacUnderOverLookup = 0;
            NativeVu0ClipBitsLookup = 0;
            NativeVu0DestMaskLookup = 0;
            NativeVu0PackedClampConstants = 0;

            NativeVu0MacSignLookup = vu0MacSignLookupNear;
            NativeVu0MacZeroLookup = vu0MacZeroLookupNear;
            NativeVu0MacStatusLookup = vu0MacStatusLookupNear;
            NativeVu0MacCombinedLookup = vu0MacCombinedLookupNear;
            NativeVu0MacStatusCombinedLookup = vu0MacStatusCombinedLookupNear;
            NativeVu0MacUnderOverLookup = vu0MacUnderOverLookupNear;
            NativeVu0ClipBitsLookup = vu0ClipBitsLookupNear;
            NativeVu0DestMaskLookup = vu0DestMaskLookupNear;
            NativeVu0PackedClampConstants = vu0PackedClampConstantsNear;

            // Use the exact stable VU0 register pointer already published through the
            // authoritative EE JIT context. The normal block prologue loads this same
            // pointer; static derived addresses must come from it as well.
            PX86.PS2Emulator.VU.VU0.VectorUnit_Registers* vu0RegisterPtr = GetVu0RegistersPointer(cpuEE);
            if (vu0RegisterPtr == null)
            {
                // EE may initialize the JIT before publishing the VU0 register backing.
                // Leave all VU0-derived native addresses null until the authoritative
                // EEJitContext.Vu0RegistersPtr is published, then refresh through
                // SetVu0RegistersPointer/BuildNativeVu0Pointers.
                return;
            }

            SetVu0RegistersPointer(vu0RegisterPtr);
            ulong baseRegisters = NativeVu0Registers;

            if (!ReferenceEquals(_vu0DataMemArray, cpuEE.VectorUnit0.DataMem))
            {
                if (_vu0DataMemHandle.IsAllocated) _retiredVu0Pins.Add(_vu0DataMemHandle);
                _vu0DataMemHandle = default;
                _vu0DataMemArray = cpuEE.VectorUnit0.DataMem;
                if (_vu0DataMemArray != null)
                    _vu0DataMemHandle = GCHandle.Alloc(_vu0DataMemArray, GCHandleType.Pinned);
            }
            NativeVu0DataMem = _vu0DataMemHandle.IsAllocated ? (ulong)_vu0DataMemHandle.AddrOfPinnedObject().ToInt64() : 0;
            NativeVu1Registers = PX86.PS2Emulator.VU.VU1.VU1.NativeRegistersAddress;

            // position/FBRST/CMSAR0/VPU_STAT now live inside v0registers as well.
            NativeVu0Position = baseRegisters + (ulong)Vu0RegistersPositionOffset;
            NativeVu0Fbrst = baseRegisters + (ulong)Vu0RegistersFbrstOffset;
            NativeVu0Cmsar0 = baseRegisters + (ulong)Vu0RegistersCmsar0Offset;
            NativeVu0VpuStat = baseRegisters + (ulong)Vu0RegistersVpuStatOffset;

            // Running/Stalled/QBusy/PBusy live in VU0's RuntimeState, which is
            // allocated once for the process and never moves, so these are plain
            // addresses -- no pinning, and no second copy of the state to keep in
            // step. Running and Stalled are ints there; the emitted `test byte`
            // reads the low byte, which is the whole value for a 0/1 flag.
            ulong vu0State = (ulong)cpuEE.VectorUnit0.runState;
            if (vu0State != 0)
            {
                NativeVu0QBusyCycles = vu0State + (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(
                    nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.QBusyCycles));
                NativeVu0PBusyCycles = vu0State + (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(
                    nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.PBusyCycles));
            }

            // Flag-pipeline bookkeeping (macFlagPipe/statusFlagPipe/clipFlagPipe/
            // flagReadyCycle/clipReadyCycle/nextFlagWrite/nextClipWrite/flagCycle)
            // now lives inside v0registers alongside VF/VI/ACC/etc, so it's reached
            // the same way -- through baseRegisters plus its field offset.
            NativeVu0NextFlagWrite = baseRegisters + (ulong)Vu0RegistersNextFlagWriteOffset;
            NativeVu0NextClipWrite = baseRegisters + (ulong)Vu0RegistersNextClipWriteOffset;
            NativeVu0FlagCycle = baseRegisters + (ulong)Vu0RegistersFlagCycleOffset;
            NativeVu0MacFlagPipe = baseRegisters + (ulong)Vu0RegistersMacFlagPipeOffset;
            NativeVu0StatusFlagPipe = baseRegisters + (ulong)Vu0RegistersStatusFlagPipeOffset;
            NativeVu0FlagReadyCycle = baseRegisters + (ulong)Vu0RegistersFlagReadyCycleOffset;
            NativeVu0ClipFlagPipe = baseRegisters + (ulong)Vu0RegistersClipFlagPipeOffset;
            NativeVu0ClipReadyCycle = baseRegisters + (ulong)Vu0RegistersClipReadyCycleOffset;

            if (vu0State != 0)
            {
                NativeVu0Running = vu0State + (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(
                    nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Running));
                NativeVu0Stalled = vu0State + (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(
                    nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Stalled));
                NativeVu0Count = vu0State + (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU0.VU0.RuntimeState>(
                    nameof(PX86.PS2Emulator.VU.VU0.VU0.RuntimeState.Count));
            }

            PX86.PS2Emulator.VU.VU1.VU1 vu1Unit = _ee.VectorUnit1;
            if (vu1Unit != null && vu1Unit.runState != null)
            {
                NativeVu1Running = (ulong)vu1Unit.runState +
                    (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(
                        nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.Running));
                NativeVu1Count = (ulong)vu1Unit.runState +
                    (ulong)(int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(
                        nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.Count));
            }

        }

        private static bool NativeIopSio2Alias(uint pAddr)
        {
            return (pAddr >= 0x0200u && pAddr <= 0x0280u) || (pAddr >= 0x7200u && pAddr <= 0x7280u);
        }

        private static uint NativeCanonicalIopSio2Address(uint pAddr)
        {
            return pAddr >= 0x7200u ? pAddr : pAddr + 0x7000u;
        }

        private static bool NativeIopDev9Address(uint pAddr)
        {
            if (NativeIopSio2Alias(pAddr))
                return false;

            if (pAddr == 0x1F80146Eu) return true;
            if (pAddr >= 0x1F808000u && pAddr <= 0x1F80A0FFu) return true;
            if (pAddr == 0x046Eu) return true;
            if (pAddr >= 0x7000u && pAddr <= 0x90FFu) return true;
            return false;
        }

        private static readonly byte[] NativeIopTimerRegisterMap = BuildNativeIopTimerRegisterMap();

        private static byte[] BuildNativeIopTimerRegisterMap()
        {
            byte[] map = new byte[(0x04A8 >> 2) + 1];
            uint[] addresses =
            {
                0x0100, 0x0104, 0x0108,
                0x0110, 0x0114, 0x0118,
                0x0120, 0x0124, 0x0128,
                0x0480, 0x0484, 0x0488,
                0x0490, 0x0494, 0x0498,
                0x04A0, 0x04A4, 0x04A8
            };
            for (int i = 0; i < addresses.Length; i++)
                map[addresses[i] >> 2] = 1;
            return map;
        }

        private static bool NativeIopTimerRegister(uint pAddr)
        {
            uint index = pAddr >> 2;
            return (pAddr & 3u) == 0 && index < (uint)NativeIopTimerRegisterMap.Length && NativeIopTimerRegisterMap[index] != 0;
        }

        private static uint NativeReadIopRaw32(uint pAddr)
        {
            return PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[(pAddr & 0x0FFFu) >> 2];
        }

        private static uint NativeReadIopRaw16(uint pAddr)
        {
            uint local = pAddr & 0x0FFFu;
            uint word = PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[(local & ~3u) >> 2];
            return (word >> (int)((local & 2u) * 8u)) & 0xFFFFu;
        }

        private static uint NativeReadIopRaw8(uint pAddr)
        {
            uint local = pAddr & 0x0FFFu;
            uint word = PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[(local & ~3u) >> 2];
            return (word >> (int)((local & 3u) * 8u)) & 0xFFu;
        }

        private static uint NativeReadIopSio2_8(uint pAddr) => PX86.PS2Emulator.HWController.Sio2.Read8(pAddr);
        private static uint NativeReadIopSio2_16(uint pAddr) => PX86.PS2Emulator.HWController.Sio2.Read16(pAddr);
        private static uint NativeReadIopSio2_32(uint pAddr) => PX86.PS2Emulator.HWController.Sio2.Read32(pAddr);
        private static uint NativeReadIopOhci_8(uint pAddr) => PX86.PS2Emulator.HWController.Ohci.Read8(pAddr);
        private static uint NativeReadIopOhci_16(uint pAddr) => PX86.PS2Emulator.HWController.Ohci.Read16(pAddr);
        private static uint NativeReadIopOhci_32(uint pAddr) => PX86.PS2Emulator.HWController.Ohci.Read32(pAddr);

        private static readonly delegate*<uint, uint>[] NativeIopSio2Readers =
        {
            &NativeReadIopSio2_8,
            &NativeReadIopSio2_16,
            &NativeReadIopSio2_32
        };

        private static readonly delegate*<uint, uint>[] NativeIopOhciReaders =
        {
            &NativeReadIopOhci_8,
            &NativeReadIopOhci_16,
            &NativeReadIopOhci_32
        };

        private static readonly delegate*<uint, uint>[] NativeIopRawReaders =
        {
            &NativeReadIopRaw8,
            &NativeReadIopRaw16,
            &NativeReadIopRaw32
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int NativeIopSizeIndex(int size) => (uint)size < 2u ? size : 2;

        private static uint NativeReadIopHw(uint pAddr, int size)
        {
            if (NativeIopDev9Address(pAddr))
                return PX86.PS2Emulator.HWController.Dev9.ReadStatic(pAddr, size);

            pAddr &= 0x0FFFu;

            if (NativeIopSio2Alias(pAddr))
            {
                uint sio2 = NativeCanonicalIopSio2Address(pAddr);
                return NativeIopSio2Readers[NativeIopSizeIndex(size)](sio2);
            }

            if (PX86.PS2Emulator.HWController.Ohci.Contains(pAddr))
            {
                return NativeIopOhciReaders[NativeIopSizeIndex(size)](pAddr);
            }

            if (NativeIopTimerRegister(pAddr))
                return PX86.PS2Emulator.HWController.IOPTimers.ReadStatic(pAddr, size);

            return NativeIopRawReaders[NativeIopSizeIndex(size)](pAddr);
        }

        private static void NativeWriteIopRaw32(uint pAddr, uint value)
        {
            PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[(pAddr & 0x0FFFu) >> 2] = value;
        }

        private static void NativeWriteIopRaw16(uint pAddr, uint value)
        {
            uint local = pAddr & 0x0FFFu;
            uint aligned = local & ~3u;
            uint shift = (local & 2u) * 8u;
            uint mask = 0xFFFFu << (int)shift;
            uint old = PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[aligned >> 2];
            PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[aligned >> 2] = (old & ~mask) | ((value & 0xFFFFu) << (int)shift);
        }

        private static void NativeWriteIopRaw8(uint pAddr, uint value)
        {
            uint local = pAddr & 0x0FFFu;
            uint aligned = local & ~3u;
            uint shift = (local & 3u) * 8u;
            uint mask = 0xFFu << (int)shift;
            uint old = PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[aligned >> 2];
            PX86.PS2Emulator.Memory.RAM.IOP_HW_REGS[aligned >> 2] = (old & ~mask) | ((value & 0xFFu) << (int)shift);
        }

        private static void NativeWriteIopHw(uint pAddr, uint value, int size)
        {
            if (NativeIopDev9Address(pAddr))
            {
                PX86.PS2Emulator.HWController.Dev9.WriteStatic(pAddr, value, size);
                return;
            }

            pAddr &= 0x0FFFu;

            if (NativeIopSio2Alias(pAddr))
            {
                uint sio2 = NativeCanonicalIopSio2Address(pAddr);
                if (size == 0) PX86.PS2Emulator.HWController.Sio2.Write8(sio2, (byte)value);
                else if (size == 1) PX86.PS2Emulator.HWController.Sio2.Write16(sio2, (ushort)value);
                else PX86.PS2Emulator.HWController.Sio2.Write32(sio2, value);
                return;
            }

            if (PX86.PS2Emulator.HWController.Ohci.Contains(pAddr))
            {
                if (size == 0) PX86.PS2Emulator.HWController.Ohci.Write8(pAddr, (byte)value);
                else if (size == 1) PX86.PS2Emulator.HWController.Ohci.Write16(pAddr, (ushort)value);
                else PX86.PS2Emulator.HWController.Ohci.Write32(pAddr, value);
                return;
            }

            if (NativeIopTimerRegister(pAddr))
            {
                PX86.PS2Emulator.HWController.IOPTimers.WriteStatic(pAddr, value, size);
                return;
            }

            if (size == 0) NativeWriteIopRaw8(pAddr, value);
            else if (size == 1) NativeWriteIopRaw16(pAddr, value);
            else NativeWriteIopRaw32(pAddr, value);
        }


        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVu0SyncCycles()
        {
            global::PX86.PS2Emulator.EE.EE ee = _ee;
            ee.VectorUnit0.SyncCycles(unchecked(ee.CPr[9] - ee.VectorUnit0.runState->Count));

        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVu0FinishProgram()
        {
            return _ee.VectorUnit0.FinishProgram(_ee) ? 0 : PX86.PS2Emulator.VU.VU0.VU0.MacroInterlockPending;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeVu0WaitProgram()
        {
            return _ee.VectorUnit0.FinishProgram(_ee, true) ? 0 : PX86.PS2Emulator.VU.VU0.VU0.MacroInterlockPending;
        }

        // VU1's consumer-side sync for the macros that observe it: VPU_STAT through
        // CFC2 and the CMSAR1 launch through CTC2. Only the interpreter needs a thunk
        // -- in recompiler mode the macro calls VU1's own native SyncX86 directly.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeVu1SyncToEe()
        {
            PX86.PS2Emulator.VU.VU1.VU1 vu1 = _ee.VectorUnit1;
            if (vu1 == null || !vu1.Running)
                return;

            PX86.PS2Emulator.HWController.Vif.SyncVu1ToEe();
        }

        internal static readonly IntPtr NativeVu1SyncToEePtr = (IntPtr)(delegate* unmanaged[Cdecl]<void>)&NativeVu1SyncToEe;
        // Which set of entry points the macro gate calls is decided when the block
        // is recompiled -- the VU0 mode cannot change while the emulator runs -- so
        // the emitted code carries one CALL and no test. In native mode all three
        // targets are emitted code: no thunk back into C# on any of them.
        // smartV2 (mode 3) has its own chain with the same three contracts.
        internal static bool Vu0RunsSmartV2 =>
            PX86.PS2Emulator.HWController.Vif.instance != null &&
            PX86.PS2Emulator.HWController.Vif.instance.vu0SmartV2Mode &&
            _ee != null && _ee.VectorUnit0 != null &&
            _ee.VectorUnit0.SmartV2SyncX86 != null && _ee.VectorUnit0.SmartV2FinishX86 != null &&
            _ee.VectorUnit0.SmartV2WaitX86 != null;

        internal static bool Vu0RunsNative =>
            PX86.PS2Emulator.HWController.Vif.instance != null &&
            PX86.PS2Emulator.HWController.Vif.instance.vu0CdChainMode &&
            _ee != null && _ee.VectorUnit0 != null &&
            _ee.VectorUnit0.SyncX86 != null && _ee.VectorUnit0.FinishX86 != null &&
            _ee.VectorUnit0.WaitX86 != null;

        internal static IntPtr Vu0SyncTarget =>
            Vu0RunsSmartV2 ? (IntPtr)_ee.VectorUnit0.SmartV2SyncX86 :
            Vu0RunsNative ? (IntPtr)_ee.VectorUnit0.SyncX86 : NativeVu0SyncCyclesPtr;

        internal static IntPtr Vu0FinishTarget =>
            Vu0RunsSmartV2 ? (IntPtr)_ee.VectorUnit0.SmartV2FinishX86 :
            Vu0RunsNative ? (IntPtr)_ee.VectorUnit0.FinishX86 : NativeVu0FinishProgramPtr;

        internal static IntPtr Vu0WaitTarget =>
            Vu0RunsSmartV2 ? (IntPtr)_ee.VectorUnit0.SmartV2WaitX86 :
            Vu0RunsNative ? (IntPtr)_ee.VectorUnit0.WaitX86 : NativeVu0WaitProgramPtr;

        internal static readonly IntPtr NativeVu0SyncCyclesPtr = (IntPtr)(delegate* unmanaged[Cdecl]<void>)&NativeVu0SyncCycles;
        internal static readonly IntPtr NativeVu0FinishProgramPtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&NativeVu0FinishProgram;
        internal static readonly IntPtr NativeVu0WaitProgramPtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&NativeVu0WaitProgram;

        internal static readonly IntPtr NativeCop1EeHwLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1EeHwLoad32;
        internal static readonly IntPtr NativeCop1EeHwStore32Ptr = PX86.PS2Emulator.HWController.SprKickX86.BuildStore32(
            (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1EeHwStore32, valueShift: 2);
        internal static readonly IntPtr NativeCop1GsLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1GsLoad32;
        internal static readonly IntPtr NativeCop1GsStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1GsStore32;
        internal static readonly IntPtr NativeCop1IopHwLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1IopHwLoad32;
        internal static readonly IntPtr NativeCop1IopHwStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1IopHwStore32;
        internal static readonly IntPtr NativeCop1CdvdLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1CdvdLoad32;
        internal static readonly IntPtr NativeCop1CdvdStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1CdvdStore32;

        internal static readonly IntPtr NativeEeHwLoad8SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad8S;
        internal static readonly IntPtr NativeEeHwLoad8UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad8U;
        internal static readonly IntPtr NativeEeHwLoad16SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad16S;
        internal static readonly IntPtr NativeEeHwLoad16UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad16U;
        internal static readonly IntPtr NativeEeHwLoad32SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad32S;
        internal static readonly IntPtr NativeEeHwLoad32UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad32U;
        internal static readonly IntPtr NativeEeHwLoadLwlPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoadLwl;
        internal static readonly IntPtr NativeEeHwLoadLwrPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoadLwr;
        internal static readonly IntPtr NativeEeHwLoad64Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad64;
        internal static readonly IntPtr NativeEeHwLoadLdlPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoadLdl;
        internal static readonly IntPtr NativeEeHwLoadLdrPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoadLdr;
        internal static readonly IntPtr NativeEeHwLoad128Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwLoad128;
        internal static readonly IntPtr NativeEeHwStore8Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwStore8;
        internal static readonly IntPtr NativeEeHwStore16Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwStore16;
        // The SPR DMA kick runs natively in front of the managed store (SprKickX86).
        internal static readonly IntPtr NativeEeHwStore32Ptr = PX86.PS2Emulator.HWController.SprKickX86.BuildStore32(
            (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwStore32);
        internal static readonly IntPtr NativeEeHwStore64Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwStore64;
        internal static readonly IntPtr NativeEeHwStore128Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeEeHwStore128;

        internal static readonly IntPtr NativeIopHwLoad8SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad8S;
        internal static readonly IntPtr NativeIopHwLoad8UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad8U;
        internal static readonly IntPtr NativeIopHwLoad16SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad16S;
        internal static readonly IntPtr NativeIopHwLoad16UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad16U;
        internal static readonly IntPtr NativeIopHwLoad32SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad32S;
        internal static readonly IntPtr NativeIopHwLoad32UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwLoad32U;
        internal static readonly IntPtr NativeIopHwStore8Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwStore8;
        internal static readonly IntPtr NativeIopHwStore16Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwStore16;
        internal static readonly IntPtr NativeIopHwStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeIopHwStore32;

        internal static readonly IntPtr NativeCdvdLoad8SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad8S;
        internal static readonly IntPtr NativeCdvdLoad8UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad8U;
        internal static readonly IntPtr NativeCdvdLoad16SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad16S;
        internal static readonly IntPtr NativeCdvdLoad16UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad16U;
        internal static readonly IntPtr NativeCdvdLoad32SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad32S;
        internal static readonly IntPtr NativeCdvdLoad32UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdLoad32U;
        internal static readonly IntPtr NativeCdvdStore8Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdStore8;
        internal static readonly IntPtr NativeCdvdStore16Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdStore16;
        internal static readonly IntPtr NativeCdvdStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeCdvdStore32;

        internal static readonly IntPtr NativeGsLoad8SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad8S;
        internal static readonly IntPtr NativeGsLoad8UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad8U;
        internal static readonly IntPtr NativeGsLoad16SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad16S;
        internal static readonly IntPtr NativeGsLoad16UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad16U;
        internal static readonly IntPtr NativeGsLoad32SPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad32S;
        internal static readonly IntPtr NativeGsLoad32UPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad32U;
        internal static readonly IntPtr NativeGsLoadLwlPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoadLwl;
        internal static readonly IntPtr NativeGsLoadLwrPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoadLwr;
        internal static readonly IntPtr NativeGsLoad64Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoad64;
        internal static readonly IntPtr NativeGsLoadLdlPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoadLdl;
        internal static readonly IntPtr NativeGsLoadLdrPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsLoadLdr;
        internal static readonly IntPtr NativeGsStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsStore32;
        internal static readonly IntPtr NativeGsStore64Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsStore64;
        internal static readonly IntPtr NativeGsStore128Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int>)&NativeGsStore128;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1EeHwLoad32(RegisterFloat* f, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) f[r].u32 = _ee.tlb.HW_Read_EE32(a & 0xFFFCu, h, out _, out _); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1EeHwStore32(RegisterFloat* f, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE32(_ee, a & 0xFFFCu, f[r].u32, h); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1GsLoad32(RegisterFloat* f, uint a, int r) { f[r].u32 = PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(a); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1GsStore32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.GS.PS2Vulkan.Write32Static(a, f[r].u32); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1IopHwLoad32(RegisterFloat* f, uint a, int r) { f[r].u32 = NativeReadIopHw(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1IopHwStore32(RegisterFloat* f, uint a, int r) { NativeWriteIopHw(a, f[r].u32, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1CdvdLoad32(RegisterFloat* f, uint a, int r) { f[r].u32 = PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a, 2); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1CdvdStore32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a, f[r].u32, 2); return 0; }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad8S(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 8, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad8U(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 8, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad16S(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 16, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad16U(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 16, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad32S(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 32, true); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad32U(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 32, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoadLwl(Register128* g, uint a, int r) { PX86.PS2Emulator.HWController.Vif.FlushMirrorAt(a); PX86.PS2Emulator.HWController.Gif.FlushMirrorAt(a); uint w=PX86.PS2Emulator.Memory.RAM.HW_REGS[a>>2]; int s=(int)((a&3)^3)*8; uint m=0xffffffffu<<s; g[r].u32_1=(g[r].u32_1&~m)|(w<<s); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoadLwr(Register128* g, uint a, int r) { PX86.PS2Emulator.HWController.Vif.FlushMirrorAt(a); PX86.PS2Emulator.HWController.Gif.FlushMirrorAt(a); uint w=PX86.PS2Emulator.Memory.RAM.HW_REGS[a>>2]; int s=(int)(a&3)*8; uint m=0xffffffffu>>s; g[r].u32_1=(g[r].u32_1&~m)|(w>>s); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad64(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 64, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoadLdl(Register128* g, uint a, int r) { PX86.PS2Emulator.HWController.Vif.FlushMirrorAt(a); PX86.PS2Emulator.HWController.Gif.FlushMirrorAt(a); fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS){ulong w=((ulong*)h)[a>>3];int s=(int)((a&7)^7)*8;ulong m=ulong.MaxValue<<s;g[r].u64_1=(g[r].u64_1&~m)|(w<<s);} return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoadLdr(Register128* g, uint a, int r) { PX86.PS2Emulator.HWController.Vif.FlushMirrorAt(a); PX86.PS2Emulator.HWController.Gif.FlushMirrorAt(a); fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS){ulong w=((ulong*)h)[a>>3];int s=(int)(a&7)*8;ulong m=ulong.MaxValue>>s;g[r].u64_1=(g[r].u64_1&~m)|(w>>s);} return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwLoad128(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Read_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 128, false); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwStore8(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 8); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwStore16(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 16); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwStore32(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 32); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwStore64(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 64); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeEeHwStore128(Register128* g, uint a, int r) { fixed(uint* h=PX86.PS2Emulator.Memory.RAM.HW_REGS) _ee.tlb.HW_Write_EE(_ee, a, (byte*)h, (ushort*)h, h, (ulong*)h, r, 128); return 0; }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad8S(Register128* g,uint a,int r){g[r].s64_1=(sbyte)(byte)NativeReadIopHw(a,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad8U(Register128* g,uint a,int r){g[r].u64_1=(byte)NativeReadIopHw(a,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad16S(Register128* g,uint a,int r){g[r].s64_1=(short)(ushort)NativeReadIopHw(a,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad16U(Register128* g,uint a,int r){g[r].u64_1=(ushort)NativeReadIopHw(a,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad32S(Register128* g,uint a,int r){g[r].s64_1=(int)NativeReadIopHw(a,2);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwLoad32U(Register128* g,uint a,int r){g[r].u64_1=NativeReadIopHw(a,2);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwStore8(Register128* g,uint a,int r){NativeWriteIopHw(a,g[r].u32_1,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwStore16(Register128* g,uint a,int r){NativeWriteIopHw(a,g[r].u32_1,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeIopHwStore32(Register128* g,uint a,int r){NativeWriteIopHw(a,g[r].u32_1,2);return 0;}

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad8S(Register128* g,uint a,int r){g[r].s64_1=(sbyte)(byte)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad8U(Register128* g,uint a,int r){g[r].u64_1=(byte)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad16S(Register128* g,uint a,int r){g[r].s64_1=(short)(ushort)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad16U(Register128* g,uint a,int r){g[r].u64_1=(ushort)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad32S(Register128* g,uint a,int r){g[r].s64_1=(int)PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,2);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdLoad32U(Register128* g,uint a,int r){g[r].u64_1=PX86.PS2Emulator.HWController.Cdvd.ReadStatic(a,2);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdStore8(Register128* g,uint a,int r){PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a,g[r].u8_1,0);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdStore16(Register128* g,uint a,int r){PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a,g[r].u16_1,1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCdvdStore32(Register128* g,uint a,int r){PX86.PS2Emulator.HWController.Cdvd.WriteStatic(a,g[r].u32_1,2);return 0;}

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad8S(Register128* g,uint a,int r){g[r].s64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read8Static(a,true);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad8U(Register128* g,uint a,int r){g[r].u64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read8Static(a,false);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad16S(Register128* g,uint a,int r){g[r].s64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read16Static(a,true);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad16U(Register128* g,uint a,int r){g[r].u64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read16Static(a,false);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad32S(Register128* g,uint a,int r){g[r].s64_1=(int)PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(a);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad32U(Register128* g,uint a,int r){g[r].u64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(a);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoadLwl(Register128* g,uint a,int r){uint w=PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(a&~3u);int s=(int)((a&3)^3)*8;uint m=0xffffffffu<<s;g[r].u32_1=(g[r].u32_1&~m)|(w<<s);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoadLwr(Register128* g,uint a,int r){uint w=PX86.PS2Emulator.GS.PS2Vulkan.Read32Static(a&~3u);int s=(int)(a&3)*8;uint m=0xffffffffu>>s;g[r].u32_1=(g[r].u32_1&~m)|(w>>s);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoad64(Register128* g,uint a,int r){g[r].u64_1=PX86.PS2Emulator.GS.PS2Vulkan.Read64Static(a);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoadLdl(Register128* g,uint a,int r){ulong w=PX86.PS2Emulator.GS.PS2Vulkan.Read64Static(a&~7u);int s=(int)((a&7)^7)*8;ulong m=ulong.MaxValue<<s;g[r].u64_1=(g[r].u64_1&~m)|(w<<s);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsLoadLdr(Register128* g,uint a,int r){ulong w=PX86.PS2Emulator.GS.PS2Vulkan.Read64Static(a&~7u);int s=(int)(a&7)*8;ulong m=ulong.MaxValue>>s;g[r].u64_1=(g[r].u64_1&~m)|(w>>s);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsStore32(Register128* g,uint a,int r){PX86.PS2Emulator.GS.PS2Vulkan.Write32Static(a,g[r].u32_1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsStore64(Register128* g,uint a,int r){PX86.PS2Emulator.GS.PS2Vulkan.Write64Static(a,g[r].u64_1);return 0;}
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeGsStore128(Register128* g,uint a,int r){PX86.PS2Emulator.GS.PS2Vulkan.Write128Static(a,g[r].u64_1,g[r].u64_3);return 0;}
        // RAM_TYPE_HLE (0x05390000 HLE RAM): every width routes to HLE_Ram with the JIT's
        // width code as `bits` -- loads 8/9(LBU)/16/17(LHU)/32/33(LWU)/64/128 and -32/-33/-64/-65
        // for LWL/LWR/LDL/LDR; stores 8/16/32/64/128 and -32/-33/-64/-65 for SWL/SWR/SDL/SDR.
        // The shared slow footer still has the width code in R9D when it CALLs the target,
        // which is the Win64 4th argument, so one thunk per direction covers the region.
        internal static readonly IntPtr NativeHleLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeHleLoad;
        internal static readonly IntPtr NativeHleStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeHleStore;
        // A watched page (Debugger.MemoryWatches) whose access the compiled code could not test
        // itself (merge widths, COP1): `a` is the virtual address; the managed accessor tests the
        // watch and performs the access as the page's own type.
        internal static readonly IntPtr NativeWatchLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeWatchLoad;
        internal static readonly IntPtr NativeWatchStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeWatchStore;
        internal static readonly IntPtr NativeCop1WatchLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1WatchLoad;
        internal static readonly IntPtr NativeCop1WatchStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1WatchStore;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeWatchLoad(Register128* g, uint a, int r, int bits) => _ee.tlb.TLB_Read_EE(_ee, a, r, bits);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeWatchStore(Register128* g, uint a, int r, int bits) => _ee.tlb.TLB_Write_EE(_ee, a, r, bits);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1WatchLoad(RegisterFloat* f, uint a, int r) => _ee.tlb.TLB_Read_COP1(_ee, a, r);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1WatchStore(RegisterFloat* f, uint a, int r) => _ee.tlb.TLB_Write_COP1(_ee, a, r);
        // Watch mode LQC2/SQC2 off the load table (EE.EmitCop2WatchPath): a = the virtual address,
        // data = 16 bytes to store or to load into. The watch test, then exactly the COP2 region
        // access the inline code makes (SQC2 invalidates no code, as there).
        internal static readonly IntPtr NativeCop2WatchAccessPtr = (IntPtr)(delegate* unmanaged[Cdecl]<uint, int, byte*, int>)&NativeCop2WatchAccess;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeCop2WatchAccess(uint a, int store, byte* data)
        {
            ref PX86.PS2Emulator.Memory.TLB.MapEntry entry = ref _ee.tlb.table[a >> 12];
            if (entry.mem32 != null && entry.ramType >= PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED)
            {
                int stop = PX86.PS2Emulator.Debugger.MemoryWatches.Check(ref entry, (a - entry.vBase) & ~15u, 16, store != 0, 0);
                if (stop != 0) return stop;
            }
            // Plain storage only, as the load table has it: anything else is a bus error.
            if (entry.mem32 == null || (entry.ramType >= PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED
                    ? PX86.PS2Emulator.Debugger.MemoryWatches.OriginalType(ref entry) : entry.ramType) > PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED)
                return EXC_BusError_Data;
            byte* host = (byte*)entry.mem32 + ((a - entry.vBase) & ~15u);
            if (store != 0) Buffer.MemoryCopy(data, host, 16, 16);
            else Buffer.MemoryCopy(host, data, 16, 16);
            return 0;
        }
        internal static readonly IntPtr NativeCop1HleLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1HleLoad32;
        internal static readonly IntPtr NativeCop1HleStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1HleStore32;
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeHleLoad(Register128* g, uint a, int r, int bits) { PX86.PS2Emulator.Memory.HLE.HLE_Ram.EE_Read(_ee, a, r, bits); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeHleStore(Register128* g, uint a, int r, int bits) { PX86.PS2Emulator.Memory.HLE.HLE_Ram.EE_Write(_ee, a, r, bits); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1HleLoad32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.Memory.HLE.HLE_Ram.COP1_Read(_ee, a, r); return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1HleStore32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.Memory.HLE.HLE_Ram.COP1_Write(_ee, a, r, 32); return 0; }

        // RAM_TYPE_VU0_CODE / RAM_TYPE_VU1_CODE (VU micro memory): `a` is the offset into
        // the window. Every width goes through the managed EE access at the window's own
        // address -- the same stores and loads as any memory, and a store reaches the VU's
        // recompilers as an upload. Only code that touches micro memory ever comes here.
        internal static readonly IntPtr NativeVu0CodeLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu0CodeLoad;
        internal static readonly IntPtr NativeVu0CodeStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu0CodeStore;
        internal static readonly IntPtr NativeVu1CodeLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu1CodeLoad;
        internal static readonly IntPtr NativeVu1CodeStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu1CodeStore;
        internal static readonly IntPtr NativeVu0DataLoadPtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu0DataLoad;
        internal static readonly IntPtr NativeVu0DataStorePtr = (IntPtr)(delegate* unmanaged[Cdecl]<Register128*, uint, int, int, int>)&NativeVu0DataStore;
        internal static readonly IntPtr NativeCop1Vu0DataLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu0DataLoad32;
        internal static readonly IntPtr NativeCop1Vu0DataStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu0DataStore32;
        internal static readonly IntPtr NativeCop1Vu0CodeLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu0CodeLoad32;
        internal static readonly IntPtr NativeCop1Vu0CodeStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu0CodeStore32;
        internal static readonly IntPtr NativeCop1Vu1CodeLoad32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu1CodeLoad32;
        internal static readonly IntPtr NativeCop1Vu1CodeStore32Ptr = (IntPtr)(delegate* unmanaged[Cdecl]<RegisterFloat*, uint, int, int>)&NativeCop1Vu1CodeStore32;
        // RAM_TYPE_VU0_DATA: `a` is the offset into VU0 data memory; the handlers level VU0.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu0DataLoad(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Read_EE(_ee, 0x11004000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu0DataStore(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Write_EE(_ee, 0x11004000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu0DataLoad32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe(); f[r].u32 = PX86.PS2Emulator.Memory.RAM.VU0_DATA[(a >> 2) & (PX86.PS2Emulator.Memory.RAM.SIZE_VU0_DATA / 4 - 1)]; return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu0DataStore32(RegisterFloat* f, uint a, int r) { PX86.PS2Emulator.HWController.Vif.SyncVu0ToEe(); PX86.PS2Emulator.Memory.RAM.VU0_DATA[(a >> 2) & (PX86.PS2Emulator.Memory.RAM.SIZE_VU0_DATA / 4 - 1)] = f[r].u32; return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu0CodeLoad(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Read_EE(_ee, 0x11000000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu0CodeStore(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Write_EE(_ee, 0x11000000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu1CodeLoad(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Read_EE(_ee, 0x11008000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeVu1CodeStore(Register128* g, uint a, int r, int bits) { return _ee.tlb.TLB_Write_EE(_ee, 0x11008000u + a, r, bits); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu0CodeLoad32(RegisterFloat* f, uint a, int r) { f[r].u32 = PX86.PS2Emulator.Memory.RAM.VU0_CODE[(a >> 2) & (PX86.PS2Emulator.Memory.RAM.SIZE_VU0_CODE / 4 - 1)]; return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu0CodeStore32(RegisterFloat* f, uint a, int r) { return _ee.tlb.TLB_Write_COP1(_ee, 0x11000000u + a, r); }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu1CodeLoad32(RegisterFloat* f, uint a, int r) { f[r].u32 = PX86.PS2Emulator.Memory.RAM.VU1_CODE[(a >> 2) & (PX86.PS2Emulator.Memory.RAM.SIZE_VU1_CODE / 4 - 1)]; return 0; }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })] private static int NativeCop1Vu1CodeStore32(RegisterFloat* f, uint a, int r) { return _ee.tlb.TLB_Write_COP1(_ee, 0x11008000u + a, r); }

        private static void BuildNativeFastMemoryPointers(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            NativeEeRamMem8 = 0;
            NativeEeRamMem16 = 0;
            NativeEeRamMem32 = 0;
            NativeEeRamMem64 = 0;
            NativeEeRom0Mem32 = 0;
            NativeEeScratchMem8 = 0;
            NativeEeScratchMem16 = 0;
            NativeEeScratchMem32 = 0;
            NativeEeScratchMem64 = 0;

            if (cpuEE == null || cpuEE.tlb == null || cpuEE.tlb.table == null)
                return;

            for (int i = 0; i < cpuEE.tlb.table.Length; i++)
            {
                ref PX86.PS2Emulator.Memory.TLB.MapEntry e = ref cpuEE.tlb.table[i];
                if (e.mem32 == null)
                    continue;

                if (e.mem32 == PX86.PS2Emulator.Memory.RAM.EE && NativeEeRamMem32 == 0)
                {
                    NativeEeRamMem8 = (ulong)e.mem8;
                    NativeEeRamMem16 = (ulong)e.mem16;
                    NativeEeRamMem32 = (ulong)e.mem32;
                    NativeEeRamMem64 = (ulong)e.mem64;
                }
                else if (e.mem32 == PX86.PS2Emulator.Memory.RAM.EE_SCRATCHPAD && NativeEeScratchMem32 == 0)
                {
                    NativeEeScratchMem8 = (ulong)e.mem8;
                    NativeEeScratchMem16 = (ulong)e.mem16;
                    NativeEeScratchMem32 = (ulong)e.mem32;
                    NativeEeScratchMem64 = (ulong)e.mem64;
                }
                else if (e.mem32 == PX86.PS2Emulator.Memory.RAM.ROM0 && NativeEeRom0Mem32 == 0)
                {
                    NativeEeRom0Mem32 = (ulong)e.mem32;
                }
            }
        }


        // JitICacheEntry.cacheValid is the sole freshness authority for JITx86 execution.
        // No managed delegate is stored per block (the tables hold no GC references). Validity is governed by
        // cacheValid/isBlockHead/isBlockJit plus the raw x86DelegatePtr.
        public static bool IsExecutableBlock(JitICacheEntry* cache, JitXCacheEntry* xcache, int index)
        {
            return cache != null && xcache != null &&
                   (uint)index < (uint)global::PX86.PS2Emulator.EE.EE.Entries(cache) &&
                   (uint)index < (uint)global::PX86.PS2Emulator.EE.EE.Entries(xcache) &&
                   cache[index].cacheValid &&
                   cache[index].isBlockHead &&
                   cache[index].isBlockJit &&
                   cache[index].x86DelegatePtr != IntPtr.Zero;
        }

        private static readonly object ManagedRecompileLock = new object();
        [ThreadStatic] private static X64RegPlan _recompilePlan;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static X64RegPlan AcquireRecompilePlan()
        {
            X64RegPlan plan = _recompilePlan;
            if (plan == null)
            {
                plan = new X64RegPlan();
                _recompilePlan = plan;
            }
            plan.ResetDefaults();
            return plan;
        }

        public static BlockDelegateX86 Recompile(int index)
        {
            if (_ee == null || _ee.JitICache == null)
                return null!;

            return Recompile(_ee, _ee.JitICache, _ee.JitXCache, index, DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(int index, int scanLimit)
        {
            if (_ee == null || _ee.JitICache == null)
                return null!;

            return Recompile(_ee, _ee.JitICache, _ee.JitXCache, index, scanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index)
        {
            return Recompile(ee, cache, xcache, index, DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index, int scanLimit)
        {
            return Recompile(ee, cache, xcache, index, scanLimit, X86InstructionDispatch.ActiveInstructionSet);
        }

        public static BlockDelegateX86 Recompile(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index, int scanLimit, X86InstructionSet instructionSet)
        {
            lock (ManagedRecompileLock)
            {
                RecompileNativeCore(ee, cache, xcache, index, scanLimit, instructionSet, true, X86CompileMode.Standalone, 0, out BlockDelegateX86 entry);
                return entry;
            }
        }

        internal static bool RecompileNative(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index, int scanLimit, X86InstructionSet instructionSet)
        {
            return RecompileNativeCore(ee, cache, xcache, index, scanLimit, instructionSet, false, X86CompileMode.Standalone, 0, out _).ToInt64() > 0;
        }

        public static IntPtr RecompileChain(int index)
        {
            if (_ee == null || _ee.JitICache == null || _chainLink0Ptr == IntPtr.Zero)
                return IntPtr.Zero;
            return RecompileChain(_ee, _ee.JitICache, _ee.JitXCache, index, DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet, _chainLink0Ptr);
        }

        public static IntPtr RecompileChain(int index, int scanLimit)
        {
            if (_ee == null || _ee.JitICache == null || _chainLink0Ptr == IntPtr.Zero)
                return IntPtr.Zero;
            return RecompileChain(_ee, _ee.JitICache, _ee.JitXCache, index, scanLimit, X86InstructionDispatch.ActiveInstructionSet, _chainLink0Ptr);
        }

        internal static IntPtr RecompileChain(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index, int scanLimit, X86InstructionSet instructionSet, nint chainLinkPtr)
        {
            if (chainLinkPtr == 0)
                throw new InvalidOperationException("RecompileChain requires the permanent RunX86Chain ChainLink pointer.");

            lock (ManagedRecompileLock)
                return RecompileNativeCore(ee, cache, xcache, index, scanLimit, instructionSet, false, X86CompileMode.Chain, chainLinkPtr, out _);
        }

        private static IntPtr RecompileNativeCore(global::PX86.PS2Emulator.EE.EE ee, JitICacheEntry* cache, JitXCacheEntry* xcache, int index, int scanLimit, X86InstructionSet instructionSet, bool createManagedDelegate, X86CompileMode compileMode, nint chainLinkPtr, out BlockDelegateX86 managedEntry)
        {
            managedEntry = null;
            if (IntPtr.Size != 8)
                throw new PlatformNotSupportedException("JITx86 requires x64. Disable Prefer 32-bit and run a 64-bit process.");

            if (ee == null || cache == null || xcache == null || global::PX86.PS2Emulator.EE.EE.Entries(cache) != global::PX86.PS2Emulator.EE.EE.Entries(xcache) || (uint)index >= (uint)global::PX86.PS2Emulator.EE.EE.Entries(cache))
                return IntPtr.Zero;

            if (!ReferenceEquals(_ee, ee))
                _ee = ee;
            if (ee.x86CtxPtr != null)
                ee.x86CtxPtr->RunStatePtr = ee.runState;
            DecodedOps ops = _ops;
            ops.Begin(ee, cache, xcache);

            if (scanLimit <= 0)
                scanLimit = DefaultLinearScanLimit;

            instructionSet ??= X86InstructionDispatch.ActiveInstructionSet;

            // Recompile never invalidates owners. The invalidator is the only authority that
            // clears cacheValid on owner heads. An invalid entry only has its own stale block
            // metadata/ownership detached before decode; valid entries merely prune stale owners.
            if (!cache[index].cacheValid)
                ClearInvalidatedEntryForRecompile(cache, index);
            else
                PruneStaleOwners(cache, index);

            if (!EnsureDecoded(ee, ops, index))
            {
                EmitRejectedTrace(ee, ops, index, index, null);
                MarkBounce(ops, index);
                // The word is not an instruction: hand the error code back to the caller.
                return (IntPtr)UnknownInstruction;
            }

            if (IsActiveInterpreterDelaySlot(ee))
                return IntPtr.Zero;

            if (!CanJitDecoded(instructionSet, ref ops[index]))
            {
                EmitRejectedTrace(ee, ops, index, index, null);
                MarkBounce(ops, index);
                return IntPtr.Zero;
            }

            X64RegPlan compilePlan = AcquireRecompilePlan();
            if (compileMode == X86CompileMode.Chain)
                compilePlan.ResetChainDefaults();
            else
                compilePlan.ResetDefaults();
            compilePlan.CompileMode = compileMode;
            if (compileMode == X86CompileMode.Chain)
            {
                compilePlan.ChainLink0Ptr = _chainLink0Ptr;
                compilePlan.ChainLink1Ptr = _chainLink1Ptr;
                compilePlan.ChainLink2Ptr = _chainLink2Ptr;
                compilePlan.ChainLink3Ptr = _chainLink3Ptr;
                compilePlan.ChainKnownLink0Ptr = _chainKnownLink0Ptr;
                compilePlan.ChainKnownLink1Ptr = _chainKnownLink1Ptr;
                compilePlan.ChainKnownLink2Ptr = _chainKnownLink2Ptr;
            }

            // Every compile mode uses the same authoritative pipeline:
            // Decode -> Scan -> BlockShape -> Build -> Emit.
            // CompileMode may only affect register planning and emitted entry/exit code.
            X86BlockShape shape = X86BlockScanner.Build(ee, ops, index, scanLimit, instructionSet, EnableTraceLog);
            if (shape.OrderedIndices.Length == 0 || shape.MaxIndex < index)
            {
                EmitRejectedTrace(ee, ops, index, index, shape);
                MarkBounceOrDelayOwner(ee, ops, index);
                return IntPtr.Zero;
            }

            X86BuildResult build = X86BlockBuilder.Build(ops, shape, 0, EXC_ArithmeticOverflow, compilePlan, instructionSet);
            if (build.Emitter == null || build.CodeLength <= 0 || build.NativeOpCount <= 0 || !build.NativeComplete)
            {
                int rejected = build.TerminalBounceIndex >= 0 ? build.TerminalBounceIndex : index;
                EmitRejectedTrace(ee, ops, index, rejected, shape);
                MarkBounceOrDelayOwner(ee, ops, rejected);
                return IntPtr.Zero;
            }

            // Chain blocks go to a pooled place that a recompile of the same head leaves
            // parked until the next safe point, so code memory, region and attribution records
            // are reused instead of growing with every recompile.
            IntPtr mem;
            int allocatedBytes;
            int region = -1;
            if (compileMode == X86CompileMode.Chain)
            {
                mem = JITx86ExecutableMemory.PlaceEeBlock(xcache[index].PoolSlot - 1, build.CodeLength,
                    build.Emitter.WindowsUnwindInfoSize, out IntPtr unwindAt, out int slot, out region, out allocatedBytes);
                build.Emitter.PatchAbsoluteRel32(mem);
                build.Emitter.Code.CopyTo(mem);
                if (unwindAt != IntPtr.Zero)
                    build.Emitter.CopyWindowsUnwindInfoTo(unwindAt);
                xcache[index].PoolSlot = slot + 1;
            }
            else
            {
                mem = JITx86ExecutableMemory.Allocate(build.Emitter, build.CodeLength, out allocatedBytes);
            }
            // Guest PC per emitted offset, for the sampling profiler (compile time only).
            if (build.InstructionIndices != null && region >= 0)
                JITx86ExecutableMemory.NameEeBlock(region, ee.runState->BaseAddress, index, build.InstructionIndices.AsSpan(), build.InstructionOffsets.AsSpan());
            if (createManagedDelegate)
                managedEntry = Marshal.GetDelegateForFunctionPointer<BlockDelegateX86>(mem);

            // Both ABIs use the authoritative ICache metadata and owner publication.
            MarkCompiled(ops, index, shape.OwnedIndices, managedEntry, mem);
            // A through-call polling loop's routine: owned by this block (and nothing else
            // about those words changes), so a write to it recompiles the block.
            for (int n = 0; n < shape.PollCalleeIndices.Length; n++)
            {
                int callee = shape.PollCalleeIndices[n];
                if ((uint)callee < (uint)ops.Count)
                    AddOwner(cache, callee, index);
            }
            EmitTrace(ee, ops, index, shape.MaxIndex, shape, build.NativeOpCount, build.EmittedX86InstructionCount, build.CodeLength);
            return mem;
        }

        // Takes the word at 'index' into the recompiler's cache: false when it is no instruction.
        private static bool EnsureDecoded(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            WidenEeCodeBounds(index);
            if ((uint)index >= (uint)cache.Count || ee == null)
                return false;

            ref JitICacheEntry entry = ref cache.Jit[index];
            if (entry.cacheValid)
            {
                entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref cache[index]);
                return cache.IsInstruction(index);
            }

            // The invalidator already handled every owner that had to become invalid. Decode
            // must not walk or invalidate owners again. Clear only this invalid entry's stale
            // local ownership/JIT metadata before repopulating it.
            ClearInvalidatedEntryForRecompile(cache.Jit, index);
            entry.cantJIT = true;

            if (ee.execRAM == null || (uint)index >= (uint)RAM.Words(ee.execRAM))
                return false;

            ref R5900.ICacheEntry op = ref cache[index];
            if (op.Index >= 0)
                entry.isPolling = false;
            if (!cache.IsInstruction(index))
                return false;

            entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref op);
            entry.cacheValid = true;
            MarkCodePage(ref cache.Jit[index & ~1023], index);
            return true;
        }

        private static bool IsActiveInterpreterDelaySlot(global::PX86.PS2Emulator.EE.EE ee)
        {
            return ee != null && (ee.runState->isBranching == 1 || ee.runState->isBranching == 2);
        }


        private static int GetBranchTargetIndexForBlock(ref R5900.ICacheEntry op, int branchIndex)
        {
            // Decoder-owned. FetchRegs already populated op.bTarget.
            // JITx86 must not recompute, adjust, or rewrite it.
            return op.bTarget;
        }

        private static bool CanJitDecoded(X86InstructionSet instructionSet, ref R5900.ICacheEntry op)
        {
            if (_ops.HasBreakpoint(op.iIndex))
                return false;

            if (op.Index == -2)
                return op.MacroIndex >= 0;

            return CanJit(op.Index);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool CanJit(int index)
        {
            if (index < 0)
                return index == -2;

            return (uint)index >= (uint)RuntimeOpcodeFlags.Length ||
                   (RuntimeOpcodeFlags[index] & RuntimeOpCannotJit) == 0;
        }

        private static void MarkBounceWithDelaySlot(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            if ((uint)index >= (uint)cache.Count)
                return;

            bool ownsDelay = (ee != null && ee.execRAM != null && (uint)index < (uint)RAM.Words(ee.execRAM) &&
                              IsRawDelaySlotOwner(ee.execRAM[index])) || HasDelaySlot(ref cache[index]);
            MarkBounce(cache, index);

            if (ownsDelay)
            {
                int delayIndex = index + 1;
                if ((uint)delayIndex < (uint)cache.Count)
                {
                    EnsureDecoded(ee, cache, delayIndex);
                    MarkBounce(cache, delayIndex);
                }
            }
        }


        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsDecodedConditionalBranch(ref R5900.ICacheEntry op)
        {
            if (op.Index == -2)
                return (uint)op.MacroIndex < (uint)RuntimeMacroConditionalBranches.Length && RuntimeMacroConditionalBranches[op.MacroIndex];

            return (uint)op.Index < (uint)RuntimeOpcodeFlags.Length &&
                   (RuntimeOpcodeFlags[op.Index] & RuntimeOpConditionalBranch) != 0;
        }

        private static bool IsRawBranchOrJump(uint raw)
        {
            uint opcode = raw >> 26;

            // J / JAL
            if (opcode == 0x02 || opcode == 0x03)
                return true;

            // BEQ / BNE / BLEZ / BGTZ
            if (opcode == 0x04 || opcode == 0x05 || opcode == 0x06 || opcode == 0x07)
                return true;

            // REGIMM branch group only for actual branch rt values.  Primary 0x01
            // also contains EE MTSAB/MTSAH encodings and those are not delay-slot owners.
            if (opcode == 0x01)
            {
                uint rt = (raw >> 16) & 0x1F;
                if (rt == 0x00 || rt == 0x01 || rt == 0x02 || rt == 0x03 ||
                    rt == 0x10 || rt == 0x11 || rt == 0x12 || rt == 0x13)
                    return true;
            }

            // SPECIAL JR / JALR
            if (opcode == 0x00)
            {
                uint funct = raw & 0x3F;
                if (funct == 0x08 || funct == 0x09)
                    return true;
            }

            // COP0/COP1 branch groups: opcode 0x10/0x11 with rs == 0x08.
            if (opcode == 0x10 || opcode == 0x11)
            {
                uint rs = (raw >> 21) & 0x1F;
                if (rs == 0x08)
                    return true;
            }

            return false;
        }

        private static bool IsRawLikelyBranch(uint raw)
        {
            uint opcode = raw >> 26;

            // BEQL / BNEL / BLEZL / BGTZL
            if (opcode == 0x14 || opcode == 0x15 || opcode == 0x16 || opcode == 0x17)
                return true;

            if (opcode == 0x01)
            {
                uint rt = (raw >> 16) & 0x1F;
                // BLTZL/BGEZL/BLTZALL/BGEZALL
                if (rt == 0x02 || rt == 0x03 || rt == 0x12 || rt == 0x13)
                    return true;
            }

            if (opcode == 0x10 || opcode == 0x11)
            {
                uint rs = (raw >> 21) & 0x1F;
                uint rt = (raw >> 16) & 0x1F;
                // COP branch likely rt bit 1 set: BC?FL/BC?TL in this decoder family.
                if (rs == 0x08 && (rt == 0x02 || rt == 0x03))
                    return true;
            }

            return false;
        }

        private static bool IsRawDelaySlotOwner(uint raw)
        {
            return IsRawBranchOrJump(raw) || IsRawLikelyBranch(raw);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasDelaySlot(ref R5900.ICacheEntry op)
        {
            if (op.Index == -2)
                return (uint)op.MacroIndex < (uint)RuntimeMacroConditionalBranches.Length && RuntimeMacroConditionalBranches[op.MacroIndex];

            return (uint)op.Index < (uint)RuntimeOpcodeFlags.Length &&
                   (RuntimeOpcodeFlags[op.Index] & RuntimeOpDelaySlotOwner) != 0;
        }


        private static void MarkBounceOrDelayOwner(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            if ((uint)index < (uint)cache.Count &&
                ((ee != null && ee.execRAM != null && (uint)index < (uint)RAM.Words(ee.execRAM) &&
                  IsRawDelaySlotOwner(ee.execRAM[index])) || HasDelaySlot(ref cache[index])))
            {
                MarkBounceWithDelaySlot(ee, cache, index);
                return;
            }

            MarkBounce(cache, index);
        }

        private static void MarkBounce(DecodedOps ops, int index)
        {
            if ((uint)index >= (uint)ops.Count)
                return;

            // A compile refusal must not poison a cache-valid compiled block head at this
            // address. cacheValid is the authority; delegate contents are irrelevant.
            ref JitICacheEntry entry = ref ops.Jit[index];
            if (entry.cacheValid && entry.isBlockHead && entry.isBlockJit)
                return;

            // A rejected invalid entry only clears its own stale metadata. Recompile/bounce
            // never invalidates or recursively tears down owner heads.
            if (!entry.cacheValid)
                ClearInvalidatedEntryForRecompile(ops.Jit, index);
            else
                PruneStaleOwners(ops.Jit, index);

            entry.cantJIT = !CanJitDecoded(X86InstructionDispatch.ActiveInstructionSet, ref ops[index]);
            entry.isBlockHead = false;
            entry.isBlockJit = false;
            entry.x86DelegatePtr = IntPtr.Zero;
        }

        private static void MarkCompiled(DecodedOps ops, int start, IndexBuffer retainedIndices, BlockDelegateX86 exec, IntPtr nativeEntryPtr)
        {
            JitICacheEntry* cache = ops.Jit;
            if ((uint)start >= (uint)ops.Count || retainedIndices == null || retainedIndices.Length == 0)
                return;

            WidenEeCodeBounds(start);
            for (int n = 0; n < retainedIndices.Length; n++)
            {
                int i = retainedIndices[n];
                if ((uint)i >= (uint)ops.Count)
                    continue;
                WidenEeCodeBounds(i);

                // cacheValid is the sole freshness authority. A cache-valid head remains a
                // live head regardless of delegate nullness; an invalid entry is stale regardless
                // of any delegate left in XCache.
                bool existingBlockHead =
                    i != start &&
                    cache[i].cacheValid &&
                    cache[i].isBlockHead &&
                    cache[i].isBlockJit;

                if (!cache[i].cacheValid)
                    ClearInvalidatedEntryForRecompile(cache, i);
                else
                    PruneStaleOwners(cache, i);

                if (existingBlockHead)
                {
                    cache[i].cantJIT = ops.HasBreakpoint(i);
                    cache[i].cacheValid = true;
                    MarkCodePage(ref cache[i & ~1023], i);
                    AddOwner(cache, i, start);
                    continue;
                }

                cache[i].cantJIT = ops.HasBreakpoint(i);
                cache[i].cacheValid = true;
                MarkCodePage(ref cache[i & ~1023], i);
                cache[i].isBlockJit = true;

                if (i == start)
                    continue;

                // isBlockHead is intentionally NOT cleared here.  Only cache invalidation
                // (InvalidateFastEEWord) has the right to tear down a block head.  Absorbing
                // an address into this block's owned set must not flip an address that was (or
                // will be) a head back to false — that is exactly what caused repeated
                // recompilation of the same PCs.
                cache[i].x86DelegatePtr = IntPtr.Zero;
                AddOwner(cache, i, start);
            }

            // Build the complete head metadata before publishing the executable entry.
            // RunX86/RunX86Chain may inspect this cache concurrently; isBlockJit and
            // isBlockHead are the publication gates and therefore must be written last.
            cache[start].isBlockHead = false;
            cache[start].isBlockJit = false;
            cache[start].cantJIT = ops.HasBreakpoint(start);
            cache[start].cacheValid = true;
            MarkCodePage(ref cache[start & ~1023], start);
            AddOwner(cache, start, start);

            // Managed callers may request a compatibility delegate; the native chain does not allocate one.
            cache[start].x86DelegatePtr = nativeEntryPtr;

            // Publish only after every field and owner pointer is complete.
            System.Threading.Volatile.Write(ref cache[start].isBlockJit, true);
            System.Threading.Volatile.Write(ref cache[start].isBlockHead, true);
        }

        public static void InvalidateOverlappingBlocksForWrite(global::PX86.PS2Emulator.EE.EE ee, uint* backing, int startIndex, int wordCount)
        {
            if (ee == null || backing == null || wordCount <= 0)
                return;

            // The written memory owns the cache that is invalidated -- never the active
            // one. A main-RAM write while executing from expansion RAM must not touch the
            // expansion entries at the same index (that wiped their polling tags), and an
            // expansion-RAM write must reach the expansion cache.
            JitICacheEntry* icache;
            if (backing == PX86.PS2Emulator.Memory.RAM.EE)
            {
                icache = ee.EE_RAM_JitCache;
            }
            else if (backing == PX86.PS2Emulator.Memory.RAM.EE_EXPANSION_RAM)
            {
                icache = ee.EE_EXPANSION_JitCache;
            }
            else
                return;
            int entries = global::PX86.PS2Emulator.EE.EE.Entries(icache);

            int endIndex = startIndex + wordCount - 1;
            if (startIndex < 0) startIndex = 0;
            if (endIndex >= entries) endIndex = entries - 1;
            if (endIndex < startIndex) return;

            for (int index = startIndex; index <= endIndex; index++)
            {
                // Same contract as the native store footer: a word that holds no valid cached
                // instruction and owns nothing costs nothing. DMA writes over data (frame
                // buffers, SIF/SPR payloads) must not dirty every cache entry they cover.
                if (!icache[index].cacheValid && icache[index].ownerCount <= 0)
                    continue;

                // Exact JITx86 invalidation contract: invalidate the written instruction, then
                // consume its owner array. Only current block heads are invalidated. Owner slots
                // are marked -1 in place; recompilation prunes them when ownership is rebuilt.
                icache[index].cacheValid = false;
                if (icache[index].isBlockHead)
                {
                    icache[index].x86DelegatePtr = IntPtr.Zero;
                }

                int* owners = icache[index].blockOwners;
                int ownerCount = icache[index].ownerCount;
                if (owners == null || ownerCount <= 0)
                {
                    icache[index].ownerCount = 0;
                    continue;
                }

                int ownerCapacity = OwnerStore.Capacity(owners);
                if (ownerCount > ownerCapacity)
                    ownerCount = ownerCapacity;

                for (int i = 0; i < ownerCount; i++)
                {
                    int owner = owners[i];
                    if (owner < 0)
                        continue;

                    // Only the invalidator invalidates recorded parent block heads.
                    if ((uint)owner < (uint)entries && icache[owner].isBlockHead)
                    {
                        icache[owner].cacheValid = false;
                        icache[owner].x86DelegatePtr = IntPtr.Zero;
                    }
                }

                // The invalidated child loses its entire logical owner list. Its storage stays
                // attached for reuse; zero live entries for both managed and native paths.
                icache[index].ownerCount = 0;
            }
        }

        // Recompile-side cleanup is deliberately non-propagating. The invalidator is the only
        // code allowed to invalidate owner heads. Ownership is one-way: each child instruction
        // stores the block-head indices that own it. A block head never reconstructs or walks a
        // reverse child range from the compiled block's code span.
        private static void ClearInvalidatedEntryForRecompile(JitICacheEntry* icache, int index)
        {
            if ((uint)index >= (uint)global::PX86.PS2Emulator.EE.EE.Entries(icache))
                return;

            if (icache[index].cacheValid)
            {
                PruneStaleOwners(icache, index);
                return;
            }

            // An invalidated cache entry owns no surviving parent references. The invalidator
            // already invalidated the recorded parent heads; erase this child's owner slots in
            // place while keeping the owner-array storage/pinned pointer permanently valid.
            icache[index].ownerCount = 0;

            // Reset only this invalid entry's stale compiled-head metadata. Recompile never
            // invalidates another entry, never walks owners recursively, and never scans
            // compiled-block ranges to infer reverse ownership.
            icache[index].x86DelegatePtr = IntPtr.Zero;
            icache[index].isBlockHead = false;
            icache[index].isBlockJit = false;
        }

        // Still-valid cache entries retain ownership. Compact only stale/consumed parent IDs in
        // place so the existing owner list and its blockOwners pointer remain stable. This routine never changes validity or compiled state on any entry.
        private static void PruneStaleOwners(JitICacheEntry* icache, int index)
        {
            if ((uint)index >= (uint)global::PX86.PS2Emulator.EE.EE.Entries(icache))
                return;

            int* owners = icache[index].blockOwners;
            if (owners == null)
                return;

            int count = icache[index].ownerCount;
            int capacity = OwnerStore.Capacity(owners);
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            for (int i = 0; i < count; i++)
            {
                int owner = owners[i];
                if (owner < 0)
                    continue;

                if ((uint)owner < (uint)global::PX86.PS2Emulator.EE.EE.Entries(icache) &&
                    icache[owner].cacheValid &&
                    icache[owner].isBlockHead &&
                    icache[owner].isBlockJit)
                {
                    owners[dst++] = owner;
                }
            }

            icache[index].ownerCount = dst;
        }

        [ThreadStatic] private static X86BlockShape _legacyTraceShape;
        [ThreadStatic] private static X86BlockShape _rejectedTraceShape;

        private static void EmitTrace(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int end, List<int> scanned, List<int> jitted, int emittedX86InstructionCount)
        {
            if (!EnableTraceLog) return;
            X86BlockShape shape = _legacyTraceShape ??= new X86BlockShape();
            shape.Reset();
            shape.ScannedIndices.CopyFrom(scanned);
            shape.TraceEvents.CopyFrom(scanned);
            shape.OrderedIndices.CopyFrom(jitted);
            shape.OwnedIndices.CopyFrom(jitted);
            shape.MaxIndex = end;
            EmitTrace(ee, cache, start, end, shape, shape.OrderedIndices.Length, emittedX86InstructionCount, 0);
        }

        private static void EmitRejectedTrace(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int rejectedIndex, X86BlockShape sourceShape)
        {
            if (!EnableTraceLog)
                return;

            int sourceCount = sourceShape?.TraceEvents?.Length ?? 0;
            bool appendRejected = (uint)rejectedIndex < (uint)cache.Count;
            if (appendRejected)
            {
                for (int i = 0; i < sourceCount; i++)
                {
                    if (sourceShape.TraceEvents[i] == rejectedIndex)
                    {
                        appendRejected = false;
                        break;
                    }
                }
            }

            bool appendStart = sourceCount == 0 && !appendRejected && (uint)start < (uint)cache.Count;
            X86BlockShape rejectedShape = _rejectedTraceShape ??= new X86BlockShape();
            rejectedShape.Reset();
            int eventCount = sourceCount + (appendRejected || appendStart ? 1 : 0);
            rejectedShape.TraceEvents.SetLength(eventCount);
            for (int i = 0; i < sourceCount; i++)
                rejectedShape.TraceEvents[i] = sourceShape.TraceEvents[i];
            if (appendRejected)
                rejectedShape.TraceEvents[sourceCount] = rejectedIndex;
            else if (appendStart)
                rejectedShape.TraceEvents[sourceCount] = start;
            rejectedShape.ScannedIndices.CopyFrom(rejectedShape.TraceEvents);
            rejectedShape.MaxIndex = rejectedIndex;
            rejectedShape.VerticalBranchIndex = start;
            EmitTrace(ee, cache, start, rejectedIndex, rejectedShape, 0, 0, 0);
        }


        private static void AppendHex8(StringBuilder sb, uint value)
        {
            Span<char> chars = stackalloc char[8];
            value.TryFormat(chars, out _, "X8");
            sb.Append(chars);
        }

        private static void AppendFixed2(StringBuilder sb, double value)
        {
            Span<char> chars = stackalloc char[32];
            if (value.TryFormat(chars, out int written, "F2"))
                sb.Append(chars.Slice(0, written));
        }

        private static void AppendPadding(StringBuilder sb, int count)
        {
            if (count > 0)
                sb.Append(' ', count);
        }

        private static void AppendTraceBranchTargetSuffix(StringBuilder sb, global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            if (ee == null || cache == null || (uint)index >= (uint)cache.Count)
                return;

            ref R5900.ICacheEntry op = ref cache[index];
            int target = -1;
            if (IsDecodedConditionalBranch(ref op))
                target = op.bTarget;
            else if (op.Index == R5900.OpIndexes.ASM_J || op.Index == R5900.OpIndexes.ASM_JAL)
                target = op.iTarget;

            if ((uint)target >= (uint)cache.Count)
                return;

            sb.Append("  -> [");
            AppendHex8(sb, GetTraceAddress(ee, cache, target));
            sb.Append(']');
        }

        private static void EmitTrace(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int start, int end, X86BlockShape shape, int nativeMipsCount, int emittedX86InstructionCount, int emittedCodeBytes)
        {
            if (!EnableTraceLog)
                return;

            StringBuilder sb = _traceBuilder ??= new StringBuilder(4096);
            sb.Clear();
            sb.Append("Recompiling ["); AppendHex8(sb, GetTraceAddress(ee, cache, start)); sb.AppendLine("]:");
            sb.AppendLine("                  MIPS Block Scanned                         MIPS Block JIT");

            TraceIndexSet jittedSet = _traceJittedSet ??= new TraceIndexSet();
            jittedSet.Clear();
            if (shape != null && shape.OwnedIndices != null)
            {
                for (int n = 0; n < shape.OwnedIndices.Length; n++)
                {
                    int ownedIndex = shape.OwnedIndices[n];
                    jittedSet.Add(ownedIndex);
                }
            }

            TraceRowBuffer rowsList = _traceRows ??= new TraceRowBuffer();
            rowsList.Clear();
            TraceIndexSet rowSet = _traceRowSet ??= new TraceIndexSet();
            rowSet.Clear();
            IndexBuffer traceEvents = shape != null && shape.TraceEvents != null && shape.TraceEvents.Length != 0
                ? shape.TraceEvents
                : shape != null ? shape.ScannedIndices : null;
            bool scannerDrivenTrace = shape != null && shape.TraceEvents != null && shape.TraceEvents.Length != 0;
            bool showVerticalTrace =
                shape != null &&
                shape.IsVerticalBranchBlock &&
                shape.VerticalTargetIndex >= 0 &&
                shape.VerticalBranchIndex >= 0;

            if (traceEvents != null)
            {
                for (int n = 0; n < traceEvents.Length; n++)
                {
                    int ev = traceEvents[n];
                    if (ev < 0)
                    {
                        // Preserve scanner-owned skip events exactly like BlockJIT.  Do not
                        // dedupe these through rowSet; repeated skip markers describe path
                        // transitions, not executable rows.
                        rowsList.Add(ev);
                        continue;
                    }

                    int rowIndex = TraceEventIndex(ev);
                    if (rowSet.Add(rowIndex))
                        rowsList.Add(ev);
                }
            }

            if (shape != null && shape.OwnedIndices != null)
            {
                for (int n = 0; n < shape.OwnedIndices.Length; n++)
                {
                    int idx = shape.OwnedIndices[n];
                    if (rowSet.Add(idx))
                    {
                        if (rowsList.Count != 0)
                        {
                            int prev = rowsList[rowsList.Count - 1];
                            if (prev >= 0 && idx > prev + 1)
                                rowsList.Add(~idx);
                        }
                        rowsList.Add(idx);
                    }
                }
            }

            if (shape != null && shape.StopIndex >= 0 && StopReasonHasInstructionRow(shape.StopReason) && (uint)shape.StopIndex < (uint)cache.Count)
            {
                if (rowSet.Add(shape.StopIndex))
                    rowsList.Add(shape.StopIndex);
            }

            if (rowsList.Count == 0)
                return;

            const int leftWidth = 44;
            const int gutterWidth = 3;

            int previousTraceIndex = int.MinValue;
            for (int r = 0; r < rowsList.Count; r++)
            {
                int encoded = rowsList[r];
                if (encoded < 0)
                {
                    int skipPayload = ~encoded;
                    int skipTarget = skipPayload & 0x00FFFFFF;
                    int skipReason = (skipPayload >> 24) & 0xF;

                    // 8..11 = the walk ENDED here. Always printed: a block must never just
                    // stop in the listing without saying which rule stopped it.
                    if (skipReason >= 8)
                    {
                        sb.Append("                                    ~~~~ Scan End At ");
                        AppendHex8(sb, GetTraceAddress(ee, cache, skipTarget));
                        switch (skipReason - 8)
                        {
                            case 1: sb.AppendLine(" -- cache end, no pending targets"); break;
                            case 2: sb.AppendLine(" -- scan limit, no pending targets"); break;
                            case 3: sb.AppendLine(" -- path join, no pending targets"); break;
                            case 4: sb.AppendLine(" -- decode failed, no pending targets"); break;
                            default: sb.AppendLine(" -- no pending targets"); break;
                        }
                        continue;
                    }

                    // 1..4 = the walk LEFT this index for the stated reason. Always printed,
                    // and it names the abandoned index -- not wherever the walk resumed.
                    if (skipReason >= 1 && skipReason <= 4)
                    {
                        sb.Append("                                    ~~~~ Left ");
                        AppendHex8(sb, GetTraceAddress(ee, cache, skipTarget));
                        switch (skipReason)
                        {
                            case 1: sb.AppendLine(" -- cache end"); break;
                            case 2: sb.AppendLine(" -- scan limit"); break;
                            case 3: sb.AppendLine(" -- path join, already retained (emitted elsewhere in this block)"); break;
                            case 4: sb.AppendLine(" -- decode failed"); break;
                        }
                        continue;
                    }

                    if (previousTraceIndex == int.MinValue || skipTarget > previousTraceIndex + 1)
                    {
                        sb.Append("                                    ~ Skip To ");
                        AppendHex8(sb, GetTraceAddress(ee, cache, skipTarget));
                        sb.AppendLine(" ~");
                    }
                    previousTraceIndex = skipTarget - 1;
                    continue;
                }

                int rowIndex = TraceEventIndex(encoded);
                int inlineDepth = TraceEventDepth(encoded);
                if (previousTraceIndex != int.MinValue && rowIndex > previousTraceIndex + 1)
                {
                    if (!scannerDrivenTrace)
                    {
                        sb.Append("                                    ~ Skip To ");
                        AppendHex8(sb, GetTraceAddress(ee, cache, rowIndex));
                        sb.AppendLine(" ~");
                    }
                }
                previousTraceIndex = rowIndex;

                StringBuilder leftBuilder = _traceOpBuilder ??= new StringBuilder(128);
                leftBuilder.Clear();
                AppendTraceOp(leftBuilder, ee, cache, rowIndex);
                int leftLength = leftBuilder.Length;
                bool emittedOnRight = jittedSet.Contains(rowIndex) || (shape != null && shape.IsInlineReturnJump(rowIndex));
                bool verticalTarget = showVerticalTrace && rowIndex == shape.VerticalTargetIndex;
                bool verticalBody = showVerticalTrace && rowIndex > shape.VerticalTargetIndex && rowIndex < shape.VerticalBranchIndex;
                bool verticalBranch = showVerticalTrace && rowIndex == shape.VerticalBranchIndex;

                sb.Append("    ");
                AppendBuilder(sb, leftBuilder);
                AppendPadding(sb, leftWidth - leftLength);
                sb.Append("    ");
                if (verticalTarget) sb.Append(" _> ");
                else if (verticalBody) sb.Append("|   ");
                else if (verticalBranch) sb.Append("---");
                else AppendPadding(sb, gutterWidth);

                if (emittedOnRight)
                {
                    if (inlineDepth > 0) sb.Append('>', inlineDepth);
                    AppendBuilder(sb, leftBuilder);
                    AppendTraceBranchTargetSuffix(sb, ee, cache, rowIndex);
                }

                if (verticalBranch)
                {
                    sb.Append(" ~~~~ Branched Up To [");
                    AppendHex8(sb, GetTraceAddress(ee, cache, shape.VerticalTargetIndex));
                    sb.Append(']');
                }

                if (shape != null && rowIndex == shape.StopIndex && shape.StopReason != X86StopReason.None && StopReasonHasInstructionRow(shape.StopReason))
                    sb.Append(" ~~~~ Scan Stop: ").Append(StopReasonText(shape.StopReason));

                sb.AppendLine();
            }

            if (shape != null && shape.StopIndex >= 0 && shape.StopReason != X86StopReason.None && !StopReasonHasInstructionRow(shape.StopReason))
            {
                sb.Append("                                    ~ Scan Stop: ");
                sb.Append(StopReasonText(shape.StopReason));
                if ((uint)shape.StopIndex < (uint)cache.Count)
                {
                    sb.Append(" [");
                    AppendHex8(sb, GetTraceAddress(ee, cache, shape.StopIndex));
                    sb.Append("]");
                }
                sb.AppendLine(" ~");
            }

            if (shape != null && shape.OwnedIndices != null && shape.OwnedIndices.Length != 0)
            {
                int mipsCount = nativeMipsCount > 0 ? nativeMipsCount : shape.OwnedIndices.Length;
                sb.Append("Emitted MIPS Instructions: ").Append(mipsCount).AppendLine(" R5900 Instructions");
                sb.Append("Emitted Block Size: ").Append(emittedX86InstructionCount).AppendLine(" x86 Instructions");
                if (emittedCodeBytes > 0)
                    sb.Append("Emitted Native Bytes: ").Append(emittedCodeBytes).AppendLine(" bytes");
                double ratio = mipsCount > 0 ? (double)emittedX86InstructionCount / mipsCount : 0.0;
                sb.Append("        Efficiency (x86:MIPS): "); AppendFixed2(sb, ratio); sb.Append(":1");
                if (emittedX86InstructionCount > 0)
                {
                    sb.Append(' ');
                    AppendUpdatedTraceStats(sb, mipsCount, emittedX86InstructionCount);
                }
                sb.AppendLine();
                IndexBuffer ordered = shape.OrderedIndices != null && shape.OrderedIndices.Length != 0
                    ? shape.OrderedIndices
                    : shape.OwnedIndices;
                sb.Append("Block Start: "); AppendHex8(sb, GetTraceAddress(ee, cache, ordered[0])); sb.AppendLine();
                sb.Append("Block End: "); AppendHex8(sb, GetTraceAddress(ee, cache, ordered[ordered.Length - 1])); sb.AppendLine();
            }
            sb.AppendLine();

            WriteTrace(sb);
        }

        private static void ResetTraceStats()
        {
            _traceBestMips = 0;
            _traceBestNative = 0;
            _traceWorstMips = 0;
            _traceWorstNative = 0;
            _traceTotalMips = 0;
            _traceTotalNative = 0;
            _traceCompiledBlocks = 0;
        }

        private static void AppendUpdatedTraceStats(StringBuilder sb, int mipsCount, int nativeCount)
        {
            if (mipsCount <= 0 || nativeCount <= 0)
            {
                sb.Append("{Best 0.00:1}, {Worst 0.00:1}, {Average 0.00:1}");
                return;
            }

            if (_traceCompiledBlocks == 0 || IsBetterRatio(nativeCount, mipsCount, _traceBestNative, _traceBestMips))
            {
                _traceBestMips = mipsCount;
                _traceBestNative = nativeCount;
            }
            if (_traceCompiledBlocks == 0 || IsBetterRatio(_traceWorstNative, _traceWorstMips, nativeCount, mipsCount))
            {
                _traceWorstMips = mipsCount;
                _traceWorstNative = nativeCount;
            }

            _traceTotalMips += mipsCount;
            _traceTotalNative += nativeCount;
            _traceCompiledBlocks++;

            sb.Append("{Best "); AppendExactRatio(sb, _traceBestNative, _traceBestMips);
            sb.Append("}, {Worst "); AppendExactRatio(sb, _traceWorstNative, _traceWorstMips);
            sb.Append("}, {Average "); AppendExactRatio(sb, _traceTotalNative, _traceTotalMips);
            sb.Append('}');
        }

        private static bool IsBetterRatio(long nativeA, long mipsA, long nativeB, long mipsB)
        {
            if (mipsA <= 0)
                return false;
            if (mipsB <= 0)
                return true;

            return nativeA * mipsB < nativeB * mipsA;
        }

        private static void AppendExactRatio(StringBuilder sb, long nativeCount, long mipsCount)
        {
            double ratio = mipsCount > 0 ? (double)nativeCount / mipsCount : 0.0;
            AppendFixed2(sb, ratio);
            sb.Append(":1");
        }

        private static int TraceEventIndex(int encoded)
        {
            return encoded & 0x00FFFFFF;
        }

        private static int TraceEventDepth(int encoded)
        {
            return (encoded >> 24) & 0x7F;
        }

        private static readonly string[] StopReasonTexts =
        {
            string.Empty,
            "decode failed",
            "cannot jit",
            "delay slot cannot jit",
            "not retained",
            "branch targets delay slot",
            "path join",
            "terminal branch",
            "terminal jal",
            "terminal jump",
            "terminal register jump",
            "terminal system",
            "cache end",
            "scan limit",
            "control flow",
            "not emitted"
        };

        private static readonly bool[] StopReasonInstructionRows =
        {
            false,
            true, true, true, true, true, true,
            true, true, true, true, true,
            false, false, false, false
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool StopReasonHasInstructionRow(X86StopReason reason)
        {
            int index = (int)reason;
            return (uint)index < (uint)StopReasonInstructionRows.Length && StopReasonInstructionRows[index];
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string StopReasonText(X86StopReason reason)
        {
            int index = (int)reason;
            return (uint)index < (uint)StopReasonTexts.Length ? StopReasonTexts[index] : string.Empty;
        }


        private static void WriteTrace(string text)
        {
            if (string.IsNullOrEmpty(text))
                return;

            string path = string.IsNullOrWhiteSpace(TraceLogPath)
                ? Path.Combine("dumps", "JITx86_blockJit_trace.txt")
                : TraceLogPath;

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            lock (_traceWriteLock)
            {
                using FileStream stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete, 65536, FileOptions.SequentialScan);
                using StreamWriter writer = new StreamWriter(stream);
                writer.Write(text);
            }
        }

        private static void WriteTrace(StringBuilder text)
        {
            if (text == null || text.Length == 0)
                return;

            string path = string.IsNullOrWhiteSpace(TraceLogPath)
                ? Path.Combine("dumps", "JITx86_blockJit_trace.txt")
                : TraceLogPath;

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            // Do not retain an open handle to the trace file. This keeps the log freely
            // appendable/editable by external tools while the emulator is running.
            lock (_traceWriteLock)
            {
                using FileStream stream = new FileStream(
                    path,
                    FileMode.Append,
                    FileAccess.Write,
                    FileShare.ReadWrite | FileShare.Delete,
                    65536,
                    FileOptions.SequentialScan);
                using StreamWriter writer = new StreamWriter(stream);
                foreach (ReadOnlyMemory<char> chunk in text.GetChunks())
                    writer.Write(chunk.Span);
            }
        }

        [ThreadStatic]
        private static Dictionary<uint, string> _traceDisassemblyCache;

        private static void AppendTraceOp(StringBuilder sb, global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            if ((uint)index >= (uint)cache.Count)
                return;

			R5900.ICacheEntry op = cache[index];
            uint addr = GetTraceAddress(ee, cache, index);
            uint raw = (ee != null && ee.execRAM != null && (uint)index < (uint)RAM.Words(ee.execRAM))
                ? ee.execRAM[index]
                : GetTraceRaw(op);

            AppendHex8(sb, addr);
            sb.Append(' ');
            AppendHex8(sb, raw);
            sb.Append(' ');
            AppendTraceDecoded(sb, ee, raw, op);
        }

        private static void AppendBuilder(StringBuilder destination, StringBuilder source)
        {
            foreach (ReadOnlyMemory<char> chunk in source.GetChunks())
                destination.Append(chunk.Span);
        }

        private static uint GetTraceAddress(global::PX86.PS2Emulator.EE.EE ee, DecodedOps cache, int index)
        {
            if (ee != null)
                return unchecked((uint)ee.runState->BaseAddress | ((uint)index << 2));

            return unchecked((uint)((uint)index << 2));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static uint GetTraceRaw(R5900.ICacheEntry op) => op.u32;

        private static string GetCachedTraceDisassembly(global::PX86.PS2Emulator.EE.EE ee, uint raw)
        {
            Dictionary<uint, string> cache = _traceDisassemblyCache;
            if (cache == null)
            {
                cache = new Dictionary<uint, string>(512);
                _traceDisassemblyCache = cache;
            }
            else if (cache.TryGetValue(raw, out string cached))
            {
                return cached;
            }

            string decoded = R5900.Disassemble(raw);
            if (cache.Count >= 4096)
                cache.Clear();
            cache[raw] = decoded ?? string.Empty;
            return decoded;
        }

        private static void AppendTraceDecoded(StringBuilder sb, global::PX86.PS2Emulator.EE.EE ee, uint raw, R5900.ICacheEntry op)
        {
            if (op.Index == -2)
            {
                sb.Append("~MACRO: ");
                if (ee != null && ee.VectorUnit0 != null &&
                    (uint)op.MacroIndex < (uint)MacroAsm.Instructions.Length)
                {
                    string macroText = MacroAsm.Instructions[op.MacroIndex].Instruction;
                    if (!string.IsNullOrWhiteSpace(macroText))
                    {
                        sb.Append(macroText);
                        return;
                    }
                }

                sb.Append('#');
                sb.Append(op.MacroIndex);
                return;
            }

            if (ee != null)
            {
                string dis = GetCachedTraceDisassembly(ee, raw);
                if (!string.IsNullOrWhiteSpace(dis))
                    sb.Append(dis);
            }
        }

        private static void AddOwner(JitICacheEntry* cache, int index, int head)
        {
            int* owners = cache[index].blockOwners;
            int capacity = OwnerStore.Capacity(owners);
            int count = cache[index].ownerCount;
            if (count < 0) count = 0;
            if (count > capacity) count = capacity;

            int dst = 0;
            bool alreadyPresent = false;
            if (owners != null)
            {
                for (int i = 0; i < count; i++)
                {
                    int owner = owners[i];
                    // Prune first, with the same validity test as PruneStaleOwners: drop
                    // -1/negative slots and any owner that is no longer a live compiled
                    // block head. Only then is this head appended.
                    if (owner < 0)
                        continue;
                    if ((uint)owner >= (uint)global::PX86.PS2Emulator.EE.EE.Entries(cache) ||
                        !cache[owner].cacheValid ||
                        !cache[owner].isBlockHead ||
                        !cache[owner].isBlockJit)
                    {
                        if (owner != head)
                            continue;
                    }
                    if (owner == head)
                        alreadyPresent = true;
                    owners[dst++] = owner;
                }
            }

            if (alreadyPresent)
            {
                cache[index].ownerCount = dst;
                return;
            }

            // The list is reused for as long as it has room; only a full one moves to the next
            // size class (its old block is free for the next list of that size).
            if (owners == null || dst == capacity)
            {
                int* next = EeOwners.Allocate(capacity == 0 ? 4 : capacity * 2);
                for (int i = 0; i < dst; i++)
                    next[i] = owners[i];
                EeOwners.Free(owners);
                owners = next;
                cache[index].blockOwners = owners;
            }

            owners[dst++] = head;
            cache[index].ownerCount = dst;
        }


        /// <summary>
        /// Stopped EE reset, after all cache entries were cleared. Reset the owner-list
        /// and compiled-block pools for reuse; retain their storage and the cache pins.
        /// </summary>
        public static void ReleaseResetState()
        {
            // Every cache was cleared: no owner list is reachable any more.
            EeOwners.ReleaseAll();
            JITx86ExecutableMemory.ReleaseGroup(JITx86ExecutableMemory.PoolGroupEe);
        }

    }
}
