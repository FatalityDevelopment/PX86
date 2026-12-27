using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private struct ScannedInstruction
        {
            internal Assembly.ICacheEntry Instruction;
            internal uint Physical;
        }

        private static ScannedInstruction[] decoded = new ScannedInstruction[DefaultLinearScanLimit], scanDecoded = new ScannedInstruction[DefaultLinearScanLimit];
        private static uint[] instructionPC = new uint[DefaultLinearScanLimit], scanPC = new uint[DefaultLinearScanLimit];
        private static readonly uint[] sourceBytes = new uint[DefaultLinearScanLimit * Assembly.MaximumLength];
        private static readonly uint[] pendingTargets = new uint[DefaultLinearScanLimit * 2 + 1];
        private static readonly bool[] sectionStarts = new bool[DefaultLinearScanLimit];
        private static int pendingCount, retainedCount, byteCount;
        // Compiler-only sets, reused for each scan. No generated-code lookup.
        private static readonly AddressSet scannedPCs = new(), queuedPCs = new();

        // Addresses of the head's page as bits by page offset, the rest in a set.
        private sealed class AddressSet
        {
            internal readonly ulong[] Bits = new ulong[64];
            private readonly HashSet<uint> others = new();
            private uint page;
            internal void Clear(uint pc) { page = pc >> 12; Array.Clear(Bits); if (others.Count != 0) others.Clear(); }
            internal bool Contains(uint pc) => pc >> 12 == page
                ? (Bits[(pc & 4095) >> 6] >> (int)(pc & 63) & 1) != 0 : others.Contains(pc);
            internal bool Add(uint pc)
            {
                if (pc >> 12 != page) return others.Add(pc);
                ref ulong word = ref Bits[(pc & 4095) >> 6];
                ulong bit = 1ul << (int)(pc & 63);
                if ((word & bit) != 0) return false;
                word |= bit;
                return true;
            }
        }

        // Index of a scanned instruction by its page offset. A paged graph lies
        // in one page; another may hold several instructions with one offset.
        private static readonly ushort[] pageIndex = new ushort[4096];
        private static bool onePage;
        internal static int IndexOf(uint pc)
        {
            int index = pageIndex[pc & 4095];
            if (index < retainedCount && instructionPC[index] == pc) return index;
            return onePage ? -1 : Array.BinarySearch(instructionPC, 0, retainedCount, pc);
        }

        private static void SortScan()
        {
            if (!onePage)
            {
                Array.Sort(instructionPC, decoded, 0, retainedCount);
                for (int i = 0; i < retainedCount; i++) pageIndex[instructionPC[i] & 4095] = (ushort)i;
                return;
            }
            uint[] fromPC = instructionPC; ScannedInstruction[] from = decoded;
            uint[] toPC = scanPC; ScannedInstruction[] to = scanDecoded;
            for (int i = 0; i < retainedCount; i++) pageIndex[fromPC[i] & 4095] = (ushort)i;
            int n = 0;
            for (int word = 0; word < 64; word++)
                for (ulong left = scannedPCs.Bits[word]; left != 0; left &= left - 1)
                {
                    int offset = (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(left);
                    int source = pageIndex[offset];
                    toPC[n] = fromPC[source]; to[n] = from[source];
                    pageIndex[offset] = (ushort)n++;
                }
            instructionPC = toPC; decoded = to; scanPC = fromPC; scanDecoded = from;
        }

        private static void QueueTarget(uint target)
        {
            if (scannedPCs.Contains(target) || pendingCount >= pendingTargets.Length || !queuedPCs.Add(target))
                return;
            pendingTargets[pendingCount++] = target;
        }

        private static int Scan(uint pc, bool tail, bool split, bool singleStep,
            byte* bytes, uint* physical)
        {
            retainedCount = byteCount = pendingCount = 0;
            hookHead = false;
            scannedPCs.Clear(pc); queuedPCs.Clear(pc);
            onePage = cpu.Paging;
            uint headBase = 0;
            bool headROM = false;
            QueueTarget(pc);
            for (int pending = 0; pending < pendingCount && retainedCount < DefaultLinearScanLimit; pending++)
            {
                uint cursor = pendingTargets[pending];
                while (retainedCount < DefaultLinearScanLimit &&
                       !scannedPCs.Contains(cursor))
                {
                    bool first = retainedCount == 0;
                    // An armed hook PC is never inside a block: it ends the
                    // block before it, or is the sole instruction of its own.
                    bool hooked = !tail && Hooked(cursor);
                    if (hooked && !first) break;
                    if (hooked) hookHead = true;
                    // A paged graph is owned by its instruction page. Cross-page
                    // branches use the ordinary native dispatcher, which validates
                    // the destination translation after CR3/INVLPG without discarding
                    // otherwise unchanged native code.
                    if (!first && cpu.Paging && (cursor >> 12) != (pc >> 12)) break;
                    // Only an actually executing head resolves a missing TLB
                    // entry. Off-path CFG discovery may not raise page faults.
                    int available = cpu.memory.Fetch(cursor, bytes, physical, first);
                    // A published native head is a terminal CFG edge. Do
                    // not run the decoder again just to discover that edge.
                    if (!first && available != 0)
                    {
                        bool targetROM = physical[0] >= RAM.FLASH_BASE;
                        uint targetOffset = targetROM ? physical[0] - RAM.FLASH_BASE : physical[0];
                        JitCacheEntry* targetEntry = CacheEntry(physical[0]);
                        JitHead* target = HeadAt(physical[0]);
                        if (targetROM != headROM || unchecked(cursor - targetOffset) != headBase)
                            break;
                        // Already compiled code: a published head here, or a remembered section.
                        if (!tail && targetEntry != null && *(ulong*)targetEntry != 0 &&
                            (target != null && target->x86DelegatePtr != 0 && target->virtualPC == cursor ||
                             FindCFGSection(cursor, physical[0], out _)))
                            break;
                    }
                    // A breakpoint address is never inside a block: the block ends before it.
                    if (!first && !tail && available != 0 && cpu.BreakpointCount != 0 && cpu.HasBreakpoint(physical[0]))
                        break;
                    int decodeStatus = available == 0 ? Assembly.Truncated : 0;
                    Assembly.ICacheEntry op = default;
                    if (available != 0)
                    {
                        decodeStatus = Assembly.Fetch(bytes, available, cpu.Code32, cpu.Code32, ref op);
                        if (decodeStatus >= 0)
                            decodeStatus = Assembly.FetchRegs(bytes, available, decodeStatus, ref op);
                        if (decodeStatus >= 0 && !X64Emitter.CanEmit(op, cpu))
                            decodeStatus = Assembly.Unsupported;
                    }
                    if (decodeStatus < 0)
                    {
                        if (!first)
                            break;
                        if (available != 0 && decodeStatus != Assembly.Truncated)
                            state->PageFaultCode = -1;
                        return Error(available == 0 ? $"Xbox instruction fetch unavailable at {pc:X8}." :
                            $"Xbox IA-32 instruction unavailable at linear={pc:X8}, EIP={cpu.EIP:X8}, bytes={Convert.ToHexString(new ReadOnlySpan<byte>(bytes, available))}, decode={decodeStatus}.",
                            decodeStatus == Assembly.INVALID ? CPU.UnknownInstruction : CPU.HardwareUnavailable);
                    }
                    bool crossing = cpu.Paging && ((ulong)(cursor & 4095) + op.Length > 4096);
                    if (!first && crossing) break;
                    bool rom = physical[0] >= RAM.FLASH_BASE;
                    uint offset = rom ? physical[0] - RAM.FLASH_BASE : physical[0];
                    if (first)
                    {
                        SelectCache(pc, physical[0]);
                        headBase = unchecked(pc - offset);
                        headROM = rom;
                    }
                    if (split && (op.Lock != 0 || op.Memory != 0 && op.Index == Assembly.OpIndexes.ASM_XCHG))
                        return Error($"Xbox atomic split memory operation unavailable at {pc:X8}.");
                    // PX86 scheduler unit: one decoded instruction execution.
                    // REP is restartable and consumes one unit per executed element.
                    op.Cycles = 1;
                    scannedPCs.Add(cursor);
                    instructionPC[retainedCount] = cursor;
                    decoded[retainedCount++] = new ScannedInstruction { Instruction = op, Physical = physical[0] };
                    if (!tail)
                    {
                        for (int i = 0; i < op.Length; i++)
                            sourceBytes[byteCount++] = physical[i];
                        MarkCode(physical[0]);
                    }
                    uint next = cpu.NextPC(cursor, op.Length);
                    if (singleStep || split || crossing || hooked)
                        break;
                    if (!tail && DirectBranch(op))
                    {
                        QueueTarget(cpu.BranchPC(cursor, op));
                        if (!ConditionalBranch(op)) break;
                        // Only the taken destination is an independent entry.
                        // Keep decoding the ordinary fallthrough in this section.
                        if (next != (ulong)cursor + op.Length) break;
                        cursor = next;
                        continue;
                    }
                    if (!tail && X64Emitter.Terminal(op) && HasContinuation(op))
                    {
                        QueueTarget(next);
                        if (DirectCall(op)) QueueTarget(cpu.BranchPC(cursor, op));
                    }
                    if (X64Emitter.Terminal(op) || next != (ulong)cursor + op.Length)
                        break;
                    cursor = next;
                }
                if (tail)
                    break;
            }
            state->PageFaultCode = -1;
            if (retainedCount == 0)
                return Error($"Xbox instruction fetch unavailable at {pc:X8}.");
            SortScan();
            Array.Clear(sectionStarts, 0, retainedCount);
            sectionStarts[0] = true;
            int head = IndexOf(pc);
            sectionStarts[head] = true;
            for (int i = 0; i < retainedCount; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                uint next = cpu.NextPC(instructionPC[i], op.Length);
                // REP and port I/O can resume at the same instruction. Give
                // those edges a native entry even if reached by fallthrough.
                if (op.Index is Assembly.OpIndexes.ASM_IN or Assembly.OpIndexes.ASM_INS or Assembly.OpIndexes.ASM_OUTS ||
                    op.Repeat != 0 && op.Index is (Assembly.OpIndexes.ASM_MOVS or Assembly.OpIndexes.ASM_STOS or
                    Assembly.OpIndexes.ASM_LODS or Assembly.OpIndexes.ASM_CMPS or Assembly.OpIndexes.ASM_SCAS))
                    sectionStarts[i] = true;
                if (i + 1 < retainedCount && (next != instructionPC[i + 1] ||
                    X64Emitter.Terminal(op) && !ConditionalBranch(op)))
                    sectionStarts[i + 1] = true;
                if (!tail && (DirectBranch(op) || DirectCall(op)))
                {
                    int target = IndexOf(cpu.BranchPC(instructionPC[i], op));
                    if (target >= 0)
                        sectionStarts[target] = true;
                    if (DirectCall(op))
                    {
                        target = IndexOf(next);
                        if (target >= 0)
                            sectionStarts[target] = true;
                    }
                }
            }
            return 0;
        }
    }
}
