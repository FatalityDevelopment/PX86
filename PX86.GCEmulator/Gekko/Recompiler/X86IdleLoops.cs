using System;
using PX86.GCEmulator.Memory;
using Assembly = PX86.Gekko;
using Op = PX86.Gekko.OpIndexes;

namespace PX86.GCEmulator.Gekko
{
    // A guest waiting for hardware often waits in a loop of calls: read a status, yield
    // the thread, test again. One turn saves and restores a whole context and changes
    // nothing. Such a turn is found by a rehearsal: from the slice's first instruction,
    // on the register bank and an overlay of memory, until the machine is back at an
    // earlier point with every register and every memory word it touched as they were.
    //
    // The next turn is then the same turn, as long as what it reads still holds the same
    // values: registers, words, page translations and status registers (devices only move
    // between slices). What it writes before reading does not matter. The loop's head compares them once a slice and retires all turns
    // but the last one or two, which run as ever and leave the machine as they always do.
    public static unsafe partial class JITx86_Gekko
    {
        private const int RehearsalInterval = 4093, RehearsalSteps = 2048;
        private const int IdleLoopCount = 8, IdleWords = 1024, IdlePages = 32, IdleReads = 16, IdleLifetime = 64;

        // One turn from one state. A loop that waits in several states has one for each.
        private sealed class IdleLoop
        {
            public uint Pc;
            // Passes: how often a turn comes by its head, whatever the state then.
            public int Length, Passes;
            public long Used;
            public nint Head;
            public readonly uint[] Registers = new uint[IdleRegisterCount];
            public ulong Read;
            public int WordCount, RunCount, PageCount, ReadCount;
            public readonly uint[] Words = new uint[IdleWords];
            public readonly (nint Address, int First, int Count)[] Runs = new (nint, int, int)[IdleWords];
            public readonly (uint Page, nint Memory, byte Access)[] Pages = new (uint, nint, byte)[IdlePages];
            public readonly (uint Address, int Bits, uint Value)[] Reads = new (uint, int, uint)[IdleReads];
        }
        private struct RehearsedWord { public nint Address; public uint Start, Current; public int Pass, Turn; public bool Read, Written; }

        private const byte AccessRead = 0, AccessWrite = 1, AccessCode = 2;
        // GPR0-31, CR, MSR, then the special registers a rehearsal may use.
        private static readonly ushort[] idleSprs =
            [Gekko.XER, Gekko.LR, Gekko.CTR, Gekko.SRR0, Gekko.SRR1, 272, 273, 274, 275, 912, 913, 914, 915, 916, 917, 918, 919, 920];
        private const int IdleRegisterCount = 34 + 18, FirstTrackedSpr = 3;
        // CR, MSR, XER, LR and CTR count as read by every turn.
        private const ulong AlwaysRead = 0x1Ful << 32;
        private static ulong registersRead, registersWritten;
        private static void NoteRegisters(ulong read, ulong written)
        {
            registersRead |= read & ~registersWritten;
            registersWritten |= written;
        }
        private static uint IdleReads32(in Assembly.ICacheEntry op, uint writes)
        {
            uint d = 1u << op.Rd, a = 1u << op.Ra, b = 1u << op.Rb;
            switch (op.Raw32 >> 26)
            {
                case 16: case 18: case 19: return 0;
                case 21: case 24: case 25: case 26: case 27: case 28: case 29: return d;
                case 23: return d | b;
                case 20: case 36: case 37: case 38: case 39: case 44: case 45: return d | a;
                case 47: return a | uint.MaxValue << op.Rd;
                case 7: case 8: case 10: case 11: case 12: case 13: case 14: case 15:
                case 32: case 33: case 34: case 35: case 40: case 41: case 42: case 43: case 46: return op.Ra == 0 ? a & 1 : a;
                case 31: break;
                default: return uint.MaxValue;
            }
            switch (op.Index)
            {
                case Op.ASM_MFCR: case Op.ASM_MFMSR: case Op.ASM_MFSPR: case Op.ASM_SYNC: return 0;
                case Op.ASM_MTSPR: case Op.ASM_MTMSR: case Op.ASM_MTCRF:
                case Op.ASM_CNTLZW: case Op.ASM_EXTSB: case Op.ASM_EXTSH: case Op.ASM_SRAWI: return d;
                case Op.ASM_CMP: case Op.ASM_CMPL: return a | b;
                case Op.ASM_NEG: case Op.ASM_ADDZE: case Op.ASM_ADDME: case Op.ASM_SUBFME: case Op.ASM_SUBFZE: return a;
                case Op.ASM_AND: case Op.ASM_ANDC: case Op.ASM_EQV: case Op.ASM_NAND: case Op.ASM_NOR: case Op.ASM_OR:
                case Op.ASM_ORC: case Op.ASM_XOR: case Op.ASM_SLW: case Op.ASM_SRW: case Op.ASM_SRAW: return d | b;
                default: return (writes & d) != 0 ? a | b : a | b | d;
            }
        }

