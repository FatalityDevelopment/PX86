using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;
using Assembly = PX86.DSP16;

namespace PX86.GCEmulator.DSP
{
    // The DSP owns its native chain just as EE/IOP/Gekko do. Cache entries,
    // not compiled blocks, own reverse references for invalidation. The
    // interpreter is an entirely separate execution mode and is untouched.
    public static unsafe partial class JITx86_DSP
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct ChainState
        {
            // Fields read or written by compiled heads come first: their
            // [rbx+disp8] forms are three bytes shorter than disp32.
            public long SliceEnd;
            public long SliceStart;
            // Lazy SR status (bits 0..5): the operands and result of the last
            // accumulator status instruction whose status was not computed.
            // LazyMode = carry mode + 1 (0: SR holds the current status).
            // Never pending outside the native chain: the chain computes it
            // before an interrupt service and before returning.
            public long LazyA;
            public long LazyB;
            public long LazyResult;
            public int Error;
            public int ActiveBacking;
            public int ActiveHead;
            public byte ActiveCodeInvalidated;
            // Set only by memory-mapped DSP bus accesses. Ordinary data RAM
            // accesses cannot change DSP control, IRQ, or code ownership.
            public byte MemoryHardwareEvent;
            public byte LazyMode;
            public byte Reserved0;
            public int ColdAddress;
            public int ColdValue;
            public nint ColdContinuation;
            public int ExtCount;
            public fixed uint ExtWrites[4];
            public ulong GuardedEntryCount;
            // Pinned head descriptor for a repeat-head native link. Cache
            // invalidation sets ActiveCodeInvalidated before this can be used.
            public nint ActiveCacheEntry;
            public ulong NativeSameHeadLinks;
            // The exit cell of the block whose link missed (set by the link
            // entry that carries one); the dispatcher fills it on success.
            public nint PendingLinkCell;
            public nint Registers;
            public nint Runtime;
            public nint DataMap;
            public nint InstructionMap;
            public nint WidthTable;
            public nint HWRegisters;
            public nint RamCache;
            public nint RomCache;
            public nint Stacks;
            public nint StackDepth;
            // Dynamic branch targets: per 4K-word region of the 16-bit PC,
            // (backing index, base address); IRAM at 0, IROM at 0x8000,
            // every other region -1 (no instruction memory).
            public fixed int TargetMap[32];
        }

        internal static int OffsetRegisters = OffsetOf(0);
        internal static int OffsetRuntime = OffsetOf(1);
        internal static int OffsetDataMap = OffsetOf(2);
        internal static int OffsetInstructionMap = OffsetOf(19);
        internal static int OffsetWidthTable = OffsetOf(20);
        internal static int OffsetHWRegisters = OffsetOf(3);
        internal static int OffsetRamCache = OffsetOf(4);
        internal static int OffsetRomCache = OffsetOf(5);
        internal static int OffsetStacks = OffsetOf(6);
        internal static int OffsetStackDepth = OffsetOf(7);
        internal static int OffsetSliceStart = OffsetOf(8);
        internal static int OffsetSliceEnd = OffsetOf(9);
        internal static int OffsetError = OffsetOf(10);
        internal static int OffsetActiveBacking = OffsetOf(11);
        internal static int OffsetActiveHead = OffsetOf(12);
        internal static int OffsetActiveCodeInvalidated = OffsetOf(13);
        internal static int OffsetColdAddress = OffsetOf(14);
        internal static int OffsetColdValue = OffsetOf(15);
        internal static int OffsetColdContinuation = OffsetOf(16);
        internal static int OffsetExtCount = OffsetOf(17);
        internal static int OffsetExtWrites = OffsetOf(18);
        internal static int OffsetGuardedEntryCount = OffsetOf(22);
        internal static int OffsetActiveCacheEntry = OffsetOf(23);
        internal static int OffsetNativeSameHeadLinks = OffsetOf(24);
        internal static int OffsetMemoryHardwareEvent = OffsetOf(25);
        internal static int OffsetLazyA = OffsetOf(26);
        internal static int OffsetLazyB = OffsetOf(27);
        internal static int OffsetLazyResult = OffsetOf(28);
        internal static int OffsetLazyMode = OffsetOf(29);
        internal static readonly int OffsetTargetMap = TargetMapOffset();
        internal static readonly int OffsetPendingLinkCell = PendingLinkCellOffset();
        private static int PendingLinkCellOffset()
        {
            ChainState state = default;
            return (int)((byte*)&state.PendingLinkCell - (byte*)&state);
        }

