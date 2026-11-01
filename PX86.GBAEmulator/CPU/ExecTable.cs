namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        private void InitializeExecTable()
        {
            ExecTable = new delegate* managed<CPU, ref ARM7TDMI.ICacheEntry, int>[ARM7TDMI.InstructionCount];
            ExecTable[ARM7TDMI.OpIndexes.ASM_ADC] = &_ASM_ADC;
            ExecTable[ARM7TDMI.OpIndexes.ASM_ADD] = &_ASM_ADD;
            ExecTable[ARM7TDMI.OpIndexes.ASM_AND] = &_ASM_AND;
            ExecTable[ARM7TDMI.OpIndexes.ASM_ASR] = &_ASM_ASR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_B] = &_ASM_B;
            ExecTable[ARM7TDMI.OpIndexes.ASM_BIC] = &_ASM_BIC;
            ExecTable[ARM7TDMI.OpIndexes.ASM_BL] = &_ASM_BL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_BX] = &_ASM_BX;
            ExecTable[ARM7TDMI.OpIndexes.ASM_CDP] = &Undefined;
            ExecTable[ARM7TDMI.OpIndexes.ASM_CMN] = &_ASM_CMN;
            ExecTable[ARM7TDMI.OpIndexes.ASM_CMP] = &_ASM_CMP;
            ExecTable[ARM7TDMI.OpIndexes.ASM_EOR] = &_ASM_EOR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDC] = &Undefined;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDM] = &_ASM_LDM;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDR] = &_ASM_LDR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDRB] = &_ASM_LDRB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDRH] = &_ASM_LDRH;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDRSB] = &_ASM_LDRSB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LDRSH] = &_ASM_LDRSH;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LSL] = &_ASM_LSL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_LSR] = &_ASM_LSR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MCR] = &Undefined;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MLA] = &_ASM_MLA;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MOV] = &_ASM_MOV;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MRC] = &Undefined;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MRS] = &_ASM_MRS;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MSR] = &_ASM_MSR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MUL] = &_ASM_MUL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_MVN] = &_ASM_MVN;
            ExecTable[ARM7TDMI.OpIndexes.ASM_NEG] = &_ASM_NEG;
            ExecTable[ARM7TDMI.OpIndexes.ASM_ORR] = &_ASM_ORR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_POP] = &_ASM_POP;
            ExecTable[ARM7TDMI.OpIndexes.ASM_PUSH] = &_ASM_PUSH;
            ExecTable[ARM7TDMI.OpIndexes.ASM_ROR] = &_ASM_ROR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_RSB] = &_ASM_RSB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_RSC] = &_ASM_RSC;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SBC] = &_ASM_SBC;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SMLAL] = &_ASM_SMLAL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SMULL] = &_ASM_SMULL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_STC] = &Undefined;
            ExecTable[ARM7TDMI.OpIndexes.ASM_STM] = &_ASM_STM;
            ExecTable[ARM7TDMI.OpIndexes.ASM_STR] = &_ASM_STR;
            ExecTable[ARM7TDMI.OpIndexes.ASM_STRB] = &_ASM_STRB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_STRH] = &_ASM_STRH;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SUB] = &_ASM_SUB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SWI] = &_ASM_SWI;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SWP] = &_ASM_SWP;
            ExecTable[ARM7TDMI.OpIndexes.ASM_SWPB] = &_ASM_SWPB;
            ExecTable[ARM7TDMI.OpIndexes.ASM_TEQ] = &_ASM_TEQ;
            ExecTable[ARM7TDMI.OpIndexes.ASM_TST] = &_ASM_TST;
            ExecTable[ARM7TDMI.OpIndexes.ASM_UMLAL] = &_ASM_UMLAL;
            ExecTable[ARM7TDMI.OpIndexes.ASM_UMULL] = &_ASM_UMULL;
        }
        private static int Undefined(CPU cpu, ref ARM7TDMI.ICacheEntry instruction)
        {
            uint oldStatus = *cpu.CPSR;
            cpu.SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
            *cpu.SPSR = oldStatus;
            cpu.GPr[LR].u32 = cpu.runState->Address;
            cpu.runState->Address = 0x04;
            cpu.runState->Sequential = false;
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
            cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
            return 0;
        }
    }
}
