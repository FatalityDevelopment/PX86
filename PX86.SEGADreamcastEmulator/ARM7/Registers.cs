using System.Runtime.CompilerServices;

namespace PX86.SEGADreamcastEmulator.ARM7
{
    public unsafe partial class ARM7
    {
        // CPSR write: banks r8-r14 for the new mode and selects its SPSR.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void SetStatus(uint value)
        {
            uint oldMode = *CPSR & 0x1F, newMode = value & 0x1F;
            Register* r = GPr;
            if (oldMode != newMode)
            {
                if (oldMode == MODE_FIQ)
                {
                    for (int k = 0; k < 5; k++) { r[FIQ_BANK + k] = r[8 + k]; r[8 + k] = r[USR_HIGH + k]; }
                }
                else if (newMode == MODE_FIQ)
                {
                    for (int k = 0; k < 5; k++) { r[USR_HIGH + k] = r[8 + k]; r[8 + k] = r[FIQ_BANK + k]; }
                }
                int oldBank = oldMode switch
                {
                    MODE_FIQ => FIQ_BANK + 5, MODE_SVC => BANK_SVC, MODE_ABT => BANK_ABT,
                    MODE_IRQ => BANK_IRQ, MODE_UND => BANK_UND, _ => BANK_USR
                };
                int newBank = newMode switch
                {
                    MODE_FIQ => FIQ_BANK + 5, MODE_SVC => BANK_SVC, MODE_ABT => BANK_ABT,
                    MODE_IRQ => BANK_IRQ, MODE_UND => BANK_UND, _ => BANK_USR
                };
                if (oldBank != newBank)
                {
                    r[oldBank] = r[SP]; r[oldBank + 1] = r[LR];
                    r[SP] = r[newBank]; r[LR] = r[newBank + 1];
                }
            }
            *CPSR = value;
            int spsr = newMode switch
            {
                MODE_FIQ => SPSR_FIQ, MODE_SVC => SPSR_SVC, MODE_ABT => SPSR_ABT,
                MODE_IRQ => SPSR_IRQ, MODE_UND => SPSR_UND, _ => -1
            };
            SPSR = spsr < 0 ? null : &r[spsr].u32;
        }
    }
}