        private static readonly IdleLoop[] idleLoops = CreateIdleLoops();
        private static IdleLoop[] CreateIdleLoops()
        {
            var loops = new IdleLoop[IdleLoopCount];
            for (int i = 0; i < loops.Length; i++) loops[i] = new IdleLoop();
            return loops;
        }
        private static readonly RehearsedWord[] rehearsed = new RehearsedWord[IdleWords * 4];
        private static readonly int[] rehearsedOrder = new int[IdleWords];
        private static readonly nint[] rehearsedAddresses = new nint[IdleWords];
        private static int rehearsedCount, rehearsalPass, rehearsalTurn, rehearsalSlices, rehearsalWait = RehearsalInterval / 32;
        private static long idleClock;
        private static readonly uint[] rehearsalStart = new uint[IdleRegisterCount];
        private static readonly byte[] rehearsalBank = new byte[1203 * 4];
        private static readonly IdleLoop rehearsal = new();
        private static readonly Assembly.ICacheEntry[] rehearsalOp = GC.AllocateArray<Assembly.ICacheEntry>(1, pinned: true);

        internal static bool IsIdleLoop(uint pc)
        {
            foreach (IdleLoop loop in idleLoops) if (loop.Pc == pc && loop.Length != 0) return true;
            return false;
        }
        private static void ClearIdleLoops()
        {
            foreach (IdleLoop loop in idleLoops) loop.Length = 0;
        }

        // Before a native slice.
        internal static void WatchIdleLoops(Gekko cpu)
        {
            if (++rehearsalSlices < RehearsalInterval) return;
            rehearsalSlices = 0;
            idleClock++;
            if (cpu.runState->DecrementerPending || cpu.InterruptPending || !ReferenceEquals(owner, cpu)) return;
            // Over, or its head lies inside a compiled block and is never entered.
            foreach (IdleLoop loop in idleLoops)
                if (loop.Length != 0 && idleClock - loop.Used > IdleLifetime) DropIdleLoop(cpu, loop);
            Gekko.RuntimeState* state = cpu.runState;
            uint baseAddress = state->BaseAddress, globalIndex = state->GlobalIndex;
            bool branch = state->BranchInstruction, taken = state->BranchTaken;
            var bank = new Span<byte>(cpu.GPr, rehearsalBank.Length);
            bank.CopyTo(rehearsalBank);
            bool found = Rehearse(cpu, baseAddress + (globalIndex << 2));
            rehearsalBank.CopyTo(bank);
            state->BaseAddress = baseAddress;
            state->GlobalIndex = globalIndex;
            state->BranchInstruction = branch;
            state->BranchTaken = taken;
            if (found) KeepIdleLoop(cpu);
            // A known loop in an unknown state is rehearsed sooner than the interval, less
            // and less so while that finds nothing.
            rehearsalWait = found ? RehearsalInterval / 32 : Math.Max(rehearsalWait / 2, 1);
        }

        private static void ReadIdleRegisters(Gekko cpu, uint[] to)
        {
            new Span<uint>(cpu.GPr, 32).CopyTo(to);
            to[32] = *cpu.CR;
            to[33] = *cpu.MSR;
            for (int i = 0; i < idleSprs.Length; i++) to[34 + i] = cpu.SPr[idleSprs[i]];
        }

