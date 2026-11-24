using System;
using O = PX86.DSP16.OpIndexes;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public sealed unsafe partial class X64DspEmitter
    {
        private bool EmitPrimaryMemory(ref ICacheEntry op, ushort pc, out bool terminal)
        {
            terminal = false;
            int d = Register(op.Reg0), ar = Register(op.Reg2);
            bool load = op.Index is O.ASM_LR or O.ASM_LRS or O.ASM_LRR or
                O.ASM_LRRD or O.ASM_LRRI or O.ASM_LRRN or O.ASM_ILRR or
                O.ASM_ILRRD or O.ASM_ILRRI or O.ASM_ILRRN;
            bool store = op.Index is O.ASM_SR or O.ASM_SRS or O.ASM_SRSH or
                O.ASM_SRR or O.ASM_SRRD or O.ASM_SRRI or O.ASM_SRRN or O.ASM_SI;
            if (!load && !store) return false;

            // LR/SR/SI carry an absolute data-bus word address. For DRAM
            // these instructions require neither a map branch nor a cold
            // continuation: the decoded address is an immutable operand of
            // this compiled instruction. Data and instruction RAM are
            // distinct; this uses only the pinned data-RAM map.
            if (op.Index is O.ASM_LR or O.ASM_SR or O.ASM_SI)
            {
                int address = (int)(op.Index == O.ASM_SI ? op.Reg2 : op.Immediate);
                if ((uint)address < 0x1000)
                {
                    if (op.Index != O.ASM_SR)
                        Load64(11, 14, 12); // pinned DSP data RAM
                    if (op.Index == O.ASM_LR)
                    {
                        Load16(0, 11, address * 2);
                        WriteDSPRegister(d);
                    }
                    else if (op.Index == O.ASM_SI)
                        Store16Imm(11, address * 2, op.Immediate);
                    else
                    {
                        ReadDSPRegister(d);
                        Load64(11, 14, 12);
                        Store16(11, address * 2, 0);
                    }
                    return true;
                }
            }

            if (store && op.Index != O.ASM_SI)
            {
                ReadDSPRegister(d);
                // Preserve the value in volatile EDX while EAX constructs
                // the address. The addressing emitters touch only EAX;
                // the previous implementation stored to ChainState and
                // loaded again, imposing two memory operations per store.
                Mov32(2, 0);
            }

            // Only instruction loads consult the separate pinned DSP
            // instruction map. The read-only IROM mapping is respected.
            switch (op.Index)
            {
                case O.ASM_LR:
                case O.ASM_SR:
                case O.ASM_SI:
                    Mov32Imm(0, op.Index == O.ASM_SI ? (int)op.Reg2 : op.Immediate);
                    if (op.Index == O.ASM_SI) Mov32Imm(2, op.Immediate);
                    break;
                case O.ASM_LRS:
                case O.ASM_SRS:
                case O.ASM_SRSH:
                    GuestRead(0, DSP.CR);
                    ShlImm(0, 8);
                    OrImm(0, op.Immediate);
                    break;
                default:
                    GuestRead(0, ar);
                    break;
            }

            if (load)
            {
                ReadDSPWord(op.Index is O.ASM_ILRR or O.ASM_ILRRD or
                    O.ASM_ILRRI or O.ASM_ILRRN,
                    addressAlreadyMasked: op.Index is not (O.ASM_LRS or O.ASM_SRSH));
                WriteDSPRegister(d);
            }
            else
                WriteDSPWord(addressAlreadyMasked: op.Index is not (O.ASM_SRS or O.ASM_SRSH));

            if (op.Index is O.ASM_LRRD or O.ASM_ILRRD or O.ASM_SRRD)
            {
                if (WrapKnown) StepRegister16(ar, 1, ar + 4);
                else
                {
                    CalculateDSPAddressNext(ar, 1);
                    GuestWrite(ar, 0);
                }
            }
            else if (op.Index is O.ASM_LRRI or O.ASM_ILRRI or O.ASM_SRRI)
            {
                if (WrapKnown) StepRegister16(ar, 0, ar + 4);
                else
                {
                    CalculateDSPAddressNext(ar, 0);
                    GuestWrite(ar, 0);
                }
            }
            else if (op.Index is O.ASM_LRRN or O.ASM_ILRRN or O.ASM_SRRN)
            {
                if (WrapKnown) StepRegister16(ar, 2, ar + 4);
                else
                {
                    CalculateDSPAddressNext(ar, 2, ar + 4);
                    GuestWrite(ar, 0);
                }
            }
            return true;
        }
    }
}
