using System;
using E = PX86.DSP16.ExtensionOpIndexes;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        // Only L/LN writing AC.m has runtime-dependent bus destinations.
        // All other DSP parallel write destinations were decoded already.
        private bool packedExtensionWrites;
        // Compile-time write-bus lanes. Address updates may move to commit
        // only when the primary leaves AR/IX/WR unchanged. No guest result
        // is kept outside the existing register backing after the instruction.
        private bool deferExtensionAddresses;
        private uint deferredAddressSlots, indexedAddressSlots, zeroExtensionSlots;

        private void ReadDSPParallelValue(int source)
        {
            GuestRead(0, source);
            if (source < 30) return;
            if (KnownMode(0x4000, out bool sxm)) { if (sxm) EmitSaturatedACMiddle(source); return; }
            GuestRead(1, DSP.SR);
            TestImm(1, 0x4000);
            int bypass = Jcc(4);
            EmitSaturatedACMiddle(source);
            Patch(bypass, Length);
        }

        private void StageDSPAddressUpdate(int slot, int addressRegister, bool byIndex)
        {
            if (deferExtensionAddresses)
            {
                deferredAddressSlots |= 1u << slot;
                if (byIndex) indexedAddressSlots |= 1u << slot;
                return;
            }
            CalculateDSPAddressNext(addressRegister, byIndex ? 2 : 0, addressRegister + 4);
            StageDSPWrite(slot, addressRegister, 0);
        }

        private bool EmitParallelOperation(ref ICacheEntry op)
        {
            int d = Register(op.ExtReg0), s = Register(op.ExtReg1), ar = Register(op.ExtReg2);
            // A mode-specialized head has fixed destinations even for AC.m.
            // Only the generic mode needs register IDs and a runtime count.
            packedExtensionWrites = (op.ExtIndex is E.ASM_L or E.ASM_LN) && d >= 30 &&
                !KnownMode(0x4000, out _);
            deferredAddressSlots = indexedAddressSlots = zeroExtensionSlots = 0;
            deferExtensionAddresses = WrapKnown && !packedExtensionWrites &&
                (WritesAllAccumulatorFlags(ref op) || op.Index is O.ASM_NOP or O.ASM_NX or
                    O.ASM_CLR or O.ASM_CLRP or O.ASM_MUL or O.ASM_MULAXH or O.ASM_MULC or O.ASM_MULX or
                    O.ASM_MADD or O.ASM_MADDC or O.ASM_MADDX or O.ASM_MSUB or O.ASM_MSUBC or O.ASM_MSUBX);
            // Both LD buses can name AR3. Those two writes use the same old
            // address, so retain staging instead of stepping it twice.
            if (ar == 3 && (op.ExtIndex is E.ASM_LDAX or E.ASM_LDAXN or E.ASM_LDAXM or E.ASM_LDAXNM or
                E.ASM_LD or E.ASM_LDN or E.ASM_LDM or E.ASM_LDNM))
                deferExtensionAddresses = false;
            switch (op.ExtIndex)
            {
                case E.ASM_DR:
                case E.ASM_IR:
                case E.ASM_NR:
                {
                    if (deferExtensionAddresses)
                    {
                        deferredAddressSlots = 1;
                        if (op.ExtIndex == E.ASM_NR) indexedAddressSlots = 1;
                        return true;
                    }
                    CalculateDSPAddressNext(ar, op.ExtIndex == E.ASM_DR ? 1 :
                        op.ExtIndex == E.ASM_IR ? 0 : 2, ar + 4);
                    StageDSPWrite(0, ar, 0);
                    StageDSPCount(1);
                    return true;
                }
                case E.ASM_MV:
                    ReadDSPParallelValue(s);
                    StageDSPWrite(0, d, 0);
                    StageDSPCount(1);
                    return true;
                case E.ASM_S:
                case E.ASM_SN:
                {
                    ReadDSPParallelValue(s);
                    Mov32(2, 0);
                    GuestRead(0, ar);
                    WriteDSPWord(addressAlreadyMasked: true);
                    StageDSPAddressUpdate(0, ar, op.ExtIndex == E.ASM_SN);
                    StageDSPCount(1);
                    return true;
                }
                case E.ASM_L:
                case E.ASM_LN:
                {
                    GuestRead(0, ar);
                    ReadDSPWord(addressAlreadyMasked: true);
                    StageDSPWrite(0, d, 0);
                    int stage = 1;
                    if (d >= 30 && KnownMode(0x4000, out bool sxm))
                    {
                        if (sxm)
                        {
                            Load16(0, 3, JITx86_DSP.OffsetExtWrites, signed: true);
                            SarImm(0, 31);
                            StageDSPWrite(stage, d - 14, 0);
                            StageDSPWriteImmediate(stage + 1, d - 2, 0);
                            StageDSPAddressUpdate(stage + 2, ar, op.ExtIndex == E.ASM_LN);
                            StageDSPCount(stage + 3);
                        }
                        else
                        {
                            StageDSPAddressUpdate(stage, ar, op.ExtIndex == E.ASM_LN);
                            StageDSPCount(stage + 1);
                        }
                    }
                    else if (d >= 30)
                    {
                        GuestRead(0, DSP.SR);
                        TestImm(0, 0x4000);
                        int unextended = Jcc(4);
                        // The interpreter adds the high and low extension
                        // write-bus lanes only when the mode bit is set.
                        Load32(0, 3, JITx86_DSP.OffsetExtWrites);
                        ShlImm(0, 16); SarImm(0, 16);
                        SarImm(0, 31);
                        StageDSPWrite(stage, d - 14, 0);
                        StageDSPWriteImmediate(stage + 1, d - 2, 0);
                        StageDSPAddressUpdate(stage + 2, ar, op.ExtIndex == E.ASM_LN);
                        StageDSPCount(stage + 3);
                        int finish = Jmp();
                        Patch(unextended, Length);
                        StageDSPAddressUpdate(stage, ar, op.ExtIndex == E.ASM_LN);
                        StageDSPCount(stage + 1);
                        Patch(finish, Length);
                    }
                    else
                    {
                        StageDSPAddressUpdate(stage, ar, op.ExtIndex == E.ASM_LN);
                        StageDSPCount(stage + 1);
                    }
                    return true;
                }
                case E.ASM_LS: case E.ASM_SL:
                case E.ASM_LSN: case E.ASM_SLN:
                case E.ASM_LSM: case E.ASM_SLM:
                case E.ASM_LSNM: case E.ASM_SLNM:
                {
                    bool storeTo3 = op.ExtIndex is E.ASM_LS or E.ASM_LSN or E.ASM_LSM or E.ASM_LSNM;
                    bool n0 = op.ExtIndex is E.ASM_LSN or E.ASM_SLN or E.ASM_LSNM or E.ASM_SLNM;
                    bool n3 = op.ExtIndex is E.ASM_LSM or E.ASM_SLM or E.ASM_LSNM or E.ASM_SLNM;
                    ReadDSPParallelValue(s);
                    Mov32(2, 0);
                    GuestRead(0, storeTo3 ? 3 : 0);
                    WriteDSPWord(addressAlreadyMasked: true);
                    GuestRead(0, storeTo3 ? 0 : 3);
                    ReadDSPWord(addressAlreadyMasked: true);
                    StageDSPWrite(0, d, 0);
                    StageDSPAddressUpdate(1, 0, n0);
                    StageDSPAddressUpdate(2, 3, n3);
                    StageDSPCount(3);
                    return true;
                }
                case E.ASM_LDAX: case E.ASM_LDAXN:
                case E.ASM_LDAXM: case E.ASM_LDAXNM:
                case E.ASM_LD: case E.ASM_LDN:
                case E.ASM_LDM: case E.ASM_LDNM:
                {
                    // Two physical DSP data buses. If both addresses select
                    // the same 1K-word area, the second bus reuses the first.
                    GuestRead(0, ar);
                    Store32(3, JITx86_DSP.OffsetColdAddress, 0);
                    ReadDSPWord(addressAlreadyMasked: true);
                    Store32(3, JITx86_DSP.OffsetColdValue, 0);
                    GuestRead(1, 3);
                    Load32(0, 3, JITx86_DSP.OffsetColdAddress);
                    ShrImm(0, 10); ShrImm(1, 10);
                    Cmp32(0, 1);
                    int same = Jcc(4);
                    GuestRead(0, 3);
                    ReadDSPWord(addressAlreadyMasked: true);
                    int completed = Jmp();
                    Patch(same, Length);
                    Load32(0, 3, JITx86_DSP.OffsetColdValue);
                    Patch(completed, Length);
                    StageDSPWrite(1, s, 0);
                    Load32(0, 3, JITx86_DSP.OffsetColdValue);
                    StageDSPWrite(0, d, 0);
                    bool n0 = op.ExtIndex is E.ASM_LDAXN or E.ASM_LDAXNM or E.ASM_LDN or E.ASM_LDNM;
                    bool n3 = op.ExtIndex is E.ASM_LDAXM or E.ASM_LDAXNM or E.ASM_LDM or E.ASM_LDNM;
                    StageDSPAddressUpdate(2, ar, n0);
                    StageDSPAddressUpdate(3, 3, n3);
                    StageDSPCount(4);
                    return true;
                }
                default:
                    return false;
            }
        }
    }
}
