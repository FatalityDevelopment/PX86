using System;
using System.Collections.Generic;
using Assembly = PX86.Gekko;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public static unsafe class X86BlockScanner
    {
        // Short callees are retained in their caller. Larger ones use their
        // own head rather than duplicating their CFG and every instruction
        // owner in each caller.
        internal const int MaxInlineCompiledCallInstructions = 16;

        public sealed class Block
        {
            public uint Address { get; internal set; }
            public uint PhysicalPage { get; internal set; }
            public int BackingIndex { get; internal set; }
            // Indices are CFG instruction slots, not virtual-address displacements.
            // This allows a linked B to include a callee on another physical page
            // without manufacturing an enormous block of intervening instructions.
            public uint[] Addresses { get; internal set; } = [];
            public Assembly.ICacheEntry[] Instructions { get; internal set; } = [];
            public uint[] SourceWords { get; internal set; } = [];
            public int[] SourceBackings { get; internal set; } = [];
            public uint[] SourceIndices { get; internal set; } = [];
            public bool[] Retained { get; internal set; } = [];
            public bool[] Emitted { get; internal set; } = [];
            // Source instruction indexes at which a *taken* backwards branch
            // closes a read-only polling loop. Unlike MIPS there is no delay slot.
            public bool[] PollingBackedges { get; internal set; } = [];
            // One loop-invariant watched load; -1 means not classified.
            public int[] PollingWatchRegisters { get; internal set; } = [];
            public bool[] PollingInstructions { get; internal set; } = [];
            public int RetainedCount { get; internal set; }
            public uint[] InlineReturnTargets { get; internal set; } = [];
            public bool EndsInTerminal { get; internal set; }
            public uint EndAddress => RetainedCount == 0 ? Address : unchecked(Addresses[RetainedCount - 1] + 4);
            public int IndexOf(uint pc) => Array.BinarySearch(Addresses, 0, RetainedCount, pc);
        }

        // Compile-time scratch, retained by the compilation thread as in EE.
        // No guest mapping or published native head retains these buffers.
        // Standalone scans still return independently owned result arrays.
        [ThreadStatic] private static ScannerWorkspace? workspace;
        private sealed class ScannerWorkspace
        {
            internal readonly Dictionary<uint, TLB.MapEntry> Pages = new();
            internal readonly List<uint> Retained = new();
            internal readonly HashSet<uint> Queued = new();
            internal readonly Stack<uint> Pending = new();
            internal readonly List<uint> Returns = new();
            internal readonly Block Result = new();
            // The instructions of this scan as it finds them, and their places in address order.
            internal Assembly.ICacheEntry[] Decoded = [];
            internal int[] Order = [];
        }

        // The EE/IOP scan ceiling limits *retained guest instructions*.
        // It does not restrict source addresses to the initial physical page,
        // and direct B/BL/BC edges are not automatically block terminals.
        public static int Scan(Gekko cpu, uint address, int maximumInstructions, out Block? block, bool reuse = false)
        {
            block = null;
            if ((address & 3) != 0 || maximumInstructions <= 0 || cpu.runState == null)
                return Gekko.HardwareUnavailable;
            int first = cpu.tlb.Translate(address, false, true, out TLB.MapEntry firstMap, out uint firstOffset);
            if (first != 0) return first;
            if (firstMap.ramType > TLB.RAM_TYPE_CACHED || firstMap.mem32 == null ||
                (uint)firstMap.backingIndex >= (uint)cpu.tlb.tableHandles.Length)
                return Gekko.HardwareUnavailable;

            ScannerWorkspace work = workspace ??= new();
            Dictionary<uint, TLB.MapEntry> pages = work.Pages;
            pages.Clear();
            pages.Add(address >> 12, firstMap);
            uint originalExceptionCause = cpu.runState->ExceptionCause;

            // Match EE branch discovery: forward branches may extend the CFG,
            // but an existing compiled target uses its native chain entry.
            // Retain short compiled calls to avoid adding chain transitions
            // around small bodies. Physical instruction owners still invalidate
            // every compiled head that includes changed source words.

            List<uint> retained = work.Retained;
            HashSet<uint> queued = work.Queued;
            Stack<uint> pending = work.Pending;
            List<uint> returns = work.Returns;
            retained.Clear(); queued.Clear(); pending.Clear(); returns.Clear();
            retained.EnsureCapacity(maximumInstructions);
            if (work.Decoded.Length < maximumInstructions)
            {
                work.Decoded = new Assembly.ICacheEntry[maximumInstructions];
                work.Order = new int[maximumInstructions];
            }
            queued.EnsureCapacity(maximumInstructions);
            bool hasBranch = false;
            pending.Push(address);
            queued.Add(address);

            void Queue(uint target, bool branchTarget = false, bool callTarget = false)
            {
                if ((target & 3) != 0) return;
                if (branchTarget && target != address)
                {
                    if (queued.Contains(target)) return;
                    if (!pages.TryGetValue(target >> 12, out TLB.MapEntry mapping))
                    {
                        int translation = cpu.tlb.Translate(target, false, true, out mapping, out _);
                        cpu.runState->ExceptionCause = originalExceptionCause;
                        if (translation != 0) return;
                        pages.Add(target >> 12, mapping);
                    }
                    // A callee in another instruction mapping can be
                    // replaced independently. Link to its own physical head
                    // so replacing it only invalidates its own compiled code.
                    if (callTarget && (mapping.backingIndex != firstMap.backingIndex ||
                        mapping.vBase != firstMap.vBase)) return;
                    Gekko.JitICacheEntry* cache = Gekko.RegionJitCache(mapping.backingIndex);
                    uint index = unchecked(target - mapping.vBase) >> 2;
                    if (cache != null && index < cpu.tlb.tableHandles[mapping.backingIndex].words &&
                        cache[index].x86DelegatePtr != 0 && cache[index].x86PC == target &&
                        (!callTarget || cache[index].isLongBlock)) return;
                }
                if (queued.Add(target)) pending.Push(target);
            }

            // The callee is a short run of instructions that ends in its return and calls nothing.
            bool SmallLeaf(uint target)
            {
                if ((target & 3) != 0) return false;
                if (!pages.TryGetValue(target >> 12, out TLB.MapEntry mapping))
                {
                    int translation = cpu.tlb.Translate(target, false, true, out mapping, out _);
                    cpu.runState->ExceptionCause = originalExceptionCause;
                    if (translation != 0) return false;
                    pages.Add(target >> 12, mapping);
                }
                if (mapping.mem32 == null || (uint)mapping.backingIndex >= (uint)cpu.tlb.tableHandles.Length) return false;
                uint index = unchecked(target - mapping.vBase) >> 2;
                var table = cpu.tlb.tableHandles[mapping.backingIndex];
                for (int i = 0; i < MaxInlineCompiledCallInstructions && index + i < table.words; i++)
                {
                    uint raw = table.backing32[index + i];
                    if (raw == 0x4E800020) return true;
                    if (raw >> 26 == 18 || raw >> 26 == 19) return false;
                }
                return false;
            }

            while (pending.Count != 0 && retained.Count < maximumInstructions)
            {
                uint pc = pending.Pop();
                if (!pages.TryGetValue(pc >> 12, out TLB.MapEntry map))
                {
                    int translation = cpu.tlb.Translate(pc, false, true, out map, out _);
                    // CFG discovery is not execution. A speculative off-path
                    // instruction fetch must not leave an ISI cause in the CPU.
                    cpu.runState->ExceptionCause = originalExceptionCause;
                    if (translation != 0) continue; // External native-chain edge.
                    pages.Add(pc >> 12, map);
                }
                if (map.ramType > TLB.RAM_TYPE_CACHED || map.mem32 == null ||
                    (uint)map.backingIndex >= (uint)cpu.tlb.tableHandles.Length)
                    continue;
                uint offset = unchecked(pc - map.vBase);
                var table = cpu.tlb.tableHandles[map.backingIndex];
                uint indexInBacking = offset >> 2;
                if (indexInBacking >= table.words)
                {
                    if (pc == address) return Gekko.HardwareUnavailable;
                    continue;
                }
                uint raw = table.backing32[indexInBacking];
                int firstWord = (uint)map.backingIndex < (uint)Gekko.RegionFirstWords.Length ? Gekko.RegionFirstWords[map.backingIndex] : -1;
                if (firstWord < 0) continue;
                // A word with a breakpoint is never compiled: it is an exit, and arriving there
                // runs it in the interpreter (ChainRecompile).
                if (cpu.BreakpointCount != 0 && cpu.Breakpoints[firstWord + indexInBacking].OpType != 0)
                {
                    if (pc == address) return Gekko.HardwareUnavailable;
                    continue;
                }
                int opIndex = Assembly.Fetch(raw);
                if (opIndex < 0)
                {
                    if (pc == address)
                    {
                        cpu.LastError = $"Gekko JIT instruction unavailable at 0x{pc:X8}: 0x{raw:X8}, decode {opIndex}.";
                        return opIndex == Gekko.UnknownInstruction ? Gekko.UnknownInstruction : Gekko.HardwareUnavailable;
                    }
                    continue;
                }
                ref Assembly.ICacheEntry op = ref work.Decoded[retained.Count];
                int width;
                fixed (Assembly.ICacheEntry* decodedOp = &op)
                    width = Assembly.FetchRegs(raw, opIndex, decodedOp);
                if (width != 4)
                {
                    if (pc == address)
                    {
                        cpu.LastError = $"Gekko JIT decode unavailable at 0x{pc:X8}: 0x{raw:X8}.";
                        return Gekko.HardwareUnavailable;
                    }
                    continue;
                }
                work.Order[retained.Count] = retained.Count;
                retained.Add(pc);
                if (X86ControlFlowRules.IsBranch(opIndex)) hasBranch = true;

                if (opIndex == Assembly.OpIndexes.ASM_B)
                {
                    uint target = X86ControlFlowRules.DirectTarget(pc, in op);
                    bool retain = op.LK != 0 ? SmallLeaf(target) : target > pc;
                    if (op.LK != 0)
                    {
                        uint continuation = unchecked(pc + 4);
                        if (retain && !returns.Contains(continuation)) returns.Add(continuation);
                        Queue(continuation);
                    }
                    // Only short callees, in either address direction: a call and
                    // its return link natively, while a copy of a larger callee in
                    // every caller overflows the host's instruction caches.
                    // A backward non-call edge reuses a retained local target
                    // or chains to its head; it does not grow the CFG backwards.
                    if (retain)
                        Queue(target, true, op.LK != 0);
                    continue;
                }
                if (opIndex == Assembly.OpIndexes.ASM_BC)
                {
                    // BO=20 is an unconditional direct branch; its sequential
                    // successor is dead unless another reachable edge owns it.
                    if ((op.BO & 20) != 20) Queue(unchecked(pc + 4));
                    uint target = X86ControlFlowRules.DirectTarget(pc, in op);
                    if (target > pc) Queue(target, true);
                    continue;
                }
                if (opIndex is Assembly.OpIndexes.ASM_BCLR or Assembly.OpIndexes.ASM_BCCTR)
                {
                    if ((op.BO & 20) != 20) Queue(unchecked(pc + 4));
                    continue;
                }
                // DCBI and TLBSYNC retain a retirement boundary but cannot
                // change the mapping of the following instruction.
                if (opIndex is Assembly.OpIndexes.ASM_DCBI or Assembly.OpIndexes.ASM_TLBSYNC ||
                    !X86ControlFlowRules.IsTerminalForCFG(in op, pc))
                    Queue(unchecked(pc + 4));
            }
            if (retained.Count == 0) return Gekko.HardwareUnavailable;

            int count = retained.Count;
            Block result = reuse ? work.Result : new Block();
            if (result.Addresses.Length < count)
            {
                int capacity = reuse ? maximumInstructions : count;
                result.Addresses = new uint[capacity];
                result.Instructions = new Assembly.ICacheEntry[capacity];
                result.SourceWords = new uint[capacity];
                result.SourceBackings = new int[capacity];
                result.SourceIndices = new uint[capacity];
                result.Retained = new bool[capacity];
                result.Emitted = new bool[capacity];
                result.PollingBackedges = new bool[capacity];
                result.PollingWatchRegisters = new int[capacity];
                result.PollingInstructions = new bool[capacity];
            }
            uint[] addresses = result.Addresses;
            retained.CopyTo(addresses, 0);
            Array.Sort(addresses, work.Order, 0, count);
            var decoded = result.Instructions;
            uint[] words = result.SourceWords;
            int[] sourceBackings = result.SourceBackings;
            uint[] sourceIndices = result.SourceIndices;
            // Copy each decoded instruction to its sorted CFG slot, using one
            // map per page.
            for (int i = 0; i < count;)
            {
                uint page = addresses[i] >> 12;
                TLB.MapEntry map = pages[page];
                do
                {
                    uint index = unchecked(addresses[i] - map.vBase) >> 2;
                    decoded[i] = work.Decoded[work.Order[i]];
                    words[i] = decoded[i].Raw32;
                    sourceBackings[i] = map.backingIndex;
                    sourceIndices[i] = index;
                    i++;
                } while (i < count && addresses[i] >> 12 == page);
            }
            // The EE/IOP wait-watcher allows a short backward loop of reads,
            // comparisons and logical instructions. Gekko also requires a
            // non-CTR, non-linking branch: BC can otherwise mutate CTR/LR.
            // Loops that write memory, read time-base, alter SPRs or contain
            // unknown CFG edges never receive a native idle classification.
            bool[] pollingBackedges = result.PollingBackedges;
            int[] pollingWatchRegisters = result.PollingWatchRegisters;
            bool[] pollingInstructions = result.PollingInstructions;
            Array.Clear(pollingBackedges, 0, count);
            Array.Clear(pollingInstructions, 0, count);
            Array.Fill(pollingWatchRegisters, -1, 0, count);
            for (int i = 0; i < count; i++)
            {
                ref readonly Assembly.ICacheEntry branch = ref decoded[i];
                if (branch.Index is not (Assembly.OpIndexes.ASM_B or Assembly.OpIndexes.ASM_BC) ||
                    branch.LK != 0 || (branch.Index == Assembly.OpIndexes.ASM_BC && (branch.BO & 4) == 0))
                    continue;
                uint target = X86ControlFlowRules.DirectTarget(addresses[i], in branch);
                if (target >= addresses[i]) continue;
                int firstIndex = Array.BinarySearch(addresses, 0, count, target);
                if (firstIndex < 0 || firstIndex >= i) continue;
                bool valid = true;
                bool hasRead = false;
                int watchRegister = -1;
                for (int j = firstIndex; j <= i; j++)
                {
                    if (j != firstIndex && addresses[j] != unchecked(addresses[j - 1] + 4))
                    { valid = false; break; }
                    ref readonly Assembly.ICacheEntry instruction = ref decoded[j];
                    if (j == i) continue;
                    switch (instruction.Index)
                    {
                        case Assembly.OpIndexes.ASM_LBZ:
                        case Assembly.OpIndexes.ASM_LHZ:
                        case Assembly.OpIndexes.ASM_LHA:
                        case Assembly.OpIndexes.ASM_LWZ:
                        case Assembly.OpIndexes.ASM_LBZX:
                        case Assembly.OpIndexes.ASM_LHZX:
                        case Assembly.OpIndexes.ASM_LHAX:
                        case Assembly.OpIndexes.ASM_LWZX:
                            if (watchRegister >= 0) { valid = false; break; }
                            hasRead = true;
                            watchRegister = instruction.Rd;
                            break;
                        case Assembly.OpIndexes.ASM_AND:
                        case Assembly.OpIndexes.ASM_ANDC:
                        case Assembly.OpIndexes.ASM_ANDI_:
                        case Assembly.OpIndexes.ASM_ANDIS_:
                        case Assembly.OpIndexes.ASM_OR:
                        case Assembly.OpIndexes.ASM_ORI:
                        case Assembly.OpIndexes.ASM_ORIS:
                        case Assembly.OpIndexes.ASM_XOR:
                        case Assembly.OpIndexes.ASM_XORI:
                        case Assembly.OpIndexes.ASM_XORIS:
                        case Assembly.OpIndexes.ASM_NOR:
                        case Assembly.OpIndexes.ASM_RLWINM:
                        case Assembly.OpIndexes.ASM_CMP:
                        case Assembly.OpIndexes.ASM_CMPI:
                        case Assembly.OpIndexes.ASM_CMPL:
                        case Assembly.OpIndexes.ASM_CMPLI:
                            break;
                        case Assembly.OpIndexes.ASM_BC:
                            // A conditional exit may leave a polling loop; it
                            // must not decrement CTR or modify LR, and must
                            // transfer *out* of the loop when taken.
                            if (instruction.LK != 0 || (instruction.BO & 4) == 0)
                            { valid = false; break; }
                            uint exit = X86ControlFlowRules.DirectTarget(addresses[j], in instruction);
                            if (exit >= addresses[firstIndex] && exit <= addresses[i])
                                valid = false;
                            break;
                        default:
                            // PowerPC NOP = ORI r0,r0,0 and is already allowed.
                            valid = false;
                            break;
                    }
                    if (!valid) break;
                }
                if (!valid || !hasRead) continue;
                // The effective address of every polling load must be loop
                // invariant. A loop which advances its pointer on every turn
                // is processing a stream, not polling one hardware condition.
                uint writtenGprs = 0;
                for (int j = firstIndex; j < i; j++)
                {
                    ref readonly Assembly.ICacheEntry instruction = ref decoded[j];
                    if (words[j] == 0x60000000) continue; // PPC architectural NOP
                    switch (instruction.Index)
                    {
                        case Assembly.OpIndexes.ASM_LBZ:
                        case Assembly.OpIndexes.ASM_LHZ:
                        case Assembly.OpIndexes.ASM_LHA:
                        case Assembly.OpIndexes.ASM_LWZ:
                        case Assembly.OpIndexes.ASM_LBZX:
                        case Assembly.OpIndexes.ASM_LHZX:
                        case Assembly.OpIndexes.ASM_LHAX:
                        case Assembly.OpIndexes.ASM_LWZX:
                            writtenGprs |= 1u << instruction.Rd;
                            break;
                        case Assembly.OpIndexes.ASM_AND:
                        case Assembly.OpIndexes.ASM_ANDC:
                        case Assembly.OpIndexes.ASM_ANDI_:
                        case Assembly.OpIndexes.ASM_ANDIS_:
                        case Assembly.OpIndexes.ASM_OR:
                        case Assembly.OpIndexes.ASM_ORI:
                        case Assembly.OpIndexes.ASM_ORIS:
                        case Assembly.OpIndexes.ASM_XOR:
                        case Assembly.OpIndexes.ASM_XORI:
                        case Assembly.OpIndexes.ASM_XORIS:
                        case Assembly.OpIndexes.ASM_NOR:
                        case Assembly.OpIndexes.ASM_RLWINM:
                            writtenGprs |= 1u << instruction.Ra;
                            break;
                    }
                }
                uint initializedGprs = ~writtenGprs;
                for (int j = firstIndex; j < i; j++)
                {
                    ref readonly Assembly.ICacheEntry instruction = ref decoded[j];
                    if (words[j] == 0x60000000) continue;
                    if (instruction.Index is Assembly.OpIndexes.ASM_LBZ or Assembly.OpIndexes.ASM_LHZ or
                        Assembly.OpIndexes.ASM_LHA or Assembly.OpIndexes.ASM_LWZ or
                        Assembly.OpIndexes.ASM_LBZX or Assembly.OpIndexes.ASM_LHZX or
                        Assembly.OpIndexes.ASM_LHAX or Assembly.OpIndexes.ASM_LWZX)
                    {
                        if ((instruction.Ra != 0 && (writtenGprs & (1u << instruction.Ra)) != 0) ||
                            (instruction.Index is Assembly.OpIndexes.ASM_LBZX or Assembly.OpIndexes.ASM_LHZX or
                             Assembly.OpIndexes.ASM_LHAX or Assembly.OpIndexes.ASM_LWZX) &&
                            (writtenGprs & (1u << instruction.Rb)) != 0)
                        { valid = false; break; }
                        initializedGprs |= 1u << instruction.Rd;
                        continue;
                    }
                    bool readsSource = instruction.Index is Assembly.OpIndexes.ASM_AND or
                        Assembly.OpIndexes.ASM_ANDC or Assembly.OpIndexes.ASM_ANDI_ or
                        Assembly.OpIndexes.ASM_ANDIS_ or Assembly.OpIndexes.ASM_OR or
                        Assembly.OpIndexes.ASM_ORI or Assembly.OpIndexes.ASM_ORIS or
                        Assembly.OpIndexes.ASM_XOR or Assembly.OpIndexes.ASM_XORI or
                        Assembly.OpIndexes.ASM_XORIS or Assembly.OpIndexes.ASM_NOR or
                        Assembly.OpIndexes.ASM_RLWINM;
                    if (readsSource)
                    {
                        if ((initializedGprs & (1u << instruction.Rd)) == 0)
                        { valid = false; break; }
                        bool binary = instruction.Index is Assembly.OpIndexes.ASM_AND or
                            Assembly.OpIndexes.ASM_ANDC or Assembly.OpIndexes.ASM_OR or
                            Assembly.OpIndexes.ASM_XOR or Assembly.OpIndexes.ASM_NOR;
                        if (binary && (initializedGprs & (1u << instruction.Rb)) == 0)
                        { valid = false; break; }
                        initializedGprs |= 1u << instruction.Ra;
                    }
                    else if (instruction.Index is Assembly.OpIndexes.ASM_CMP or Assembly.OpIndexes.ASM_CMPI or
                             Assembly.OpIndexes.ASM_CMPL or Assembly.OpIndexes.ASM_CMPLI)
                    {
                        if ((initializedGprs & (1u << instruction.Ra)) == 0 ||
                            (instruction.Index is Assembly.OpIndexes.ASM_CMP or Assembly.OpIndexes.ASM_CMPL) &&
                            (initializedGprs & (1u << instruction.Rb)) == 0)
                        { valid = false; break; }
                    }
                }
                if (!valid) continue;
                pollingBackedges[i] = true;
                pollingWatchRegisters[i] = watchRegister;
                for (int j = firstIndex; j <= i; j++) pollingInstructions[j] = true;
            }
            result.Address = address;
            result.PhysicalPage = (firstMap.pBase + firstOffset) >> 12;
            result.BackingIndex = firstMap.backingIndex;
            result.RetainedCount = count;
            result.InlineReturnTargets = returns.ToArray();
            result.EndsInTerminal = hasBranch;
            Array.Fill(result.Retained, true, 0, count);
            Array.Clear(result.Emitted, 0, count);
            block = result;
            return 0;
        }
    }
}
