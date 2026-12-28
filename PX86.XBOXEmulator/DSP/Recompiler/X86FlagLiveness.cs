using static PX86.DSP56300;
using O = PX86.DSP56300.OpIndexes;
using ICacheEntry = PX86.DSP56300.ICacheEntry;

namespace PX86.XBOXEmulator.DSP;

public sealed unsafe partial class DSP
{
    // What one P word means for the control flow and the condition codes, decoded with the word
    // after it. Kept until one of the two changes.
    private struct WordFacts
    {
        public byte Reads, Kills;
        public bool Any, Hazard, Decoded, Return, Call, Loop, Repeat;
        public int Next, Target, Fall, LoopEnd; // -1: none
    }
    private const int ProgramSize = 4096;
    private readonly WordFacts[] wordFacts = new WordFacts[ProgramSize];
    private readonly uint[] analyzedWords = new uint[ProgramSize];
    private readonly int[] changedWords = new int[ProgramSize];
    private bool programReplaced = true;

    // Condition codes live after the instruction at each P address, and the P addresses LA can
    // hold, for the program version they were computed from.
    private byte[] ccrLiveOut = new byte[ProgramSize], nextLiveOut = new byte[ProgramSize];
    private bool[] loopEnds = new bool[ProgramSize], nextLoopEnds = new bool[ProgramSize];
    private readonly byte[] ccrLiveIn = new byte[ProgramSize];
    private readonly bool[] returnTargets = new bool[ProgramSize], loopLast = new bool[ProgramSize];
    // Successors besides the two of the instruction itself: a list per word.
    private readonly int[] extraFirst = new int[ProgramSize], extraNext = new int[ProgramSize * 3], extraTarget = new int[ProgramSize * 3];
    private long analyzedVersion = -1;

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
        // A program that writes LA, SP or the stack directly, or ends a loop
        // on a call, can form loops the static flow does not show: every code
        // is live everywhere.
        // Blocks that use the result check the program version at entry.
        // Returns whether the blocks of an earlier version are valid again: the words written since
        // then changed nothing for the rest of the program. Blocks that hold such a word are gone.
        private static bool AnalyzeProgram(DSP dsp)
        {
            NativeContext* context = dsp.nativeContext;
            if (dsp.analyzedVersion == context->ProgramVersion && !dsp.programReplaced) return false;
            WordFacts[] facts = dsp.wordFacts;
            bool replaced = dsp.programReplaced;
            // Compared with the words themselves: compiled code writes P memory too.
            uint[] known = dsp.analyzedWords; int[] changes = dsp.changedWords;
            int changed = 0;
            for (int pc = 0; pc < ProgramSize; pc++)
                if (replaced || known[pc] != dsp.pp[pc]) { known[pc] = dsp.pp[pc]; changes[changed++] = pc; }
            for (int i = 0; i < changed; i++)
            {
                int pc = changes[i];
                facts[pc] = ReadFacts(dsp, (uint)pc);
                if (pc != 0 && !replaced) facts[pc - 1] = ReadFacts(dsp, (uint)pc - 1);
            }
            bool hazard = UnknownLoop(dsp);
            for (int pc = 0; pc < ProgramSize; pc++) hazard |= facts[pc].Hazard || EndsOnCall(facts, facts[pc]);
            FindLiveOut(dsp, hazard);
            FindLoopEnds(dsp, hazard);
            bool same = !replaced;
            for (int pc = 0, i = 0; pc < ProgramSize && same; pc++)
            {
                if (i < changed && changes[i] == pc) { i++; continue; }
                same = dsp.ccrLiveOut[pc] == dsp.nextLiveOut[pc] && dsp.loopEnds[pc] == dsp.nextLoopEnds[pc];
            }
            (dsp.ccrLiveOut, dsp.nextLiveOut) = (dsp.nextLiveOut, dsp.ccrLiveOut);
            (dsp.loopEnds, dsp.nextLoopEnds) = (dsp.nextLoopEnds, dsp.loopEnds);
            if (same) context->ProgramVersion = dsp.analyzedVersion;
            else dsp.analyzedVersion = context->ProgramVersion;
            dsp.programReplaced = false;
            return same;
        }

