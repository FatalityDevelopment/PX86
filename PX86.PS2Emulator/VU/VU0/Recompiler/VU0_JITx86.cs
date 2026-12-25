using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using L = global::PX86.MicroLowerAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    /// <summary>
    /// VU0 cycle-dependent recompiler.
    ///
    /// One instruction pair becomes one native block. A block executes the upper and
    /// lower halves, settles the pair's bit state, advances one VU cycle, bumps the
    /// retired-cycle register and then jumps straight into the next pair's block --
    /// there is no dispatcher loop, no managed call, and no per-pair frame between
    /// the entry and the exit block. There are exactly four ways out, and none of
    /// them runs a VU instruction anywhere else: the program stopped (E bit), a
    /// packet is waiting for the GIF, an interrupt is waiting for INTC, or the
    /// cycle budget for this invocation is spent.
    ///
    /// Every block address lives in the cycle-dependent icache next to the decoded
    /// pair, so VIF can swap a whole microprogram by copying icache entries: the very
    /// next inter-pair jump reads the new pointer. Nothing patches emitted code.
    /// </summary>
    public static unsafe partial class VU0_JITx86
    {
        // VU0-only compilation scratch. The EE emitter has a fixed 4 MiB code buffer;
        // retain one instance per compilation thread instead of allocating it per pair.
        // Each finished block is copied into its own native executable allocation.
        [ThreadStatic] private static X64Emitter _compileEmitter;

        private static X64Emitter AcquireCompileEmitter()
        {
            X64Emitter x = _compileEmitter;
            if (x == null)
                _compileEmitter = x = new X64Emitter();
            else
                x.Reset();
            return x;
        }

        private static VU0 _vu;
        private static VU0.VU_CD_ICacheEntry[] _cache;
        private static GCHandle _cachePin;
        private static GCHandle _dataPin;

        // Chain image addresses, resolved once and stable for the process lifetime.
        internal static IntPtr ChainEntry;
        internal static IntPtr ChainBudgetEntry;
        internal static IntPtr RoutineTable;
        // Where an unpublished slot leads. The M-bit and interrupt terminals are
        // only ever reached by a pair, which finds them through the routine table.
        private static IntPtr _stopBlock;

        internal static bool Initialized => ChainEntry != IntPtr.Zero;

        public static int CompiledPairCount { get; private set; }
        public static int CompileFailureCount { get; private set; }

        /// <summary>Builds the chain image once. Safe to call repeatedly.</summary>
        public static void Initialize(VU0 vu)
        {
            if (vu == null || Initialized)
                return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;
            if (vu.v0registers == null || vu.runState == null || vu.DataMem == null || vu.VU_CD_ICache == null)
                return;

            _vu = vu;
            _cache = vu.VU_CD_ICache;
            _cachePin = GCHandle.Alloc(_cache, GCHandleType.Pinned);
            _dataPin = GCHandle.Alloc(vu.DataMem, GCHandleType.Pinned);

            BuildChainImage();

            // Nothing is published yet. Every slot points at the stop block, so a
            // pointer VIF has not filled in ends the program instead of jumping into
            // whatever that slot happened to hold -- and it costs the VU no test.
            for (int i = 0; i < _cache.Length; i++)
            {
                _cache[i].Valid = false;
                _cache[i].x86DelegatePtr = _stopBlock;
                _cache[i].Linear_x86DelegatePtr = _stopBlock;
                _cache[i].Next_x86DelegatePtr = _stopBlock;
            }

            vu.RunX86Chain = (delegate* unmanaged<int>)ChainEntry;
            vu.RunX86Pairs = (delegate* unmanaged<uint, int>)ChainBudgetEntry;
        }

        internal static IntPtr CacheBase => _cachePin.IsAllocated ? _cachePin.AddrOfPinnedObject() : IntPtr.Zero;
        internal static IntPtr DataBase => _dataPin.IsAllocated ? _dataPin.AddrOfPinnedObject() : IntPtr.Zero;

        public static void AnalyzeProgramFlagNeeds(int[] pairIndices, int count, bool[] needsMacStatus)
        {
            if (pairIndices == null || needsMacStatus == null)
                return;
            if (count > pairIndices.Length) count = pairIndices.Length;
            if (count > needsMacStatus.Length) count = needsMacStatus.Length;

            for (int i = 0; i < count; i++)
                needsMacStatus[i] = false;

            // Anything unexpected, and every pair produces -- the safe direction.
            if (!Initialized || _vu == null)
            {
                for (int i = 0; i < count; i++) needsMacStatus[i] = true;
                return;
            }

            for (int i = 0; i < count; i++)
            {
                int index = pairIndices[i];
                if ((uint)index >= (uint)_cache.Length)
                {
                    for (int k = 0; k < count; k++) needsMacStatus[k] = true;
                    return;
                }

                VU0.VU_ICacheEntry decoded = _vu.DecodeCyclePair(index);
                if (!decoded.I_BIT &&
                    decoded.LowerIndex >= L.ASM_LOWER_FMAND && decoded.LowerIndex <= L.ASM_LOWER_FSSET)
                {
                    for (int k = 0; k < count; k++) needsMacStatus[k] = true;
                    return;
                }
            }

            for (int i = 0; i < count; i++)
            {
                VU0.VU_ICacheEntry decoded = _vu.DecodeCyclePair(pairIndices[i]);
                if (!decoded.E_BIT && !decoded.M_BIT)
                    continue;
                for (int back = 0; back < 4; back++)
                    if (i - back >= 0)
                        needsMacStatus[i - back] = true;
            }
        }


        /// <summary>
        /// The stall each pair owes if its LINEAR predecessor is what ran before it.
        /// -1 means there is nothing to precompute and the pair keeps the runtime scan.
        ///
        /// microVU does not scan at runtime at all: it tracks a per-lane countdown while
        /// it walks the block and bakes `mVUstall` in as a constant
        /// (microVU_Analyze.inl, analyzeReg2 sets the written lane to 4 and a read takes
        /// the maximum of what remains). It can do that because it compiles a block with
        /// a known entry. Pairs here are independent blocks reachable from anywhere, so
        /// the emitted fast path proves the predecessor at run time instead -- see
        /// EmitPair -- and this only has to supply the answer for that one case.
        ///
        /// The model assumes each preceding pair took a single cycle. That is the
        /// MINIMUM depth its producer can have reached, so any real stall pushes the
        /// older producers further down the pipe and the computed stall can only be too
        /// large, never too small. Over-stalling costs cycles; under-stalling would read
        /// a stale register, so the direction matters.
        /// </summary>
        public static void AnalyzeProgramStalls(int[] pairIndices, int count, int[] stallCycles)
        {
            if (pairIndices == null || stallCycles == null)
                return;
            if (count > pairIndices.Length) count = pairIndices.Length;
            if (count > stallCycles.Length) count = stallCycles.Length;

            for (int i = 0; i < count; i++)
                stallCycles[i] = -1;

            if (!Initialized || _vu == null)
                return;

            for (int i = 1; i < count; i++)
            {
                int index = pairIndices[i];
                if ((uint)index >= (uint)_cache.Length)
                    continue;

                // The emitted guard compares against index - 1, so the pair that
                // physically precedes it in micro memory has to be the one this program
                // put there.
                if (pairIndices[i - 1] != index - 1)
                    continue;

                VU0.VU_ICacheEntry reader = _vu.DecodeCyclePair(index);
                if (reader.FmacRead0 == 0 && reader.FmacRead1 == 0 &&
                    reader.FmacRead2 == 0 && reader.FmacRead3 == 0)
                {
                    stallCycles[i] = 0;
                    continue;
                }

                // Stage 0 holds the pair before this one, stage 1 the one before that,
                // stage 2 the one before that; a conflict in stage s costs 3 - s cycles,
                // so walking back from the nearest gives the largest first.
                int stall = 0;
                for (int back = 1; back <= 3; back++)
                {
                    int slot = i - back;
                    if (slot < 0 || pairIndices[slot] != index - back)
                        break;

                    VU0.VU_ICacheEntry producer = _vu.DecodeCyclePair(pairIndices[slot]);
                    if (FmacPairConflicts(in producer, in reader))
                    {
                        stall = 4 - back;
                        break;
                    }
                }

                stallCycles[i] = stall;
            }
        }

        // Descriptors pack the VF register in bits 0-4, the xyzw field in bits 5-8 and
        // valid in bit 9. Both of a pair's write descriptors are tested: when one is
        // suppressed it is because the other writes the same register, so including it
        // cannot widen the answer.
        private static bool FmacPairConflicts(in VU0.VU_ICacheEntry producer, in VU0.VU_ICacheEntry reader)
        {
            return DescriptorConflicts(producer.FmacUpperWrite, in reader)
                || (!producer.I_BIT && DescriptorConflicts(producer.FmacLowerWrite, in reader));
        }

        private static bool DescriptorConflicts(uint write, in VU0.VU_ICacheEntry reader)
        {
            if ((write & 0x200u) == 0)
                return false;
            return ReadConflicts(write, reader.FmacRead0) || ReadConflicts(write, reader.FmacRead1)
                || ReadConflicts(write, reader.FmacRead2) || ReadConflicts(write, reader.FmacRead3);
        }

        private static bool ReadConflicts(uint write, uint read) =>
            (read & 0x200u) != 0 && (write & 0x1Fu) == (read & 0x1Fu) && (write & read & 0x1E0u) != 0;

        private static bool PairMaySetBranch(in VU0.VU_CD_ICacheEntry p) =>
            !p.I_BIT && p.LowerIndex is
                L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR or
                L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;

        private static IntPtr SelectStraightLineEntry(in VU0.VU_CD_ICacheEntry predecessor, in VU0.VU_CD_ICacheEntry target) =>
            PairMaySetBranch(in predecessor) ? target.x86DelegatePtr : target.Linear_x86DelegatePtr;

        private static string[] _profilePairNames;

        public static void CompilePair(int pairIndex, ref VU0.VU_CD_ICacheEntry entry,
            out int staticBranchTarget, bool needsMacStatusFlags = true, int linearStallCycles = -1)
        {
            staticBranchTarget = -1;
            if (!Initialized || (uint)pairIndex >= (uint)_cache.Length)
                return;

            // One decode feeds both: the interpreter's form drives every compile-time
            // decision, the cycle-dependent form is what the running chain reads.
            VU0.VU_ICacheEntry decoded = _vu.DecodeCyclePair(pairIndex);
            Describe(pairIndex, in decoded, ref entry);

            // A PC-relative branch resolves to a known pair, so the program cache can
            // catalog the ones that leave it. JR and JALR compute their destination
            // from VI at run time and have nothing to catalog; the emitted branch path
            // reads whatever block is published for the pair it lands on either way.
            if (!decoded.I_BIT && decoded.LowerIndex is
                L.ASM_LOWER_B or L.ASM_LOWER_BAL or
                L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ)
                staticBranchTarget = (pairIndex + 1 + decoded.L_IMM11) & PairIndexMask;

            X64Emitter x = AcquireCompileEmitter();
            if (!EmitPair(x, in decoded, in entry, pairIndex, needsMacStatusFlags, linearStallCycles, out int linearEntryOffset))
            {
                // Every pair is meant to compile. Reaching this is a recompiler bug,
                // reported here at publication time: the running chain never tests
                // for it, it simply stops if it is ever reached.
                entry.x86DelegatePtr = _stopBlock;
                entry.Linear_x86DelegatePtr = _stopBlock;
                entry.Valid = true;
                CompileFailureCount++;
                ConsoleOutput.PrintLine(ConsoleColor.Red,
                    $"[VU0-JIT] pair 0x{pairIndex * 8:X4} has no emitter: upper={decoded.UpperIndex} lower={decoded.LowerIndex}");
                return;
            }

            // A pair block is a skeleton, not a function: no prologue, no epilogue, no
            // unwind record. It is jumped to with the chain's register ABI already set
            // up for it and it jumps on to the next block or to the exit block, all on
            // the frame the entry block owns.
            entry.x86DelegatePtr = JITx86ExecutableMemory.AllocateRaw(x.Code, x.Position, JITx86ExecutableMemory.PoolGroupVu);
            entry.Linear_x86DelegatePtr = linearEntryOffset > 0 ? entry.x86DelegatePtr + linearEntryOffset : entry.x86DelegatePtr;
            entry.Valid = true;
            CompiledPairCount++;
            // The profile names a sample in this block by its pair (names built once).
            if (_profilePairNames == null)
            {
                _profilePairNames = new string[_cache.Length];
                for (int i = 0; i < _profilePairNames.Length; i++)
                    _profilePairNames[i] = $"VU0 pair 0x{i * 8:X4}";
            }
            JITx86ExecutableMemory.NameRegion(entry.x86DelegatePtr, _profilePairNames[pairIndex], null);
            TracePair(pairIndex, in decoded, in entry, x);
        }

        /// <summary>
        /// Returns a live slot to its unpublished state, and tells the pair in front
        /// of it that its successor's block is gone.
        /// </summary>
        /// <summary>
        /// The catalogs were reset: every slot leads to the stop block again, so none
        /// reaches a compiled pair before the pairs' memory is released.
        /// </summary>
        public static void InvalidateAllPairs()
        {
            if (!Initialized)
                return;
            for (int i = 0; i < _cache.Length; i++)
            {
                _cache[i].Valid = false;
                _cache[i].x86DelegatePtr = _stopBlock;
                _cache[i].Linear_x86DelegatePtr = _stopBlock;
                _cache[i].Next_x86DelegatePtr = _stopBlock;
            }
        }

        public static void InvalidatePair(int pairIndex)
        {
            if (!Initialized || (uint)pairIndex >= (uint)_cache.Length)
                return;
            _cache[pairIndex].Valid = false;
            _cache[pairIndex].x86DelegatePtr = _stopBlock;
            _cache[pairIndex].Linear_x86DelegatePtr = _stopBlock;
            _cache[pairIndex].Next_x86DelegatePtr = _stopBlock;
            _cache[(pairIndex - 1) & PairIndexMask].Next_x86DelegatePtr = _stopBlock;
        }

        /// <summary>True when a live slot has a block of its own.</summary>
        public static bool IsPublished(int pairIndex) =>
            Initialized && (uint)pairIndex < (uint)_cache.Length &&
            _cache[pairIndex].x86DelegatePtr != _stopBlock;

        /// <summary>
        /// The straight-line link is the one pointer the chain does not read live: a
        /// pair caches its successor's block address so the common path is a single
        /// indirect jump. That copy has to be corrected the moment the successor's
        /// block changes, which is what this does -- the slot in front of a freshly
        /// published pair is handed the new address.
        /// </summary>
        public static void RelinkPredecessor(int pairIndex)
        {
            if (!Initialized || (uint)pairIndex >= (uint)_cache.Length)
                return;
            int predecessor = (pairIndex - 1) & PairIndexMask;
            _cache[predecessor].Next_x86DelegatePtr =
                SelectStraightLineEntry(in _cache[predecessor], in _cache[pairIndex]);
        }

        /// <summary>A link whose destination lies outside the program that owns it.</summary>
        public readonly record struct ExternalLink(int Local, int Target);

        /// <summary>
        /// Links every entry of a published program to the block of the pair that
        /// follows it, so a straight-line pair reaches its successor with one indirect
        /// jump. A link that stays inside the program is settled for good: those block
        /// addresses belong to this program and never move. A link that leaves it is
        /// resolved against whatever is published right now and returned to the caller,
        /// because a later upload can replace the pair it lands on.
        /// </summary>
        public static ExternalLink[] LinkProgram(VU0.VU_CD_ICacheEntry[] program, int[] pairIndices)
        {
            if (!Initialized || program == null || pairIndices == null)
                return Array.Empty<ExternalLink>();

            List<ExternalLink> external = new List<ExternalLink>(2);
            for (int i = 0; i < program.Length; i++)
            {
                int next = (int)program[i].NextIndex;
                int resolved = -1;
                for (int j = 0; j < pairIndices.Length; j++)
                    if (pairIndices[j] == next) { resolved = j; break; }

                if (resolved >= 0)
                {
                    program[i].Next_x86DelegatePtr =
                        SelectStraightLineEntry(in program[i], in program[resolved]);
                    continue;
                }

                program[i].Next_x86DelegatePtr =
                    SelectStraightLineEntry(in program[i], in _cache[next]);
                external.Add(new ExternalLink(i, next));
            }
            return external.ToArray();
        }

        /// <summary>
        /// Re-resolves the links that leave a program, in the program's own copy and
        /// in the live slot it occupies. A program is selected by copying its entries
        /// back into the icache, so its copy carries the block addresses that were
        /// current when it was compiled: without this, re-selecting it would undo
        /// every correction made while it was away.
        /// </summary>
        public static void RelinkExternal(VU0.VU_CD_ICacheEntry[] program, int[] pairIndices,
            ExternalLink[] links)
        {
            if (!Initialized || program == null || pairIndices == null || links == null)
                return;
            for (int i = 0; i < links.Length; i++)
            {
                int local = links[i].Local;
                IntPtr block = SelectStraightLineEntry(
                    in program[local], in _cache[links[i].Target]);
                program[local].Next_x86DelegatePtr = block;

                // Only correct the live slot while this program still owns it; another
                // upload may have taken that pair over in the meantime.
                int live = pairIndices[local];
                if (_cache[live].x86DelegatePtr == program[local].x86DelegatePtr)
                    _cache[live].Next_x86DelegatePtr = block;
            }
        }

        // ------------------------------------------------------------------------
        //  Decode
        // ------------------------------------------------------------------------
        private static void Describe(int pairIndex, in VU0.VU_ICacheEntry decoded, ref VU0.VU_CD_ICacheEntry entry)
        {
            entry.u64 = decoded.u64;
            entry.LowerIndex = decoded.LowerIndex;
            entry.I_BIT = decoded.I_BIT;
            entry.NextIndex = (uint)((pairIndex + 1) & (_cache.Length - 1));
            entry.NextPC = entry.NextIndex << 3;
            entry.FmacRead0 = decoded.FmacRead0;
            entry.FmacRead1 = decoded.FmacRead1;
            entry.FmacRead2 = decoded.FmacRead2;
            entry.FmacRead3 = decoded.FmacRead3;
        }

        // ------------------------------------------------------------------------
        //  Shared emit fragments
        // ------------------------------------------------------------------------

        private static void EmitPrologue(X64Emitter x)
        {
            x.Vzeroupper();
            for (int i = 0; i < Reg.Preserved.Length; i++)
            {
                x.Push(Reg.Preserved[i]);
                x.RecordUnwindPush(Reg.Preserved[i]);
            }
            x.SubRspImm32(Reg.FrameBytes);
            x.RecordUnwindStackAllocation(Reg.FrameBytes);

            // XMM13-15 are the host's to preserve, and the chain parks three broadcast
            // constants in them for every pair to use.
            // Nothing to spill and nothing to build: the clamp constants live in the
            // chain image and every use reads them in place, so XMM12-15 are
            // never touched and the host's copies never have to be preserved.
        }

        // call qword ptr [R14 + slot]
        private static void EmitCallRoutine(X64Emitter x, int slot)
        {
            x.Code.Add(0x41); x.Code.Add(0xFF); x.Code.Add(0x96);
            x.Code.AddI32(slot);
        }

        // jmp qword ptr [R10 + disp] -- always the authoritative pointer out of the
        // icache, so a VIF microprogram swap takes effect on the next inter-pair jump
        // without patching a single byte of emitted code.
        private static void EmitJumpThroughPair(X64Emitter x, int disp)
        {
            x.Code.Add(0x41); x.Code.Add(0xFF); x.Code.Add(0xA2);
            x.Code.AddI32(disp);
        }

        // stmxcsr / ldmxcsr [RSP + disp]
        private static void EmitMxcsr(X64Emitter x, bool load, int disp)
        {
            x.Code.Add(0x0F); x.Code.Add(0xAE); x.Code.Add(load ? (byte)0x94 : (byte)0x9C);
            x.Code.Add(0x24); x.Code.AddI32(disp);
        }
    }
}
