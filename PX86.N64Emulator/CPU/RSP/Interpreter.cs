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

        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            executed = 0;
            sliceLimit = 1;
            faultCode = 0;
            if ((State->Status & 1) != 0)
                return 1;

            uint pc = State->PC;
            uint word = *(uint*)(RAM.SPIMEMPtr + pc);
            ref RSPAssembly.ICacheEntry decoded = ref instructionCache[pc >> 2];
            // Width == 0 marks an uninitialized slot. RSP instructions
            // are always 32-bit; the raw word detects overwritten IMEM.
            if (decoded.Width == 0 || decoded.Raw32 != word)
            {
                int index = RSPAssembly.Fetch(word);
                if (index == RSPAssembly.INVALID)
                {
                    FaultPC = pc;
                    FaultInstruction = word;
                    FaultIndex = index;
                    return -1;
                }
                if ((uint)index >= (uint)execTable.Length || execTable[index] == null)
                {
                    FaultPC = pc;
                    FaultInstruction = word;
                    FaultIndex = index;
                    return -2;
                }
                // FetchRegs writes every decode field; decoding in place keeps the
                // recompiler's half of the entry (its block and owner state).
                fixed (RSPAssembly.ICacheEntry* entry = &decoded)
                    RSPAssembly.FetchRegs(word, index, entry, pc);
                decoded.Flags2 = ElementLaneMasks[decoded.Element & 15];
            }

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

            // Resolve a branch only after its delay-slot instruction has run.
            // A branch taken by this instruction is retained for the next one.
            byte doJump = State->IsBranching;
            uint destination = State->BranchTarget;
            State->IsBranching = 0;
            State->PC = (pc + 4) & 0xffc;
            execTable[decoded.Index](this, ref decoded);
            if (doJump != 0)
                State->PC = destination;
            gpr[0] = 0;

            // Scalar loads/coprocessor moves need two intervening issue
            // stages before a consumer; ALU results bypass these stages.
            int stalls = (decoded.ScalarReadMask & State->ScalarStage0) != 0 ? 2 :
                (decoded.ScalarReadMask & State->ScalarStage1) != 0 ? 1 : 0;
            if ((decoded.Flags & RSPAssembly.PipelineStore) != 0)
            {
                if (stalls == 0 && (State->ScalarStage1 & 1) != 0)
                    stalls = (State->ScalarStage0 & 1) != 0 ? 2 : 1;
                else if (stalls == 1 && (State->ScalarStage0 & 1) != 0)
                    stalls = 2;
            }
            State->ScalarStage1 = stalls == 0 ? State->ScalarStage0 : 0;
            State->ScalarStage0 = (decoded.Flags & RSPAssembly.DelayedScalarResult) != 0
                ? (1u << decoded.Rt) & ~1u : 0;
            if ((decoded.Flags & RSPAssembly.PipelineLoad) != 0)
                State->ScalarStage0 |= 1;
            executed += 1 + stalls;

            // A taken branch inserts a pipeline bubble after its delay slot.
            if (doJump != 0)
            {
                State->ScalarStage1 = State->ScalarStage0;
                State->ScalarStage0 = 0;
                executed++;
            }

            return faultCode;
        }

        public int RunX(int budget, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            executed = 0;
            sliceLimit = budget;
            faultCode = 0;

            while (executed < sliceLimit && (State->Status & 1) == 0)
            {
                uint pc = State->PC;
                uint word = *(uint*)(RAM.SPIMEMPtr + pc);
                ref RSPAssembly.ICacheEntry decoded = ref instructionCache[pc >> 2];
                // Width == 0 marks an uninitialized slot. RSP instructions
                // are always 32-bit; the raw word detects overwritten IMEM.
                if (decoded.Width == 0 || decoded.Raw32 != word)
                {
                    int index = RSPAssembly.Fetch(word);
                    if (index == RSPAssembly.INVALID)
                    {
                        FaultPC = pc;
                        FaultInstruction = word;
                        FaultIndex = index;
                        return -1;
                    }
                    if ((uint)index >= (uint)execTable.Length || execTable[index] == null)
                    {
                        FaultPC = pc;
                        FaultInstruction = word;
                        FaultIndex = index;
                        return -2;
                    }
                    // FetchRegs writes every decode field; decoding in place keeps the
                    // recompiler's half of the entry (its block and owner state).
                    fixed (RSPAssembly.ICacheEntry* entry = &decoded)
                        RSPAssembly.FetchRegs(word, index, entry, pc);
                    decoded.Flags2 = ElementLaneMasks[decoded.Element & 15];
                }

                // Capture this frame before advancing PC or executing the instruction.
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

                // Resolve a branch only after its delay-slot instruction has run.
                // A branch taken by this instruction is retained for the next one.
                byte doJump = State->IsBranching;
                uint destination = State->BranchTarget;
                State->IsBranching = 0;
                State->PC = (pc + 4) & 0xffc;
                execTable[decoded.Index](this, ref decoded);
                if (doJump != 0)
                    State->PC = destination;
                gpr[0] = 0;

                // Scalar loads/coprocessor moves need two intervening issue
                // stages before a consumer; ALU results bypass these stages.
                int stalls = (decoded.ScalarReadMask & State->ScalarStage0) != 0 ? 2 :
                    (decoded.ScalarReadMask & State->ScalarStage1) != 0 ? 1 : 0;
                if ((decoded.Flags & RSPAssembly.PipelineStore) != 0)
                {
                    if (stalls == 0 && (State->ScalarStage1 & 1) != 0)
                        stalls = (State->ScalarStage0 & 1) != 0 ? 2 : 1;
                    else if (stalls == 1 && (State->ScalarStage0 & 1) != 0)
                        stalls = 2;
                }
                State->ScalarStage1 = stalls == 0 ? State->ScalarStage0 : 0;
                State->ScalarStage0 = (decoded.Flags & RSPAssembly.DelayedScalarResult) != 0
                    ? (1u << decoded.Rt) & ~1u : 0;
                if ((decoded.Flags & RSPAssembly.PipelineLoad) != 0)
                    State->ScalarStage0 |= 1;
                executed += 1 + stalls;

                // A taken branch inserts a pipeline bubble after its delay slot.
                if (doJump != 0)
                {
                    State->ScalarStage1 = State->ScalarStage0;
                    State->ScalarStage0 = 0;
                    executed++;
                }
            }
            return faultCode != 0 ? faultCode : executed;
        }

    }
}
