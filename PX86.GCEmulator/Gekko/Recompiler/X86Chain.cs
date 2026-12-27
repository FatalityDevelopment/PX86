using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    // The Gekko CPU directly owns and calls the native x86-64 chain entry.
    // Compiler/memory callbacks never execute guest instructions.
    public static unsafe partial class JITx86_Gekko
    {
        // Offsets are calculated from the actual unmanaged CPU RuntimeState layout.
        // Marshal.OffsetOf is not used here: Win32 marshaling expands C# bools.
        private static (int PC, int Error, int SliceStart, int SliceEnd,
            int ReadMap, int WriteMap, int MapTag, int MapAccessTag, int WriteEpoch, int PageStamps,
            int BlockInstructions, int MultipleAddress, int TemporaryValue,
            int StringIndex, int StringCount, int StringValue, int QuantScale,
            int QuantType, int QuantWidth, int QuantWord, int BaseAddress,
            int GlobalIndex, int MappingValid, int JitInstructionCache,
            int JitVirtualBase, int JitInstructionCount, int CodePage,
            int CodePhysicalPage, int CodeBackingIndex, int CodeStale,
            int ActiveCodeHead, int ActiveCodeEntry, int ActiveCodeInvalidated, int InvalidateSavedMap,
            int InvalidateSavedOffset, int InvalidateSavedR8,
            int InterruptPending, int DecrementerPending, int Cycles,
            int TimeBase, int TimeBasePhase, int PollingMode, int WasPolling,
            int LastPollPC, int LastPollValue, int LastPollValid, int ColdPC, int ColdRetired, int ColdContinuation) GetOffsets()
        {
            Gekko.RuntimeState state = default;
            Gekko.RuntimeState* p = &state;
            byte* root = (byte*)p;
            return (
                (int)((byte*)&p->PC - root), (int)((byte*)&p->Error - root),
                (int)((byte*)&p->SliceStart - root), (int)((byte*)&p->SliceEnd - root),
                (int)((byte*)&p->ReadMap - root), (int)((byte*)&p->WriteMap - root),
                (int)((byte*)&p->MapTag - root), (int)((byte*)&p->MapAccessTag - root),
                (int)((byte*)&p->WriteEpoch - root),
                (int)((byte*)&p->PageStamps - root), (int)((byte*)&p->BlockInstructions - root),
                (int)((byte*)&p->MultipleAddress - root), (int)((byte*)&p->TemporaryValue - root),
                (int)((byte*)&p->StringIndex - root), (int)((byte*)&p->StringCount - root),
                (int)((byte*)&p->StringValue - root), (int)((byte*)&p->QuantScale - root),
                (int)((byte*)&p->QuantType - root), (int)((byte*)&p->QuantWidth - root),
                (int)((byte*)&p->QuantWord - root), (int)((byte*)&p->BaseAddress - root),
                (int)((byte*)&p->GlobalIndex - root), (int)((byte*)&p->MappingValid - root),
                (int)((byte*)&p->JitInstructionCache - root),
                (int)((byte*)&p->JitVirtualBase - root),
                (int)((byte*)&p->JitInstructionCount - root),
                (int)((byte*)&p->CodePage - root),
                (int)((byte*)&p->CodePhysicalPage - root), (int)((byte*)&p->CodeBackingIndex - root),
                (int)((byte*)&p->CodeStale - root),
                (int)((byte*)&p->ActiveCodeHead - root), (int)((byte*)&p->ActiveCodeEntry - root),
                (int)((byte*)&p->ActiveCodeInvalidated - root),
                (int)((byte*)&p->InvalidateSavedMap - root), (int)((byte*)&p->InvalidateSavedOffset - root),
                (int)((byte*)&p->InvalidateSavedR8 - root),
                (int)((byte*)&p->JitInterruptPending - root),
                (int)((byte*)&p->DecrementerPending - root), (int)((byte*)&p->Cycles - root),
                (int)((byte*)&p->TimeBase - root), (int)((byte*)&p->TimeBasePhase - root),
                (int)((byte*)&p->PollingMode - root), (int)((byte*)&p->WasPolling - root),
                (int)((byte*)&p->LastPollPC - root), (int)((byte*)&p->LastPollValue - root),
                (int)((byte*)&p->LastPollValid - root), (int)((byte*)&p->ColdPC - root), (int)((byte*)&p->ColdRetired - root),
                (int)((byte*)&p->ColdContinuation - root));
        }

        internal static readonly (int PC, int Error, int SliceStart, int SliceEnd,
            int ReadMap, int WriteMap, int MapTag, int MapAccessTag, int WriteEpoch, int PageStamps,
            int BlockInstructions, int MultipleAddress, int TemporaryValue,
            int StringIndex, int StringCount, int StringValue, int QuantScale,
            int QuantType, int QuantWidth, int QuantWord, int BaseAddress,
            int GlobalIndex, int MappingValid, int JitInstructionCache,
            int JitVirtualBase, int JitInstructionCount, int CodePage,
            int CodePhysicalPage, int CodeBackingIndex, int CodeStale,
            int ActiveCodeHead, int ActiveCodeEntry, int ActiveCodeInvalidated, int InvalidateSavedMap,
            int InvalidateSavedOffset, int InvalidateSavedR8,
            int InterruptPending, int DecrementerPending, int Cycles,
            int TimeBase, int TimeBasePhase, int PollingMode, int WasPolling,
            int LastPollPC, int LastPollValue, int LastPollValid, int ColdPC, int ColdRetired, int ColdContinuation) Layout = GetOffsets();

        internal static readonly int PCOffset = Layout.PC, ErrorOffset = Layout.Error,
            SliceStartOffset = Layout.SliceStart, SliceEndOffset = Layout.SliceEnd,
            ReadMapOffset = Layout.ReadMap, WriteMapOffset = Layout.WriteMap,
            MapTagOffset = Layout.MapTag, MapAccessTagOffset = Layout.MapAccessTag,
            WriteEpochOffset = Layout.WriteEpoch,
            PageStampsOffset = Layout.PageStamps, BlockInstructionsOffset = Layout.BlockInstructions,
            MultipleAddressOffset = Layout.MultipleAddress, TemporaryValueOffset = Layout.TemporaryValue,
            StringIndexOffset = Layout.StringIndex, StringCountOffset = Layout.StringCount,
            StringValueOffset = Layout.StringValue, QuantScaleOffset = Layout.QuantScale,
            QuantTypeOffset = Layout.QuantType, QuantWidthOffset = Layout.QuantWidth,
            QuantWordOffset = Layout.QuantWord;
        internal static readonly int CodeStaleOffset = Layout.CodeStale,
            CodePhysicalPageOffset = Layout.CodePhysicalPage,
            CodeBackingIndexOffset = Layout.CodeBackingIndex;
        internal static readonly int CodePageOffset = Layout.CodePage;
        internal static readonly int JitInstructionCacheOffset = Layout.JitInstructionCache;
        internal static readonly int JitVirtualBaseOffset = Layout.JitVirtualBase;
        internal static readonly int JitInstructionCountOffset = Layout.JitInstructionCount;


        // The native entry is owned by Gekko.RunX86Chain. Compiled heads are
        // the CPU's physically indexed, pinned ICache slots. No host hash table,
        // managed block dispatch, or per-op interpreter execution exists.
        private static Gekko? owner;
        private static nint chainEntry;
        internal static nint ChainLinkPtr;
        internal static GCHandle stampPin;
        private static GCHandle fifoGatherPin, fifoCountPin, fifoMetricsPin;
        internal static nint FifoGatherPointer, FifoCountPointer, FifoMetricsPointer;
        // Pinned MAIN_RAM and HW_REGS (TLB backings 0 and 2) for the native burst commit.
        internal static nint MainRamPointer, HwRegsPointer;
        // Just like the EE/IOP code pool, retired native code is kept alive
        // until CPU reset/stop. Overwriting a head never frees an executable
        // pointer which the native chain could still be executing.
        private static readonly List<NativeBlock> codePool = new();
        // Compiled assumptions guarded once per section (see EmitCompileModeGuard).
        internal const int ModeFpTraps = 1, ModePse = 2, ModeSo = 3;
        // Not an assumption: an entry stub's count ran out (X86EntryStubs.cs).
        internal const int ModePromote = 4;
        // Nor this: the head of a known idle loop (X86IdleLoops.cs).
        internal const int ModeIdle = 5;
        // XER.SO is assumed clear by blocks without an XER write: their compares
        // and record forms omit it, guarded once at the block head. A set SO
        // switches to the dynamic form for good (flush + recompile).
        internal static bool SoAssumedClear = true;
        // The FPSCR enable bits the code checks for: an operation is followed by a trap
        // check only when it can raise one of them. With FEX itself in the mask (a trap was
        // already pending) every operation is.
        internal const uint FpTrapPending = 0x40000000u, FpTrapEnables = 0xF8u;
        internal static uint FpTrapMask;
        internal static bool FpCompareTraps => (FpTrapMask & (FpTrapPending | 0x80u)) != 0;
        internal static bool PseAssumed = true;

        // Called from a compiled guard: the assumption failed. Recompile all
        // code under the new assumption; the guard then exits to the link
        // without touching the (now unpublished) block again.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void SwitchCompileMode(int mode)
        {
            if (mode == ModePromote) { PromoteStub(); return; }
            if (mode == ModeIdle) { SkipIdleTurns(); return; }
            if (mode == ModeFpTraps) FpTrapMask |= owner!.GPr[1202].u32 & (FpTrapPending | FpTrapEnables);
            else if (mode == ModePse) PseAssumed = !PseAssumed;
            else if (mode == ModeSo) SoAssumedClear = false;
            FlushCodeCache(owner!);
            owner!.runState->CodeValid = false;
        }

        // Direct-link exit cells: the top of the code arena, data only (never
        // executed, so filling one never writes a page holding code). One per
        // direct exit site (linked entry, PC), recycled with the arena.
        private const int LinkCellCount = 1 << 20, LinkCellBytes = 16;
        private const int CodeArenaSize = ExecutableArenaSize - LinkCellCount * LinkCellBytes;
        private static nint linkCells;
        private static int linkCellsUsed;
        // The head ChainRecompile compiles and its instruction page's select.
        private static X64Emitter.LinkInfo compileLink;
        // Neither value can be a translated entry's flags (bit 1 is never set in them).
        internal const uint CodeTagNone = 0xFFFFFFFF, CodeTagPhysical = 0xFFFFFFFE;

        // The first cells: where any LR/CTR branch goes when its own cell holds
        // another target, indexed by the target's PC. A branch jumps through
        // them from any page, so they are filled with far entries only.
        internal const int IndirectCells = 8192;
        internal static nint IndirectTable;
        // The page selection records of the compiled blocks, two cells each.
        private static readonly Dictionary<(uint Page, bool Translated, uint VirtualBase, uint PhysicalPage, int Backing), nint> pageSelections = new();
        private static bool PrepareCells()
        {
            if (linkCellsUsed != 0) return true;
            if (!CommitLinks(IndirectCells)) return false;
            for (int i = 0; i < IndirectCells; i++) ResetCell(linkCells + (nint)i * LinkCellBytes, far: true);
            linkCellsUsed = IndirectCells;
            return true;
        }
        // An empty cell goes to the resolve link; +12 is where a target's linked
        // entry lies from its head entry.
        private static void ResetCell(nint cell, bool far)
        {
            *(nint*)cell = SlowHandlers[X64Emitter.HandlerChainResolve];
            *(uint*)(cell + 8) = 0;
            *(int*)(cell + 12) = -(far ? X64Emitter.LinkedEntryBytes + X64Emitter.FarEntryBytes : X64Emitter.LinkedEntryBytes);
        }
        private static nint PageSelection(in X64Emitter.LinkInfo link)
        {
            if (!PrepareCells()) return 0;
            var key = (link.Page, link.Translated, link.VirtualBase, link.PhysicalPage, link.Backing);
            if (pageSelections.TryGetValue(key, out nint record)) return record;
            if (!CommitLinks(2)) return 0;
            record = linkCells + (nint)linkCellsUsed * LinkCellBytes;
            linkCellsUsed += 2;
            *(nint*)record = link.Cache;
            *(uint*)(record + 8) = link.VirtualBase;
            *(uint*)(record + 12) = link.Count;
            *(uint*)(record + 16) = link.Page;
            *(uint*)(record + 20) = link.PhysicalPage;
            *(int*)(record + 24) = link.Backing;
            *(uint*)(record + 28) = CodeTagNone;
            pageSelections.Add(key, record);
            return record;
        }
        // A block that is no longer its head's code: its near entry (a far one
        // runs into it) goes to the resolve link.
        private static void RetireEntry(nint entry)
        {
            nint near = entry - X64Emitter.LinkedEntryBytes;
            *(byte*)near = 0xe9;
            *(int*)(near + 1) = checked((int)(SlowHandlers[X64Emitter.HandlerChainResolve] - (near + 5)));
        }
        // Every place a head's native entry is cleared or replaced.
        internal static void UnlinkEntry(nint entry)
        {
            if (entry == 0) return;
            RetireEntry(entry);
            DropBlockStubs(entry);
        }
        // An instruction page translation was dropped: every selection record is checked again.
        internal static void RecheckPageSelections()
        {
            foreach (nint record in pageSelections.Values) *(uint*)(record + 28) = CodeTagNone;
        }
        internal static readonly nint[] SlowHandlers = new nint[2 * X64Emitter.HandlerCount];
        // Quantization constants (16-byte pairs) in the shared handler code.
        internal static nint QuantConstants;
        private static int executableArenaBase;
        internal static readonly uint[] BackingCounts = GC.AllocateArray<uint>(5, pinned: true);
        internal static nint PhysicalMapPointer, InstructionMapPointer;
        internal static nint BackingCountsPointer { get { fixed (uint* p = BackingCounts) return (nint)p; } }

        private static void ClearNativeEntries(Gekko cpu)
        {
            cpu.ClearInstructionCaches();
            cpu.runState->CodeValid = false;
            cpu.runState->ActiveCodeHead = 0;
            cpu.runState->ActiveCodeEntry = 0;
            cpu.runState->ActiveCodeInvalidated = false;
            ClearCodeOwners();
            cpu.runState->PollingMode = false;
            cpu.runState->WasPolling = false;
            cpu.runState->LastPollValid = false;
        }

        // Host-only RuntimeState fields the compiled code depends on. Reset and
        // save-state loads rebuild RuntimeState from zero/architectural state,
        // so they are re-established there as well as at chain creation.
        internal static void PrepareRuntimeState(Gekko cpu)
        {
            cpu.runState->ReservedStoreMap = (nint)TLB.ReservedStoreTable;
            cpu.runState->GprBank = (nint)cpu.GPr;
            cpu.runState->CrFieldBits[0] = 8;
            cpu.runState->CrFieldBits[1] = 4;
            cpu.runState->CrFieldBits[2] = 2;
            cpu.runState->PublishStoreMap();
        }

        public static int InitializeX86Chain(Gekko cpu)
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                cpu.LastError = "Gekko native chain requires Windows x86-64.";
                return Gekko.HardwareUnavailable;
            }
            if (owner == cpu && chainEntry != 0)
            {
                cpu.RunX86Chain = (delegate* unmanaged<long, long>)chainEntry;
                return 0;
            }
            DisposeChain();
            owner = cpu;
            // One page-indexed map of invalid entries (demand-zero pages).
            PrepareRuntimeState(cpu);
            ResetTraceStats();
            stampPin = GCHandle.Alloc(RAM.GX_RAM_PAGE_STAMP, GCHandleType.Pinned);
            fifoGatherPin = GCHandle.Alloc(RAM.GX_WRITE_GATHER, GCHandleType.Pinned);
            fifoCountPin = GCHandle.Alloc(RAM.GX_FIFO_GATHER_COUNT, GCHandleType.Pinned);
            fifoMetricsPin = GCHandle.Alloc(RAM.GX_FIFO_NATIVE_COUNTS, GCHandleType.Pinned);
            FifoGatherPointer = fifoGatherPin.AddrOfPinnedObject();
            FifoCountPointer = fifoCountPin.AddrOfPinnedObject();
            FifoMetricsPointer = fifoMetricsPin.AddrOfPinnedObject();
            MainRamPointer = (nint)cpu.tlb.tableHandles[0].backing32;
            HwRegsPointer = (nint)cpu.tlb.tableHandles[2].backing32;
            InitializeCodeOwners(cpu);
            executableArena = VirtualAlloc(0, (nuint)ExecutableArenaSize, ReserveOnly, PageNoAccess);
            executableArenaBase = 0;
            executableArenaUsed = coldArenaUsed = 0;
            executableArenaCommitted = coldArenaCommitted = linkCellsCommitted = 0;
            executableArenaFull = false;
            // The first step holds the chain and the shared handlers.
            if (executableArena == 0 || !CommitArena(0, ref executableArenaCommitted, 1, CodeCommitStep))
            {
                cpu.LastError = "Gekko native code arena allocation failed.";
                DisposeChain();
                return Gekko.HardwareUnavailable;
            }
            // Per-backing instruction-word pointers and lengths for the native
            // page select (the same values ChainSelect derives per call).
            for (int backing = 0; backing < BackingCounts.Length; backing++)
            {
                var handle = cpu.tlb.tableHandles[backing];
                BackingCounts[backing] = handle.words;
            }
            PhysicalMapPointer = (nint)cpu.tlb.JitPhysicalMap;
            InstructionMapPointer = (nint)cpu.tlb.JitInstructionMap;
            // The chain (with its unwind registration) and the shared handlers
            // occupy the start of the code arena, so every block reaches the
            // link and the handlers with rel32 jumps; they survive flushes.
            byte[] chainCode = new X64Emitter().EmitRunX86Chain(cpu, out int linkOffset, out int resolveOffset);
            int chainBytes = PlaceChainInArena(chainCode);
            if (chainBytes == 0)
            {
                cpu.LastError = "Gekko native chain allocation failed.";
                DisposeChain();
                return Gekko.HardwareUnavailable;
            }
            chainEntry = executableArena;
            ChainLinkPtr = chainEntry + linkOffset;
            nint handlerBase = executableArena + ((chainBytes + 63) & ~63);
            X64Emitter handlers = new();
            int[] handlerOffsets = handlers.EmitSlowHandlers();
            byte[] handlerCode = handlers.Code.ToArray();
            Marshal.Copy(handlerCode, 0, handlerBase, handlerCode.Length);
            for (int i = 0; i < handlerOffsets.Length; i++) SlowHandlers[i] = handlerBase + handlerOffsets[i];
            QuantConstants = handlerBase + handlers.QuantTableOffset;
            SlowHandlers[X64Emitter.HandlerChainLink] = SlowHandlers[X64Emitter.HandlerChainLink + X64Emitter.HandlerCount] = ChainLinkPtr;
            SlowHandlers[X64Emitter.HandlerChainResolve] = SlowHandlers[X64Emitter.HandlerChainResolve + X64Emitter.HandlerCount] =
                chainEntry + resolveOffset;
            linkCells = executableArena + CodeArenaSize;
            IndirectTable = linkCells;
            linkCellsUsed = 0;
            pageSelections.Clear();
            foreach (var jump in handlers.HandlerJumps)
                *(int*)(handlerBase + jump.At) = checked((int)(ChainLinkPtr - (handlerBase + jump.At + 4)));
            executableArenaBase = (int)(handlerBase - executableArena) + ((handlerCode.Length + 63) & ~63);
            executableArenaUsed = executableArenaBase;
            cpu.RunX86Chain = (delegate* unmanaged<long, long>)chainEntry;
            return 0;
        }

        // The chain at the arena start: code, its unwind info and RUNTIME_FUNCTION.
        private static nint arenaFunctionTable;
        private static int PlaceChainInArena(byte[] bytes)
        {
            byte[] unwind = { 1, 16, 9, 0, 16, 0x42, 12, 0x70, 11, 0x60,
                              10, 0x50, 9, 0xF0, 7, 0xE0, 5, 0xD0, 3, 0xC0,
                              1, 0x30, 0, 0 };
            int unwindOffset = (bytes.Length + 3) & ~3;
            int functionOffset = unwindOffset + unwind.Length;
            Marshal.Copy(bytes, 0, executableArena, bytes.Length);
            Marshal.Copy(unwind, 0, executableArena + unwindOffset, unwind.Length);
            uint* function = (uint*)(executableArena + functionOffset);
            function[0] = 0;
            function[1] = (uint)bytes.Length;
            function[2] = (uint)unwindOffset;
            if (RtlAddFunctionTable(executableArena + functionOffset, 1, (ulong)(nuint)executableArena) == 0) return 0;
            arenaFunctionTable = executableArena + functionOffset;
            return functionOffset + 12;
        }

        private static nint AllocateCode(byte[] bytes, bool nativeChain = false)
        {
            // Blocks are JMP targets inside the single native chain frame.
            // Standalone register tests retain the original RBX/R12 frame;
            // the production chain additionally saves R13/R14/R15/RBP/RSI,
            // which hold map pointers/tag and RAM page-stamp pointer/epoch.
            // RtlAddFunctionTable must describe the EXACT prologue actually
            // emitted; otherwise unwinding through a native MMU callback fails.
            // RDI holds the Gekko cycle counter across native links.
            const int runtimeFunctionSize = 12;
            byte[] unwind = nativeChain
                ? new byte[] { 1, 16, 9, 0, 16, 0x42, 12, 0x70, 11, 0x60,
                               10, 0x50, 9, 0xF0, 7, 0xE0, 5, 0xD0, 3, 0xC0,
                               1, 0x30, 0, 0 }
                : new byte[] { 1, 7, 3, 0, 7, 0x42, 3, 0xC0, 1, 0x30, 0, 0 };
            int unwindOffset = (bytes.Length + 3) & ~3;
            int functionOffset = unwindOffset + unwind.Length;
            int allocationSize = checked(functionOffset + runtimeFunctionSize);
            nint mem = VirtualAlloc(0, (nuint)allocationSize, CommitReserve, PageReadWrite);
            if (mem == 0) return 0;
            Marshal.Copy(bytes, 0, mem, bytes.Length);
            Marshal.Copy(unwind, 0, mem + unwindOffset, unwind.Length);
            uint* function = (uint*)(mem + functionOffset);
            function[0] = 0;
            function[1] = (uint)bytes.Length;
            function[2] = (uint)unwindOffset;
            if (!VirtualProtect(mem, (nuint)allocationSize, PageExecuteRead, out _) ||
                RtlAddFunctionTable(mem + functionOffset, 1, (ulong)(nuint)mem) == 0)
            {
                VirtualFree(mem, 0, Release);
                return 0;
            }
            unwindTables.Add(mem, mem + functionOffset);
            return mem;
        }

        // EE-style append-only executable slabs. Gekko publishes native code
        // into its CPU-owned physical cache heads; the code is immutable until
        // the CPU is stopped/reset. The slab is executable for its lifetime,
        // just as the EE JIT executable arena is, avoiding thousands of per-block
        // VirtualAlloc/VirtualProtect calls and 64 KiB reservation granularity.
        // Blocks are JMP targets inside RunX86Chain's frame, not separate unwind
        // frames: only that chain owns registered Windows unwind information.
        private static nint AllocateBlockCode(ReadOnlySpan<byte> bytes)
        {
            nint entry = AllocateCode(bytes.Length, false);
            if (entry != 0) bytes.CopyTo(new Span<byte>((void*)entry, bytes.Length));
            return entry;
        }
        // Rare paths fill the second half: the code that runs stays together.
        private const int ColdArenaStart = CodeArenaSize / 2 & ~(CodeCommitStep - 1);
        private static nint AllocateCode(int bytes, bool cold)
        {
            if (executableArena == 0) return 0;
            int start = cold ? ColdArenaStart : 0, size = cold ? CodeArenaSize - ColdArenaStart : ColdArenaStart;
            ref int used = ref cold ? ref coldArenaUsed : ref executableArenaUsed;
            ref int committed = ref cold ? ref coldArenaCommitted : ref executableArenaCommitted;
            int alignment = cold ? 16 : ExecutableAlignment;
            int aligned = (bytes + alignment - 1) & ~(alignment - 1);
            if (aligned > size - used || !CommitArena(start, ref committed, used + aligned, CodeCommitStep))
            {
                executableArenaFull = true;
                return 0;
            }
            nint entry = executableArena + start + used;
            used += aligned;
            return entry;
        }

        // The arena is one reservation; each of its parts (code, rare paths, exit cells) is
        // committed a step at a time as it fills, and stays committed when it is recycled.
        private const int CodeCommitStep = 4 << 20, LinkCommitStep = 256 << 10;
        private static int executableArenaCommitted, coldArenaCommitted, linkCellsCommitted;
        private static bool CommitArena(int start, ref int committed, int needed, int step)
        {
            if (needed <= committed) return true;
            int bytes = (needed - committed + step - 1) & ~(step - 1);
            if (start == ColdArenaStart) bytes = Math.Min(bytes, CodeArenaSize - ColdArenaStart - committed);
            if (VirtualAlloc(executableArena + start + committed, (nuint)bytes, CommitOnly, PageExecuteReadWrite) == 0) return false;
            committed += bytes;
            return true;
        }
        // Room for one more block (or stub) with this many exit cells.
        private static bool CommitLinks(int cells) =>
            cells <= LinkCellCount - linkCellsUsed &&
            CommitArena(CodeArenaSize, ref linkCellsCommitted, (linkCellsUsed + cells) * LinkCellBytes, LinkCommitStep);

        // Reset/stop and full-arena flush: every head was already cleared.
        private static void ReleaseExecutableSlabs()
        {
            linkCellsUsed = 0;
            pageSelections.Clear();
            executableArenaUsed = executableArenaBase;
            coldArenaUsed = 0;
            executableArenaFull = false;
        }

        // Called only from ChainRecompile (dispatcher context). Clears every
        // published head and recycles the arena. Guest-visible state, including
        // the polling observation, is untouched: the code cache is host state.
        private static void FlushCodeCache(Gekko cpu)
        {
            cpu.ClearInstructionCaches();
            cpu.runState->ActiveCodeHead = 0;
            cpu.runState->ActiveCodeEntry = 0;
            cpu.runState->ActiveCodeInvalidated = false;
            ClearCodeOwners();
            for (int i = 0; i < codePool.Count; i++) codePool[i].Dispose();
            codePool.Clear();
            ReleaseExecutableSlabs();
        }

        private static void FreeExecutable(nint address)
        {
            if (address == 0) return;
            if (unwindTables.Remove(address, out nint functionTable))
                RtlDeleteFunctionTable(functionTable);
            VirtualFree(address, 0, Release);
        }

        // Brings TB/DEC up to the committed Cycles (see RuntimeState.TbSyncCycles).
        // Same arithmetic as advancing them at every link: the 12-cycle carry
        // composes, and DEC wraps once across the aggregate.
        private static void SyncTimeBase(Gekko cpu, Gekko.RuntimeState* state)
        {
            ulong elapsed = state->Cycles - state->TbSyncCycles;
            state->TbSyncCycles = state->Cycles;
            ulong total = state->TimeBasePhase + elapsed;
            ulong ticks = total / 12;
            state->TimeBasePhase = (byte)(total % 12);
            if (ticks == 0) return;
            state->TimeBase += ticks;
            uint dec = cpu.SPr[Gekko.DEC];
            if (dec < ticks) state->DecrementerPending = true;
            cpu.SPr[Gekko.DEC] = unchecked(dec - (uint)ticks);
        }
        // After managed code: TB/DEC are current at Cycles; the deadline is the
        // slice end or the DEC wrap, whichever is first.
        private static void PublishTimeDeadline(Gekko cpu, Gekko.RuntimeState* state)
        {
            state->TbSyncCycles = state->Cycles;
            ulong wrap = state->Cycles + 12 * ((ulong)cpu.SPr[Gekko.DEC] + 1) - state->TimeBasePhase;
            state->SliceEnd = Math.Min(state->RealSliceEnd, wrap);
            // A deliverable interrupt ends the path at the next deadline
            // compare (backedge, link, linked entry), where the dispatcher
            // takes it: compiled code tests no interrupt flags itself.
            if ((*cpu.MSR & 0x8000) != 0 && (state->JitInterruptPending || state->DecrementerPending))
                state->SliceEnd = state->Cycles;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void ChainFinish(nint statePointer)
        {
            Gekko.RuntimeState* state = (Gekko.RuntimeState*)statePointer;
            SyncTimeBase(owner!, state);
            state->BlockInstructions = 0;
            // Native chain parking is visible across the synchronous CPU
            // handoff, not lost when the next invocation clears PollingMode.
            state->WasPolling = state->PollingMode;
            state->PollingMode = false;
            if (state->Error > 0) state->LastPollValid = false;
            if (state->Error <= 0) return;
            Gekko cpu = owner!;
            int exception = state->Error;
            state->Error = 0;
            state->BaseAddress = state->PC;
            state->GlobalIndex = 0;
            cpu.ProcessException(exception, state->PC);
            state->PC = unchecked(state->BaseAddress + (state->GlobalIndex << 2));
        }

        // Executed only when native dispatch enters a different/unselected
        // instruction page or when a guest interrupt is pending. Like the
        // VR4300 ChainSelect, this is translation/exception work, not execution
        // of an interpreter opcode and not a managed block runner.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int ChainSelect(nint statePointer)
        {
            Gekko.RuntimeState* state = (Gekko.RuntimeState*)statePointer;
            SyncTimeBase(owner!, state);
            int result = ChainSelectCore(statePointer);
            PublishTimeDeadline(owner!, state);
            return result;
        }
        private static int ChainSelectCore(nint statePointer)
        {
            Gekko.RuntimeState* state = (Gekko.RuntimeState*)statePointer;
            Gekko cpu = owner!;
            if (state->Error < 0) return state->Error;
            if (state->Error > 0)
            {
                int exception = state->Error;
                state->Error = 0;
                state->BaseAddress = state->PC;
                state->GlobalIndex = 0;
                state->WasPolling = state->PollingMode;
                state->PollingMode = false;
                state->LastPollValid = false;
                cpu.ProcessException(exception, state->PC);
                state->PC = unchecked(state->BaseAddress + (state->GlobalIndex << 2));
                state->CodeValid = false;
                return 1;
            }
            if ((*cpu.MSR & 0x8000) != 0 &&
                (cpu.InterruptPending || state->DecrementerPending))
            {
                int exception = cpu.InterruptPending ? Gekko.EXC_External : Gekko.EXC_Decrementer;
                if (!cpu.InterruptPending) state->DecrementerPending = false;
                state->BaseAddress = state->PC;
                state->GlobalIndex = 0;
                state->WasPolling = state->PollingMode;
                state->PollingMode = false;
                state->LastPollValid = false;
                cpu.ProcessException(exception, state->PC);
                state->PC = unchecked(state->BaseAddress + (state->GlobalIndex << 2));
                state->CodeValid = false;
                return 1;
            }
            int translated = cpu.tlb.Translate(state->PC, false, true,
                out TLB.MapEntry mapping, out uint offset);
            if (translated != 0)
            {
                state->BaseAddress = state->PC;
                state->GlobalIndex = 0;
                state->WasPolling = state->PollingMode;
                state->PollingMode = false;
                state->LastPollValid = false;
                cpu.ProcessException(translated, state->PC);
                state->PC = unchecked(state->BaseAddress + (state->GlobalIndex << 2));
                state->CodeValid = false;
                return 1;
            }
            if (mapping.ramType > TLB.RAM_TYPE_CACHED || mapping.mem32 == null ||
                (uint)mapping.backingIndex >= (uint)cpu.tlb.tableHandles.Length)
            {
                cpu.LastError = $"Gekko JIT instruction backing unavailable (-2) at 0x{state->PC:X8}.";
                state->Error = Gekko.HardwareUnavailable;
                return state->Error;
            }
            if ((*cpu.MSR & 0x600) != 0)
            {
                cpu.LastError = $"Gekko JIT trace execution unavailable (-2) at 0x{state->PC:X8}.";
                state->Error = Gekko.HardwareUnavailable;
                return state->Error;
            }
            uint* backing = cpu.tlb.tableHandles[mapping.backingIndex].backing32;
            uint backingWords = cpu.tlb.tableHandles[mapping.backingIndex].words;
            nint cache = (nint)Gekko.RegionJitCache(mapping.backingIndex);
            uint index = offset >> 2;
            if (backing == null || index >= backingWords || cache == 0)
            {
                cpu.LastError = $"Gekko JIT fetch outside instruction cache (-2) at 0x{state->PC:X8}.";
                state->Error = Gekko.HardwareUnavailable;
                return state->Error;
            }
            state->ReadMap = (nint)cpu.tlb.JitReadMap;
            state->WriteMap = (nint)cpu.tlb.JitWriteMap;
            state->PublishStoreMap();
            state->MapTag = cpu.tlb.JitMapTag;
            state->MapAccessTag = state->MapTag | 1u;
            state->WriteEpoch = RAM.GX_RAM_WRITE_EPOCH;
            state->InstructionVersion = cpu.tlb.InstructionVersion;
            state->JitInstructionCache = cache;
            state->JitVirtualBase = mapping.vBase;
            state->JitInstructionCount = backingWords;
            state->CodePage = state->PC >> 12;
            state->CodePhysicalPage = (mapping.pBase + offset) >> 12;
            state->CodeBackingIndex = mapping.backingIndex;
            state->CodeValid = true;
            state->CodeTag = (*cpu.MSR & 0x20) == 0 ? CodeTagPhysical :
                (state->InstructionVersion << 4) | ((*cpu.MSR & 0x4000) != 0 ? 9u : 1u);
            return 0;
        }

        // Called by the native chain only for a missing/stale CPU ICache head.
        // Builds a complete native block and publishes its entry in that head.
        // There is no secondary managed cache, no source-owner hash, and nothing
        // is reclaimed or re-pointed during executing code.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static nint ChainRecompile(nint statePointer)
        {
            Gekko.RuntimeState* state = (Gekko.RuntimeState*)statePointer;
            Gekko cpu = owner!;
            if (state->Error != 0) return 0;
            if (!state->CodeValid)
            {
                cpu.LastError = $"Gekko native compilation entered without a selected instruction page (-2) at 0x{state->PC:X8}.";
                state->Error = Gekko.HardwareUnavailable;
                return 0;
            }
            // A new head needs only its instruction page made visible. Other
            // pending EFB copies remain deferred to GX; compiling unrelated
            // code must not force their readback during the CPU slice. The
            // scanner translates every additional instruction page it visits.
            if (state->CodeBackingIndex == 0)
                Memory.RAM.ResolveGpuWrites(state->CodePhysicalPage << 12, 0x1000);
            uint headIndex = (state->PC - state->JitVirtualBase) >> 2;
            // A word with a breakpoint (no block holds one) runs alone in the interpreter, which
            // performs its breakpoint operation; a pause leaves the chain.
            if (cpu.BreakpointCount != 0 && headIndex < state->JitInstructionCount &&
                cpu.Breakpoints[(Gekko.JitICacheEntry*)state->JitInstructionCache + headIndex - Gekko.JitICache].OpType != 0)
            {
                SyncTimeBase(cpu, state);
                state->BaseAddress = state->PC;
                state->GlobalIndex = 0;
                state->MappingValid = false;
                long ran = cpu.RunX(1);
                state->PC = unchecked(state->BaseAddress + (state->GlobalIndex << 2));
                state->CodeValid = false;
                PublishTimeDeadline(cpu, state);
                if (ran < 0)
                {
                    state->Error = (int)ran;
                    return 0;
                }
                return 1;
            }
            {
                uint page = state->PC >> 12;
                bool translated = (*cpu.MSR & 0x20) != 0;
                TLB.MapEntry* map = (translated ? cpu.tlb.JitInstructionMap : cpu.tlb.JitPhysicalMap) + page;
                int backingIndex = map->backingIndex;
                bool known = (uint)backingIndex < (uint)BackingCounts.Length;
                compileLink = new X64Emitter.LinkInfo(
                    headIndex < state->JitInstructionCount ? (nint)((Gekko.JitICacheEntry*)state->JitInstructionCache + headIndex) : 0,
                    page, translated, (nint)map, map->vBase, map->pBase, backingIndex,
                    known ? ((nint*)InstructionBanksPointer)[backingIndex] : 0,
                    known ? BackingCounts[backingIndex] : 0,
                    unchecked(state->PC - map->vBase + map->pBase) >> 12, map->ramType);
            }
            // A label of a compiled block that owns this word: a stub head.
            if (headIndex < state->JitInstructionCount &&
                compileLink.Backing == state->CodeBackingIndex && compileLink.PhysicalPage == state->CodePhysicalPage)
            {
                Gekko.JitICacheEntry* owned = (Gekko.JitICacheEntry*)state->JitInstructionCache + headIndex;
                if (owned->cacheValid)
                {
                    nint stub = promotedStubs.Contains(state->PC) ? 0 : CompileEntryStub(state, owned);
                    if (stub != 0) return stub;
                }
            }
            // Compile a stable physical cache head. Slice size and time-base
            // phase never form part of a compiled block's identity.
            // The scan window is taken from the EE recompiler configuration.
            // It is independent of the runtime time-base/slice allowance.
            long compileStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            int scanned = X86BlockScanner.Scan(cpu, state->PC, DefaultLinearScanLimit,
                out X86BlockScanner.Block? scan, reuse: true);
            if (scanned != 0 || scan == null)
            {
                state->Error = scanned == 0 ? Gekko.HardwareUnavailable : scanned;
                return 0;
            }
            if (scan.BackingIndex != state->CodeBackingIndex ||
                scan.PhysicalPage != state->CodePhysicalPage)
            {
                cpu.LastError = $"Gekko JIT instruction mapping changed during compilation (-2) at 0x{state->PC:X8}: " +
                    $"selected backing={state->CodeBackingIndex}, page=0x{state->CodePhysicalPage:X}, " +
                    $"scanned backing={scan.BackingIndex}, page=0x{scan.PhysicalPage:X}.";
                state->CodeValid = false;
                state->Error = Gekko.HardwareUnavailable;
                return 0;
            }
            int result = CompileChainBlock(cpu, scan, out NativeBlock? block);
            if (result != 0 && executableArenaFull)
            {
                // The arena is full: drop every compiled block and compile
                // this head again into the recycled arena.
                FlushCodeCache(cpu);
                cpu.LastError = string.Empty;
                result = CompileChainBlock(cpu, scan, out block);
            }
            if (result != 0 || block == null)
            {
                state->Error = result == 0 ? Gekko.HardwareUnavailable : result;
                return 0;
            }
            uint index = (state->PC - state->JitVirtualBase) >> 2;
            if (index >= state->JitInstructionCount)
            {
                block.Dispose();
                cpu.LastError = $"Gekko native ICache head outside selected instruction backing (-2) at 0x{state->PC:X8}: " +
                    $"index={index}, count={state->JitInstructionCount}.";
                state->Error = Gekko.HardwareUnavailable;
                return 0;
            }
            codePool.Add(block);
            // A compiled block is published only at its real entry PC.  The
            // instructions it contains may also be owned by other compiled
            // blocks, including existing valid heads.  Never rewrite their
            // native entry pointers simply because this block overlaps them.
            // Publish only the native head. Instructions refer *back* to it
            // through their own owner lists; the head has no list of its
            // children and does not walk their source range at dispatch.
            Gekko.JitICacheEntry* head = (Gekko.JitICacheEntry*)state->JitInstructionCache + index;
            PublishHead(head, state->PC, block.Entry, block.Count);
            RegisterBlockOwners(cpu, scan, head, block.Entry);
            RegisterBlockLabels(block.Entry, block.Count);
            if (compileStart != 0)
            {
                SystemMetrics.GekkoRecompiles++;
                SystemMetrics.GekkoCompileTicks += System.Diagnostics.Stopwatch.GetTimestamp() - compileStart;
            }
            // The native head is authoritative. The dispatch/link CFG records
            // retirement for the executed path, not a 12-cycle allowance.
            return block.Entry;
        }

        public static void Invalidate(Gekko cpu)
        {
            if (owner != cpu) return;
            ClearNativeEntries(cpu);
            // Reset/stop only, after leaving native execution. The CPU owns all
            // compiled code until this boundary; cache-head replacement never
            // unmaps memory while native code could still use it.
            for (int i = 0; i < codePool.Count; i++) codePool[i].Dispose();
            codePool.Clear();
            ReleaseExecutableSlabs();
            // No code is left that was compiled without them: the next game starts with
            // every assumption again, not without those the last one broke.
            SoAssumedClear = PseAssumed = true;
            FpTrapMask = 0;
        }

        // The game closed: what it compiled is gone, and so is the memory that held it. The chain
        // and the shared handlers stay.
        public static void ReleaseCode(Gekko cpu)
        {
            if (owner != cpu || executableArena == 0) return;
            Invalidate(cpu);
            int kept = (executableArenaBase + 4095) & ~4095;
            VirtualFree(executableArena + kept, (nuint)(ExecutableArenaSize - kept), Decommit);
            executableArenaCommitted = kept;
            coldArenaCommitted = 0;
            linkCellsCommitted = 0;
            gekkoOwners.Release();
        }

        public static void DisposeChain()
        {
            lock (traceWriteLock) CloseTraceWriter();
            if (owner != null) Invalidate(owner);
            chainEntry = 0; // inside the arena
            if (arenaFunctionTable != 0) { RtlDeleteFunctionTable(arenaFunctionTable); arenaFunctionTable = 0; }
            if (executableArena != 0) { VirtualFree(executableArena, 0, Release); executableArena = 0; }
            ChainLinkPtr = 0;
            if (stampPin.IsAllocated) stampPin.Free();
            if (fifoGatherPin.IsAllocated) fifoGatherPin.Free();
            if (fifoCountPin.IsAllocated) fifoCountPin.Free();
            if (fifoMetricsPin.IsAllocated) fifoMetricsPin.Free();
            FifoGatherPointer = FifoCountPointer = FifoMetricsPointer = 0;
            DisposeCodeOwners();
            if (owner != null) owner.RunX86Chain = null;
            owner = null;
        }
    }
}
