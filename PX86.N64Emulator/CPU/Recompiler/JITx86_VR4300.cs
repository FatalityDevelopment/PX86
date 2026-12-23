using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.VR4300.OpIndexes;
    using ICacheEntry = global::PX86.VR4300.ICacheEntry;

    public static unsafe partial class JITx86_VR4300
    {
        public static bool EnableTraceLog = false;

        internal static CPU _cpu = null!;
        // The breakpoint word ChainRecompile is compiling alone: the scanner admits only it.
        internal static ICacheEntry* _breakpointHead;

        // RuntimeState is the authoritative execution state of the chain and the
        // interpreter alike; compiled code addresses its fields directly.
        private static int StateOffset(string field) => (int)Marshal.OffsetOf<CPU.RuntimeState>(field);
        internal static readonly int ICacheRaw32Offset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.Raw32));
        internal static readonly int RunStateGlobalIndex = StateOffset(nameof(CPU.RuntimeState.GlobalIndex));
        internal static readonly int RunStateBranchIndex = StateOffset(nameof(CPU.RuntimeState.BranchIndex));
        internal static readonly int RunStateBranchPending = StateOffset(nameof(CPU.RuntimeState.BranchPending));
        internal static readonly int RunStateSkipDelay = StateOffset(nameof(CPU.RuntimeState.SkipDelay));
        internal static readonly int RunStateRedirect = StateOffset(nameof(CPU.RuntimeState.Redirect));
        internal static readonly int RunStateLinked = StateOffset(nameof(CPU.RuntimeState.Linked));
        internal static readonly int RunStateCountPhase = StateOffset(nameof(CPU.RuntimeState.CountPhase));
        internal static readonly int RunStateExceptionCoprocessor = StateOffset(nameof(CPU.RuntimeState.ExceptionCoprocessor));
        internal static readonly int RunStateExecRAM = StateOffset(nameof(CPU.RuntimeState.ExecRAM));
        internal static readonly int RunStateExecCache = StateOffset(nameof(CPU.RuntimeState.ExecCache));
        internal static readonly int RunStateCompareTick = StateOffset(nameof(CPU.RuntimeState.CompareTick));
        internal static readonly int RunStateDeadline = StateOffset(nameof(CPU.RuntimeState.Deadline));
        internal static readonly int RunStateRandomAnchor = StateOffset(nameof(CPU.RuntimeState.RandomAnchor));
        internal static readonly int RunStateLoadMask = StateOffset(nameof(CPU.RuntimeState.LoadMask));
        internal static readonly int RunStateLoadExpect = StateOffset(nameof(CPU.RuntimeState.LoadExpect));
        internal static readonly int RunStateStoreMask = StateOffset(nameof(CPU.RuntimeState.StoreMask));
        internal static readonly int RunStateStoreExpect = StateOffset(nameof(CPU.RuntimeState.StoreExpect));
        internal static readonly int RunStateAllow64 = StateOffset(nameof(CPU.RuntimeState.Allow64));
        internal static readonly int RunStateCop0Usable = StateOffset(nameof(CPU.RuntimeState.Cop0Usable));
        internal static readonly int RunStateCop1Usable = StateOffset(nameof(CPU.RuntimeState.Cop1Usable));
        internal static readonly int RunStateFr = StateOffset(nameof(CPU.RuntimeState.Fr));
        internal static readonly int RunStateFCR31 = StateOffset(nameof(CPU.RuntimeState.FCR31));
        internal static readonly int RunStateRefreshedStatus = StateOffset(nameof(CPU.RuntimeState.RefreshedStatus));
        internal static readonly int RunStateRefreshedMode = StateOffset(nameof(CPU.RuntimeState.RefreshedMode));
        internal static readonly int RunStateSliceTicks = StateOffset(nameof(CPU.RuntimeState.SliceTicks));
        internal static readonly int ICachePCOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.PC));

        // TLB.MapEntry: byte* Memory @0, uint Physical @8, Flags @12, Access @13, Type @14.
        internal const int MapEntryMemoryOffset = 0;
        internal const int MapEntryPhysicalOffset = 8;
        internal const int MapEntryFlagsOffset = 12;
        internal const int MapEntrySize = 16;

        // Out-of-line paths placed after a block's code (X64Emitter.DeferredMemoryPath).
        internal const byte DeferredInstructionCheck = 20;
        internal const byte DeferredNopRunCheck = 21;
        internal const byte DeferredLoadSlow = 22;
        internal const byte DeferredStoreSlow = 23;
        internal const byte DeferredInvalidate = 24;
        internal const byte DeferredException = 25;
        internal const byte DeferredSelfBranch = 26;

        private static GCHandle _mapTableHandle;
        private static GCHandle _fprHandle;
        // FPU_REGISTERS - GPr: compiled COP1 addresses register n at [RBX + FprDelta + 8n].
        internal static int FprDelta;
        internal static long MapTablePtr;

        // A compiled head's place, as the EE's (PlaceEeBlock): a head in the code cache
        // (RDRAM, SP) keeps its pooled place in PoolSlots; a recompile parks the old one,
        // which becomes free at the next recompile (RecycleParkedEeBlocks in ChainRecompile:
        // the dispatcher calls it with no compiled block on the stack), so code memory and
        // region records are reused instead of growing with every recompile. Heads outside
        // the code cache keep a place until reset.
        private static IntPtr PlaceHeadBlock(ICacheView cache, int index, X86BuildResult build)
        {
            IntPtr mem;
            IntPtr unwindAt;
            int region = cache.RegionStart + index;
            if (cache.Region == _cpu.CodeICache && (uint)region < (uint)CPU.CodeICacheEntries)
            {
                mem = JITx86ExecutableMemory.PlaceEeBlock(PoolSlots[region] - 1, build.CodeLength,
                    build.WindowsUnwindInfoLength, out unwindAt, out int slot, out _, out _);
                PoolSlots[region] = slot + 1;
            }
            else
            {
                mem = JITx86ExecutableMemory.PlaceGroupBlock(JITx86ExecutableMemory.PoolGroupVr4300,
                    build.CodeLength, build.WindowsUnwindInfoLength, out unwindAt, out _);
            }
            NativeHelpers.Copy(build.Code, (void*)mem, build.CodeLength);
            if (unwindAt != IntPtr.Zero)
                NativeHelpers.Copy(build.WindowsUnwindInfo, (byte*)unwindAt, build.WindowsUnwindInfoLength);
            return mem;
        }

        public static void InitializeVR4300(CPU cpu)
        {
            _cpu = cpu;
            if (sizeof(TLB.MapEntry) != MapEntrySize)
                throw new InvalidOperationException("VR4300 x86 init: TLB map entry layout changed.");
            if (_mapTableHandle.IsAllocated)
                _mapTableHandle.Free();
            _mapTableHandle = GCHandle.Alloc(cpu.tlb.table, GCHandleType.Pinned);
            MapTablePtr = (long)_mapTableHandle.AddrOfPinnedObject();
            // The FPU registers are addressed from RBX (the GPRs), so both stay pinned.
            if (_fprHandle.IsAllocated)
                _fprHandle.Free();
            _fprHandle = GCHandle.Alloc(cpu.FPU_REGISTERS, GCHandleType.Pinned);
            long fprDelta = (long)_fprHandle.AddrOfPinnedObject() - (long)cpu.GPr;
            if (fprDelta != (int)fprDelta || Math.Abs(fprDelta) > 0x3fffffff)
                throw new InvalidOperationException("VR4300 x86 init: the FPU registers are not within reach of the GPR base.");
            FprDelta = (int)fprDelta;
            InitializeX86Chain(cpu);
        }

        // ------------------------------------------------------------------
        // The compile window: the run of one region's decoded cache under one virtual
        // mapping (X86ICacheView). KSEG0/KSEG1 map all of RDRAM directly, so their window
        // is all of it; any other mapping is one 4 KiB page.
        [ThreadStatic] private static ICacheView _view;

        private static bool IsDirectSegment(ulong address) =>
            address >= 0xffffffff80000000UL && address < 0xffffffffc0000000UL;

        // The window holding the instruction at virtual index globalIndex. Translation
        // succeeded at the dispatcher before any compile reaches here.
        private static ICacheView SelectWindow(ulong globalIndex)
        {
            ICacheView v = _view ??= new ICacheView();
            ulong address = globalIndex << 2;
            if (_cpu.tlb.Translate(address, false, out uint physical, out byte* memory, out byte type) != 0 ||
                memory == null)
                return null;

            bool direct = IsDirectSegment(address);
            uint pagePhysical = physical & ~0xfffu;
            v.PhysicalPage = pagePhysical;
            v.Region = _cpu.CodeICache;
            v.RegionLength = CPU.CodeICacheEntries;
            if (type == TLB.BackingRAM && physical < RAM.RDRAMSize)
            {
                if (direct)
                {
                    v.Ptr = _cpu.CodeICache;
                    v.Length = CPU.RDRAMICacheEntries;
                    v.Words = (uint*)RAM.RDRAMPtr;
                    v.BaseIndex = (address - physical) >> 2;
                    v.RegionStart = 0;
                    return v;
                }
                v.RegionStart = (int)(pagePhysical >> 2);
            }
            else if (type == TLB.BackingSP && physical >= CPU.SPPhysicalBase &&
                     physical < CPU.SPPhysicalBase + (uint)(CPU.SPICacheEntries << 2))
            {
                v.RegionStart = CPU.RDRAMICacheEntries + (int)((pagePhysical - CPU.SPPhysicalBase) >> 2);
            }
            else
            {
                // A page outside the code regions (PIF ROM, cartridge ROM): its own cache.
                v.Region = _cpu.ICachePage(physical);
                v.RegionLength = 1024;
                v.RegionStart = 0;
            }
            v.Ptr = v.Region + v.RegionStart;
            v.Length = 1024;
            v.Words = (uint*)(memory - (physical & 0xfff));
            v.BaseIndex = (address & ~0xfffUL) >> 2;
            return v;
        }

        // An RSP store into DMEM: one code-valid byte test when no VR4300 code is there.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static void InvalidateDmemWrite(uint offset, uint bytes)
        {
            int first = CPU.RDRAMICacheEntries + (int)(offset >> 2);
            int last = CPU.RDRAMICacheEntries + (int)(((offset + bytes - 1) & 0xfff) >> 2);
            if (CodeValid[first] != 0 || CodeValid[last] != 0)
                InvalidatePhysicalWrite(CPU.SPPhysicalBase + offset, bytes);
        }

        // A store that missed the native path, or a DMA, wrote [physical, physical + bytes).
        public static void InvalidatePhysicalWrite(uint physical, uint bytes)
        {
            if (bytes == 0)
                return;
            // A write into IMEM is also over the RSP's code.
            if (physical >= CPU.SPPhysicalBase + 0x1000 && physical < CPU.SPPhysicalBase + 0x2000)
                JITx86_RSP.InvalidateImemWrite(physical - (CPU.SPPhysicalBase + 0x1000), bytes);
            if (_cpu == null)
                return;
            int start;
            if (physical < RAM.RDRAMSize)
                start = (int)(physical >> 2);
            else if (physical >= CPU.SPPhysicalBase && physical < CPU.SPPhysicalBase + (uint)(CPU.SPICacheEntries << 2))
                start = CPU.RDRAMICacheEntries + (int)((physical - CPU.SPPhysicalBase) >> 2);
            else
                return;
            long end = start + (((long)physical + bytes - 1) >> 2) - (physical >> 2);
            if (end >= CPU.CodeICacheEntries) end = CPU.CodeICacheEntries - 1;
            for (int i = start; i <= end; i++)
            {
                if (CodeValid[i] != 0)
                    InvalidateOverlappingBlocksForWrite(_cpu.CodeICache, CPU.CodeICacheEntries, i, 1);
            }
        }

        internal static IntPtr RecompileChain(CPU cpu, ulong globalIndex, int scanLimit, X86InstructionSet instructionSet,
            nint chainLinkPtr, nint normalChainLinkPtr, nint staticBranchChainLinkPtr)
        {
            if (chainLinkPtr == 0 || normalChainLinkPtr == 0 || staticBranchChainLinkPtr == 0)
                return IntPtr.Zero;
            if (IntPtr.Size != 8 || cpu == null)
                return IntPtr.Zero;

            if (!ReferenceEquals(_cpu, cpu))
                _cpu = cpu;

            ICacheView cache = SelectWindow(globalIndex);
            if (cache == null)
                return IntPtr.Zero;
            long windowIndex = cache.IndexOf(globalIndex);
            if ((ulong)windowIndex >= (ulong)cache.Length)
                return IntPtr.Zero;
            int index = (int)windowIndex;

            // A physical writer can change RDRAM without using the emulated CPU
            // bus. If the native dispatcher spotted a different instruction word,
            // invalidate the old decoded entry AND its dependent block heads before
            // recompiling. Merely overwriting Raw32 would leave stale owners live.
            if (cache[index].cacheValid && cache[index].Raw32 != cache.Words[index])
                InvalidateOverlappingBlocksForWrite(cache.Region, cache.RegionLength,
                    cache.RegionStart + index, 1);

            if (scanLimit <= 0)
                scanLimit = DefaultLinearScanLimit;
            instructionSet ??= X86InstructionDispatch.ActiveInstructionSet;

            // The head was compiled under another virtual alias of this code: its exits
            // publish that alias's addresses. Decode it again under this one.
            if (cache[index].cacheValid && cache[index].PC != (uint)cache.Address(index))
                cache[index].cacheValid = false;

            if (!cache[index].cacheValid)
                ClearInvalidatedEntryForRecompile(cache, index);
            else
                PruneStaleOwners(cache, index);

            if (!EnsureDecoded(cache, index))
            {
                MarkNotCompiled(cache, index);
                return IntPtr.Zero;
            }

            if (!CanJitDecoded(instructionSet, ref cache[index]))
                return IntPtr.Zero;

            // A branch in the window's last word: its delay slot is fetched from the next
            // page, through the dispatcher's pending-delay path. So does a slot with a
            // breakpoint, for its operation.
            if (IsControlFlowWithDelaySlot(ref cache[index]) && (index + 1 >= cache.Length || Marked(cache.Ptr + index + 1)))
                return CompileEdgeBranch(cache, index, chainLinkPtr, normalChainLinkPtr, staticBranchChainLinkPtr);

            X86BlockShape shape = X86BlockScanner.Build(cache, index, scanLimit, instructionSet, EnableTraceLog);
            if (shape == null || shape.OrderedIndices == null || shape.OrderedIndices.Length == 0 ||
                shape.OwnedIndices == null || shape.OwnedIndices.Length == 0)
                return IntPtr.Zero;

            X64RegPlan plan = X64RegPlan.Chain(chainLinkPtr, normalChainLinkPtr, staticBranchChainLinkPtr);
            X86BuildResult build = X86BlockBuilder.Build(cache, shape, plan, instructionSet);
            if (build == null || !build.NativeComplete || build.Code == null ||
                build.CodeLength == 0 || build.NativeOpCount <= 0)
            {
                LastCompileFailure = build != null ? build.TerminalBounceIndex : -1;
                LastCompileFailureBase = cache.BaseIndex;
                return IntPtr.Zero;
            }

            IntPtr mem = PlaceHeadBlock(cache, index, build);
            CompiledBlocks++;

            MarkCompiled(cache, index, shape.MaxIndex, shape.OwnedIndices, build.NativeOpCount, mem);
            cache[index].PC = (uint)cache.Address(index);
            return mem;
        }

        [ThreadStatic] private static X64Emitter _edgeEmitter;
        [ThreadStatic] private static X86BuildResult _edgeResult;
        private static readonly int[] _edgeOwned = new int[1];

        private static bool Marked(ICacheEntry* entry) => _cpu.BreakpointCount != 0 &&
            (ulong)(entry - _cpu.CodeICache) < (ulong)CPU.CodeICacheEntries && _cpu.Breakpoints[entry - _cpu.CodeICache].OpType != 0;

        // The branch alone, as the interpreter runs it: its link, then BranchPending and
        // BranchIndex (the target, or the instruction after the slot), and on to the slot.
        // A likely branch not taken skips the slot.
        private static IntPtr CompileEdgeBranch(ICacheView cache, int index,
            nint chainLinkPtr, nint normalChainLinkPtr, nint staticBranchChainLinkPtr)
        {
            ref ICacheEntry op = ref cache[index];
            X64RegPlan p = X64RegPlan.Chain(chainLinkPtr, normalChainLinkPtr, staticBranchChainLinkPtr);
            p.ICacheBasePtr = (long)cache.Ptr;
            p.ICacheCount = cache.Length;
            p.BaseIndex = cache.BaseIndex;
            p.CurrentIndex = index;
            X64Emitter x = _edgeEmitter ??= new X64Emitter();
            x.Reset();
            x.DeferredMemoryPlan = p;
            X86BlockEmitter.EmitInstructionCheck(x, p, index);

            ulong self = unchecked(cache.BaseIndex + (ulong)(long)index);
            ulong fallthrough = unchecked(self + 2);
            if (op.Index == OpIndexes.ASM_J || op.Index == OpIndexes.ASM_JAL)
            {
                ulong target = (((self << 2) + 4) & ~0x0fffffffUL | ((ulong)op.Target << 2)) >> 2;
                if (op.Index == OpIndexes.ASM_JAL)
                    EmitLinkWrite(x, p, 31, index);
                if (target == self)
                    EmitSelfBranchHaltCheck(x, p, index);
                x.MovReg64Imm64(X64Reg.RAX, unchecked((long)target));
                x.MovMem64(p.IsBranchingBase, RunStateBranchIndex, X64Reg.RAX);
            }
            else if (IsRegisterJump(ref op))
            {
                x.Mov64(X64Reg.RCX, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, index);
                if (op.Index == OpIndexes.ASM_JALR && op.Rd != 0)
                    EmitLinkWrite(x, p, op.Rd, index);
            }
            else
            {
                if (IsLinkBranch(ref op))
                    EmitLinkWrite(x, p, 31, index);
                ulong target = unchecked(self + 1 + (ulong)(long)op.Imm);
                int taken = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
                if (!constKnown && taken < 0)
                    return IntPtr.Zero;
                bool likely = IsLikelyBranch(ref op);
                if (!constKnown || !constTaken)
                {
                    // Not taken.
                    if (likely)
                    {
                        X86BlockEmitter.EmitRetireCount(x, p);
                        x.MovReg64Imm64(X64Reg.RAX, unchecked((long)fallthrough));
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        X86BlockEmitter.EmitReturnBlock(x, p, 0);
                    }
                    else
                    {
                        x.MovReg64Imm64(X64Reg.RAX, unchecked((long)fallthrough));
                        x.MovMem64(p.IsBranchingBase, RunStateBranchIndex, X64Reg.RAX);
                    }
                }
                if (!constKnown || constTaken)
                {
                    int join = !constKnown && !likely ? x.JmpRel32Placeholder() : 0;
                    if (!constKnown)
                        x.PatchRel32(taken, x.Position);
                    if (target == self)
                        EmitSelfBranchHaltCheck(x, p, index);
                    x.MovReg64Imm64(X64Reg.RAX, unchecked((long)target));
                    x.MovMem64(p.IsBranchingBase, RunStateBranchIndex, X64Reg.RAX);
                    if (join != 0)
                        x.PatchRel32(join, x.Position);
                }
            }
            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
            X86BlockEmitter.EmitRetireCount(x, p);
            X86BlockEmitter.EmitPublishGlobalIndex(x, p, index + 1);
            X86BlockEmitter.EmitReturnBlock(x, p, 0);
            EmitSpecialMemoryFooter(x);
            X86BlockEmitter.EmitNativeInvalidationFooter(x, p);

            X86BuildResult build = _edgeResult ??= new X86BuildResult();
            build.Code = x.Code.Buffer;
            build.CodeLength = x.Code.Count;
            build.WindowsUnwindInfo = x.GetWindowsUnwindBuffer(out int unwindLength);
            build.WindowsUnwindInfoLength = unwindLength;
            IntPtr mem = PlaceHeadBlock(cache, index, build);
            // The slot too when the window has it, so that clearing its breakpoint withdraws this
            // block.
            bool slot = index + 1 < cache.Length;
            _edgeOwned[0] = index;
            MarkCompiled(cache, index, slot ? index + 1 : index, slot ? [index, index + 1] : _edgeOwned, 1, mem);
            cache[index].PC = (uint)cache.Address(index);
            return mem;
        }

        // Blocks compiled since start (the tools report it).
        internal static long CompiledBlocks;

        // Where the last refused compile stopped (window index and the window's base).
        internal static int LastCompileFailure;
        internal static ulong LastCompileFailureBase;

        [ThreadStatic] private static X64Emitter _pendingDelayEmitter;
        private static IntPtr _pendingDelayCode;

        // The chain was entered between a branch and its delay slot (a branch whose slot
        // lies past its window, or a run that stopped there). Run the slot alone, then
        // continue at the branch's published target.
        internal static IntPtr CompilePendingDelaySlot(CPU cpu)
        {
            ulong globalIndex = cpu.runState->GlobalIndex;
            ICacheView cache = SelectWindow(globalIndex);
            if (cache == null)
                return IntPtr.Zero;
            long windowIndex = cache.IndexOf(globalIndex);
            if ((ulong)windowIndex >= (ulong)cache.Length)
                return IntPtr.Zero;
            int index = (int)windowIndex;
            if (!EnsureDecoded(cache, index)) return IntPtr.Zero;
            ref ICacheEntry op = ref cache[index];
            X64RegPlan p = X64RegPlan.Chain(_vrChainLinkPtr, _vrNormalChainLinkPtr, _vrStaticBranchChainLinkPtr);
            p.ICacheBasePtr = (long)cache.Ptr;
            p.ICacheCount = cache.Length;
            p.BaseIndex = cache.BaseIndex;
            p.CurrentIndex = index;
            p.EmittingDelaySlot = true;
            X64Emitter x = _pendingDelayEmitter ??= new X64Emitter();
            x.Reset();
            x.DeferredMemoryPlan = p;
            if (!X86InstructionDispatch.ActiveInstructionSet.TryEmit(x, p, ref op)) return IntPtr.Zero;
            p.EmittingDelaySlot = false;
            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 0);
            X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
            EmitSpecialMemoryFooter(x);
            X86BlockEmitter.EmitNativeInvalidationFooter(x, p);
            byte[] unwind = x.GetWindowsUnwindBuffer(out int unwindLength);
            // The previous slot code is never on a stack here: it ran to its exit. Its place
            // is parked and reused like a head's.
            _pendingDelayCode = JITx86ExecutableMemory.PlaceEeBlock(_pendingDelaySlot - 1, x.Code.Count, unwindLength,
                out IntPtr delayUnwindAt, out int delaySlot, out _, out _);
            _pendingDelaySlot = delaySlot + 1;
            NativeHelpers.Copy(x.Code.Buffer, (void*)_pendingDelayCode, x.Code.Count);
            if (delayUnwindAt != IntPtr.Zero)
                NativeHelpers.Copy(unwind, (byte*)delayUnwindAt, unwindLength);
            return _pendingDelayCode;
        }

        // ------------------------------------------------------------------
        // Control-flow helpers shared by the builder.

        // JAL/JALR/BxxAL: the link is the address after the delay slot.
        private static void EmitLinkWrite(X64Emitter x, X64RegPlan p, int linkReg, int instructionIndex)
        {
            if ((linkReg & 31) == 0) return;
            long link = unchecked((long)((p.BaseIndex + (ulong)(long)instructionIndex) << 2) + 8);
            if (link == (int)link)
                x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(linkReg & 31), (int)link);
            else
            {
                x.MovReg64Imm64(p.T0, link);
                x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(linkReg & 31), p.T0);
            }
            p.ClearConstGpr(linkReg);
        }

        // JR/JALR: the target index (the register >> 2, as the interpreter takes it) is
        // published to BranchIndex before the delay slot can change the register. A jump
        // to itself while no interrupt can ever arrive is the critical halt.
        private static void EmitRegisterJumpResolve(X64Emitter x, X64RegPlan p, X64Reg targetReg, int jumpIndex)
        {
            x.MovReg64Reg64(p.JumpTarget, targetReg);
            x.Shr64Imm(p.JumpTarget, 2);
            x.MovMem64(p.IsBranchingBase, RunStateBranchIndex, p.JumpTarget);

            x.MovReg64Imm64(X64Reg.R9, unchecked((long)(p.BaseIndex + (ulong)(long)jumpIndex)));
            x.Cmp64RegReg(p.JumpTarget, X64Reg.R9);
            int notSelf = x.JnzRel32Placeholder();
            EmitSelfBranchHaltCheck(x, p, jumpIndex);
            x.PatchRel32(notSelf, x.Position);
        }

        // The interpreter's self-branch halt: taken to itself, and either interrupts are
        // not enabled (Status IE/EXL/ERL) or no interrupt line is unmasked.
        private static void EmitSelfBranchHaltCheck(X64Emitter x, X64RegPlan p, int branchIndex)
        {
            x.Mov32(X64Reg.R9, p.CPrBase, X64RegPlan.CprOffset(CPU.Status));
            x.MovReg32Reg32(X64Reg.R10, X64Reg.R9);
            x.And32Imm(X64Reg.R10, 7);
            x.Cmp32Imm(X64Reg.R10, 1);
            int halt0 = x.JnzRel32Placeholder();
            x.Test32Imm(X64Reg.R9, 0xff00);
            int halt1 = x.JzRel32Placeholder();
            int resume = x.Position;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = DeferredSelfBranch, Entry = halt0, Entry1 = halt1, Resume = resume,
                FaultIndex = branchIndex
            });
        }

        // Emits the branch condition and returns a rel32 placeholder that jumps when the
        // branch is TAKEN. Comparisons are the interpreter's: full 64-bit registers.
        private static int EmitBranchConditionToTaken(X64Emitter x, X64RegPlan p, ref ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false;
            constTaken = false;
            // Branches fed entirely by proven straight-line constants need no
            // guest-register compare or conditional host jump.
            if (p.TryGetConstGpr(op.Rs, out ulong knownRs))
            {
                bool twoKnown = p.TryGetConstGpr(op.Rt, out ulong knownRt);
                switch (op.Index)
                {
                    case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BEQL:
                    case OpIndexes.ASM_BNE: case OpIndexes.ASM_BNEL:
                        if (twoKnown)
                        {
                            constKnown = true;
                            bool equals = knownRs == knownRt;
                            constTaken = op.Index == OpIndexes.ASM_BEQ || op.Index == OpIndexes.ASM_BEQL ? equals : !equals;
                            return -1;
                        }
                        break;
                    case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL:
                    case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL:
                        constKnown = true; constTaken = (long)knownRs >= 0; return -1;
                    case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                    case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                        constKnown = true; constTaken = (long)knownRs < 0; return -1;
                    case OpIndexes.ASM_BGTZ: case OpIndexes.ASM_BGTZL:
                        constKnown = true; constTaken = (long)knownRs > 0; return -1;
                    case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BLEZL:
                        constKnown = true; constTaken = (long)knownRs <= 0; return -1;
                }
            }

            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ:
                case OpIndexes.ASM_BEQL:
                    if (op.Rs == op.Rt) { constKnown = true; constTaken = true; return -1; }
                    if ((op.Rs & 31) == 0 || (op.Rt & 31) == 0)
                    {
                        x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(((op.Rs & 31) == 0 ? op.Rt : op.Rs) & 31));
                        x.Test64RegReg(p.T0, p.T0);
                        return x.JeRel32Placeholder();
                    }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Cmp64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rt & 31));
                    return x.JeRel32Placeholder();

                case OpIndexes.ASM_BNE:
                case OpIndexes.ASM_BNEL:
                    if (op.Rs == op.Rt) { constKnown = true; constTaken = false; return -1; }
                    if ((op.Rs & 31) == 0 || (op.Rt & 31) == 0)
                    {
                        x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(((op.Rs & 31) == 0 ? op.Rt : op.Rs) & 31));
                        x.Test64RegReg(p.T0, p.T0);
                        return x.JnzRel32Placeholder();
                    }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Cmp64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rt & 31));
                    return x.JnzRel32Placeholder();

                case OpIndexes.ASM_BGEZ:
                case OpIndexes.ASM_BGEZAL:
                case OpIndexes.ASM_BGEZL:
                case OpIndexes.ASM_BGEZALL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Test64RegReg(p.T0, p.T0);
                    return x.JnsRel32Placeholder();

                case OpIndexes.ASM_BLTZ:
                case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_BLTZL:
                case OpIndexes.ASM_BLTZALL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Test64RegReg(p.T0, p.T0);
                    return x.JlRel32Placeholder();

                case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BGTZL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Test64RegReg(p.T0, p.T0);
                    return x.JgRel32Placeholder();

                case OpIndexes.ASM_BLEZ:
                case OpIndexes.ASM_BLEZL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.Mov64(p.T0, p.GPrBase, X64RegPlan.GprOffset(op.Rs & 31));
                    x.Test64RegReg(p.T0, p.T0);
                    return x.JleRel32Placeholder();

                case OpIndexes.ASM_BC1F:
                case OpIndexes.ASM_BC1FL:
                case OpIndexes.ASM_BC1T:
                case OpIndexes.ASM_BC1TL:
                    return EmitCop1BranchCondition(x, p, ref op);

                default:
                    return -1;
            }
        }

        private static bool IsControlFlow(int index)
        {
            switch (index)
            {
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BEQL: case OpIndexes.ASM_BNEL: case OpIndexes.ASM_BLEZL: case OpIndexes.ASM_BGTZL:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL: case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                case OpIndexes.ASM_BC1F: case OpIndexes.ASM_BC1T: case OpIndexes.ASM_BC1FL: case OpIndexes.ASM_BC1TL:
                case OpIndexes.ASM_J: case OpIndexes.ASM_JAL: case OpIndexes.ASM_JR: case OpIndexes.ASM_JALR:
                    return true;
                default:
                    return false;
            }
        }

        // ------------------------------------------------------------------
        // Compile-time constant GPR tracking (5a.2). The values are the full 64-bit
        // register contents at the matching runtime point.
        private static void TrackConstants(X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Raw32 == 0) // canonical NOP
                return;

            ulong a, b;
            switch (op.Index)
            {
                case OpIndexes.ASM_LUI:
                    p.SetConstGpr(op.Rt, unchecked((ulong)(long)(int)((uint)op.uImm << 16)));
                    return;

                case OpIndexes.ASM_ADDI:
                case OpIndexes.ASM_ADDIU:
                    // ADDI overflow raises an exception exit; the continuation is exact.
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, unchecked((ulong)(long)(int)((uint)a + (uint)(int)op.Imm)));
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_DADDI:
                case OpIndexes.ASM_DADDIU:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, unchecked(a + (ulong)(long)op.Imm));
                    else p.ClearConstGpr(op.Rt);
                    return;

                case OpIndexes.ASM_ORI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a | op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_ANDI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a & op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_XORI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a ^ op.uImm);
                    else p.ClearConstGpr(op.Rt);
                    return;

                case OpIndexes.ASM_ADD:
                case OpIndexes.ASM_ADDU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked((ulong)(long)(int)((uint)a + (uint)b)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SUB:
                case OpIndexes.ASM_SUBU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked((ulong)(long)(int)((uint)a - (uint)b)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DADD:
                case OpIndexes.ASM_DADDU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked(a + b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSUB:
                case OpIndexes.ASM_DSUBU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, unchecked(a - b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_AND:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a & b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_OR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a | b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_XOR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a ^ b);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_NOR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, ~(a | b));
                    else p.ClearConstGpr(op.Rd);
                    return;

                case OpIndexes.ASM_SLT:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, (long)a < (long)b ? 1UL : 0UL);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SLTU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b)) p.SetConstGpr(op.Rd, a < b ? 1UL : 0UL);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SLTI:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, (long)a < op.Imm ? 1UL : 0UL);
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_SLTIU:
                    if (p.TryGetConstGpr(op.Rs, out a)) p.SetConstGpr(op.Rt, a < unchecked((ulong)(long)op.Imm) ? 1UL : 0UL);
                    else p.ClearConstGpr(op.Rt);
                    return;

                case OpIndexes.ASM_SLL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((ulong)(long)(int)((uint)a << op.Sa)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SRL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((ulong)(long)(int)((uint)a >> op.Sa)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SRA:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((ulong)(long)((int)a >> op.Sa)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSLL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a << op.Sa);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSLL32:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a << (op.Sa + 32));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSRL:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a >> op.Sa);
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSRL32:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, a >> (op.Sa + 32));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSRA:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((ulong)((long)a >> op.Sa)));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_DSRA32:
                    if (p.TryGetConstGpr(op.Rt, out a)) p.SetConstGpr(op.Rd, unchecked((ulong)((long)a >> (op.Sa + 32))));
                    else p.ClearConstGpr(op.Rd);
                    return;

                // Writes of a value not known at compile time.
                case OpIndexes.ASM_LB: case OpIndexes.ASM_LBU: case OpIndexes.ASM_LH: case OpIndexes.ASM_LHU:
                case OpIndexes.ASM_LW: case OpIndexes.ASM_LWU: case OpIndexes.ASM_LWL: case OpIndexes.ASM_LWR:
                case OpIndexes.ASM_LD: case OpIndexes.ASM_LDL: case OpIndexes.ASM_LDR: case OpIndexes.ASM_LL:
                case OpIndexes.ASM_LLD: case OpIndexes.ASM_SC: case OpIndexes.ASM_SCD:
                case OpIndexes.ASM_MFC0: case OpIndexes.ASM_DMFC0: case OpIndexes.ASM_MFC1: case OpIndexes.ASM_DMFC1:
                case OpIndexes.ASM_CFC1:
                    p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_MFHI: case OpIndexes.ASM_MFLO:
                case OpIndexes.ASM_SLLV: case OpIndexes.ASM_SRLV: case OpIndexes.ASM_SRAV:
                case OpIndexes.ASM_DSLLV: case OpIndexes.ASM_DSRLV: case OpIndexes.ASM_DSRAV:
                    p.ClearConstGpr(op.Rd);
                    return;

                // No GPR writes.
                case OpIndexes.ASM_SB: case OpIndexes.ASM_SH: case OpIndexes.ASM_SW: case OpIndexes.ASM_SWL:
                case OpIndexes.ASM_SWR: case OpIndexes.ASM_SD: case OpIndexes.ASM_SDL: case OpIndexes.ASM_SDR:
                case OpIndexes.ASM_MULT: case OpIndexes.ASM_MULTU: case OpIndexes.ASM_DIV: case OpIndexes.ASM_DIVU:
                case OpIndexes.ASM_DMULT: case OpIndexes.ASM_DMULTU: case OpIndexes.ASM_DDIV: case OpIndexes.ASM_DDIVU:
                case OpIndexes.ASM_MTHI: case OpIndexes.ASM_MTLO: case OpIndexes.ASM_MTC0: case OpIndexes.ASM_DMTC0:
                case OpIndexes.ASM_MTC1: case OpIndexes.ASM_DMTC1: case OpIndexes.ASM_CTC1:
                case OpIndexes.ASM_CACHE: case OpIndexes.ASM_SYNC: case OpIndexes.ASM_SYSCALL: case OpIndexes.ASM_BREAK:
                case OpIndexes.ASM_TEQ: case OpIndexes.ASM_TEQI: case OpIndexes.ASM_TGE: case OpIndexes.ASM_TGEI:
                case OpIndexes.ASM_TGEIU: case OpIndexes.ASM_TGEU: case OpIndexes.ASM_TLT: case OpIndexes.ASM_TLTI:
                case OpIndexes.ASM_TLTIU: case OpIndexes.ASM_TLTU: case OpIndexes.ASM_TNE: case OpIndexes.ASM_TNEI:
                case OpIndexes.ASM_TLBP: case OpIndexes.ASM_TLBR: case OpIndexes.ASM_TLBWI: case OpIndexes.ASM_TLBWR:
                case OpIndexes.ASM_LWC1: case OpIndexes.ASM_LDC1: case OpIndexes.ASM_SWC1: case OpIndexes.ASM_SDC1:
                // Control flow: link writes are tracked at their emission sites.
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BEQL: case OpIndexes.ASM_BNEL: case OpIndexes.ASM_BLEZL: case OpIndexes.ASM_BGTZL:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_BGEZL: case OpIndexes.ASM_BGEZALL: case OpIndexes.ASM_BLTZL: case OpIndexes.ASM_BLTZALL:
                case OpIndexes.ASM_BC1F: case OpIndexes.ASM_BC1T: case OpIndexes.ASM_BC1FL: case OpIndexes.ASM_BC1TL:
                case OpIndexes.ASM_J: case OpIndexes.ASM_JAL: case OpIndexes.ASM_JR: case OpIndexes.ASM_JALR:
                case OpIndexes.ASM_ERET:
                    return;

                default:
                    p.ClearAllConstGpr();
                    return;
            }
        }
    }
}