        // Per-block exit cells: {ICacheEntry* of the last linked head, its
        // key (backing << 16 | index)}. A cell is only a prediction: its use
        // re-reads that entry's validity and native entry, so cells are never
        // cleared, may be shared after wrap-around, and survive recycling.
        private const int LinkCellCount = 1 << 14;
        private static readonly long[] linkCells = InitializeLinkCells();
        private static int nextLinkCell;
        private static long[] InitializeLinkCells()
        {
            long[] cells = GC.AllocateArray<long>(LinkCellCount * 2, pinned: true);
            for (int i = 0; i < LinkCellCount; i++) cells[i * 2 + 1] = 0x7FFFFFFF; // no key
            return cells;
        }
        internal static nint AllocateLinkCell()
        {
            int index = nextLinkCell;
            nextLinkCell = (index + 1) & (LinkCellCount - 1);
            fixed (long* cells = linkCells) return (nint)(cells + index * 2);
        }
        private static int TargetMapOffset()
        {
            ChainState state = default;
            return (int)((byte*)state.TargetMap - (byte*)&state);
        }
        internal static void InitializeTargetMap(ChainState* state)
        {
            for (int region = 0; region < 16; region++)
            {
                state->TargetMap[region * 2] = region == 0 ? 0 : region == 8 ? 1 : -1;
                state->TargetMap[region * 2 + 1] = region == 8 ? 0x8000 : 0;
            }
        }
        internal static int OffsetGlobalIndex = OffsetOfRuntime(0);
        internal static int OffsetBaseAddress = OffsetOfRuntime(1);
        internal static int OffsetBackingIndex = OffsetOfRuntime(2);
        internal static int OffsetPendingExceptions = OffsetOfRuntime(3);
        internal static int OffsetCycles = OffsetOfRuntime(4);

        private static int OffsetOf(int field)
        {
            ChainState state = default;
            byte* basePtr = (byte*)&state;
            return field switch
            {
                0 => (int)((byte*)&state.Registers - basePtr),
                1 => (int)((byte*)&state.Runtime - basePtr),
                2 => (int)((byte*)&state.DataMap - basePtr),
                3 => (int)((byte*)&state.HWRegisters - basePtr),
                4 => (int)((byte*)&state.RamCache - basePtr),
                5 => (int)((byte*)&state.RomCache - basePtr),
                6 => (int)((byte*)&state.Stacks - basePtr),
                7 => (int)((byte*)&state.StackDepth - basePtr),
                8 => (int)((byte*)&state.SliceStart - basePtr),
                9 => (int)((byte*)&state.SliceEnd - basePtr),
                10 => (int)((byte*)&state.Error - basePtr),
                11 => (int)((byte*)&state.ActiveBacking - basePtr),
                12 => (int)((byte*)&state.ActiveHead - basePtr),
                13 => (int)((byte*)&state.ActiveCodeInvalidated - basePtr),
                14 => (int)((byte*)&state.ColdAddress - basePtr),
                15 => (int)((byte*)&state.ColdValue - basePtr),
                16 => (int)((byte*)&state.ColdContinuation - basePtr),
                17 => (int)((byte*)&state.ExtCount - basePtr),
                19 => (int)((byte*)&state.InstructionMap - basePtr),
                20 => (int)((byte*)&state.WidthTable - basePtr),
                22 => (int)((byte*)&state.GuardedEntryCount - basePtr),
                23 => (int)((byte*)&state.ActiveCacheEntry - basePtr),
                24 => (int)((byte*)&state.NativeSameHeadLinks - basePtr),
                25 => (int)((byte*)&state.MemoryHardwareEvent - basePtr),
                26 => (int)((byte*)&state.LazyA - basePtr),
                27 => (int)((byte*)&state.LazyB - basePtr),
                28 => (int)((byte*)&state.LazyResult - basePtr),
                29 => (int)((byte*)&state.LazyMode - basePtr),
                _ => (int)((byte*)&state.ExtCount - basePtr) + sizeof(int)
            };
        }
        private static int OffsetOfRuntime(int field)
        {
            DSP.RuntimeState state = default;
            byte* basePtr = (byte*)&state;
            return field switch
            {
                0 => (int)((byte*)&state.GlobalIndex - basePtr),
                1 => (int)((byte*)&state.BaseAddress - basePtr),
                2 => (int)((byte*)&state.BackingIndex - basePtr),
                3 => (int)((byte*)&state.PendingExceptions - basePtr),
                _ => (int)((byte*)&state.Cycles - basePtr)
            };
        }

