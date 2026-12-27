using static PX86.DSP56300;
using O = PX86.DSP56300.OpIndexes;
using ICacheEntry = PX86.DSP56300.ICacheEntry;

namespace PX86.XBOXEmulator.DSP;

public sealed unsafe partial class DSP
{
    // Condition codes live after the instruction at each P address, for the
    // program version they were computed from.
    private byte[]? ccrLiveOut;
    private long ccrLiveVersion = -1;
    private bool programHazard;
    private bool[]? loopEnds;
    private long loopEndsVersion = -1;

    private static partial class JITx86_DSP56300
    {
        private const int AllCCR = 0x3F;

        // Whole-program condition-code liveness over the static control flow
        // of P memory. Each instruction's reads and writes come from its own
        // emission (X64DSPEmitter.CCRRead/CCRKill: any SR use other than a
        // known writer or a condition reads every code; a reading instruction kills nothing,
        // its writes may be conditional). Successors: fallthrough, direct
        // branch and call targets, the DO back edge (LA to the loop start) and
        // skip (to LA + 1), the REP self edge. RTS continues at any PC the
        // stack can hold: after a call, at a DO loop's start, or what is on it
        // now. RTI, register-indirect jumps, BRK, STOP and WAIT continue
        // anywhere: every code is live.
        // A program that writes LA, SP or the stack directly can form loops
        // the static flow does not show: every code is live everywhere.
        // Blocks that use the result check the program version at entry.
        private static byte[] CCRLiveOut(DSP dsp)
        {
            long version = dsp.nativeContext->ProgramVersion;
            if (dsp.ccrLiveOut != null && dsp.ccrLiveVersion == version) return dsp.ccrLiveOut;
            const int Size = 4096;
            var reads = new byte[Size];
            var kills = new byte[Size];
            var any = new bool[Size];
            var successors = new List<int>[Size];
            bool hazard = false;
            for (uint pc = 0; pc < Size; pc++)
            {
                var next = successors[pc] = new List<int>(2);
                ICacheEntry op = default;
                int decode = Decode(dsp.pp[pc], pc + 1 < Size ? dsp.pp[pc + 1] : 0, ref op);
                if (decode < 0 || op.Width < 1 || pc + (uint)op.Width > Size) { reads[pc] = AllCCR; any[pc] = true; continue; }
                var e = new X64DSPEmitter(0);
                var emit = new OpEmitter(dsp, e, op, pc, -10000, false);
                if (!emit.Emit()) { reads[pc] = AllCCR; any[pc] = true; continue; }
                hazard |= emit.Hazard;
                reads[pc] = (byte)e.CCRRead;
                kills[pc] = e.CCRRead != 0 || e.CCRConditional ? (byte)0 : (byte)e.CCRKill;
                int fall = (int)(pc + (uint)op.Width);
                void To(long target) { if (target is >= 0 and < Size) next.Add((int)target); else any[pc] = true; }
                switch (op.Index)
                {
                    case O.ASM_BRA: case O.ASM_BSR: case O.ASM_BCC: case O.ASM_BSCC:
                        if (op.Form % 3 == 2) any[pc] = true; else To((pc + op.Reg0) & 0xffffff);
                        if (op.Index is O.ASM_BCC or O.ASM_BSCC) To(fall);
                        break;
                    case O.ASM_JMP: case O.ASM_JSR: case O.ASM_JCC: case O.ASM_JSCC:
                        if (op.Form == 1) any[pc] = true; else To(op.Reg0);
                        if (op.Index is O.ASM_JCC or O.ASM_JSCC) To(fall);
                        break;
                    case O.ASM_BRCLR: case O.ASM_BRSET: case O.ASM_BSCLR: case O.ASM_BSSET:
                        To((pc + op.Reg2) & 0xffffff); To(fall); break;
                    case O.ASM_JCLR: case O.ASM_JSET: case O.ASM_JSCLR: case O.ASM_JSSET:
                        To(op.Reg2); To(fall); break;
                    case O.ASM_DO: case O.ASM_DOR:
                        To(fall);
                        To((op.Index == O.ASM_DOR ? (pc + op.Reg1) & 0xffffff : op.Reg1) + 1);
                        break;
                    case O.ASM_RTS: break; // below
                    case O.ASM_RTI: case O.ASM_BRKCC: case O.ASM_STOP: case O.ASM_WAIT:
                        any[pc] = true; break;
                    default:
                        To(fall); break;
                }
            }
            // DO back edges and REP self edges.
            var returnTo = new HashSet<int>();
            var returning = new List<uint>();
            for (uint pc = 0; pc < Size; pc++)
            {
                ICacheEntry op = default;
                if (Decode(dsp.pp[pc], pc + 1 < Size ? dsp.pp[pc + 1] : 0, ref op) < 0 || op.Width < 1) continue;
                uint fall = pc + (uint)op.Width;
                if (op.Index == O.ASM_RTS) returning.Add(pc);
                if (fall < Size && op.Index is (O.ASM_DO or O.ASM_DOR or O.ASM_JSR or O.ASM_BSR or O.ASM_JSCC or O.ASM_BSCC or
                    O.ASM_JSCLR or O.ASM_JSSET or O.ASM_BSCLR or O.ASM_BSSET)) returnTo.Add((int)fall);
                if (op.Index is O.ASM_DO or O.ASM_DOR)
                {
                    uint end = op.Index == O.ASM_DOR ? (pc + op.Reg1) & 0xffffff : op.Reg1;
                    if (end < Size && fall < Size)
                    {
                        successors[end].Add((int)fall);
                        // LA is the second word when the loop ends with a two-word instruction.
                        if (end > 0) successors[end - 1].Add((int)fall);
                    }
                }
                else if (op.Index == O.ASM_REP && fall < Size) successors[fall].Add((int)fall);
            }
            foreach (uint value in dsp.stackPC) returnTo.Add((int)(value & 0xffffff));
            returnTo.RemoveWhere(value => value >= Size);
            var returns = new bool[Size];
            foreach (uint pc in returning) returns[pc] = true;
            var liveIn = new byte[Size];
            var liveOut = new byte[Size];
            if (hazard) Array.Fill(liveOut, (byte)AllCCR);
            else
            {
                for (bool changed = true; changed;)
                {
                    changed = false;
                    int returned = 0;
                    foreach (int target in returnTo) returned |= liveIn[target];
                    for (int pc = Size - 1; pc >= 0; pc--)
                    {
                        int outSet = any[pc] ? AllCCR : 0;
                        foreach (int s in successors[pc]) outSet |= liveIn[s];
                        if (returns[pc]) outSet |= returned;
                        int inSet = reads[pc] | (outSet & ~kills[pc]);
                        if (outSet != liveOut[pc] || inSet != liveIn[pc])
                        {
                            liveOut[pc] = (byte)outSet; liveIn[pc] = (byte)inSet; changed = true;
                        }
                    }
                }
            }
            dsp.ccrLiveOut = liveOut;
            dsp.ccrLiveVersion = version;
            dsp.programHazard = hazard;
            return liveOut;
        }