        // The word's overlay entry, or -1 when there is no room left.
        private static int Rehearsed(uint* address, bool read = true)
        {
            int at = (int)(((ulong)(nint)address >> 2) * 0x9E3779B97F4A7C15 >> 52);
            while (true)
            {
                ref RehearsedWord word = ref rehearsed[at];
                if (word.Pass != rehearsalPass)
                {
                    if (rehearsedCount == IdleWords) return -1;
                    rehearsedOrder[rehearsedCount++] = at;
                    word = new RehearsedWord { Address = (nint)address, Current = *address, Pass = rehearsalPass, Turn = -1 };
                }
                if (word.Address == (nint)address)
                {
                    if (word.Turn != rehearsalTurn)
                    {
                        word.Turn = rehearsalTurn;
                        word.Start = word.Current;
                        word.Read = word.Written = false;
                    }
                    if (!read) word.Written = true;
                    else if (!word.Written) word.Read = true;
                    return at;
                }
                at = (at + 1) & (rehearsed.Length - 1);
            }
        }

        // A page as the compiled code reaches it; 0 when that takes a slow path.
        private static byte* IdlePage(Gekko cpu, uint address, byte access)
        {
            if (access == AccessCode)
            {
                if (cpu.tlb.Translate(address, false, true, out TLB.MapEntry code, out _) != 0 ||
                    code.ramType > TLB.RAM_TYPE_CACHED) return null;
                return code.mem8 + ((address & ~0xFFFu) - code.vBase);
            }
            uint tag = cpu.runState->MapAccessTag;
            TLB.MapEntry* read = (TLB.MapEntry*)cpu.runState->ReadMap + (address >> 12);
            if (read->flags != tag) return null;
            if (access == AccessWrite)
            {
                TLB.MapEntry* write = (TLB.MapEntry*)cpu.runState->WriteMap + (address >> 12);
                // A store beside compiled code is slow for the code's sake only: a turn that
                // writes the same words again invalidates nothing the turn before it left.
                if (write->hostBias != read->hostBias || write->flags != tag &&
                    ((write->flags & ~TLB.FLAG_SLOW) != (tag & ~TLB.FLAG_SLOW) ||
                     !cpu.tlb.OnlyCodeSlowsStores((read->pBase + (address - read->vBase)) >> 12))) return null;
            }
            return (byte*)(read->hostBias + (address & ~0xFFFu));
        }
        private static byte* RehearsedPage(Gekko cpu, uint address, byte access)
        {
            for (int i = 0; i < rehearsal.PageCount; i++)
                if (rehearsal.Pages[i].Page == address >> 12 && rehearsal.Pages[i].Access == access)
                    return (byte*)rehearsal.Pages[i].Memory;
            byte* memory = IdlePage(cpu, address, access);
            if (memory == null || rehearsal.PageCount == IdlePages) return null;
            rehearsal.Pages[rehearsal.PageCount++] = (address >> 12, (nint)memory, access);
            return memory;
        }

        private static bool RehearseLoad(Gekko cpu, uint address, int bits, out uint value)
        {
            value = 0;
            if ((address & (uint)(bits / 8 - 1)) != 0) return false;
            byte* page = RehearsedPage(cpu, address, AccessRead);
            if (page == null) return RehearseHardware(cpu, address, bits, out value);
            int at = Rehearsed((uint*)(page + (address & 0xFFC)));
            if (at < 0) return false;
            uint word = rehearsed[at].Current;
            value = bits == 32 ? word : bits == 16 ? (word >> (int)(((address & 2) ^ 2) * 8)) & 0xFFFF :
                (word >> (int)(((address & 3) ^ 3) * 8)) & 0xFF;
            return true;
        }
        private static bool RehearseStore(Gekko cpu, uint address, int bits, uint value)
        {
            if ((address & (uint)(bits / 8 - 1)) != 0) return false;
            byte* page = RehearsedPage(cpu, address, AccessWrite);
            if (page == null) return false;
            int at = Rehearsed((uint*)(page + (address & 0xFFC)), read: bits != 32);
            if (at < 0) return false;
            int shift = bits == 32 ? 0 : bits == 16 ? (int)(((address & 2) ^ 2) * 8) : (int)(((address & 3) ^ 3) * 8);
            uint mask = (bits == 32 ? uint.MaxValue : (1u << bits) - 1) << shift;
            ref uint word = ref rehearsed[at].Current;
            word = (word & ~mask) | ((value << shift) & mask);
            return true;
        }
        // The status registers that only move between slices and whose reads do nothing.
        private static bool RehearseHardware(Gekko cpu, uint address, int bits, out uint value)
        {
            value = 0;
            if (cpu.tlb.Translate(address, false, false, out TLB.MapEntry entry, out uint offset) != 0 ||
                entry.ramType != TLB.RAM_TYPE_HW || entry.backingIndex != X64Emitter.PlainMmioBacking ||
                offset >= RAM.SIZE_HW_REGS || bits == 8) return false;
            int kind = plainMmioReads[offset >> 1];
            if (offset >= 4 && (kind & (bits == 32 ? X64Emitter.PlainMmioWord : X64Emitter.PlainMmioHalf)) == 0) return false;
            if (cpu.tlb.HW_Read_GEKKO(offset, bits, out value) != 0) return false;
            for (int i = 0; i < rehearsal.ReadCount; i++)
                if (rehearsal.Reads[i].Address == offset && rehearsal.Reads[i].Bits == bits) return true;
            if (rehearsal.ReadCount == IdleReads) return false;
            rehearsal.Reads[rehearsal.ReadCount++] = (offset, bits, value);
            return true;
        }

