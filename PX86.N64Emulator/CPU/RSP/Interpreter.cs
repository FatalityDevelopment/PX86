using RSPAssembly = PX86.RSP;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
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
        public int Exec1()
        {
            executed = 0;
            sliceLimit = 1;
            faultCode = 0;
            if ((State->Status & 3) != 0)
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
            executed++;

            return faultCode;
        }

        public int RunX(int budget)
        {
            executed = 0;
            sliceLimit = budget;
            faultCode = 0;

            while (executed < sliceLimit && (State->Status & 3) == 0)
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
                executed++;
            }
            return faultCode != 0 ? faultCode : executed;
        }

    }
}
