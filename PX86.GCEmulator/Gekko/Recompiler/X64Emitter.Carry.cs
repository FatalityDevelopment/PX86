using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // All carry arithmetic is native x64. The old PowerPC CA bit is sampled
        // before the arithmetic; x64 flags are captured immediately after it.
        // The result remains in EAX while CA/OV/SO are merged into XER.
        public bool EmitInteger(ref Assembly.ICacheEntry op)
            => EmitCarryArithmetic(ref op) || Emit(ref op) || EmitIntegerExtended(ref op);

        private bool EmitCarryArithmetic(ref Assembly.ICacheEntry op)
        {
            bool updateCarry = false;
            bool subtract = false;
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_ADD:
                case Assembly.OpIndexes.ASM_ADDC:
                case Assembly.OpIndexes.ASM_ADDE:
                case Assembly.OpIndexes.ASM_ADDME:
                case Assembly.OpIndexes.ASM_ADDZE:
                    updateCarry = op.Index != Assembly.OpIndexes.ASM_ADD;
                    bool registers = op.Index is Assembly.OpIndexes.ASM_ADD or Assembly.OpIndexes.ASM_ADDC or Assembly.OpIndexes.ASM_ADDE;
                    bool swap = registers && eaxSource == op.Rb;
                    LoadEax(swap ? op.Rb : op.Ra);
                    if (op.Index is Assembly.OpIndexes.ASM_ADDE or Assembly.OpIndexes.ASM_ADDME or Assembly.OpIndexes.ASM_ADDZE)
                        LoadPowerPcCarry();
                    if (op.Index is Assembly.OpIndexes.ASM_ADD or Assembly.OpIndexes.ASM_ADDC)
                    { Byte(0x03); GprSource(0, swap ? op.Ra : op.Rb); }   // add eax,GPR
                    else if (op.Index == Assembly.OpIndexes.ASM_ADDE)
                    { Byte(0x13); GprSource(0, swap ? op.Ra : op.Rb); }   // adc eax,GPR
                    else
                        Bytes(0x83, 0xd0, op.Index == Assembly.OpIndexes.ASM_ADDME ? (byte)0xff : (byte)0x00);
                    break;

                case Assembly.OpIndexes.ASM_SUBF:
                case Assembly.OpIndexes.ASM_SUBFC:
                case Assembly.OpIndexes.ASM_SUBFE:
                case Assembly.OpIndexes.ASM_SUBFME:
                case Assembly.OpIndexes.ASM_SUBFZE:
                    subtract = true;
                    LoadR9d(op.Ra);
                    updateCarry = op.Index != Assembly.OpIndexes.ASM_SUBF;
                    if (op.Index is Assembly.OpIndexes.ASM_SUBF or Assembly.OpIndexes.ASM_SUBFC or Assembly.OpIndexes.ASM_SUBFE)
                        LoadEax(op.Rb);
                    else if (op.Index == Assembly.OpIndexes.ASM_SUBFME)
                        ImmEax(-1);
                    else
                        ZeroEax();
                    if (op.Index is Assembly.OpIndexes.ASM_SUBFE or Assembly.OpIndexes.ASM_SUBFME or Assembly.OpIndexes.ASM_SUBFZE)
                    {
                        LoadPowerPcCarry();
                        Byte(0xf5); // cmc: x64 borrow-in = !PowerPC CA
                    }
                    if (op.Index is Assembly.OpIndexes.ASM_SUBF or Assembly.OpIndexes.ASM_SUBFC)
                        Bytes(0x44, 0x29, 0xc8);              // sub eax,r9d
                    else
                        Bytes(0x44, 0x19, 0xc8);              // sbb eax,r9d
                    break;

                case Assembly.OpIndexes.ASM_NEG:
                    LoadEax(op.Ra);
                    Bytes(0xf7, 0xd8);                       // neg eax (sets signed OF)
                    break;

                case Assembly.OpIndexes.ASM_MULLW:
                    LoadEax(op.Ra);
                    LoadR9d(op.Rb);
                    Bytes(0x41, 0x0f, 0xaf, 0xc1);           // imul eax,r9d (sets signed OF)
                    break;

                default:
                    return false;
            }
            CapturePowerPcArithmeticFlags(updateCarry, subtract, op.OE != 0);
            StoreEax(op.Rd);
            if (op.Record != 0) RecordCr0();
            return true;
        }

        private void LoadPowerPcCarry()
        {
            // bt dword ptr [rcx + (160+XER)*4],29 -> CF = XER.CA
            Bytes(0x0f, 0xba, 0xa1);
            Dword((160 + Gekko.XER) * 4);
            Byte(29);
        }

        private void CapturePowerPcArithmeticFlags(bool carry, bool subtract, bool overflow)
        {
            if (!carry && !overflow) return;
            if (!overflow) { CaptureCarry(subtract); return; }

            // setcc does not alter EFLAGS; capture both flags before any
            // register operations which would overwrite them.
            if (carry) Bytes(0x41, 0x0f, subtract ? (byte)0x93 : (byte)0x92, 0xc0); // setae/setc r8b
            if (overflow) Bytes(0x41, 0x0f, 0x90, 0xc1); // seto r9b
            if (carry)
            {
                Bytes(0x45, 0x0f, 0xb6, 0xc0);      // movzx r8d,r8b
                Bytes(0x41, 0xc1, 0xe0, 0x1d);      // shl r8d,29
            }
            if (overflow)
            {
                Bytes(0x45, 0x0f, 0xb6, 0xc9);      // movzx r9d,r9b
                Bytes(0x41, 0xc1, 0xe1, 0x1e);      // shl r9d,30 (OV)
            }
            LoadEdx(160 + Gekko.XER);
            uint clear = (carry ? Gekko.XER_CA : 0) | (overflow ? Gekko.XER_OV : 0);
            Bytes(0x81, 0xe2); Dword(unchecked((int)~clear));
            if (carry) Bytes(0x44, 0x09, 0xc2);     // or edx,r8d
            if (overflow)
            {
                Bytes(0x44, 0x09, 0xca);         // or edx,r9d (OV)
                Bytes(0x41, 0xd1, 0xe1);         // shl r9d,1
                Bytes(0x44, 0x09, 0xca);         // or edx,r9d (sticky SO)
            }
            StoreEdx(160 + Gekko.XER);
        }
    }
}
