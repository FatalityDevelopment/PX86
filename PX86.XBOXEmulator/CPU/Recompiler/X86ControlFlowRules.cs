using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private static bool ConditionalBranch(in Assembly.ICacheEntry op) =>
            op.Index is Op.ASM_JCC or Op.ASM_LOOP;

        // These instructions end a native section, not the statically known
        // instruction stream. Their continuation can be compiled in the same
        // graph without skipping the actual architectural exit.
        private static bool HasContinuation(in Assembly.ICacheEntry op) =>
            op.Index is Op.ASM_CALL or Op.ASM_CMPS or Op.ASM_LODS or Op.ASM_MOVS or
                Op.ASM_SCAS or Op.ASM_STOS or Op.ASM_INS or Op.ASM_OUTS or
                Op.ASM_IN or Op.ASM_OUT or Op.ASM_PUSHA or Op.ASM_POPA or
                Op.ASM_PUSHF or Op.ASM_PUSHSEG or Op.ASM_ENTER or Op.ASM_STI;

        private static bool DirectCall(in Assembly.ICacheEntry op) =>
            op.Index == Op.ASM_CALL && op.HasModRM == 0;

        private static bool DirectBranch(in Assembly.ICacheEntry op) =>
            ConditionalBranch(op) || op.Index == Op.ASM_JMP && op.HasModRM == 0;

        // A polling loop: a section that ends in a Jcc back to its own first
        // instruction and otherwise only loads memory and computes registers
        // and flags from values the loop never changes (no store, no prefix,
        // no register carried from one iteration to the next). Until a device
        // changes RAM, which happens only between CPU slices, every further
        // iteration is identical, so the back edge may charge the rest of the
        // slice at once (X64Emitter.PollingSkip). Returns the loads to check.
        private static int PollingLoads(ReadOnlySpan<Assembly.ICacheEntry> body, Assembly.ICacheEntry[] result)
        {
            if (body.Length < 2 || body.Length > 12 || body[^1].Index != Op.ASM_JCC) return 0;
            uint written = 0, carried = 0;
            bool flags = false;
            int loads = 0;
            for (int i = 0; i < body.Length - 1; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref body[i];
                if (op.Lock != 0 || op.Repeat != 0 || op.WritesMemory != 0 || op.Segment != 0 || op.AddressSize != 32) return 0;
                bool memory = op.Memory != 0;
                if (memory && op.HasModRM == 0) return 0;
                uint reads = memory ? AddressRegisters(op) : 0, writes = 0;
                int regRegister = op.Width == 8 ? op.Reg & 3 : op.Reg, rmRegister = op.Width == 8 ? op.Rm & 3 : op.Rm;
                uint reg = 1u << regRegister, rm = memory ? 0 : 1u << rmRegister;
                bool partial = op.Width != 32;
                byte code = op.Opcode;
                switch (op.Index)
                {
                    case Op.ASM_NOP:
                        if (memory) return 0;
                        break;
                    case Op.ASM_MOV when op.Extended == 0:
                        if (code is 0x88 or 0x89 && !memory) { reads |= reg; writes = rm; }
                        else if (code is 0x8A or 0x8B) { reads |= rm; writes = reg; }
                        else if (code is >= 0xB0 and <= 0xBF) writes = 1u << (code < 0xB8 ? code & 3 : code & 7);
                        else return 0;
                        break;
                    case Op.ASM_MOVZX or Op.ASM_MOVSX:
                        // A register source may be AH-BH: count both encodings as read.
                        reads |= memory ? 0 : 1u << op.Rm | 1u << (op.Rm & 3);
                        writes = 1u << op.Reg; partial = op.OperandSize != 32;
                        break;
                    case Op.ASM_ADD or Op.ASM_SUB or Op.ASM_AND or Op.ASM_OR or Op.ASM_XOR or Op.ASM_CMP or Op.ASM_TEST:
                        flags = true;
                        bool compare = op.Index is Op.ASM_CMP or Op.ASM_TEST;
                        if (op.Extended != 0) return 0;
                        if (code is 0x80 or 0x81 or 0x83 or 0xF6 or 0xF7) { reads |= rm; if (!compare) writes = rm; }
                        else if (code is 0x84 or 0x85) reads |= reg | rm;
                        else if (code is 0xA8 or 0xA9 || (code & 7) is 4 or 5) { reads |= 1; if (!compare) writes = 1; }
                        else if ((code & 7) is 0 or 1) { if (memory) return 0; reads |= reg | rm; if (!compare) writes = rm; }
                        else if ((code & 7) is 2 or 3)
                        {
                            // XOR/SUB of a register with itself does not read it.
                            bool idiom = !memory && op.Reg == op.Rm && op.Index is Op.ASM_XOR or Op.ASM_SUB;
                            if (!idiom) reads |= reg | rm;
                            if (!compare) writes = reg;
                        }
                        else return 0;
                        break;
                    default:
                        return 0;
                }
                if ((writes & 0x10) != 0) return 0; // ESP
                if (partial) reads |= writes; // the untouched bits come from the last iteration
                carried |= reads & ~written;
                written |= writes;
                if (memory) loads++;
            }
            if (!flags || loads == 0 || (carried & written) != 0) return 0;
            for (int i = 0, n = 0; i < body.Length - 1; i++)
                if (body[i].Memory != 0) result[n++] = body[i];
            return loads;
        }
        // An idle loop: a path from a head instruction back to it through
        // direct jumps and conditional branches whose other edge leaves the
        // path. It only loads memory, compares, tests, moves
        // registers that are not carried between iterations and toggles IF
        // (STI/CLI); every branch reads flags computed earlier in the same
        // iteration. With no store, an iteration that reaches its back edge
        // with the same RAM, no interrupt pending and no trap is repeated
        // unchanged until devices advance at the end of the slice
        // (X64Emitter.IdleSkip). Keyed by the back edge's PC.
        internal sealed class IdleLoop
        {
            internal uint Head;
            internal int Count;
            internal readonly Assembly.ICacheEntry[] Ops = new Assembly.ICacheEntry[IdlePathLimit];
            internal readonly bool[] StayTaken = new bool[IdlePathLimit]; // per op: a branch stays on the loop when taken
            internal int InterruptFlag = -1; // IF after an iteration; -1: not changed
            internal bool EnablesInterrupts;
        }

        private const int IdlePathLimit = 24;
        // The loops of the block being compiled; their objects are used again for the next one.
        private static readonly Dictionary<uint, IdleLoop> idleLoops = new(16);
        private static readonly List<IdleLoop> idleLoopPool = new(16);
        private static readonly List<int> idlePath = new(IdlePathLimit);
        private static readonly List<bool> idleStayTaken = new(IdlePathLimit);
        private static Dictionary<uint, IdleLoop>? FindIdleLoops(bool tail)
        {
            if (tail) return null;
            idleLoops.Clear();
            for (int back = 0; back < retainedCount; back++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[back].Instruction;
                if (!(op.Index == Op.ASM_JCC || op.Index == Op.ASM_JMP && op.HasModRM == 0)) continue;
                int head = IndexOf(cpu.BranchPC(instructionPC[back], op));
                if (head < 0 || !IdleLoopPossible(head, back) || !IdleLoopPath(head, back, idlePath, idleStayTaken)) continue;
                if (idleLoopPool.Count == idleLoops.Count) idleLoopPool.Add(new());
                IdleLoop loop = idleLoopPool[idleLoops.Count];
                if (AnalyzeIdleLoop(idlePath, idleStayTaken, loop)) idleLoops[instructionPC[back]] = loop;
            }
            return idleLoops.Count != 0 ? idleLoops : null;
        }

        // Every path starts with the instructions up to the first branch, so
        // one that AnalyzeIdleLoop never accepts there settles it.
        private static bool IdleLoopPossible(int head, int back)
        {
            for (int i = head; ; i++)
            {
                ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
                if (op.Lock != 0 || op.Segment != 0 || op.AddressSize != 32) return false;
                if (op.Index is Op.ASM_JMP or Op.ASM_JCC) return true;
                if (op.Index is not (Op.ASM_CMP or Op.ASM_TEST) && (op.WritesMemory != 0 ||
                    op.Index is not (Op.ASM_MOV or Op.ASM_MOVZX or Op.ASM_NOP or Op.ASM_STI or Op.ASM_CLI))) return false;
                if (i == back) return true;
                if (i + 1 >= retainedCount || instructionPC[i + 1] != cpu.NextPC(instructionPC[i], op.Length)) return false;
            }
        }

        // The path from head to back: direct jumps are followed, each
        // conditional branch stays on the loop by one edge (taken or
        // fallthrough) and its other edge must leave the path.
        private static bool IdleLoopPath(int head, int back, List<int> path, List<bool> stayTaken)
        {
            path.Clear(); stayTaken.Clear();
            if (!IdleLoopSearch(head, back, path, stayTaken)) return false;
            for (int n = 0; n < path.Count - 1; n++)
            {
                Assembly.ICacheEntry op = decoded[path[n]].Instruction;
                if (op.Index != Op.ASM_JCC) continue;
                uint exit = stayTaken[n] ? cpu.NextPC(instructionPC[path[n]], op.Length) : cpu.BranchPC(instructionPC[path[n]], op);
                // A second edge to the head is another back edge, not a path
                // join: the probe leaves at any branch that deviates.
                foreach (int other in path) if (instructionPC[other] == exit && other != path[0]) return false;
            }
            return true;
        }
        private static bool IdleLoopSearch(int i, int back, List<int> path, List<bool> stayTaken)
        {
            if (path.Count >= IdlePathLimit || path.Contains(i)) return false;
            path.Add(i); stayTaken.Add(false);
            if (i == back) return true;
            ref readonly Assembly.ICacheEntry op = ref decoded[i].Instruction;
            uint next = cpu.NextPC(instructionPC[i], op.Length);
            int fall = i + 1 < retainedCount && instructionPC[i + 1] == next ? i + 1 : -1;
            if (op.Index is Op.ASM_JMP or Op.ASM_JCC)
            {
                if (op.HasModRM != 0) { path.RemoveAt(path.Count - 1); stayTaken.RemoveAt(stayTaken.Count - 1); return false; }
                int taken = IndexOf(cpu.BranchPC(instructionPC[i], op));
                if (taken >= 0)
                {
                    stayTaken[^1] = true;
                    if (IdleLoopSearch(taken, back, path, stayTaken)) return true;
                    stayTaken[^1] = false;
                }
                if (op.Index == Op.ASM_JMP) fall = -1;
            }
            if (fall >= 0 && IdleLoopSearch(fall, back, path, stayTaken)) return true;
            path.RemoveAt(path.Count - 1); stayTaken.RemoveAt(stayTaken.Count - 1);
            return false;
        }

        private static bool AnalyzeIdleLoop(List<int> path, List<bool> stayTaken, IdleLoop loop)
        {
            uint written = 0, carried = 0;
            // clobbered: a load's translation checks ran after the last compare.
            bool flags = false, loads = false, enables = false, clobbered = false;
            int interruptFlag = -1;
            for (int n = 0; n < path.Count; n++)
            {
                Assembly.ICacheEntry op = decoded[path[n]].Instruction;
                loop.Ops[n] = op; loop.StayTaken[n] = stayTaken[n];
                if (op.Lock != 0 || op.Segment != 0 || op.AddressSize != 32) return false;
                bool memory = op.Memory != 0;
                if (op.WritesMemory != 0 && op.Index is not (Op.ASM_CMP or Op.ASM_TEST)) return false;
                switch (op.Index)
                {
                    case Op.ASM_JCC: if (!flags || clobbered) return false; continue;
                    case Op.ASM_JMP: continue;
                    case Op.ASM_STI: interruptFlag = 1; enables = true; continue;
                    case Op.ASM_CLI: interruptFlag = 0; continue;
                    case Op.ASM_NOP when !memory && op.Opcode == 0x90 && op.Extended == 0 && op.Repeat is 0 or 0xF3: continue;
                }
                if (op.Repeat != 0) return false;
                uint reads = memory ? AddressRegisters(op) : 0, writes = 0;
                int regRegister = op.Width == 8 ? op.Reg & 3 : op.Reg, rmRegister = op.Width == 8 ? op.Rm & 3 : op.Rm;
                uint reg = 1u << regRegister, rm = memory ? 0 : 1u << rmRegister;
                bool partial = op.Width != 32;
                byte code = op.Opcode;
                switch (op.Index)
                {
                    case Op.ASM_CMP or Op.ASM_TEST when op.Extended == 0:
                        flags = true;
                        if (code is 0x80 or 0x81 or 0x83 or 0xF6 or 0xF7) reads |= rm;
                        else if (code is 0x38 or 0x39 or 0x3A or 0x3B or 0x84 or 0x85) reads |= reg | rm;
                        else if (code is 0x3C or 0x3D or 0xA8 or 0xA9) reads |= 1;
                        else return false;
                        partial = false;
                        break;
                    case Op.ASM_MOV when op.Extended == 0:
                        if (code is 0x88 or 0x89 && !memory) { reads |= reg; writes = rm; }
                        else if (code is 0x8A or 0x8B) { reads |= rm; writes = reg; }
                        else if (code is >= 0xB0 and <= 0xBF) writes = 1u << (code < 0xB8 ? code & 3 : code & 7);
                        else if (code is 0xA0 or 0xA1 && memory) writes = 1; // AL/EAX from an absolute address
                        else return false;
                        break;
                    case Op.ASM_MOVZX when op.OperandSize == 32:
                        reads |= memory ? 0 : 1u << op.Rm | 1u << (op.Rm & 3);
                        writes = 1u << op.Reg; partial = false;
                        break;
                    default:
                        return false;
                }
                if ((writes & 0x10) != 0) return false; // ESP
                if (partial) reads |= writes;
                carried |= reads & ~written;
                written |= writes;
                loads |= memory;
                if (op.Index is Op.ASM_CMP or Op.ASM_TEST) clobbered = false;
                else if (memory) clobbered = true;
            }
            if (!loads && !enables || (carried & written) != 0) return false;
            loop.Head = instructionPC[path[0]]; loop.Count = path.Count;
            loop.InterruptFlag = interruptFlag; loop.EnablesInterrupts = enables;
            return true;
        }

        private static uint AddressRegisters(in Assembly.ICacheEntry op)
        {
            if (op.HasModRM == 0) return 0; // moffs: absolute address
            if (op.HasSIB != 0)
                return (op.Mod == 0 && op.SIBBase == 5 ? 0u : 1u << op.SIBBase) | (op.SIBIndex == 4 ? 0u : 1u << op.SIBIndex);
            return op.Mod == 0 && op.Rm == 5 ? 0u : 1u << op.Rm;
        }
    }
}