        private static bool Rehearse(Gekko cpu, uint pc)
        {
            rehearsalPass++;
            rehearsalTurn = 0;
            rehearsedCount = rehearsal.PageCount = rehearsal.ReadCount = 0;
            Gekko.RuntimeState* state = cpu.runState;
            // The loop's head: the first return to a caller out of a longer call, or out of
            // an exception, as compiled blocks end there.
            uint head = 0;
            int headStep = 0, callStep = 0, anchor = 0;
            bool called = false;
            uint codePage = 1;
            byte* code = null;
            fixed (Assembly.ICacheEntry* op = rehearsalOp)
                for (int step = 0; step < RehearsalSteps; step++)
                {
                    if (pc == head && step != headStep)
                    {
                        rehearsal.Passes++;
                        ReadIdleRegisters(cpu, rehearsal.Registers);
                        if (RehearsedUnchanged())
                        {
                            rehearsal.Read = registersRead;
                            rehearsal.Pc = head;
                            rehearsal.Length = step - headStep;
                            return true;
                        }
                        // The turns before may still lead into the wait: compare with this one
                        // from here on, each time after twice as many.
                        if (rehearsal.Passes == anchor)
                        {
                            anchor *= 2;
                            headStep = step;
                            StartTurn(cpu);
                            codePage = 1;
                        }
                    }
                    if (pc >> 12 != codePage)
                    {
                        code = RehearsedPage(cpu, pc, AccessCode);
                        if (code == null) return false;
                        codePage = pc >> 12;
                    }
                    int fetched = Rehearsed((uint*)(code + (pc & 0xFFC)));
                    if (fetched < 0) return false;
                    uint raw = rehearsed[fetched].Current;
                    int index = Assembly.Fetch(raw);
                    if (index < 0 || Assembly.FetchRegs(raw, index, op) != 4) return false;
                    uint next = pc + 4;
                    bool returned = false;
                    uint writes = GprWrites(in *op);
                    NoteRegisters(IdleReads32(in *op, writes), writes);
                    switch (index)
                    {
                        case Op.ASM_B:
                        case Op.ASM_BC:
                        case Op.ASM_BCLR:
                        case Op.ASM_BCCTR:
                            state->BaseAddress = 0;
                            state->GlobalIndex = pc >> 2;
                            state->BranchTaken = false;
                            if (cpu.ExecTable[index](cpu, ref *op) != 0) return false;
                            if (!state->BranchTaken) break;
                            next = state->GlobalIndex << 2;
                            if (op->LK != 0) { callStep = step; called = true; }
                            else if (index == Op.ASM_BCLR)
                            {
                                // A short callee without calls is compiled into its caller.
                                returned = !called || step - callStep > X86BlockScanner.MaxInlineCompiledCallInstructions;
                                called = false;
                            }
                            break;
                        case Op.ASM_RFI:
                        case Op.ASM_MTMSR:
                        {
                            uint old = *cpu.MSR;
                            uint value = index == Op.ASM_MTMSR ? cpu.GPr[op->Rd].u32 :
                                (old & ~0x87C0FFFFu) | (cpu.SPr[Gekko.SRR1] & 0x87C0FFFFu);
                            // Interrupt enable, recoverable interrupt and FP available only.
                            if (((old | value) & 0x4600) != 0 || ((old ^ value) & ~0xA002u) != 0) return false;
                            *cpu.MSR = value;
                            if (index == Op.ASM_MTMSR) break;
                            NoteRegisters(3ul << 34 + FirstTrackedSpr, 0);
                            next = cpu.SPr[Gekko.SRR0] & ~3u;
                            returned = true;
                            break;
                        }
                        case Op.ASM_MFSPR:
                        case Op.ASM_MTSPR:
                        {
                            int spr = Array.IndexOf(idleSprs, op->SPR);
                            if (spr < 0 || op->SPR == 920 && index == Op.ASM_MTSPR) return false;
                            if (index == Op.ASM_MFSPR) NoteRegisters(1ul << 34 + spr, 0);
                            else NoteRegisters(0, 1ul << 34 + spr);
                            goto case Op.ASM_MFMSR;
                        }
                        case Op.ASM_MFMSR:
                            if (cpu.ExecTable[index](cpu, ref *op) != 0) return false;
                            break;
                        case Op.ASM_ISYNC:
                        case Op.ASM_SYNC:
                            break;
                        case Op.ASM_LMW:
                        case Op.ASM_STMW:
                        {
                            uint address = IdleAddress(cpu, op, false);
                            for (int register = op->Rd; register < 32; register++, address += 4)
                                if (index == Op.ASM_LMW ? !RehearseLoad(cpu, address, 32, out cpu.GPr[register].u32) :
                                    !RehearseStore(cpu, address, 32, cpu.GPr[register].u32)) return false;
                            break;
                        }
                        default:
                            int access = IdleAccess(index, out bool store, out bool indexed, out bool update, out bool signed);
                            if (access != 0)
                            {
                                uint address = IdleAddress(cpu, op, indexed);
                                if (store)
                                {
                                    if (!RehearseStore(cpu, address, access, cpu.GPr[op->Rd].u32)) return false;
                                }
                                else
                                {
                                    if (!RehearseLoad(cpu, address, access, out uint value)) return false;
                                    cpu.GPr[op->Rd].u32 = signed ? (uint)(short)value : value;
                                }
                                if (update) cpu.GPr[op->Ra].u32 = address;
                                break;
                            }
                            if (!X64Emitter.IsIntegerOnly(in *op) || cpu.ExecTable[index](cpu, ref *op) != 0) return false;
                            break;
                    }
                    pc = next;
                    if (returned && (head == 0 || !IsIdleLoop(head) && IsIdleLoop(pc)))
                    {
                        head = pc;
                        headStep = step + 1;
                        anchor = 2;
                        StartTurn(cpu);
                        codePage = 1;
                    }
                }
            return false;
        }
        private static void StartTurn(Gekko cpu)
        {
            rehearsalTurn++;
            rehearsal.PageCount = rehearsal.ReadCount = rehearsal.Passes = 0;
            registersRead = AlwaysRead;
            registersWritten = 0;
            ReadIdleRegisters(cpu, rehearsalStart);
        }
        private static uint IdleAddress(Gekko cpu, Assembly.ICacheEntry* op, bool indexed) =>
            (op->Ra == 0 ? 0 : cpu.GPr[op->Ra].u32) + (indexed ? cpu.GPr[op->Rb].u32 : unchecked((uint)(int)op->Displacement));

