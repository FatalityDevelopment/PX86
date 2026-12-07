namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        public void ProcessException(int exception, uint address)
        {
            SPr[SRR0] = exception == EXC_SystemCall ? address + 4 : address;
            SPr[SRR1] = (*MSR & 0x87C0FFFF) | runState->ExceptionCause;
            runState->ExceptionCause = 0;     // this exception's cause bits only
            uint vector = ((*MSR & 0x40) != 0 ? 0xFFF00000u : 0) | (uint)exception;
            runState->GlobalIndex = (vector - runState->BaseAddress) >> 2;
            uint entered = (*MSR & ~0x0004EF37u) | ((*MSR >> 16) & 1); // Exception LE comes from ILE.
            *MSR = entered;
            tlb.SelectDataMap();
            runState->ClearReservation();
            runState->InException = true;

            // MSR selects direct/translated mappings. No translation changes,
            // so no mapping needs to be cleared or invalidated on exception entry.
            runState->MappingValid = false;

            // Fault paths continue the runner after entry, bypassing normal
            // instruction retirement. Account for this boundary exactly once.
            runState->Cycles++;
            if (++runState->TimeBasePhase == 12)
            {
                runState->TimeBasePhase = 0;
                runState->TimeBase++;
                if (SPr[DEC]-- == 0)
                    runState->DecrementerPending = true;
            }
        }
    }
}
