using ICacheEntry = PX86.DSP56300.ICacheEntry;

namespace PX86.XBOXEmulator.DSP
{
    public sealed unsafe partial class DSP
    {
        private static readonly delegate* managed<DSP, ref ICacheEntry, int>[] ExecTable =
        [
            &_ASM_INVALID,
            &_ASM_ABS,
            &_ASM_ADC,
            &_ASM_ADD,
            &_ASM_ADDL,
            &_ASM_ADDR,
            &_ASM_AND,
            &_ASM_ANDI,
            &_ASM_ASL,
            &_ASM_ASR,
            &_ASM_BCC,
            &_ASM_BCHG,
            &_ASM_BCLR,
            &_ASM_BRA,
            &_ASM_BRCLR,
            &_ASM_BRKCC,
            &_ASM_BRSET,
            &_ASM_BSCC,
            &_ASM_BSCLR,
            &_ASM_BSET,
            &_ASM_BSR,
            &_ASM_BSSET,
            &_ASM_BTST,
            &_ASM_CLB,
            &_ASM_CLR,
            &_ASM_CMP,
            &_ASM_CMPM,
            &_ASM_CMPU,
            &_ASM_DEC,
            &_ASM_DIV,
            &_ASM_DMAC,
            &_ASM_DO,
            &_ASM_DOR,
            &_ASM_ENDDO,
            &_ASM_EOR,
            &_ASM_EXTRACT,
            &_ASM_EXTRACTU,
            &_ASM_INC,
            &_ASM_INSERT,
            &_ASM_JCC,
            &_ASM_JCLR,
            &_ASM_JMP,
            &_ASM_JSCC,
            &_ASM_JSCLR,
            &_ASM_JSET,
            &_ASM_JSR,
            &_ASM_JSSET,
            &_ASM_LRA,
            &_ASM_LSL,
            &_ASM_LSR,
            &_ASM_LUA,
            &_ASM_MAC,
            &_ASM_MACI,
            &_ASM_MACR,
            &_ASM_MACRI,
            &_ASM_MAX,
            &_ASM_MAXM,
            &_ASM_MERGE,
            &_ASM_MOVE,
            &_ASM_MOVEC,
            &_ASM_MOVEM,
            &_ASM_MOVEP,
            &_ASM_MPY,
            &_ASM_MPYI,
            &_ASM_MPYR,
            &_ASM_MPYRI,
            &_ASM_NEG,
            &_ASM_NOP,
            &_ASM_NORM,
            &_ASM_NORMF,
            &_ASM_NOT,
            &_ASM_OR,
            &_ASM_ORI,
            &_ASM_REP,
            &_ASM_RND,
            &_ASM_ROL,
            &_ASM_ROR,
            &_ASM_RTI,
            &_ASM_RTS,
            &_ASM_SBC,
            &_ASM_STOP,
            &_ASM_SUB,
            &_ASM_SUBL,
            &_ASM_SUBR,
            &_ASM_TCC,
            &_ASM_TFR,
            &_ASM_TST,
            &_ASM_VSL,
            &_ASM_WAIT,
        ];

        // Form zero has no parallel operation and executes the primary handler directly.
        private static readonly delegate* managed<DSP, ref ICacheEntry, int>[] ParallelExecTable =
        [
            &_ASM_INVALID,         // 0: not used
            &_PAR_REGISTER<WithAlu>,        // 1: register to register
            &_PAR_IMMEDIATE<WithAlu>,       // 2: immediate to register
            &_PAR_MEMORY<WithAlu>,          // 3: single X/Y memory move
            &_PAR_ADDRESS<WithAlu>,         // 4: address update
            &_PAR_XY<WithAlu>,              // 5: dual X/Y move
            &_PAR_MEMORY_REGISTER<WithAlu>, // 6: X memory and register move
            &_PAR_MEMORY_REGISTER<WithAlu>, // 7: Y memory and register move
            &_PAR_REGISTER_MEMORY<WithAlu>, // 8: X register and memory move
            &_PAR_REGISTER_MEMORY<WithAlu>, // 9: Y register and memory move
            &_PAR_LONG<WithAlu>,            // 10: long memory move
            &_PAR_IF<WithAlu>,              // 11: conditional ALU, preserve CCR
            &_PAR_IFU<WithAlu>,             // 12: conditional ALU, update CCR
        ];

        private static readonly delegate* managed<DSP, ref ICacheEntry, int>[] ParallelMoveTable =
        [
            &_ASM_INVALID,         // 0: not used
            &_PAR_REGISTER<MoveOnly>,        // 1: register to register
            &_PAR_IMMEDIATE<MoveOnly>,       // 2: immediate to register
            &_PAR_MEMORY<MoveOnly>,          // 3: single X/Y memory move
            &_PAR_ADDRESS<MoveOnly>,         // 4: address update
            &_PAR_XY<MoveOnly>,              // 5: dual X/Y move
            &_PAR_MEMORY_REGISTER<MoveOnly>, // 6: X memory and register move
            &_PAR_MEMORY_REGISTER<MoveOnly>, // 7: Y memory and register move
            &_PAR_REGISTER_MEMORY<MoveOnly>, // 8: X register and memory move
            &_PAR_REGISTER_MEMORY<MoveOnly>, // 9: Y register and memory move
            &_PAR_LONG<MoveOnly>,            // 10: long memory move
            &_PAR_IF<MoveOnly>,              // 11: conditional ALU, preserve CCR
            &_PAR_IFU<MoveOnly>,             // 12: conditional ALU, update CCR
        ];
    }
}