        // An active loop whose DO is no longer in P memory: the static flow does not show it either.
        // Follows the hardware stack down: a DO pushed LA and LC, then the loop start and SR; a call
        // pushed its return address and SR.
        private static bool UnknownLoop(DSP dsp)
        {
            uint loopEnd = dsp.Reg[LA];
            bool active = (dsp.Reg[SR] & 0x8000) != 0;
            for (int n = dsp.runState.StackDepth; n > 0; n--)
            {
                uint address = dsp.stackPC[n];
                bool loop = false, call = false;
                foreach (ref readonly WordFacts f in dsp.wordFacts.AsSpan())
                {
                    if ((uint)f.Fall != address) continue;
                    loop |= f.Loop && (uint)f.LoopEnd == loopEnd;
                    call |= f.Call;
                }
                if (active && !loop && !call) return true;
                active = (dsp.stackSR[n] & 0x8000) != 0;
                if (loop && !call && n > 1) loopEnd = dsp.stackPC[--n];
            }
            return active;
        }

        // A loop whose last instruction is a call pops the call's stack entry as its own: LA and LC
        // then come from a pushed address and SR.
        private static bool EndsOnCall(WordFacts[] facts, in WordFacts f) =>
            f.Loop && f.LoopEnd < ProgramSize && (facts[f.LoopEnd].Call || f.LoopEnd > 0 && facts[f.LoopEnd - 1].Call);

        private static WordFacts ReadFacts(DSP dsp, uint pc)
        {
            var facts = new WordFacts { Next = -1, Target = -1, Fall = -1, LoopEnd = -1 };
            ICacheEntry op = default;
            int decode = Decode(dsp.pp[pc], pc + 1 < ProgramSize ? dsp.pp[pc + 1] : 0, ref op);
            if (decode >= 0 && op.Width >= 1)
            {
                int fall = (int)(pc + (uint)op.Width);
                facts.Decoded = true; facts.Fall = fall;
                facts.Return = op.Index == O.ASM_RTS;
                facts.Repeat = op.Index == O.ASM_REP;
                facts.Loop = op.Index is O.ASM_DO or O.ASM_DOR;
                facts.Call = op.Index is O.ASM_JSR or O.ASM_BSR or O.ASM_JSCC or O.ASM_BSCC or
                    O.ASM_JSCLR or O.ASM_JSSET or O.ASM_BSCLR or O.ASM_BSSET;
                if (facts.Loop) facts.LoopEnd = (int)(op.Index == O.ASM_DOR ? (pc + op.Reg1) & 0xffffff : op.Reg1);
            }
            if (!facts.Decoded || pc + (uint)op.Width > ProgramSize) { facts.Reads = AllCCR; facts.Any = true; return facts; }
            X64DSPEmitter e = dsp.compiler!.Emitter;
            e.Restart(0);
            OpEmitter emit = dsp.compiler.Op.Start(op, pc, -10000, false, default);
            if (!emit.Emit()) { facts.Reads = AllCCR; facts.Any = true; return facts; }
            facts.Hazard = emit.Hazard;
            facts.Reads = (byte)e.CCRRead;
            facts.Kills = e.CCRRead != 0 || e.CCRConditional ? (byte)0 : (byte)e.CCRKill;
            long target = -1; bool falls = false;
            switch (op.Index)
            {
                case O.ASM_BRA: case O.ASM_BSR: case O.ASM_BCC: case O.ASM_BSCC:
                    if (op.Form % 3 == 2) facts.Any = true; else target = (pc + op.Reg0) & 0xffffff;
                    falls = op.Index is O.ASM_BCC or O.ASM_BSCC;
                    break;
                case O.ASM_JMP: case O.ASM_JSR: case O.ASM_JCC: case O.ASM_JSCC:
                    if (op.Form == 1) facts.Any = true; else target = op.Reg0;
                    falls = op.Index is O.ASM_JCC or O.ASM_JSCC;
                    break;
                case O.ASM_BRCLR: case O.ASM_BRSET: case O.ASM_BSCLR: case O.ASM_BSSET:
                    target = (pc + op.Reg2) & 0xffffff; falls = true; break;
                case O.ASM_JCLR: case O.ASM_JSET: case O.ASM_JSCLR: case O.ASM_JSSET:
                    target = op.Reg2; falls = true; break;
                case O.ASM_DO: case O.ASM_DOR:
                    target = (long)facts.LoopEnd + 1; falls = true; break;
                case O.ASM_RTS: break; // continues where the calls return to
                case O.ASM_RTI: case O.ASM_BRKCC: case O.ASM_STOP: case O.ASM_WAIT:
                    facts.Any = true; break;
                default:
                    falls = true; break;
            }
            if (target >= ProgramSize) facts.Any = true; else facts.Target = (int)target;
            if (falls) { if (facts.Fall < ProgramSize) facts.Next = facts.Fall; else facts.Any = true; }
            return facts;
        }