        private static int IdleAccess(int index, out bool store, out bool indexed, out bool update, out bool signed)
        {
            store = index is Op.ASM_STB or Op.ASM_STBU or Op.ASM_STBUX or Op.ASM_STBX or Op.ASM_STH or Op.ASM_STHU or
                Op.ASM_STHUX or Op.ASM_STHX or Op.ASM_STW or Op.ASM_STWU or Op.ASM_STWUX or Op.ASM_STWX;
            indexed = index is Op.ASM_LBZX or Op.ASM_LBZUX or Op.ASM_LHAX or Op.ASM_LHAUX or Op.ASM_LHZX or Op.ASM_LHZUX or
                Op.ASM_LWZX or Op.ASM_LWZUX or Op.ASM_STBX or Op.ASM_STBUX or Op.ASM_STHX or Op.ASM_STHUX or Op.ASM_STWX or Op.ASM_STWUX;
            update = index is Op.ASM_LBZU or Op.ASM_LBZUX or Op.ASM_LHAU or Op.ASM_LHAUX or Op.ASM_LHZU or Op.ASM_LHZUX or
                Op.ASM_LWZU or Op.ASM_LWZUX or Op.ASM_STBU or Op.ASM_STBUX or Op.ASM_STHU or Op.ASM_STHUX or Op.ASM_STWU or Op.ASM_STWUX;
            signed = index is Op.ASM_LHA or Op.ASM_LHAU or Op.ASM_LHAX or Op.ASM_LHAUX;
            return index switch
            {
                Op.ASM_LBZ or Op.ASM_LBZU or Op.ASM_LBZX or Op.ASM_LBZUX or
                Op.ASM_STB or Op.ASM_STBU or Op.ASM_STBX or Op.ASM_STBUX => 8,
                Op.ASM_LHA or Op.ASM_LHAU or Op.ASM_LHAX or Op.ASM_LHAUX or Op.ASM_LHZ or Op.ASM_LHZU or Op.ASM_LHZX or
                Op.ASM_LHZUX or Op.ASM_STH or Op.ASM_STHU or Op.ASM_STHX or Op.ASM_STHUX => 16,
                Op.ASM_LWZ or Op.ASM_LWZU or Op.ASM_LWZX or Op.ASM_LWZUX or
                Op.ASM_STW or Op.ASM_STWU or Op.ASM_STWX or Op.ASM_STWUX => 32,
                _ => 0
            };
        }