        // P addresses LA can hold while LF is set, for this program version.
        // LA changes only by DO/DOR (to the loop end) and by the loop-end and
        // ENDDO pops of what DO pushed from LA; with no direct LA, SP or
        // stack writes (hazard) its values are closed over: the loop ends of
        // the program, LA and the hardware stack now, and every PC the stack
        // can hold (call returns, DO loop starts), so even an unbalanced stack
        // yields none outside. An exit whose end is not in the set never ends
        // a loop iteration. Blocks that use the result check the program
        // version at entry.
        private static bool[] PossibleLoopEnds(DSP dsp)
        {
            long version = dsp.nativeContext->ProgramVersion;
            if (dsp.loopEnds != null && dsp.loopEndsVersion == version) return dsp.loopEnds;
            CCRLiveOut(dsp);
            const int Size = 4096;
            var ends = new bool[Size];
            void Mark(uint address) { if (address < Size) ends[address] = true; }
            if (dsp.programHazard) Array.Fill(ends, true);
            else
            {
                for (uint pc = 0; pc < Size; pc++)
                {
                    ICacheEntry op = default;
                    if (Decode(dsp.pp[pc], pc + 1 < Size ? dsp.pp[pc + 1] : 0, ref op) < 0 || op.Width < 1) continue;
                    uint fall = pc + (uint)op.Width;
                    switch (op.Index)
                    {
                        case O.ASM_DO: case O.ASM_DOR:
                            Mark(op.Index == O.ASM_DOR ? (pc + op.Reg1) & 0xffffff : op.Reg1); Mark(fall); break;
                        case O.ASM_JSR: case O.ASM_BSR: case O.ASM_JSCC: case O.ASM_BSCC:
                        case O.ASM_JSCLR: case O.ASM_JSSET: case O.ASM_BSCLR: case O.ASM_BSSET:
                            Mark(fall); break;
                    }
                }
                Mark(dsp.Reg[LA]);
                foreach (uint value in dsp.stackPC) Mark(value & 0xffffff);
            }
            dsp.loopEnds = ends;
            dsp.loopEndsVersion = version;
            return ends;
        }
    }
}
