using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using X86BlockShape = global::PX86.N64Emulator.JITx86_VR4300.X86BlockShape;
    using JITx86ExecutableMemory = global::PX86.N64Emulator.JITx86_VR4300.JITx86ExecutableMemory;
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    // The RSP recompiler: the VR4300/IOP RunX86Chain design over IMEM. One compile window
    // is all of IMEM (index = SP_PC >> 2, wrapping at 4 KiB); the scanner, builder, block
    // emitter and owner lists are the same structure as the VR4300's, and the emitters are
    // the RSP interpreter's instructions (CPU/RSP) in x64.
    //
    // Chain ABI: RBX = R14 = RSP.RspState (GPRs, vector file, accumulators, flags, SP_PC,
    // SP_STATUS), R12 = DMEM, R13 = the VR4300 code-valid bytes of DMEM, RSI = context,
    // R15 = RCP clocks consumed by this call, including pipeline stalls.
    public static unsafe partial class JITx86_RSP
    {
        public static bool EnableTraceLog = false;
        private static RSP _rsp = null!;
        // The breakpoint word ChainRecompile is compiling alone: the scanner admits only it.
        internal static int _breakpointHead = -1;
        internal const int RspUnknownInstruction = -1;

        private static int StateOffset(string field) => (int)Marshal.OffsetOf<RSP.RspState>(field);
        internal static readonly int StateGpr = StateOffset(nameof(RSP.RspState.Gpr));
        internal static readonly int StateVector = StateOffset(nameof(RSP.RspState.Vector));
        internal static readonly int StateVco = StateOffset(nameof(RSP.RspState.Vco));
        internal static readonly int StateVcc = StateOffset(nameof(RSP.RspState.Vcc));
        internal static readonly int StateVce = StateOffset(nameof(RSP.RspState.Vce));
        internal static readonly int StateDividerHigh = StateOffset(nameof(RSP.RspState.DividerHigh));
        internal static readonly int StateIsBranching = StateOffset(nameof(RSP.RspState.IsBranching));
        internal static readonly int StateBranchTarget = StateOffset(nameof(RSP.RspState.BranchTarget));
        internal static readonly int StateDividerInput = StateOffset(nameof(RSP.RspState.DividerInput));
        internal static readonly int StateDividerResult = StateOffset(nameof(RSP.RspState.DividerResult));
        internal static readonly int StatePC = StateOffset(nameof(RSP.RspState.PC));
        internal static readonly int StateStatus = StateOffset(nameof(RSP.RspState.Status));
        internal static readonly int Stage = StateOffset(nameof(RSP.RspState.Stages));
        internal static readonly int StateStop = StateOffset(nameof(RSP.RspState.Stop));
        internal static readonly int ICachePCOffset = (int)Marshal.OffsetOf<ICacheEntry>(nameof(ICacheEntry.PC));

        internal static int GprOffset(int reg) => StateGpr + (reg & 31) * 4;
        internal static int VectorLane(int reg, int lane) => StateVector + (reg & 31) * 16 + lane * 2;

        internal static readonly X86InstructionSet RspInstructions = CreateRspInstructionSet();

        private static ICacheView _view;

        private static IntPtr PlaceGroupBlock(byte[] code, int codeLength, byte[] unwind, int unwindLength)
        {
            IntPtr mem = JITx86ExecutableMemory.PlaceGroupBlock(JITx86ExecutableMemory.PoolGroupRsp, codeLength,
                unwindLength, out IntPtr unwindAt, out _);
            JITx86_VR4300.NativeHelpers.Copy(code, (void*)mem, codeLength);
            if (unwindAt != IntPtr.Zero)
                JITx86_VR4300.NativeHelpers.Copy(unwind, (byte*)unwindAt, unwindLength);
            return mem;
        }

        public static void InitializeRSP(RSP rsp)
        {
            _rsp = rsp;
            _view = new ICacheView
            {
                Ptr = rsp.instructionCache, Length = 1024, Words = (uint*)RAM.SPIMEMPtr, BaseIndex = 0,
                Region = rsp.instructionCache, RegionLength = 1024, RegionStart = 0
            };
            InitializeX86Chain(rsp);
        }

        // IMEM bytes [offset, offset + bytes) were written (SP DMA, a VR4300 store). Only a
        // word whose content changed invalidates: microcode is DMA'd again at every task,
        // mostly the same words.
        public static void InvalidateImemWrite(uint offset, uint bytes)
        {
            if (_rsp == null || bytes == 0)
                return;
            int first = (int)((offset & 0xfff) >> 2);
            int count = (int)((((offset & 0xfff) + bytes + 3) >> 2) - (uint)first);
            if (first + count > 1024) count = 1024 - first;
            ICacheEntry* cache = _rsp.instructionCache;
            uint* words = (uint*)RAM.SPIMEMPtr;
            for (int i = first; i < first + count; i++)
            {
                if (!cache[i].cacheValid || (cache[i].Width == 4 && cache[i].Raw32 == words[i]))
                    continue;
                InvalidateOverlappingBlocksForWrite(cache, 1024, i, 1);
            }
        }

        // Every block compiled at a head, with the IMEM words it was compiled from. The
        // microcodes a game swaps through IMEM are a fixed set: a head whose words match a
        // variant takes that code again, with no compile and no new code memory.
        private sealed class RspVariant
        {
            public IntPtr Code;
            public int MaxIndex;
            public int[] Owned;
            public uint[] Words;
            // Which of the words had a breakpoint, and whether the head was compiled alone.
            public bool[] Marked;
            public bool Alone;
        }
        private static readonly List<RspVariant>[] _variants = new List<RspVariant>[1024];

        private static IntPtr TakeVariant(ICacheView cache, int index, bool alone)
        {
            List<RspVariant> list = _variants[index];
            if (list == null)
                return IntPtr.Zero;
            uint* words = cache.Words;
            for (int v = 0; v < list.Count; v++)
            {
                RspVariant variant = list[v];
                bool same = variant.Alone == alone;
                for (int k = 0; k < variant.Owned.Length && same; k++)
                    same = words[variant.Owned[k]] == variant.Words[k] && Marked(variant.Owned[k]) == variant.Marked[k];
                if (!same)
                    continue;
                for (int k = 0; k < variant.Owned.Length; k++)
                    EnsureDecoded(cache, variant.Owned[k]);
                MarkCompiled(cache, index, variant.MaxIndex, variant.Owned, variant.Owned.Length, variant.Code);
                return variant.Code;
            }
            return IntPtr.Zero;
        }

        private static void KeepVariant(ICacheView cache, int index, int maxIndex, int[] owned, IntPtr code, bool alone)
        {
            int[] ownedCopy = new int[owned.Length];
            uint[] words = new uint[owned.Length];
            bool[] marked = new bool[owned.Length];
            for (int k = 0; k < owned.Length; k++)
            {
                ownedCopy[k] = owned[k];
                words[k] = cache.Words[owned[k]];
                marked[k] = Marked(owned[k]);
            }
            (_variants[index] ??= new List<RspVariant>(2)).Add(new RspVariant
            {
                Code = code, MaxIndex = maxIndex, Owned = ownedCopy, Words = words, Marked = marked, Alone = alone
            });
        }

        // A reset drops the code memory: the variants go with it.
        internal static void ClearVariants()
        {
            Array.Clear(_variants);
            Array.Clear(_slotCode);
        }

        private static bool Marked(int index) => _rsp.BreakpointCount != 0 && _rsp.Breakpoints[index].OpType != 0;

        internal static IntPtr RecompileChain(RSP rsp, int index, int scanLimit = 0)
        {
            ICacheView cache = _view;
            index &= 1023;
            if (!cache[index].cacheValid)
                ClearInvalidatedEntryForRecompile(cache, index);
            else
                PruneStaleOwners(cache, index);
            if (!EnsureDecoded(cache, index))
            {
                MarkNotCompiled(cache, index);
                return IntPtr.Zero;
            }
            if (!CanJitDecoded(RspInstructions, ref cache[index]))
                return IntPtr.Zero;

            IntPtr known = TakeVariant(cache, index, scanLimit == 1);
            if (known != IntPtr.Zero)
                return known;

            // A branch in IMEM's last word: its delay slot is the first word, through the
            // dispatcher's pending-delay path. So does a slot with a breakpoint, for its operation.
            if (IsControlFlowWithDelaySlot(ref cache[index]) && (index == 1023 || Marked(index + 1)))
                return CompileEdgeBranch(cache, index, scanLimit == 1);

            X86BlockShape shape = X86BlockScanner.Build(cache, index, scanLimit > 0 ? scanLimit : DefaultLinearScanLimit, RspInstructions, EnableTraceLog);
            if (shape == null || shape.OrderedIndices == null || shape.OrderedIndices.Length == 0 ||
                shape.OwnedIndices == null || shape.OwnedIndices.Length == 0)
                return IntPtr.Zero;

            X64RegPlan plan = Plan();
            X86BuildResult build = X86BlockBuilder.Build(cache, shape, plan, RspInstructions);
            if (build == null || !build.NativeComplete || build.Code == null || build.CodeLength == 0 || build.NativeOpCount <= 0)
            {
                LastCompileFailure = build != null ? build.TerminalBounceIndex : -1;
                return IntPtr.Zero;
            }

            IntPtr mem = PlaceGroupBlock(build.Code, build.CodeLength, build.WindowsUnwindInfo, build.WindowsUnwindInfoLength);
            CompiledBlocks++;
            MarkCompiled(cache, index, shape.MaxIndex, shape.OwnedIndices, build.NativeOpCount, mem);
            KeepVariant(cache, index, shape.MaxIndex, shape.OwnedIndices, mem, scanLimit == 1);
            return mem;
        }

        internal static int LastCompileFailure;
        internal static long CompiledBlocks;

        private static X64RegPlan Plan()
        {
            X64RegPlan p = X64RegPlan.Chain(_rspChainLinkPtr, _rspNormalChainLinkPtr, _rspStaticBranchChainLinkPtr);
            p.GPrBase = X64Reg.RBX;
            p.IsBranchingBase = X64Reg.R14;
            p.HIloBase = X64Reg.R12;
            p.CPrBase = X64Reg.R13;
            p.ICacheBasePtr = (long)_view.Ptr;
            p.ICacheCount = _view.Length;
            p.BaseIndex = 0;
            return p;
        }

        [ThreadStatic] private static X64Emitter _edgeEmitter;

        // The branch alone, as the interpreter runs it: its link, then IsBranching and
        // BranchTarget when taken, and on to the slot at IMEM's start.
        private static IntPtr CompileEdgeBranch(ICacheView cache, int index, bool alone)
        {
            ref ICacheEntry op = ref cache[index];
            X64RegPlan p = Plan();
            p.CurrentIndex = index;
            X64Emitter x = _edgeEmitter ??= new X64Emitter();
            x.Reset();
            x.DeferredMemoryPlan = p;
            if (op.Index == OpIndexes.ASM_J || op.Index == OpIndexes.ASM_JAL)
            {
                if (op.Index == OpIndexes.ASM_JAL)
                    EmitLinkWrite(x, p, 31, index);
                x.MovMem32Imm32(p.IsBranchingBase, StateBranchTarget, (int)((op.Target << 2) & 0xffc));
                x.MovMem8Imm8(p.IsBranchingBase, StateIsBranching, 1);
            }
            else if (IsRegisterJump(ref op))
            {
                x.Mov32(X64Reg.RCX, p.GPrBase, GprOffset(op.Rs));
                EmitRegisterJumpResolve(x, p, X64Reg.RCX, index);
                if (op.Index == OpIndexes.ASM_JALR && op.Rd != 0)
                    EmitLinkWrite(x, p, op.Rd, index);
            }
            else
            {
                if (IsLinkBranch(ref op))
                    EmitLinkWrite(x, p, 31, index);
                int taken = EmitBranchConditionToTaken(x, p, ref op, out bool constKnown, out bool constTaken);
                if (!constKnown && taken < 0)
                    return IntPtr.Zero;
                int notTaken = 0;
                if (!constKnown)
                    notTaken = x.JmpRel32Placeholder();
                if (!constKnown || constTaken)
                {
                    if (!constKnown)
                        x.PatchRel32(taken, x.Position);
                    x.MovMem32Imm32(p.IsBranchingBase, StateBranchTarget, GetBranchTargetIndexForBlock(ref op, index) << 2);
                    x.MovMem8Imm8(p.IsBranchingBase, StateIsBranching, 1);
                }
                if (notTaken != 0)
                    x.PatchRel32(notTaken, x.Position);
            }
            X86BlockEmitter.EmitRetireCount(x, p);
            X86BlockEmitter.EmitPublishGlobalIndex(x, p, index + 1);
            X86BlockEmitter.EmitReturnBlock(x, p, 0);
            EmitSpecialMemoryFooter(x);
            byte[] unwind = x.GetWindowsUnwindBuffer(out int unwindLength);
            IntPtr mem = PlaceGroupBlock(x.Code.Buffer, x.Code.Count, unwind, unwindLength);
            // The slot too, so that clearing its breakpoint withdraws this block.
            int[] owned = index == 1023 ? [index] : [index, index + 1];
            int last = owned[^1];
            MarkCompiled(cache, index, last, owned, 1, mem);
            KeepVariant(cache, index, last, owned, mem, alone);
            return mem;
        }

        [ThreadStatic] private static X64Emitter _pendingDelayEmitter;
        // The slot code of each IMEM word, kept while the word is the same.
        private static readonly (uint Word, IntPtr Code)[] _slotCode = new (uint, IntPtr)[1024];

        // The chain was entered between a taken branch and its delay slot: run the slot
        // alone, then continue at the branch's target.
        internal static IntPtr CompilePendingDelaySlot(RSP rsp)
        {
            ICacheView cache = _view;
            int index = (int)((rsp.State->PC >> 2) & 1023);
            if (!EnsureDecoded(cache, index)) return IntPtr.Zero;
            ref ICacheEntry op = ref cache[index];
            if (_slotCode[index].Code != IntPtr.Zero && _slotCode[index].Word == op.Raw32) return _slotCode[index].Code;
            X64RegPlan p = Plan();
            p.CurrentIndex = index;
            p.EmittingDelaySlot = true;
            X64Emitter x = _pendingDelayEmitter ??= new X64Emitter();
            x.Reset();
            x.DeferredMemoryPlan = p;
            // Delay-slot stubs are emitted outside X86BlockBuilder and do not
            // preload its read-only vector cache. Use architectural backing.
            if (readOnlyVectorCache != null)
                Array.Clear(readOnlyVectorCache, 0, readOnlyVectorCache.Length);
            // The slot runs with the jump consumed (the interpreter clears it first).
            x.MovMem8Imm8(p.IsBranchingBase, StateIsBranching, 0);
            x.Mov32(X64Reg.RAX, p.IsBranchingBase, StateBranchTarget);
            x.MovMem32(X64Reg.RSP, ChainPendingTargetRsp, X64Reg.RAX);
            if (!RspInstructions.TryEmit(x, p, ref op)) return IntPtr.Zero;
            p.EmittingDelaySlot = false;
            if (IsControlFlowWithDelaySlot(ref op))
                return IntPtr.Zero;
            X86BlockEmitter.EmitIssue(x, p, default);
            x.Mov32(X64Reg.RAX, X64Reg.RSP, ChainPendingTargetRsp);
            x.MovMem32(p.IsBranchingBase, StatePC, X64Reg.RAX);
            X86BlockEmitter.EmitReturnBlock(x, p, 0);
            EmitSpecialMemoryFooter(x);
            byte[] unwind = x.GetWindowsUnwindBuffer(out int unwindLength);
            IntPtr code = PlaceGroupBlock(x.Code.Buffer, x.Code.Count, unwind, unwindLength);
            _slotCode[index] = (op.Raw32, code);
            return code;
        }

        // JAL/JALR/BxxAL: the link is the address after the delay slot.
        private static void EmitLinkWrite(X64Emitter x, X64RegPlan p, int linkReg, int instructionIndex)
        {
            if ((linkReg & 31) == 0) return;
            x.MovMem32Imm32(p.GPrBase, GprOffset(linkReg), ((instructionIndex << 2) + 8) & 0xffc);
            p.ClearConstGpr(linkReg);
        }

        // JR/JALR: the target, as the interpreter takes it (& 0xffc), is published to
        // BranchTarget before the delay slot can change the register.
        private static void EmitRegisterJumpResolve(X64Emitter x, X64RegPlan p, X64Reg targetReg, int jumpIndex)
        {
            x.MovReg32Reg32(p.JumpTarget, targetReg);
            x.And32Imm(p.JumpTarget, 0xffc);
            x.MovMem32(p.IsBranchingBase, StateBranchTarget, p.JumpTarget);
        }

        // A rel32 placeholder taken when the branch is TAKEN; 32-bit compares.
        private static int EmitBranchConditionToTaken(X64Emitter x, X64RegPlan p, ref ICacheEntry op, out bool constKnown, out bool constTaken)
        {
            constKnown = false;
            constTaken = false;
            if (p.TryGetConstGpr(op.Rs, out ulong knownRs))
            {
                bool twoKnown = p.TryGetConstGpr(op.Rt, out ulong knownRt);
                switch (op.Index)
                {
                    case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE:
                        if (twoKnown)
                        {
                            constKnown = true;
                            constTaken = op.Index == OpIndexes.ASM_BEQ
                                ? (uint)knownRs == (uint)knownRt
                                : (uint)knownRs != (uint)knownRt;
                            return -1;
                        }
                        break;
                    case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL:
                        constKnown = true; constTaken = (int)knownRs >= 0; return -1;
                    case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                        constKnown = true; constTaken = (int)knownRs < 0; return -1;
                    case OpIndexes.ASM_BGTZ:
                        constKnown = true; constTaken = (int)knownRs > 0; return -1;
                    case OpIndexes.ASM_BLEZ:
                        constKnown = true; constTaken = (int)knownRs <= 0; return -1;
                }
            }
            switch (op.Index)
            {
                case OpIndexes.ASM_BEQ:
                case OpIndexes.ASM_BNE:
                {
                    bool eq = op.Index == OpIndexes.ASM_BEQ;
                    if (op.Rs == op.Rt) { constKnown = true; constTaken = eq; return -1; }
                    if ((op.Rs & 31) == 0 || (op.Rt & 31) == 0)
                        x.CmpMem32Imm(p.GPrBase, GprOffset((op.Rs & 31) == 0 ? op.Rt : op.Rs), 0);
                    else
                    {
                        x.Mov32(p.T0, p.GPrBase, GprOffset(op.Rs));
                        x.Cmp32(p.T0, p.GPrBase, GprOffset(op.Rt));
                    }
                    return eq ? x.JeRel32Placeholder() : x.JnzRel32Placeholder();
                }
                case OpIndexes.ASM_BGEZ:
                case OpIndexes.ASM_BGEZAL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.CmpMem32Imm(p.GPrBase, GprOffset(op.Rs), 0);
                    return x.JgeRel32Placeholder();
                case OpIndexes.ASM_BLTZ:
                case OpIndexes.ASM_BLTZAL:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.CmpMem32Imm(p.GPrBase, GprOffset(op.Rs), 0);
                    return x.JlRel32Placeholder();
                case OpIndexes.ASM_BGTZ:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = false; return -1; }
                    x.CmpMem32Imm(p.GPrBase, GprOffset(op.Rs), 0);
                    return x.JgRel32Placeholder();
                case OpIndexes.ASM_BLEZ:
                    if ((op.Rs & 31) == 0) { constKnown = true; constTaken = true; return -1; }
                    x.CmpMem32Imm(p.GPrBase, GprOffset(op.Rs), 0);
                    return x.JleRel32Placeholder();
                default:
                    return -1;
            }
        }

        private static bool IsControlFlow(int index)
        {
            switch (index)
            {
                case OpIndexes.ASM_BEQ: case OpIndexes.ASM_BNE: case OpIndexes.ASM_BLEZ: case OpIndexes.ASM_BGTZ:
                case OpIndexes.ASM_BGEZ: case OpIndexes.ASM_BGEZAL: case OpIndexes.ASM_BLTZ: case OpIndexes.ASM_BLTZAL:
                case OpIndexes.ASM_J: case OpIndexes.ASM_JAL: case OpIndexes.ASM_JR: case OpIndexes.ASM_JALR:
                    return true;
                default:
                    return false;
            }
        }

        // Only compiler-proven values from the current straight-line span are carried.
        // The block builder clears the set at all entry points, joins and exits.
        private static void TrackConstants(X64RegPlan p, ref ICacheEntry op)
        {
            ulong a, b;
            switch (op.Index)
            {
                case OpIndexes.ASM_LUI:
                    p.SetConstGpr(op.Rt, (uint)op.uImm << 16);
                    return;
                case OpIndexes.ASM_ADD:
                case OpIndexes.ASM_ADDU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b))
                        p.SetConstGpr(op.Rd, unchecked((uint)a + (uint)b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SUB:
                case OpIndexes.ASM_SUBU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b))
                        p.SetConstGpr(op.Rd, unchecked((uint)a - (uint)b));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_ADDI:
                case OpIndexes.ASM_ADDIU:
                    if (p.TryGetConstGpr(op.Rs, out a))
                        p.SetConstGpr(op.Rt, unchecked((uint)a + (uint)op.Imm));
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_AND:
                case OpIndexes.ASM_OR:
                case OpIndexes.ASM_XOR:
                case OpIndexes.ASM_NOR:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b))
                    {
                        uint value = op.Index switch
                        {
                            OpIndexes.ASM_AND => (uint)a & (uint)b,
                            OpIndexes.ASM_OR => (uint)a | (uint)b,
                            OpIndexes.ASM_XOR => (uint)a ^ (uint)b,
                            _ => ~((uint)a | (uint)b)
                        };
                        p.SetConstGpr(op.Rd, value);
                    }
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_ANDI:
                case OpIndexes.ASM_ORI:
                case OpIndexes.ASM_XORI:
                    if (p.TryGetConstGpr(op.Rs, out a))
                    {
                        uint value = op.Index switch
                        {
                            OpIndexes.ASM_ANDI => (uint)a & op.uImm,
                            OpIndexes.ASM_ORI => (uint)a | op.uImm,
                            _ => (uint)a ^ op.uImm
                        };
                        p.SetConstGpr(op.Rt, value);
                    }
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_SLT:
                case OpIndexes.ASM_SLTU:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b))
                        p.SetConstGpr(op.Rd, op.Index == OpIndexes.ASM_SLT
                            ? ((int)a < (int)b ? 1u : 0u)
                            : ((uint)a < (uint)b ? 1u : 0u));
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SLTI:
                case OpIndexes.ASM_SLTIU:
                    if (p.TryGetConstGpr(op.Rs, out a))
                        p.SetConstGpr(op.Rt, op.Index == OpIndexes.ASM_SLTI
                            ? ((int)a < op.Imm ? 1u : 0u)
                            : ((uint)a < unchecked((uint)op.Imm) ? 1u : 0u));
                    else p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_SLL:
                case OpIndexes.ASM_SRL:
                case OpIndexes.ASM_SRA:
                    if (p.TryGetConstGpr(op.Rt, out a))
                    {
                        uint value = op.Index switch
                        {
                            OpIndexes.ASM_SLL => (uint)a << op.Sa,
                            OpIndexes.ASM_SRL => (uint)a >> op.Sa,
                            _ => unchecked((uint)((int)a >> op.Sa))
                        };
                        p.SetConstGpr(op.Rd, value);
                    }
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_SLLV:
                case OpIndexes.ASM_SRLV:
                case OpIndexes.ASM_SRAV:
                    if (p.TryGetConstGpr(op.Rs, out a) && p.TryGetConstGpr(op.Rt, out b))
                    {
                        int shift = (int)a & 31;
                        uint value = op.Index switch
                        {
                            OpIndexes.ASM_SLLV => (uint)b << shift,
                            OpIndexes.ASM_SRLV => (uint)b >> shift,
                            _ => unchecked((uint)((int)b >> shift))
                        };
                        p.SetConstGpr(op.Rd, value);
                    }
                    else p.ClearConstGpr(op.Rd);
                    return;
                case OpIndexes.ASM_LB: case OpIndexes.ASM_LBU:
                case OpIndexes.ASM_LH: case OpIndexes.ASM_LHU: case OpIndexes.ASM_LW:
                case OpIndexes.ASM_LWL: case OpIndexes.ASM_LWR:
                case OpIndexes.ASM_MFC0: case OpIndexes.ASM_MFC2: case OpIndexes.ASM_CFC2:
                    p.ClearConstGpr(op.Rt);
                    return;
                case OpIndexes.ASM_SB: case OpIndexes.ASM_SH: case OpIndexes.ASM_SW:
                case OpIndexes.ASM_SWL: case OpIndexes.ASM_SWR:
                case OpIndexes.ASM_MTC0: case OpIndexes.ASM_MTC2: case OpIndexes.ASM_CTC2:
                case OpIndexes.ASM_BREAK:
                case OpIndexes.ASM_LBV: case OpIndexes.ASM_LDV: case OpIndexes.ASM_LFV:
                case OpIndexes.ASM_LHV: case OpIndexes.ASM_LLV: case OpIndexes.ASM_LPV:
                case OpIndexes.ASM_LQV: case OpIndexes.ASM_LRV: case OpIndexes.ASM_LSV:
                case OpIndexes.ASM_LTV: case OpIndexes.ASM_LUV: case OpIndexes.ASM_LWV:
                case OpIndexes.ASM_SBV: case OpIndexes.ASM_SDV: case OpIndexes.ASM_SFV:
                case OpIndexes.ASM_SHV: case OpIndexes.ASM_SLV: case OpIndexes.ASM_SPV:
                case OpIndexes.ASM_SQV: case OpIndexes.ASM_SRV: case OpIndexes.ASM_SSV:
                case OpIndexes.ASM_STV: case OpIndexes.ASM_SUV: case OpIndexes.ASM_SWV:
                    return;
                default:
                    // All vector arithmetic only touches vector/accumulator state.
                    if (op.Index >= OpIndexes.ASM_VABS && op.Index <= OpIndexes.ASM_VXOR)
                        return;
                    p.ClearAllConstGpr();
                    return;
            }
        }
    }
}