        private static bool RehearsedUnchanged()
        {
            for (ulong read = registersRead; read != 0; read &= read - 1)
            {
                int register = System.Numerics.BitOperations.TrailingZeroCount(read);
                if (rehearsal.Registers[register] != rehearsalStart[register]) return false;
            }
            for (int i = 0; i < rehearsedCount; i++)
            {
                ref RehearsedWord word = ref rehearsed[rehearsedOrder[i]];
                if (word.Turn == rehearsalTurn && word.Read && word.Start != word.Current) return false;
            }
            return true;
        }

        private static void KeepIdleLoop(Gekko cpu)
        {
            bool installed = IsIdleLoop(rehearsal.Pc);
            if (cpu.tlb.Translate(rehearsal.Pc, false, true, out TLB.MapEntry entry, out uint offset) != 0) return;
            Gekko.JitICacheEntry* bank = Gekko.RegionJitCache(entry.backingIndex);
            if (bank == null) return;
            IdleLoop loop = idleLoops[0];
            foreach (IdleLoop other in idleLoops)
                if (other.Length == 0) { loop = other; break; }
                else if (other.Used < loop.Used) loop = other;
            if (loop.Length != 0)
            {
                DropIdleLoop(cpu, loop);
                installed = IsIdleLoop(rehearsal.Pc);
            }
            loop.Head = (nint)(bank + (offset >> 2));
            loop.Pc = rehearsal.Pc;
            loop.Length = rehearsal.Length;
            loop.Passes = rehearsal.Passes;
            loop.Used = idleClock;
            rehearsal.Registers.CopyTo(loop.Registers, 0);
            loop.Read = rehearsal.Read;
            loop.PageCount = rehearsal.PageCount;
            Array.Copy(rehearsal.Pages, loop.Pages, loop.PageCount);
            loop.ReadCount = rehearsal.ReadCount;
            Array.Copy(rehearsal.Reads, loop.Reads, loop.ReadCount);
            int count = 0;
            for (int i = 0; i < rehearsedCount; i++)
            {
                ref RehearsedWord word = ref rehearsed[rehearsedOrder[i]];
                if (word.Turn != rehearsalTurn || !word.Read) continue;
                rehearsedAddresses[count] = word.Address;
                loop.Words[count++] = word.Start;
            }
            Array.Sort(rehearsedAddresses, loop.Words, 0, count);
            loop.WordCount = count;
            loop.RunCount = 0;
            for (int i = 0; i < count; i++)
                if (i != 0 && rehearsedAddresses[i] == rehearsedAddresses[i - 1] + 4) loop.Runs[loop.RunCount - 1].Count++;
                else loop.Runs[loop.RunCount++] = (rehearsedAddresses[i], i, 1);
            if (!installed) RecompileIdleHead(cpu, loop);
        }
        private static void DropIdleLoop(Gekko cpu, IdleLoop loop)
        {
            loop.Length = 0;
            if (!IsIdleLoop(loop.Pc)) RecompileIdleHead(cpu, loop);
        }
        // Compiled again as what it was, a block or an entry stub, with or without the check.
        private static void RecompileIdleHead(Gekko cpu, IdleLoop loop)
        {
            Gekko.JitICacheEntry* head = (Gekko.JitICacheEntry*)loop.Head;
            if (head->x86DelegatePtr == 0) return;
            if (!IsEntryStub((int)(head - Gekko.JitICache), head->x86DelegatePtr)) promotedStubs.Add(loop.Pc);
            WithdrawHead(cpu, head);
        }

