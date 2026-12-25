using RSPAssembly = PX86.RSP;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        public bool startRec = false;
        // Each vector element field selects eight source lanes. Decode once
        // with the instruction instead of branching for each of eight lanes.
        internal static readonly uint[] ElementLaneMasks =
        [
            0xFAC688u, 0xFAC688u, 0xDA4480u, 0xFED6C9u,
            0x924000u, 0xB6D249u, 0xDB6492u, 0xFFF6DBu,
            0x000000u, 0x249249u, 0x492492u, 0x6DB6DBu,
            0x924924u, 0xB6DB6Du, 0xDB6DB6u, 0xFFFFFFu
        ];

        // Keep a delay slot or unaligned target single across interpreter slices.
        private bool singleIssue;

        // The recompiler ran until now: the interpreter's pairing starts anew; a taken branch's
        // slot is known by itself.
        internal void StartInterpreter() => singleIssue = false;

        private int Decode(uint pc, ref RSPAssembly.ICacheEntry decoded)
        {
            uint word = *(uint*)(RAM.SPIMEMPtr + pc);
            if (decoded.Width != 0 && decoded.Raw32 == word) return 0;
            int index = RSPAssembly.Fetch(word);
            if (index == RSPAssembly.INVALID) return -1;
            if ((uint)index >= (uint)execTable.Length || execTable[index] == null) return -2;
            fixed (RSPAssembly.ICacheEntry* entry = &decoded)
                RSPAssembly.FetchRegs(word, index, entry, pc);
            decoded.Flags2 = ElementLaneMasks[decoded.Element & 15];
            return 0;
        }

        private void Execute(ref RSPAssembly.ICacheEntry decoded, SessionRecorder? sRec,
            bool sRecLoopMode, bool sRecAllowInts)
        {
            // Capture the architectural frame before this instruction changes any state.
            if (sRec != null)
            {
                sRec.Tick(1);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts);
                    if (sRec.LimitReached())
                    {
                        sRec.Reset();
                        startRec = false;
                    }
                }
                else if (sRec.IsRecording)
                {
                    sRec.Stop(1);
                    sRec.Reset();
                }
            }

            if (Tracing) Program.instance!.Grpc.Executed(1, State->PC);
            singleIssue = Issue.IsBranch(decoded.Raw32);
            State->PC = (State->PC + 4) & 0xffc;
            execTable[decoded.Index](this, ref decoded);
            gpr[0] = 0;
        }

        // Debugger stepping always executes just one architectural instruction.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if ((State->Status & 1) != 0) return 1;
            // A debugger step runs the word a stop held at: its resume is spent.
            BreakpointResume = null;
            int result = Run(1, true, sRec, sRecLoopMode, sRecAllowInts);
            return result < 0 ? result : 0;
        }

        public int RunX(int budget, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
            => Run(budget, false, sRec, sRecLoopMode, sRecAllowInts);

        private int Run(int budget, bool step, SessionRecorder? recorder, bool loop, bool allowInts)
        {
            executed = faultCode = 0;
            sliceLimit = budget;
            while (executed < sliceLimit && (State->Status & 1) == 0)
            {
                uint pc = State->PC;
                if (!step && BreakpointCount != 0 && Breakpoints[pc >> 2].OpType != 0)
                {
                    int handled = HandleBreakpoint(Breakpoints + (pc >> 2));
                    if (handled < 0) return handled;
                }
                ref var first = ref instructionCache[pc >> 2];
                int result = Decode(pc, ref first);
                if (result < 0)
                {
                    FaultPC = pc;
                    FaultInstruction = *(uint*)(RAM.SPIMEMPtr + pc);
                    FaultIndex = RSPAssembly.Fetch(FaultInstruction);
                    return result;
                }

                bool taken = State->IsBranching != 0;
                uint destination = State->BranchTarget;
                State->IsBranching = 0;
                Issue issue = Issue.Decode(first);
                ref var next = ref instructionCache[((pc + 4) & 0xffc) >> 2];
                bool pair = !step && !singleIssue && !taken && pc != 0xffc &&
                    (BreakpointCount == 0 || Breakpoints[(pc >> 2) + 1].OpType == 0) &&
                    Decode(pc + 4, ref next) == 0 && Issue.CanPair(first, next);
                if (pair) issue = issue.With(Issue.Decode(next));

                Execute(ref first, recorder, loop, allowInts);
                if (pair) Execute(ref next, recorder, loop, allowInts);
                executed += State->Stages.Advance(issue);
                if (taken)
                {
                    State->PC = destination;
                    singleIssue = (destination & 4) != 0;
                    executed += State->Stages.Advance(default);
                }
            }
            return faultCode != 0 ? faultCode : executed;
        }

    }
}
