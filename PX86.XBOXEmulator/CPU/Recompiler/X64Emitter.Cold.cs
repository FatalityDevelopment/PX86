using Assembly = PX86.x86ia32;
using PX86.XBOXEmulator.Memory;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        private readonly List<(int At, int Target, bool Relax)> relocations = new();
        private readonly record struct MemoryFault(int Branch, uint PC, int Retired, int Status);
        private readonly record struct DataRefill(int Branch, int Retry, uint PC, int Retired, bool Write);
        private readonly List<MemoryFault> coldFaults = new();
        private readonly record struct GuardLines(int Branch, int Resume, uint PC, int Retired, bool Write, int Width);
        private readonly List<GuardLines> coldGuardLines = new();
        private readonly List<DataRefill> coldRefills = new();
        private readonly record struct BusOperand(int Branch, int RAMEntry, int After,
            Assembly.ICacheEntry Op, uint PC, int Width, int Retired, bool Continue);
        private readonly List<BusOperand> coldBus = new();
        private int pendingColdBus = -1;
        private readonly record struct StringReadOperand(int Branch, int After, uint PC,
            int Width, int Retired, int Register, bool FPActive);
        private readonly List<StringReadOperand> coldStringReads = new();
        private readonly List<(int Branch, uint PC)> coldBudget = new();
        private readonly Dictionary<uint, int> budgetExits = new();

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
                Emit(0x49, 0x81, 0x6C, 0x24, 96); U32((uint)operand.Retired);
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
                    Emit(0x49, 0x81, 0x6C, 0x24, 96); U32((uint)retired);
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
            GuardLines[] guards = coldGuardLines.ToArray(); coldGuardLines.Clear();
            foreach (GuardLines guard in guards)
            {
                var hits = new List<int>(4);
                // A wide operand (FXSAVE and the like) may span inner lines: exit.
                if (guard.Width > 64) hits.Add(guard.Branch);
                else
                {
                    Patch(guard.Branch, Position);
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

        // Emission only. Every section terminates with its ordinary CFG edge;
        // these failure paths are placed after that edge, not between guest
        // operations. Reuse identical fault exits within an instruction.
        internal void EndSection()
        {
            r11SyncedAt = -1;
            Dictionary<(uint, int, int), int> emitted = new();
            // Out-of-line checked copies may register further cold exits.
            while (coldFast.Count + coldFaults.Count + coldRefills.Count + coldBus.Count + coldStringReads.Count + coldBudget.Count + coldLinks.Count + coldGuardLines.Count != 0)
                EmitColdPass(emitted);
            EmitSlowDescriptors();
            EmitLinkCells();
        }

        private void EmitColdPass(Dictionary<(uint, int, int), int> emitted)
        {
            FastOperand[] fast = coldFast.ToArray(); coldFast.Clear();
            foreach (FastOperand operand in fast) EmitColdFast(in operand);
            EmitGuardLines();
            MemoryFault[] faults = coldFaults.ToArray(); DataRefill[] refills = coldRefills.ToArray();
            BusOperand[] bus = coldBus.ToArray(); StringReadOperand[] strings = coldStringReads.ToArray();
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
            (int Branch, uint PC, int Cell, int Revalidate)[] links = coldLinks.ToArray(); coldLinks.Clear();
            foreach (var link in links) EmitColdLink(link);
            (int Branch, uint PC)[] budget = coldBudget.ToArray(); coldBudget.Clear();
            foreach (var (branch, pc) in budget)
            {
                // Quota exhausted on an in-graph edge: publish the target PC.
                if (!budgetExits.TryGetValue(pc, out int target))
                {
                    budgetExits.Add(pc, target = Position);
                    MovI(15, pc); Jump(service![CPU.BudgetEnd]);
                }
                Patch(branch, target);
            }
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
        private static ulong[] relocationBits = [];
        private static int[] relocationRank = [], relocationAt = [], relocationRemoved = [];
        private static (int At, int Target, bool Relax)[] relocationOrder = [];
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
            byte[] code = Code;
            int n = 0;
            removed[0] = 0;
            for (int word = 0; word < words; word++)
            {
                rank[word] = n;
                for (ulong left = bits[word]; left != 0; left &= left - 1)
                {
                    int pos = (word << 6) + System.Numerics.BitOperations.TrailingZeroCount(left);
                    var relocation = pending[index[pos]];
                    ordered[n] = relocation;
                    int distance = relocation.Target - relocation.At - 4, shorten = 0;
                    if (relocation.Relax && relocation.Target >= origin && relocation.Target <= origin + Length && distance is >= -128 and <= 127)
                    {
                        // A jump to the next instruction is removed outright.
                        if (code[pos - 1] == 0xE9) shorten = distance == 0 ? 5 : 3;
                        else if (pos >= 2 && code[pos - 2] == 0x0F && code[pos - 1] is >= 0x80 and <= 0x8F) shorten = 4;
                    }
                    removed[n + 1] = removed[n] + shorten;
                    n++;
                }
            }
            if (removed[n] == 0) return;
            int length = Length;
            int Map(int address)
            {
                int pos = address - origin;
                if (pos < 0 || pos > length) return address;
                // Every field that ends at or before this position moved it.
                pos -= 4;
                if (pos < 0) return address;
                int before = rank[pos >> 6] + System.Numerics.BitOperations.PopCount(bits[pos >> 6] & (ulong.MaxValue >> (63 - (pos & 63))));
                return address - removed[before];
            }
            int source = 0, dest = 0;
            for (int i = 0; i < n; i++)
            {
                var (at, target, _) = ordered[i];
                int pos = at - origin;
                int shrink = removed[i + 1] - removed[i];
                int start = pos - (shrink is 3 or 5 ? 1 : shrink == 4 ? 2 : 0);
                byte opcode = code[pos - 1];
                if (dest != source) code.AsSpan(source, start - source).CopyTo(code.AsSpan(dest));
                dest += start - source;
                if (shrink == 5) { }
                else if (shrink != 0)
                {
                    code[dest++] = shrink == 3 ? (byte)0xEB : (byte)(0x70 | (opcode & 15));
                    int relative = Map(target) - (origin + dest + 1);
                    code[dest++] = unchecked((byte)relative);
                }
                else
                {
                    System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(dest, 4), Map(target) - (origin + dest + 4));
                    dest += 4;
                }
                source = pos + 4;
            }
            code.AsSpan(source, length - source).CopyTo(code.AsSpan(dest));
            for (int i = 0; i < cfgCount; i++)
                if (cfgPrefixes[i] >= 0) cfgLabels[i] = Map(cfgLabels[i]);
            Length = dest + length - source;
        }
    }
}