        private static bool IdleTurnRepeats(Gekko cpu, IdleLoop loop)
        {
            Gekko.RuntimeState* state = cpu.runState;
            if (state->JitInterruptPending || state->DecrementerPending) return false;
            for (uint read = (uint)loop.Read; read != 0; read &= read - 1)
            {
                int register = System.Numerics.BitOperations.TrailingZeroCount(read);
                if (cpu.GPr[register].u32 != loop.Registers[register]) return false;
            }
            if (*cpu.CR != loop.Registers[32] || *cpu.MSR != loop.Registers[33]) return false;
            for (ulong read = loop.Read >> 34 << 34; read != 0; read &= read - 1)
            {
                int register = System.Numerics.BitOperations.TrailingZeroCount(read);
                if (cpu.SPr[idleSprs[register - 34]] != loop.Registers[register]) return false;
            }
            for (int i = 0; i < loop.PageCount; i++)
            {
                ref var page = ref loop.Pages[i];
                if (IdlePage(cpu, page.Page << 12, page.Access) != (byte*)page.Memory) return false;
            }
            for (int i = 0; i < loop.ReadCount; i++)
            {
                ref var read = ref loop.Reads[i];
                if (cpu.tlb.HW_Read_GEKKO(read.Address, read.Bits, out uint value) != 0 || value != read.Value) return false;
            }
            for (int i = 0; i < loop.RunCount; i++)
            {
                ref var run = ref loop.Runs[i];
                if (!new ReadOnlySpan<uint>((void*)run.Address, run.Count).SequenceEqual(loop.Words.AsSpan(run.First, run.Count)))
                    return false;
            }
            return true;
        }

        // At the loop's head (HandlerMeta = its PC), for the first turn of a slice.
        private static ulong idleSlice;
        private static int idlePasses;
        private static void SkipIdleTurns()
        {
            Gekko cpu = owner!;
            Gekko.RuntimeState* state = cpu.runState;
            if (idleSlice != state->SliceStart) { idleSlice = state->SliceStart; idlePasses = 0; }
            idlePasses++;
            uint pc = (uint)(state->HandlerMeta >> 32);
            long left = (long)(state->SliceEnd - state->Cycles);
            bool last = true, room = false;
            for (int i = 0; i < IdleLoopCount; i++)
            {
                IdleLoop loop = idleLoops[i];
                if (loop.Length == 0 || loop.Pc != pc) continue;
                long turns = (left - 1) / loop.Length - 1;
                if (turns <= 0) continue;
                room = true;
                if (IdleTurnRepeats(cpu, loop))
                {
                    loop.Used = idleClock;
                    state->IdleGate = 0;
                    state->Cycles += (ulong)(turns * loop.Length);
                    // The state it waits in now is the first one to try.
                    for (; i > 0; i--) idleLoops[i] = idleLoops[i - 1];
                    idleLoops[0] = loop;
                    return;
                }
                if (idlePasses < loop.Passes) last = false;
            }
            if (!last) return;
            state->IdleGate = 0;
            if (room) rehearsalSlices += rehearsalWait;
        }
    }
}