        private const uint CommitReserve = 0x3000;
        private const uint Release = 0x8000;
        private const uint PageReadWrite = 0x04;
        private const uint PageExecuteRead = 0x20;
        private const uint PageExecuteReadWrite = 0x40;
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern nint VirtualAlloc(nint address, nuint bytes, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualProtect(nint address, nuint bytes, uint protect, out uint oldProtect);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(nint address, nuint bytes, uint type);
        [DllImport("kernel32.dll", EntryPoint = "RtlAddFunctionTable")]
        private static extern byte RtlAddFunctionTable(nint functionTable, uint count, ulong baseAddress);
        [DllImport("kernel32.dll", EntryPoint = "RtlDeleteFunctionTable")]
        private static extern byte RtlDeleteFunctionTable(nint functionTable);

        private static DSP? owner;
        private static nint chainEntry;
        internal static nint ChainLink;
        // The chain link entered with R11 = the missing block's exit cell.
        internal static nint ChainLinkCell;
        internal static nint LoopUnwind;
        private static nint functionTable;
        // One executable arena reserved with the chain and committed a step at
        // a time as it fills; a full arena flushes the DSP code cache
        // from CompileHead (dispatcher context, no compiled head running).
        private const int ArenaSize = 64 * 1024 * 1024, ArenaCommitStep = 1024 * 1024;
        private static nint arena;
        private static int arenaUsed, arenaBase, arenaCommitted;
        private static bool CommitArena(int needed)
        {
            if (needed <= arenaCommitted) return true;
            int bytes = (needed - arenaCommitted + ArenaCommitStep - 1) & ~(ArenaCommitStep - 1);
            if (VirtualAlloc(arena + arenaCommitted, (nuint)bytes, 0x1000, PageExecuteReadWrite) == 0) return false; // MEM_COMMIT
            arenaCommitted += bytes;
            return true;
        }
        // Shared cold data-bus handlers at the arena start (kept across flushes).
        internal static nint ColdReadHandler, ColdWriteHandler;
        private static bool arenaFull;
        private const int Stride = 88;

        private static nint AllocateChain(byte[] bytes)
        {
            // The machine-code prologue pushes RBX/RBP/RSI/RDI/R12-R15 and
            // allocates 72 bytes, then saves XMM6/XMM7 at RSP+32/RSP+48.
            // Code offsets and unwind slots match EmitChain's 28-byte prologue.
            byte[] unwind = [1, 28, 13, 0, 28, 0x78, 3, 0, 22, 0x68, 2, 0,
                             16, 0x82, 12, 0xF0, 10, 0xE0,
                             8, 0xD0, 6, 0xC0, 4, 0x70, 3, 0x60, 2, 0x50,
                             1, 0x30, 0, 0];
            int unwindOffset = (bytes.Length + 3) & ~3;
            int functionOffset = unwindOffset + unwind.Length;
            int size = checked(functionOffset + 12);
            nint address = VirtualAlloc(0, (nuint)size, CommitReserve, PageReadWrite);
            if (address == 0) return 0;
            Marshal.Copy(bytes, 0, address, bytes.Length);
            Marshal.Copy(unwind, 0, address + unwindOffset, unwind.Length);
            uint* function = (uint*)(address + functionOffset);
            function[0] = 0;
            function[1] = (uint)bytes.Length;
            function[2] = (uint)unwindOffset;
            if (!VirtualProtect(address, (nuint)size, PageExecuteRead, out _) ||
                RtlAddFunctionTable(address + functionOffset, 1, (ulong)(nuint)address) == 0)
            {
                VirtualFree(address, 0, Release);
                return 0;
            }
            functionTable = address + functionOffset;
            return address;
        }
        private static nint AllocateBlock(ReadOnlySpan<byte> bytes)
        {
            int aligned = (bytes.Length + 15) & ~15;
            if (arena == 0) return 0;
            if (aligned > ArenaSize - arenaUsed || !CommitArena(arenaUsed + aligned))
            {
                arenaFull = true;
                return 0;
            }
            nint entry = arena + arenaUsed;
            fixed (byte* source = bytes)
                Buffer.MemoryCopy(source, (void*)entry, bytes.Length, bytes.Length);
            arenaUsed += aligned;
            return entry;
        }
        private static void DisposeCode()
        {
            if (chainEntry != 0)
            {
                if (functionTable != 0) RtlDeleteFunctionTable(functionTable);
                VirtualFree(chainEntry, 0, Release);
                chainEntry = functionTable = 0;
            }
            if (arena != 0) VirtualFree(arena, 0, Release);
            arena = 0;
            arenaUsed = arenaBase = 0;
            ColdReadHandler = ColdWriteHandler = 0;
            arenaFull = false;
            ResetTrace();
        }
        public static void DisposeChain(DSP cpu)
        {
            if (!ReferenceEquals(owner, cpu)) return;
            DisposeCode();
            owner = null;
            ChainLink = ChainLinkCell = 0;
            LoopUnwind = 0;
        }

        internal static bool InitializeChain(DSP cpu)
        {
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            {
                cpu.LastError = "DSP native x64 execution requires Windows x86-64.";
                return false;
            }
            if (ReferenceEquals(owner, cpu) && chainEntry != 0)
            {
                cpu.NativeChain = (delegate* unmanaged<nint, long, long>)chainEntry;
                return true;
            }
            if (owner != null) DisposeChain(owner);
            owner = cpu;
            byte[] code = new X64DspEmitter().EmitChain(out int linkOffset, out int linkCellOffset, out int loopOffset);
            chainEntry = AllocateChain(code);
            if (chainEntry == 0)
            {
                cpu.LastError = "DSP native chain allocation failed.";
                owner = null;
                return false;
            }
            arena = VirtualAlloc(0, (nuint)ArenaSize, 0x2000, 0x01); // MEM_RESERVE, PAGE_NOACCESS
            arenaUsed = arenaCommitted = 0;
            arenaFull = false;
            if (arena == 0 || !CommitArena(1))
            {
                cpu.LastError = "DSP native code arena allocation failed.";
                DisposeCode();
                owner = null;
                return false;
            }
            ChainLink = chainEntry + linkOffset;
            ChainLinkCell = chainEntry + linkCellOffset;
            LoopUnwind = chainEntry + loopOffset;
            byte[] shared = new X64DspEmitter().EmitSharedColdHandlers(out int readOffset, out int writeOffset);
            Marshal.Copy(shared, 0, arena, shared.Length);
            ColdReadHandler = arena + readOffset;
            ColdWriteHandler = arena + writeOffset;
            arenaBase = arenaUsed = (shared.Length + 63) & ~63;
            cpu.NativeChain = (delegate* unmanaged<nint, long, long>)chainEntry;
            return true;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int ServiceInterrupt(nint context)
        {
            DSP cpu = owner!;
            DSP.RuntimeState* state = cpu.runState;
            uint control = RAM.HW_REGS[HWController.DSPInterface.CONTROL];
            ushort status = cpu.R[DSP.SR];
            int result = 0;
            if ((control & 2) != 0 && (status & 0x800) != 0)
                result = cpu.ProcessException(DSP.EXC_External);
            else if (state->PendingExceptions != 0 && (status & 0x200) != 0)
            {
                int vector = (31 - System.Numerics.BitOperations.LeadingZeroCount(state->PendingExceptions)) * 2;
                result = cpu.ProcessException(vector);
            }
            if (result < 0) ((ChainState*)context)->Error = result;
            return result;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static nint CompileHead(nint context)
        {
            ChainState* chain = (ChainState*)context;
            DSP cpu = owner!;
            DSP.RuntimeState* state = cpu.runState;
            int bank = state->BackingIndex;
            uint offset = state->GlobalIndex;
            if ((uint)bank > 1 || offset >= 4096)
            {
                cpu.LastError = $"DSP native fetch unavailable (-2) at 0x{unchecked((ushort)(state->BaseAddress + offset)):X4}.";
                chain->Error = DSP.HardwareUnavailable;
                return 0;
            }
            long compileStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            nint entry = CompileNativeHead(cpu, chain, bank, (int)offset);
            if (entry == 0 && arenaFull)
            {
                // Drop every compiled head, recycle the arena, compile again.
                ClearNativeCache(cpu);
                chain->ActiveCodeInvalidated = 1;
                arenaUsed = arenaBase;
                arenaFull = false;
                chain->Error = 0;
                cpu.LastError = string.Empty;
                entry = CompileNativeHead(cpu, chain, bank, (int)offset);
            }
            if (entry != 0 && compileStart != 0)
            {
                SystemMetrics.DspRecompiles++;
                SystemMetrics.DspCompileTicks += System.Diagnostics.Stopwatch.GetTimestamp() - compileStart;
            }
            return entry;
        }

        // The native memory instruction has already validated the map entry
        // and selected RAM_TYPE_HW. Dispatch its side effects on the DSP bus.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static long ReadHardware(ushort address)
        {
            DSP cpu = owner!;
            int result = cpu.tlb.HW_Read_DSP(address, out ushort value);
            // Hardware reads can raise accelerator exceptions, but cannot
            // change DSP control or instruction memory. Keep ordinary sample
            // transfers in the native head until an exception needs observing.
            if (cpu.runState->PendingExceptions != 0)
                cpu.nativeState->MemoryHardwareEvent = 1;
            return ((long)result << 32) | value;
        }
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static int WriteHardware(ushort address, ushort value)
        {
            DSP cpu = owner!;
            int result = cpu.tlb.HW_Write_DSP(address, value);
            // Coefficient, accelerator-state and mailbox writes do not change
            // the DSP halt or interrupt masks. A raw accelerator write can
            // raise an exception; instruction DMA can invalidate this head.
            // Only those effects require the following instruction to relink.
            if (cpu.runState->PendingExceptions != 0 || cpu.nativeState->ActiveCodeInvalidated != 0)
                cpu.nativeState->MemoryHardwareEvent = 1;
            return result;
        }
    }
}
