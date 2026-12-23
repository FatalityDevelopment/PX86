namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public int ServiceInterrupt(bool nmi)
        {
            int result;

            // Interrupt entry includes an opcode read without advancing PC
            // and one internal cycle before the stack/vector accesses.
            result = bus.Read_SCPU(this, ((uint)*PBR << 16) | GPr[PC].u16, FETCH, 8);
            if (result < 0) return result;
            runState->Count += 6;

            if (!runState->Emulation)
            {
                result = Push(this, *PBR, 8);
                if (result < 0)
                    return result;
            }

            result = Push(this, GPr[PC].u16, 16);
            if (result < 0)
                return result;

            byte flags = *P;
            if (runState->Emulation)
                flags &= unchecked((byte)~FLAG_X);

            result = Push(this, flags, 8);
            if (result < 0)
                return result;

            *P |= FLAG_I;
            *P &= unchecked((byte)~FLAG_D);
            *PBR = 0;

            uint vector = nmi
                ? (runState->Emulation ? 0xFFFAu : 0xFFEAu)
                : (runState->Emulation ? 0xFFFEu : 0xFFEEu);

            result = bus.Read_SCPU(this, vector, TMP, 16);
            if (result < 0)
                return result;

            GPr[PC].u16 = GPr[TMP].u16;
            return 0;
        }
    }
}
