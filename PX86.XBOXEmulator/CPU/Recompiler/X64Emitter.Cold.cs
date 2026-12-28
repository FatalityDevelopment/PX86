using Assembly = PX86.x86ia32;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private readonly List<(int At, int Target, bool Relax)> relocations = new(4096);
        private readonly record struct MemoryFault(int Branch, uint PC, int Retired, int Status);
        private readonly record struct DataRefill(int Branch, int Retry, uint PC, int Retired, bool Write);
        private readonly List<MemoryFault> coldFaults = new(256);
        private readonly record struct GuardLines(int Branch, int Resume, uint PC, int Retired, bool Write, int Width);
        private readonly List<GuardLines> coldGuardLines = new(256);
        private readonly List<DataRefill> coldRefills = new(256);
        private readonly record struct BusOperand(int Branch, int RAMEntry, int After,
            Assembly.ICacheEntry Op, uint PC, int Width, int Retired, bool Continue);
        private readonly List<BusOperand> coldBus = new(256);
        private int pendingColdBus = -1;
        private readonly record struct StringReadOperand(int Branch, int After, uint PC,
            int Width, int Retired, int Register, bool FPActive);
        private readonly List<StringReadOperand> coldStringReads = new(64);
        private readonly List<(int Branch, uint PC)> coldBudget = new(256);
        private readonly Dictionary<uint, int> budgetExits = new(256);
        private readonly Dictionary<(uint, int, int), int> faultExits = new(256);

        private void EmitColdStringRead(in StringReadOperand operand)
        {
            Patch(operand.Branch, Position);
            StateMem(0x89, 9, 92); StateI(664, (uint)(operand.Width * 8));
            Emit(0x4C, 0x8D, 0x15); int resume = Position; U32(0);
            StateMem(0x89, 10, 14784, true);
            MovI(15, operand.PC); Charge(operand.Retired); Exit(CPU.BusRead);
            Patch(resume, Position, relax: false);
            StateI(128, 0); StateI(14784, 0); StateI(14788, 0);
            // The original section still owns its static retirement prefix.
            // Offset the already-published prefix before rejoining it. REP
            // index/count updates and RAM code invalidation remain in the
            // original emitted instruction, and occur only after the read.
            if (operand.Retired != 0)
            {
                GroupI(0, 14, (uint)operand.Retired);
            }
            RestoreFlags();
            if (operand.FPActive)
            {
                // The bus exit restored host FP. Reestablish guest FP if
                // subsequent instructions in this section assume it is live.
                bool previous = fpActivationEmitted;
                fpActivationEmitted = false;
                EnsureGuestFP();
                fpActivationEmitted = previous;
            }
            Prefix(operand.Width * 8);
            StateMem(operand.Width == 1 ? (byte)0x8A : (byte)0x8B, operand.Register, 88);
            Jump(operand.After);
        }


        private void EmitColdBus(in BusOperand operand)
        {
            var op = operand.Op;
            uint pc = operand.PC;
            int retired = operand.Retired;
            Patch(operand.Branch, Position);
            // The TLB has already checked the complete operand against the
            // page boundary, so alias canonicalization cannot wrap a word.
            GroupI(7, 9, RAM.RAM_APERTURE); int low = Jcc(2);
            Emit(0x45, 0x8D, 0xB9); U32(0x10000000);
            GroupI(7, 15, RAM.RAM_APERTURE); int device = Jcc(3);
            Patch(low, Position);
            GroupI(4, 9, RAM.RAM_MASK); Jump(operand.RAMEntry);
            Patch(device, Position);
            if (op.WritesMemory == 0 && cpu!.HasROM)
            {
                GroupI(7, 9, RAM.FLASH_BASE); int below = Jcc(2);
                StateMem(0x8B, 13, 80, true); GroupI(5, 9, RAM.FLASH_BASE);
                Jump(operand.RAMEntry); Patch(below, Position);
            }
            StateMem(0x89, 9, 92); StateI(664, (uint)(operand.Width * 8));
            bool read = op.WritesMemory == 0 || op.Index is not
                (Assembly.OpIndexes.ASM_MOV or Assembly.OpIndexes.ASM_SETCC);
            if (read)
            {
                Emit(0x4C, 0x8D, 0x15); int resume = Position; U32(0);
                StateMem(0x89, 10, 14784, true);
                MovI(15, pc); Charge(retired); Exit(CPU.BusRead);
                Patch(resume, Position, relax: false);
                StateI(128, 0); StateI(14784, 0); StateI(14788, 0);
            }
            else StateI(88, 0);
            Emit(0x4D, 0x8D, 0x6C, 0x24, 88);
            MovI(9, 0); RestoreFlags();
            MemoryInstruction(op, pc, read ? 0 : retired);
            StateMem(0x8B, 13, 48, true);
            int count = read ? 1 : retired + 1;
            SaveFlags();
            if (op.WritesMemory != 0)
            {
                StateI(668, pc); StateI(672, op.Cycles);
                MovI(15, cpu!.NextPC(pc, op.Length)); Charge(count); Exit(CPU.BusWrite);
                return;
            }
            if (operand.Continue)
            {
                TestState(12772, uint.MaxValue); int trace = Jcc(5);
                TestState(408, 0x100); int trap = Jcc(5);
                TestState(12724, uint.MaxValue); int irq = Jcc(5);
                StateMem(0x8B, 10, 12832); RR(0x85, 10, 10); int ack = Jcc(9);
                if (retired != 0)
                {
                    GroupI(0, 14, (uint)retired);
                }
                RestoreFlags(); Jump(operand.After);
                Patch(trace, Position); Patch(trap, Position);
                Patch(irq, Position); Patch(ack, Position);
            }
            MovI(15, cpu!.NextPC(pc, op.Length)); Charge(count); Exit(CPU.InterruptBoundary);
        }


        private void GuardMemoryFault(int condition, uint pc, int retired, int status)
            => coldFaults.Add(new(condition < 0 ? Jump() : Jcc(condition), pc, retired, status));

        // R9D = physical RAM offset of the access, flags saved, R15 free. Test
        // the guard line bits of the first and last byte (CPU.GpuResultLinesOffset);
        // only a marked line leaves the chain, otherwise resume the access.
        private void EmitGuardLines()
        {
            if (coldGuardLines.Count == 0) return;
            GuardLines[] guards = coldGuardLines.ToArray(); coldGuardLines.Clear();
            foreach (GuardLines guard in guards)
            {
                Patch(guard.Branch, Position);
                EmitWatchTest(in guard);
                // The page's GPU bits: a watched page without them is done.
                Emit(0x45, 0x89, 0xCF); // MOV R15D,R9D
                Emit(0x41, 0xC1, 0xEF, 0x0C); // SHR R15D,12
                Emit(0x4D, 0x03, 0x7C, 0x24, 112); // ADD R15,[R12+CodePages]
                Emit(0x41, 0xF6, 0x07, guard.Write ? (byte)0x18 : (byte)0x08); // TEST BYTE [R15],flags
                Patch(Jcc(4), guard.Resume);
                List<int> hits = Branches();
                // A wide operand (FXSAVE and the like) may span inner lines: exit.
                if (guard.Width > 64) hits.Add(Jump());
                else
                {
                    for (int end = 0; end < (guard.Width > 1 ? 2 : 1); end++)
                    {
                        if (end == 0) Emit(0x45, 0x89, 0xCF); // MOV R15D,R9D
                        else { Emit(0x45, 0x8D, 0x79, (byte)(guard.Width - 1)); } // LEA R15D,[R9+width-1]
                        Emit(0x41, 0xC1, 0xEF, 0x06); // SHR R15D,6
                        Emit(0x45, 0x0F, 0xA3, 0xBC, 0x24); U32(CPU.GpuResultLinesOffset); // BT [R12+lines],R15D
                        hits.Add(Jcc(2));
                        if (guard.Write)
                        {
                            Emit(0x45, 0x0F, 0xA3, 0xBC, 0x24); U32(CPU.GpuSourceLinesOffset);
                            hits.Add(Jcc(2));
                        }
                    }
                    Jump(guard.Resume);
                }
                // The exit carries the operand width (BusWidth, bits) so the
                // console can tell a pending-result line from a GPU-source line.
                foreach (int hit in hits) Patch(hit, Position);
                StateI(664, (uint)(guard.Width * 8));
                MovI(15, guard.PC);
                MovI(10, (uint)guard.Retired);
                Exit(CPU.GpuResultSync);
            }
        }

        // A page watched in this access's direction (Debugger.MemoryWatches): the
        // operand's bytes [R9D, R9D+width) are tested in the page's watch slot
        // (one bit per byte, the write bitmap 512 bytes after the read one;
        // clamped to the page). A watched byte leaves the chain before the
        // instruction (CPU.MemoryWatch) unless the pass armed for this
        // instruction's PC lets it through. Otherwise continue to the GPU test.
        // Only RAX/RCX/RDX are used, saved around the test; flags are saved.
        private void EmitWatchTest(in GuardLines guard)
        {
            Emit(0x45, 0x89, 0xCF); // MOV R15D,R9D
            Emit(0x41, 0xC1, 0xEF, 0x0C); // SHR R15D,12
            Emit(0x4D, 0x03, 0x7C, 0x24, 112); // ADD R15,[R12+CodePages]
            Emit(0x41, 0xF6, 0x07, guard.Write ? (byte)0x40 : (byte)0x20); // TEST BYTE [R15],watch
            int unwatched = Jcc(4);
            Emit(0x50, 0x51, 0x52); // PUSH RAX/RCX/RDX
            Emit(0x44, 0x89, 0xC8); // MOV EAX,R9D
            Emit(0xC1, 0xE8, 0x0C); // SHR EAX,12
            Emit(0x41, 0x8B, 0x84, 0x84); U32(CPU.WatchDirectoryOffset); // MOV EAX,[R12+RAX*4+directory]
            Emit(0x49, 0x03, 0x84, 0x24); U32(CPU.WatchPoolOffset); // ADD RAX,[R12+pool]
            if (guard.Write) { Emit(0x48, 0x05); U32(512); } // ADD RAX,512
            Emit(0x44, 0x89, 0xC9); // MOV ECX,R9D
            Emit(0x81, 0xE1); U32(0xFFF); // AND ECX,0FFFh
            Emit(0x8D, 0x91); U32((uint)guard.Width); // LEA EDX,[RCX+width]
            Emit(0x81, 0xFA); U32(4096); // CMP EDX,4096
            int inPage = Jcc(6); // JBE
            Emit(0xBA); U32(4096); // MOV EDX,4096
            Patch(inPage, Position);
            int loop = Position;
            Emit(0x0F, 0xA3, 0x08); // BT [RAX],ECX
            int hit = Jcc(2); // JC
            Emit(0xFF, 0xC1); // INC ECX
            Emit(0x39, 0xD1); // CMP ECX,EDX
            Patch(Jcc(2), loop); // JB loop
            Emit(0x5A, 0x59, 0x58); // POP RDX/RCX/RAX
            int miss = Jump();
            Patch(hit, Position);
            Emit(0x5A, 0x59, 0x58);
            // The stopped instruction running once past its watches.
            Emit(0x41, 0xBF); U32(guard.PC); // MOV R15D,pc
            Emit(0x49, 0x0F, 0xBA, 0xEF, 0x20); // BTS R15,32
            Emit(0x4D, 0x3B, 0xBC, 0x24); U32(CPU.WatchPassOffset); // CMP R15,[R12+pass]
            int stop = Jcc(5);
            Patch(miss, Position);
            Patch(unwatched, Position);
            int after = Jump();
            Patch(stop, Position);
            StateI(664, (uint)(guard.Width * 8));
            StateI(88, guard.Write ? 1u : 0u); // BusValue: the direction
            MovI(15, guard.PC);
            MovI(10, (uint)guard.Retired);
            Exit(CPU.MemoryWatch);
            Patch(after, Position);
        }

        // Emission only. Every section terminates with its ordinary CFG edge;
        // these failure paths are placed after that edge, not between guest
        // operations. Reuse identical fault exits within an instruction.
        internal void EndSection()
        {
            r11SyncedAt = -1;
            faultExits.Clear();
            // Out-of-line checked copies may register further cold exits.
            while (coldFast.Count - coldFastDone + coldFaults.Count + coldRefills.Count + coldBus.Count + coldStringReads.Count + coldBudget.Count + coldLinks.Count + coldGuardLines.Count + coldActivations.Count != 0)
                EmitColdPass(faultExits);
            EmitSlowDescriptors();
            EmitLinkCells();
        }

        private void EmitColdPass(Dictionary<(uint, int, int), int> emitted)
        {
            for (int end = coldFast.Count; coldFastDone < end; coldFastDone++) EmitColdFast(coldFastDone);
            EmitGuardLines();
            foreach (FPActivation activation in coldActivations) EmitColdActivation(activation);
            coldActivations.Clear();
            MemoryFault[] faults = coldFaults.Count == 0 ? [] : coldFaults.ToArray();
            DataRefill[] refills = coldRefills.Count == 0 ? [] : coldRefills.ToArray();
            BusOperand[] bus = coldBus.Count == 0 ? [] : coldBus.ToArray();
            StringReadOperand[] strings = coldStringReads.Count == 0 ? [] : coldStringReads.ToArray();
            coldFaults.Clear(); coldRefills.Clear(); coldBus.Clear(); coldStringReads.Clear();
            foreach (MemoryFault fault in faults)
            {
                var key = (fault.PC, fault.Retired, fault.Status);
                if (!emitted.TryGetValue(key, out int target))
                {
                    target = Position;
                    emitted.Add(key, target);
                    // All fault sites carry only their PC and retired prefix.
                    // The chain owns address publication, retirement and exit.
                    MovI(15, fault.PC);
                    MovI(10, (uint)fault.Retired);
                    Exit(fault.Status == CPU.SplitAccess ? CPU.NativeSplitFault :
                        fault.Status == CPU.GpuResultSync ? CPU.GpuResultSync : CPU.NativeMemoryUnavailable);
                }
                Patch(fault.Branch, target);
            }
            foreach (DataRefill refill in refills)
            {
                Patch(refill.Branch, Position);
                // No repeated per-instruction page-walk entry/exit sequences.
                // R10 points to the four immutable dwords after the jump.
                // This is a cold native edge only; TLB hits never execute it.
                Emit(0x4C, 0x8D, 0x15); int descriptor = Position; U32(0);
                Exit(CPU.NativeDataRefill);
                Patch(descriptor, Position, relax: false);
                int retry = Position; U32(0); Patch(retry, refill.Retry, relax: false);
                U32(refill.PC); U32((uint)refill.Retired); U32(refill.Write ? 1u : 0u);
            }
            foreach (BusOperand operand in bus) EmitColdBus(in operand);
            foreach (StringReadOperand operand in strings) EmitColdStringRead(in operand);
            int links = coldLinks.Count;
            for (int i = 0; i < links; i++) EmitColdLink(coldLinks[i]);
            coldLinks.RemoveRange(0, links);
            int budgets = coldBudget.Count;
            for (int i = 0; i < budgets; i++)
            {
                var (branch, pc) = coldBudget[i];
                // Quota exhausted on an in-graph edge: publish the target PC.
                if (!budgetExits.TryGetValue(pc, out int target))
                {
                    budgetExits.Add(pc, target = Position);
                    MovI(15, pc); Jump(service![CPU.BudgetEnd]);
                }
                Patch(branch, target);
            }
            coldBudget.RemoveRange(0, budgets);
        }

        // Relax only branches emitted through Jcc/Jump. All their rel32
        // locations (including CFG and RIP-relative continuations) are tracked.
        // Shared chain targets are fixed; only locations within this block move.
        // A conservative one-pass shortening decision is enough: removing bytes
        // can only reduce the distance between internal branch and target.
        // Locations are unique per relocation, so a bitmap of them (bit = block
        // position of the rel32 field) gives both their order and, through its
        // running population count, how many lie before any position: no
        // comparison sort and no table over every byte of the block.
        private static ulong[] relocationBits = new ulong[1 << 14];
        private static int[] relocationRank = new int[1 << 14], relocationAt = new int[1 << 20], relocationRemoved = new int[(1 << 14) + 1];
        private static (int At, int Target, bool Relax)[] relocationOrder = new (int, int, bool)[1 << 14];
        internal void CompactBranches()
        {
            int count = relocations.Count;
            if (count == 0) return;
            int words = (Length >> 6) + 1;
            if (relocationBits.Length < words)
            { relocationBits = new ulong[words * 2]; relocationRank = new int[words * 2]; relocationAt = new int[words * 2 * 64]; }
            if (relocationOrder.Length < count) { relocationOrder = new (int, int, bool)[count * 2]; relocationRemoved = new int[count * 2 + 1]; }
            ulong[] bits = relocationBits; int[] rank = relocationRank, index = relocationAt, removed = relocationRemoved;
            (int At, int Target, bool Relax)[] ordered = relocationOrder;
            Array.Clear(bits, 0, words);
            var pending = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(relocations);
            for (int i = 0; i < pending.Length; i++)
            {
                int pos = pending[i].At - origin;
                bits[pos >> 6] |= 1ul << pos;
                index[pos] = i;
            }
            // Visit in order; removed[n] is the total shortening of the first n.
            int n = 0, total = 0, length = Length, start = origin;
            fixed (byte* code = Code)
            fixed (ulong* bit = bits)
            fixed (int* ranks = rank, gone = removed)
            fixed ((int At, int Target, bool Relax)* order = ordered)
            {
                for (int word = 0; word < words; word++)
                {
                    ranks[word] = n;
                    for (ulong left = bit[word]; left != 0; left &= left - 1)
                    {
                        int pos = (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(left);
                        ref readonly var relocation = ref pending[index[pos]];
                        order[n] = relocation;
                        gone[n] = total;
                        n++;
                        int distance = relocation.Target - relocation.At - 4;
                        if ((uint)(distance + 128) <= 255 && relocation.Relax && (uint)(relocation.Target - start) <= (uint)length)
                        {
                            // A jump to the next instruction is removed outright.
                            if (code[pos - 1] == 0xE9) total += distance == 0 ? 5 : 3;
                            else if (pos >= 2 && code[pos - 2] == 0x0F && code[pos - 1] is >= 0x80 and <= 0x8F) total += 4;
                        }
                    }
                }
                gone[n] = total;
                if (total == 0) return;
                int source = 0, dest = 0;
                for (int i = 0; i < n; i++)
                {
                    int pos = order[i].At - start, target = Moved(order[i].Target, start, length, bit, ranks, gone);
                    int shrink = gone[i + 1] - gone[i];
                    int end = pos - (shrink is 3 or 5 ? 1 : shrink == 4 ? 2 : 0);
                    byte opcode = code[pos - 1];
                    if (dest != source) Buffer.MemoryCopy(code + source, code + dest, end - source, end - source);
                    dest += end - source;
                    if (shrink == 5) { }
                    else if (shrink != 0)
                    {
                        code[dest++] = shrink == 3 ? (byte)0xEB : (byte)(0x70 | (opcode & 15));
                        code[dest] = unchecked((byte)(target - (start + dest + 1)));
                        dest++;
                    }
                    else
                    {
                        *(int*)(code + dest) = target - (start + dest + 4);
                        dest += 4;
                    }
                    source = pos + 4;
                }
                Buffer.MemoryCopy(code + source, code + dest, length - source, length - source);
                for (int i = 0; i < cfgCount; i++)
                    if (cfgPrefixes[i] >= 0) cfgLabels[i] = Moved(cfgLabels[i], start, length, bit, ranks, gone);
                Length = dest + length - source;
            }
        }

        // Where a position of the block is after the shortening: every field
        // that ends at or before it moved it.
        private static int Moved(int address, int origin, int length, ulong* bits, int* rank, int* removed)
        {
            int pos = address - origin;
            if ((uint)pos > (uint)length || pos < 4) return address;
            pos -= 4;
            return address - removed[rank[pos >> 6] + System.Numerics.BitOperations.PopCount(bits[pos >> 6] & (ulong.MaxValue >> (63 - (pos & 63))))];
        }
    }
}
