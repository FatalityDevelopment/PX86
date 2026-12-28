using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        // A polling loop through a call: a back edge to a head of this block
        // whose loop path calls a routine (direct CALL, any page). Every path
        // from the head that reaches the back edge is proven store-free:
        // only loads, register arithmetic, compares, pushes and pops that
        // restore their registers, and the call/return pair; it leaves every
        // register it reads from the previous iteration unchanged. Paths that
        // store leave the loop (a known EAX constant prunes the edges a
        // routine's return value decides). Each such iteration repeats
        // unchanged until devices change RAM, which happens only between
        // slices (X64Emitter.CallIdleSkip). The routine's bytes become owners
        // of this block; its page mappings are checked when skipping.
        internal sealed class CallIdleLoop
        {
            internal uint Head;
            internal readonly List<uint> Pages = new(8), Translations = new(8);
        }

        private const int CallIdlePathLimit = 256, CallIdleStepLimit = 192, CallIdleDepthLimit = 3;

        // The loops of the block being compiled; their objects are used again for the next one.
        private static readonly Dictionary<uint, CallIdleLoop> callIdleLoops = new(16);
        private static readonly List<CallIdleLoop> callIdlePool = new(16);
        private static readonly HashSet<uint> callIdleHeads = new(16), callIdleExits = new(64), ownedBytes = new(4096);
        private static readonly CallIdleAnalysis callIdleAnalysis = new();
        private static Dictionary<uint, CallIdleLoop>? FindCallIdleLoops(bool tail, out HashSet<uint>? heads, out HashSet<uint>? exits)
        {
            heads = exits = null;
            if (tail) return null;
            callIdleLoops.Clear(); callIdleHeads.Clear(); callIdleExits.Clear();
            bool linked = false;
            for (int back = 0; back < retainedCount; back++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[back].Instruction;
                if (!(op.Index == Op.ASM_JCC || op.Index == Op.ASM_JMP) || op.HasModRM != 0) continue;
                uint headPC = cpu.BranchPC(instructionPC[back], op);
                int head = IndexOf(headPC);
                if (head < 0 || head > back) continue;
                bool call = false;
                for (int i = head; i < back; i++) call |= DirectCall(decoded[i].Instruction);
                if (!call) continue;
                if (!linked) { LinkSuccessors(); linked = true; }
                CallIdleAnalysis analysis = callIdleAnalysis;
                if (!analysis.Run(head, back)) continue;
                if (callIdlePool.Count == callIdleLoops.Count) callIdlePool.Add(new());
                CallIdleLoop loop = callIdlePool[callIdleLoops.Count];
                loop.Head = headPC; loop.Pages.Clear(); loop.Translations.Clear();
                bool mapped = true;
                if (cpu.Paging)
                    foreach (uint page in analysis.Pages)
                    {
                        uint translation = ((uint*)state->TLB)[page];
                        if ((translation & 1) == 0) { mapped = false; break; }
                        loop.Pages.Add(page); loop.Translations.Add(translation);
                    }
                if (!mapped || byteCount + analysis.Bytes.Count > sourceBytes.Length) continue;
                // The block may be emitted again for the same scan: own each byte once.
                ownedBytes.Clear();
                for (int i = 0; i < byteCount; i++) ownedBytes.Add(sourceBytes[i]);
                foreach (uint physical in analysis.Bytes) if (ownedBytes.Add(physical)) sourceBytes[byteCount++] = physical;
                callIdleLoops[instructionPC[back]] = loop;
                callIdleHeads.Add(headPC);
                foreach (uint exit in analysis.Exits) callIdleExits.Add(exit);
            }
            if (callIdleLoops.Count == 0) return null;
            foreach (uint pc in callIdleHeads) callIdleExits.Remove(pc);
            heads = callIdleHeads; exits = callIdleExits;
            return callIdleLoops;
        }

        // Graph edges of the scanned block by instruction index (-1: none):
        // the taken edge of a direct branch, and the next instruction (a call
        // falls through to its return address).
        private static readonly int[] successorTaken = new int[DefaultLinearScanLimit], successorFall = new int[DefaultLinearScanLimit];
        private static readonly int[] loopWork = new int[DefaultLinearScanLimit];
        private static readonly bool[] loopForward = new bool[DefaultLinearScanLimit], loopReaches = new bool[DefaultLinearScanLimit];
        private static void LinkSuccessors()
        {
            for (int i = 0; i < retainedCount; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                uint pc = instructionPC[i];
                successorTaken[i] = successorFall[i] = -1;
                if (op.Index is Op.ASM_JCC or Op.ASM_JMP)
                {
                    if (op.HasModRM != 0) continue;
                    successorTaken[i] = Math.Max(-1, IndexOf(cpu.BranchPC(pc, op)));
                    if (op.Index == Op.ASM_JMP) continue;
                }
                else if (X64Emitter.Terminal(op) && !DirectCall(op)) continue;
                uint next = cpu.NextPC(pc, op.Length);
                successorFall[i] = i + 1 < retainedCount && instructionPC[i + 1] == next ? i + 1 :
                    Math.Max(-1, IndexOf(next));
            }
        }

        private sealed class CallIdleAnalysis
        {
            // Symbolic register value: Orig = its value at the head, New =
            // computed in this iteration, Const = a known constant, Ret = a
            // return address pushed by a CALL of this iteration.
            private enum Kind : byte { Orig, New, Const, Ret }
            private readonly record struct Sym(Kind Kind, uint Value);
            private sealed class PathState
            {
                internal readonly Sym[] Reg = new Sym[8];
                internal readonly List<Sym> Stack = new(16);
                internal uint ReadOrig;
                internal bool Poisoned, Unbalanced, FlagsSet;
                internal int ZF = -1, Depth, Steps;
                internal void CopyFrom(PathState s)
                {
                    ReadOrig = s.ReadOrig; Poisoned = s.Poisoned; Unbalanced = s.Unbalanced; FlagsSet = s.FlagsSet;
                    ZF = s.ZF; Depth = s.Depth; Steps = s.Steps;
                    Array.Copy(s.Reg, Reg, 8);
                    Stack.Clear();
                    for (int i = 0; i < s.Stack.Count; i++) Stack.Add(s.Stack[i]);
                }
            }
            private static readonly PathState initial = new();
            private readonly List<PathState> states = new(16);
            private int statesUsed;
            private PathState Clone(PathState s)
            {
                if (statesUsed == states.Count) states.Add(new());
                PathState copy = states[statesUsed++];
                copy.CopyFrom(s);
                return copy;
            }

            private int head, back;
            private uint headPC, backPC;
            private readonly Dictionary<uint, Assembly.ICacheEntry> routine = new();
            internal readonly HashSet<uint> Pages = new(), Exits = new();
            internal readonly List<uint> Bytes = new();
            private int paths;

            internal bool Run(int head, int back)
            {
                this.head = head; this.back = back;
                headPC = instructionPC[head]; backPC = instructionPC[back];
                routine.Clear(); Pages.Clear(); Exits.Clear(); Bytes.Clear();
                paths = statesUsed = 0;
                if (!LoopBody()) return false;
                PathState start = Clone(initial);
                for (int r = 0; r < 8; r++) start.Reg[r] = new Sym(Kind.Orig, (uint)r);
                return Explore(headPC, start);
            }

            // Block instructions on a path from the head to the back edge
            // (calls fall through to their return address).
            private bool LoopBody()
            {
                Array.Clear(loopForward, 0, retainedCount); Array.Clear(loopReaches, 0, retainedCount);
                int work = 0;
                loopWork[work++] = head; loopForward[head] = true;
                while (work != 0)
                {
                    int i = loopWork[--work];
                    if (i == back && decoded[i].Instruction.Index == Op.ASM_JMP) continue;
                    int taken = successorTaken[i], fall = successorFall[i];
                    if (taken >= 0 && taken != head && !loopForward[taken]) { loopForward[taken] = true; loopWork[work++] = taken; }
                    if (fall >= 0 && fall != head && !loopForward[fall]) { loopForward[fall] = true; loopWork[work++] = fall; }
                }
                if (!loopForward[back]) return false;
                loopReaches[back] = true;
                for (bool changed = true; changed;)
                {
                    changed = false;
                    for (int i = retainedCount - 1; i >= 0; i--)
                    {
                        if (!loopForward[i] || loopReaches[i]) continue;
                        int taken = successorTaken[i], fall = successorFall[i];
                        if (taken >= 0 && taken != head && loopReaches[taken] || fall >= 0 && fall != head && loopReaches[fall])
                            loopReaches[i] = changed = true;
                    }
                }
                loopReaches[head] = true;
                return true;
            }

            private bool Decode(uint pc, out Assembly.ICacheEntry op)
            {
                int index = IndexOf(pc);
                if (index >= 0) { op = decoded[index].Instruction; return true; }
                if (routine.TryGetValue(pc, out op)) return true;
                op = default;
                byte* bytes = stackalloc byte[Assembly.MaximumLength];
                uint* physical = stackalloc uint[Assembly.MaximumLength];
                int available = cpu.memory.Fetch(pc, bytes, physical, false);
                state->PageFaultCode = -1;
                if (available == 0) return false;
                int status = Assembly.Fetch(bytes, available, cpu.Code32, cpu.Code32, ref op);
                if (status >= 0) status = Assembly.FetchRegs(bytes, available, status, ref op);
                if (status < 0 || op.Length > available || !X64Emitter.CanEmit(op, cpu)) return false;
                for (int i = 0; i < op.Length; i++)
                {
                    if (physical[i] >= PX86.XBOXEmulator.Memory.RAM.SIZE_RAM) return false;
                    Bytes.Add(physical[i]);
                    Pages.Add((pc + (uint)i) >> 12);
                }
                routine[pc] = op;
                return true;
            }

            private static bool Reads(PathState s, uint mask)
            {
                for (int r = 0; r < 8; r++)
                    if ((mask & (1u << r)) != 0 && s.Reg[r].Kind == Kind.Orig && s.Reg[r].Value == (uint)r) s.ReadOrig |= 1u << r;
                return true;
            }
            private static void Read(PathState s, int r) => Reads(s, 1u << r);

            // Follows one path; forks at undecided conditional branches.
            private bool Explore(uint pc, PathState s)
            {
                if (++paths > CallIdlePathLimit) return false;
                while (true)
                {
                    if (++s.Steps > CallIdleStepLimit) return false;
                    if (s.Depth == 0)
                    {
                        if (pc == headPC && s.Steps > 1) return false; // another way back to the head
                        int at = IndexOf(pc);
                        if (at < 0 || !loopForward[at] || !loopReaches[at])
                        {
                            // Leaves the loop: the exit clears the iteration mark.
                            if (at < 0) return false;
                            Exits.Add(pc);
                            return true;
                        }
                    }
                    if (!Decode(pc, out Assembly.ICacheEntry op)) return false;
                    if (op.Lock != 0 || op.Segment != 0 || op.AddressSize != 32 || op.Repeat != 0) return false;
                    uint next = cpu.NextPC(pc, op.Length);
                    bool memory = op.Memory != 0;
                    if (memory) Reads(s, AddressRegisters(op));
                    byte code = op.Opcode;
                    switch (op.Index)
                    {
                        case Op.ASM_JCC:
                        case Op.ASM_JMP:
                        {
                            if (op.HasModRM != 0) return false;
                            uint target = cpu.BranchPC(pc, op);
                            bool loopEdge = s.Depth == 0 && pc == backPC && target == headPC;
                            if (op.Index == Op.ASM_JMP)
                            {
                                if (loopEdge) return Complete(s);
                                pc = target; continue;
                            }
                            if (!s.FlagsSet) return false;
                            int condition = code & 15;
                            int decided = condition is 4 or 5 && s.ZF >= 0 ? ((s.ZF == 1) == (condition == 4) ? 1 : 0) : -1;
                            if (decided != 0)
                            {
                                if (loopEdge) { if (!Complete(Clone(s))) return false; }
                                else if (!Explore(target, Clone(s))) return false;
                            }
                            if (decided == 1) return true;
                            pc = next; continue;
                        }
                        case Op.ASM_CALL:
                            if (op.HasModRM != 0 || ++s.Depth > CallIdleDepthLimit) return false;
                            s.Stack.Add(new Sym(Kind.Ret, next));
                            pc = cpu.BranchPC(pc, op); continue;
                        case Op.ASM_RET:
                            if (code != 0xC3 || s.Stack.Count == 0 || s.Stack[^1].Kind != Kind.Ret || s.Depth == 0) return false;
                            pc = s.Stack[^1].Value; s.Stack.RemoveAt(s.Stack.Count - 1); s.Depth--;
                            continue;
                        case Op.ASM_PUSH:
                            if (code is >= 0x50 and <= 0x57) { if (code == 0x54) return false; Read(s, code & 7); s.Stack.Add(s.Reg[code & 7]); }
                            else if (code is 0x68 or 0x6A) s.Stack.Add(new Sym(Kind.Const, op.Immediate));
                            else return false;
                            pc = next; continue;
                        case Op.ASM_POP:
                            if (code is < 0x58 or > 0x5F || code == 0x5C) return false;
                            if (s.Stack.Count == 0) { s.Unbalanced = true; s.Reg[code & 7] = new Sym(Kind.New, 0); }
                            else { s.Reg[code & 7] = s.Stack[^1]; s.Stack.RemoveAt(s.Stack.Count - 1); }
                            pc = next; continue;
                        case Op.ASM_NOP:
                            if (memory || code != 0x90 || op.Extended != 0) return false;
                            pc = next; continue;
                    }
                    if (op.Width != 32 || op.Extended != 0) return false;
                    if (!Operation(s, op, memory)) return false;
                    pc = next;
                }
            }

            // A register, load, compare or store operation. Stores mark the path.
            private static bool Operation(PathState s, in Assembly.ICacheEntry op, bool memory)
            {
                byte code = op.Opcode;
                int reg = op.Reg, rm = op.Rm;
                Sym fresh = new(Kind.New, 0);
                switch (op.Index)
                {
                    case Op.ASM_MOV:
                        if (code == 0x89) { Read(s, reg); if (memory) s.Poisoned = true; else s.Reg[rm] = s.Reg[reg]; return true; }
                        if (code == 0x8B) { if (memory) s.Reg[reg] = fresh; else { Read(s, rm); s.Reg[reg] = s.Reg[rm]; } return reg != 4; }
                        if (code is >= 0xB8 and <= 0xBF) { s.Reg[code & 7] = new Sym(Kind.Const, op.Immediate); return (code & 7) != 4; }
                        if (code == 0xC7) { if (memory) s.Poisoned = true; else s.Reg[rm] = new Sym(Kind.Const, op.Immediate); return memory || rm != 4; }
                        if (code == 0xA1 && memory) { s.Reg[0] = fresh; return true; }
                        if (code == 0xA3 && memory) { Read(s, 0); s.Poisoned = true; return true; }
                        return false;
                    case Op.ASM_LEA:
                        if (!memory || reg == 4) return false;
                        s.Reg[reg] = fresh; return true;
                    case Op.ASM_INC or Op.ASM_DEC:
                        s.FlagsSet = true; s.ZF = -1;
                        if (code is >= 0x40 and <= 0x4F) { int r = code & 7; if (r == 4) return false; Read(s, r); s.Reg[r] = fresh; return true; }
                        if (memory) { s.Poisoned = true; return true; }
                        if (rm == 4) return false;
                        Read(s, rm); s.Reg[rm] = fresh; return true;
                    case Op.ASM_ADD or Op.ASM_SUB or Op.ASM_AND or Op.ASM_OR or Op.ASM_XOR or Op.ASM_CMP or Op.ASM_TEST:
                    {
                        bool compare = op.Index is Op.ASM_CMP or Op.ASM_TEST;
                        s.FlagsSet = true; s.ZF = -1;
                        int dest;
                        if (code is 0x81 or 0x83 or 0xF7) { if (!memory) Read(s, rm); dest = memory ? -2 : rm; }
                        else if (code is 0x85) { Read(s, reg); if (!memory) Read(s, rm); dest = -1;
                            if (!memory && reg == rm && s.Reg[reg].Kind == Kind.Const) s.ZF = s.Reg[reg].Value == 0 ? 1 : 0; }
                        else if (code is 0xA9 || (code & 7) == 5) { Read(s, 0); dest = 0; }
                        else if ((code & 7) is 1 or 3)
                        {
                            bool idiom = !memory && reg == rm && op.Index is Op.ASM_XOR or Op.ASM_SUB;
                            if (idiom) { if (!compare) s.Reg[reg] = new Sym(Kind.Const, 0); s.ZF = 1; return reg != 4; }
                            Read(s, reg); if (!memory) Read(s, rm);
                            dest = (code & 7) == 3 ? reg : memory ? -2 : rm;
                        }
                        else return false;
                        if (compare) return true;
                        if (dest == -2) { s.Poisoned = true; return true; }
                        if (dest == 4) return false;
                        if (dest >= 0) s.Reg[dest] = fresh;
                        return true;
                    }
                    default:
                        return false;
                }
            }

            // A path that reached the back edge: one identical iteration.
            private static bool Complete(PathState s)
            {
                if (s.Poisoned || s.Unbalanced || s.Stack.Count != 0 || s.Depth != 0) return false;
                uint written = 0;
                for (int r = 0; r < 8; r++)
                    if (s.Reg[r].Kind != Kind.Orig || s.Reg[r].Value != (uint)r) written |= 1u << r;
                return (written & s.ReadOrig) == 0 && (written & 0x10) == 0;
            }
        }
    }
}