        private static void FindLiveOut(DSP dsp, bool hazard)
        {
            byte[] liveOut = dsp.nextLiveOut, liveIn = dsp.ccrLiveIn;
            if (hazard) { Array.Fill(liveOut, (byte)AllCCR); return; }
            WordFacts[] facts = dsp.wordFacts;
            bool[] returnTo = dsp.returnTargets, ends = dsp.loopLast;
            int[] first = dsp.extraFirst, following = dsp.extraNext, targets = dsp.extraTarget;
            Array.Clear(liveOut); Array.Clear(liveIn); Array.Clear(returnTo); Array.Clear(ends); Array.Fill(first, -1);
            int extras = 0;
            void Extra(int from, int to) { targets[extras] = to; following[extras] = first[from]; first[from] = extras++; }
            // DO back edges and REP self edges.
            for (int pc = 0; pc < ProgramSize; pc++)
            {
                ref WordFacts f = ref facts[pc];
                if (!f.Decoded || f.Fall >= ProgramSize) continue;
                if (f.Loop || f.Call) returnTo[f.Fall] = true;
                if (f.Loop && f.LoopEnd < ProgramSize)
                {
                    Extra(f.LoopEnd, f.Fall);
                    // LA is the second word when the loop ends with a two-word instruction.
                    if (f.LoopEnd > 0) Extra(f.LoopEnd - 1, f.Fall);
                    // After a return out of a loop, its end goes to what is on the stack then.
                    ends[f.LoopEnd] = true;
                    if (f.LoopEnd > 0) ends[f.LoopEnd - 1] = true;
                }
                else if (f.Repeat) Extra(f.Fall, f.Fall);
            }
            foreach (uint value in dsp.stackPC) if ((value & 0xffffff) < ProgramSize) returnTo[value & 0xffffff] = true;
            for (bool changed = true; changed;)
            {
                changed = false;
                int returned = 0;
                for (int pc = 0; pc < ProgramSize; pc++) if (returnTo[pc]) returned |= liveIn[pc];
                for (int pc = ProgramSize - 1; pc >= 0; pc--)
                {
                    ref WordFacts f = ref facts[pc];
                    int outSet = f.Any ? AllCCR : 0;
                    if (f.Next >= 0) outSet |= liveIn[f.Next];
                    if (f.Target >= 0) outSet |= liveIn[f.Target];
                    for (int i = first[pc]; i >= 0; i = following[i]) outSet |= liveIn[targets[i]];
                    if (f.Return || ends[pc]) outSet |= returned;
                    int inSet = f.Reads | (outSet & ~f.Kills);
                    if (outSet != liveOut[pc] || inSet != liveIn[pc])
                    {
                        liveOut[pc] = (byte)outSet; liveIn[pc] = (byte)inSet; changed = true;
                    }
                }
            }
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
        private static void FindLoopEnds(DSP dsp, bool hazard)
        {
            bool[] ends = dsp.nextLoopEnds;
            Array.Fill(ends, hazard);
            if (hazard) return;
            void Mark(uint address) { if (address < ProgramSize) ends[address] = true; }
            foreach (ref readonly WordFacts f in dsp.wordFacts.AsSpan())
            {
                if (f.Loop) Mark((uint)f.LoopEnd);
                if (f.Loop || f.Call) Mark((uint)f.Fall);
            }
            Mark(dsp.Reg[LA]);
            foreach (uint value in dsp.stackPC) Mark(value & 0xffffff);
        }
    }
}
