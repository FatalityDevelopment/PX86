#nullable disable
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        // Every opcode the core has. Coprocessor opcodes stop the machine (CannotRun): nothing is
        // attached to this one.
        public static X86InstructionSet CreateARM7InstructionSet()
        {
            X86InstructionSet set = new X86InstructionSet("ARM7");
            set.Set(ISA.OpIndexes.ASM_ADC, Instructions.ARM.Emitx86_ADC);
            set.Set(ISA.OpIndexes.ASM_ADD, Instructions.ARM.Emitx86_ADD);
            set.Set(ISA.OpIndexes.ASM_AND, Instructions.ARM.Emitx86_AND);
            set.Set(ISA.OpIndexes.ASM_BIC, Instructions.ARM.Emitx86_BIC);
            set.Set(ISA.OpIndexes.ASM_CMN, Instructions.ARM.Emitx86_CMN);
            set.Set(ISA.OpIndexes.ASM_CMP, Instructions.ARM.Emitx86_CMP);
            set.Set(ISA.OpIndexes.ASM_EOR, Instructions.ARM.Emitx86_EOR);
            set.Set(ISA.OpIndexes.ASM_MOV, Instructions.ARM.Emitx86_MOV);
            set.Set(ISA.OpIndexes.ASM_MVN, Instructions.ARM.Emitx86_MVN);
            set.Set(ISA.OpIndexes.ASM_ORR, Instructions.ARM.Emitx86_ORR);
            set.Set(ISA.OpIndexes.ASM_RSB, Instructions.ARM.Emitx86_RSB);
            set.Set(ISA.OpIndexes.ASM_RSC, Instructions.ARM.Emitx86_RSC);
            set.Set(ISA.OpIndexes.ASM_SBC, Instructions.ARM.Emitx86_SBC);
            set.Set(ISA.OpIndexes.ASM_SUB, Instructions.ARM.Emitx86_SUB);
            set.Set(ISA.OpIndexes.ASM_TEQ, Instructions.ARM.Emitx86_TEQ);
            set.Set(ISA.OpIndexes.ASM_TST, Instructions.ARM.Emitx86_TST);
            set.Set(ISA.OpIndexes.ASM_MUL, Instructions.ARM.Emitx86_MUL);
            set.Set(ISA.OpIndexes.ASM_MLA, Instructions.ARM.Emitx86_MLA);
            set.Set(ISA.OpIndexes.ASM_UMULL, Instructions.ARM.Emitx86_UMULL);
            set.Set(ISA.OpIndexes.ASM_UMLAL, Instructions.ARM.Emitx86_UMLAL);
            set.Set(ISA.OpIndexes.ASM_SMULL, Instructions.ARM.Emitx86_SMULL);
            set.Set(ISA.OpIndexes.ASM_SMLAL, Instructions.ARM.Emitx86_SMLAL);
            set.Set(ISA.OpIndexes.ASM_LDR, Instructions.Memory.Emitx86_LDR);
            set.Set(ISA.OpIndexes.ASM_LDRB, Instructions.Memory.Emitx86_LDRB);
            set.Set(ISA.OpIndexes.ASM_STR, Instructions.Memory.Emitx86_STR);
            set.Set(ISA.OpIndexes.ASM_STRB, Instructions.Memory.Emitx86_STRB);
            set.Set(ISA.OpIndexes.ASM_LDM, Instructions.Memory.Emitx86_LDM);
            set.Set(ISA.OpIndexes.ASM_STM, Instructions.Memory.Emitx86_STM);
            set.Set(ISA.OpIndexes.ASM_SWP, Instructions.Memory.Emitx86_SWP);
            set.Set(ISA.OpIndexes.ASM_SWPB, Instructions.Memory.Emitx86_SWPB);
            set.Set(ISA.OpIndexes.ASM_B, Instructions.Control.Emitx86_B);
            set.Set(ISA.OpIndexes.ASM_BL, Instructions.Control.Emitx86_BL);
            set.Set(ISA.OpIndexes.ASM_SWI, Instructions.Control.Emitx86_SWI);
            set.Set(ISA.OpIndexes.ASM_MRS, Instructions.Control.Emitx86_MRS);
            set.Set(ISA.OpIndexes.ASM_MSR, Instructions.Control.Emitx86_MSR);
            return set;
        }

        public static class Instructions
        {
            private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, RDX = X64Reg.RDX;
            private const X64Reg R8 = X64Reg.R8, R9 = X64Reg.R9, R10 = X64Reg.R10, R11 = X64Reg.R11;
            private const X64Reg Bank = X64RegPlan.Bank, State = X64RegPlan.RunState, Flags = X64RegPlan.Flags;

            private static int Off(int register) => X64RegPlan.RegOffset(register);

            // A register operand; R15 is a constant.
            private static void Read(X64Emitter x, X64RegPlan p, X64Reg dst, int register, uint ahead = 0)
            {
                if (register == PC) x.MovReg32Imm32(dst, (int)(p.ProgramCounter + ahead));
                else x.Mov32(dst, Bank, Off(register));
            }

            // Opcodes whose result goes to R15 without branching change nothing.
            private static void Write(X64Emitter x, int register, X64Reg src)
            {
                if (register != PC) x.MovMem32(Bank, Off(register), src);
            }

            // Data processing and multiplies.
            public static class ARM
            {
                private const int CarryKept = 0, CarrySet = 1, CarryClear = 2, CarryInR8 = 3;

                // The second operand: a constant (returned in 'constant'), or EDX. When the opcode
                // needs the shifter's carry, where it is. Uses ECX and R8.
                private static bool EmitShifter(X64Emitter x, X64RegPlan p, uint raw, bool needCarry, out uint constant, out int carry)
                {
                    constant = 0;
                    carry = CarryKept;
                    int rm = (int)(raw & 15), amount = (int)((raw >> 7) & 31), kind = (int)((raw >> 5) & 3);
                    if ((raw & 0x02000000u) != 0)
                    {
                        int rotation = (int)((raw >> 8) & 15) * 2;
                        constant = System.Numerics.BitOperations.RotateRight(raw & 0xFF, rotation);
                        if (rotation != 0) carry = constant >> 31 != 0 ? CarrySet : CarryClear;
                        return true;
                    }
                    if ((raw & 0x10u) == 0)
                    {
                        Read(x, p, RDX, rm);
                        if (kind == 0 && amount == 0) return false;
                        switch (kind)
                        {
                            case 0: x.Shl32Imm(RDX, (byte)amount); break;
                            case 1:
                                if (amount == 0) { x.Shl32Imm(RDX, 1); if (needCarry) SaveCarry(x); x.Xor32RegReg(RDX, RDX); carry = CarryInR8; return false; }
                                x.Shr32Imm(RDX, (byte)amount);
                                break;
                            case 2:
                                if (amount == 0)
                                {
                                    // Every bit is the sign, the carry too.
                                    x.Sar32Imm(RDX, 31);
                                    if (needCarry) { x.MovReg32Reg32(R8, RDX); x.And32Imm(R8, 1); }
                                    carry = CarryInR8;
                                    return false;
                                }
                                x.Sar32Imm(RDX, (byte)amount);
                                break;
                            default:
                                if (amount == 0) { x.Bt32Imm(Flags, 8); x.Rotate32Imm(3, RDX, 1); }      // RRX: rcr
                                else x.Rotate32Imm(1, RDX, (byte)amount);
                                break;
                        }
                        if (needCarry) SaveCarry(x);
                        carry = CarryInR8;
                        return false;
                    }

                    // By a register's low byte. R15 reads 12 ahead.
                    Read(x, p, RDX, rm, 4);
                    Read(x, p, RCX, (int)((raw >> 8) & 15), 4);
                    if (needCarry)
                    {
                        x.MovReg32Reg32(R8, Flags);
                        x.Shr32Imm(R8, 8);
                        x.And32Imm(R8, 1);
                    }
                    carry = CarryInR8;
                    x.And32Imm(RCX, 0xFF);
                    int zero = x.JzRel32Placeholder();
                    int done;
                    if (kind == 3)
                    {
                        // Rotation by a multiple of 32 keeps the value; the carry is its top bit.
                        x.U8(0xD3); x.U8(0xCA);                         // ror edx, cl
                        if (needCarry) { x.MovReg32Reg32(R8, RDX); x.Shr32Imm(R8, 31); }
                        x.PatchRel32(zero, x.Position);
                        return false;
                    }
                    x.Cmp32Imm(RCX, 32);
                    int large = x.JaeRel32Placeholder();
                    if (kind == 0) x.Shl32Cl(RDX); else if (kind == 1) x.Shr32Cl(RDX); else x.Sar32Cl(RDX);
                    if (needCarry) SaveCarry(x);
                    done = x.JmpRel32Placeholder();
                    x.PatchRel32(large, x.Position);
                    if (kind == 2)
                    {
                        x.Sar32Imm(RDX, 31);
                        if (needCarry) { x.MovReg32Reg32(R8, RDX); x.And32Imm(R8, 1); }
                    }
                    else
                    {
                        // By 32 the last bit shifted out is the carry; by more it is 0.
                        if (needCarry)
                        {
                            x.Cmp32Imm(RCX, 32);
                            x.SetccReg8(0x94, RCX);
                            x.Movzx32FromReg8(R8, RCX);
                            if (kind == 1) x.Shr32Imm(RDX, 31);
                            x.And32RegReg(R8, RDX);
                        }
                        x.Xor32RegReg(RDX, RDX);
                    }
                    x.PatchRel32(done, x.Position);
                    x.PatchRel32(zero, x.Position);
                    return false;
                }

                private static void SaveCarry(X64Emitter x)
                {
                    x.SetccReg8(0x92, R8);
                    x.Movzx32FromReg8(R8, R8);
                }

                // N and Z of 'result', C from the shifter, V as it was.
                private static void EmitLogicalFlags(X64Emitter x, X64Reg result, int carry, bool tested)
                {
                    if (!tested) x.Test32RegReg(result, result);
                    x.U8(0x9F);                                         // lahf
                    x.And32Imm(RAX, X64RegPlan.FlagN | X64RegPlan.FlagZ);
                    x.And32Imm(Flags, carry == CarryKept ? X64RegPlan.FlagV | X64RegPlan.FlagC : X64RegPlan.FlagV);
                    x.Or32RegReg(Flags, RAX);
                    if (carry == CarrySet) x.Or32Imm(Flags, X64RegPlan.FlagC);
                    else if (carry == CarryInR8)
                    {
                        x.Shl32Imm(R8, 8);
                        x.Or32RegReg(Flags, R8);
                    }
                }

                private enum Kind { And, Eor, Sub, Rsb, Add, Adc, Sbc, Rsc, Orr, Mov, Bic, Mvn }

                private static void EmitData(X64Emitter x, X64RegPlan p, uint raw, Kind kind, bool writes)
                {
                    // The compares are nothing but their flags, whatever their S bit says.
                    bool status = !writes || (raw & 0x00100000u) != 0;
                    int rd = (int)((raw >> 12) & 15), rn = (int)((raw >> 16) & 15);
                    bool toProgramCounter = writes && rd == PC;
                    bool setFlags = status && !toProgramCounter;
                    bool logical = kind is Kind.And or Kind.Eor or Kind.Orr or Kind.Mov or Kind.Bic or Kind.Mvn;
                    bool isConstant = EmitShifter(x, p, raw, setFlags && logical, out uint constant, out int carry);
                    uint ahead = (raw & 0x02000010u) == 0x10u ? 4u : 0u;
                    X64Reg result = RCX;

                    if (kind is Kind.Mov or Kind.Mvn)
                    {
                        result = RDX;
                        if (isConstant) x.MovReg32Imm32(RDX, (int)(kind == Kind.Mvn ? ~constant : constant));
                        else if (kind == Kind.Mvn) x.Not32(RDX);
                    }
                    else if (logical)
                    {
                        if (kind == Kind.Bic) { if (isConstant) constant = ~constant; else x.Not32(RDX); }
                        Read(x, p, RCX, rn, ahead);
                        switch (kind)
                        {
                            case Kind.Eor: if (isConstant) x.Xor32Imm(RCX, (int)constant); else x.Xor32RegReg(RCX, RDX); break;
                            case Kind.Orr: if (isConstant) x.Or32Imm(RCX, (int)constant); else x.Or32RegReg(RCX, RDX); break;
                            default: if (isConstant) x.And32Imm(RCX, (int)constant); else x.And32RegReg(RCX, RDX); break;
                        }
                    }
                    else
                    {
                        if (isConstant && kind is not (Kind.Add or Kind.Sub)) x.MovReg32Imm32(RDX, (int)constant);
                        Read(x, p, RCX, rn, ahead);
                        switch (kind)
                        {
                            case Kind.Add:
                                // An immediate 0 still sets the flags: no INC or LEA forms.
                                if (isConstant) AluImmediate(x, 0, constant); else x.Add32RegReg(RCX, RDX);
                                break;
                            case Kind.Sub:
                                if (isConstant) AluImmediate(x, 5, constant); else x.Sub32RegReg(RCX, RDX);
                                break;
                            case Kind.Rsb: x.Sub32RegReg(RDX, RCX); result = RDX; break;
                            case Kind.Adc: x.Bt32Imm(Flags, 8); x.Adc32RegReg(RCX, RDX); break;
                            case Kind.Sbc: x.Bt32Imm(Flags, 8); x.U8(0xF5); x.Sbb32RegReg(RCX, RDX); break;
                            default: x.Bt32Imm(Flags, 8); x.U8(0xF5); x.Sbb32RegReg(RDX, RCX); result = RDX; break;
                        }
                    }

                    if (setFlags)
                    {
                        if (logical) EmitLogicalFlags(x, result, carry, tested: kind is not (Kind.Mov or Kind.Mvn));
                        else X86BlockEmitter.EmitSaveFlags(x, kind is Kind.Sub or Kind.Rsb or Kind.Sbc or Kind.Rsc);
                    }
                    if (toProgramCounter)
                    {
                        Control.EmitSetProgramCounter(x, result);
                        // S with R15: the CPSR comes back from the mode's SPSR.
                        if (status) Control.EmitRestoreStatus(x);
                        X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                        return;
                    }
                    if (writes) x.MovMem32(Bank, Off(rd), result);
                    X86BlockEmitter.EmitRetireCount(p);
                }

                // ADD (group 0) or SUB (group 5) ECX, constant, in the form that always sets flags.
                private static void AluImmediate(X64Emitter x, byte group, uint constant)
                {
                    x.U8(0x81);
                    x.U8((byte)(0xC1 | group << 3));
                    x.I32((int)constant);
                }

                public static void Emitx86_AND(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.And, true);
                public static void Emitx86_EOR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Eor, true);
                public static void Emitx86_SUB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Sub, true);
                public static void Emitx86_RSB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Rsb, true);
                public static void Emitx86_ADD(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Add, true);
                public static void Emitx86_ADC(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Adc, true);
                public static void Emitx86_SBC(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Sbc, true);
                public static void Emitx86_RSC(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Rsc, true);
                public static void Emitx86_ORR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Orr, true);
                public static void Emitx86_MOV(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Mov, true);
                public static void Emitx86_BIC(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Bic, true);
                public static void Emitx86_MVN(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Mvn, true);
                public static void Emitx86_TST(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.And, false);
                public static void Emitx86_TEQ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Eor, false);
                public static void Emitx86_CMP(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Sub, false);
                public static void Emitx86_CMN(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitData(x, p, op.Raw32, Kind.Add, false);

                // N and Z of the product; C and V stay.
                private static void EmitProductFlags(X64Emitter x, bool wide)
                {
                    if (wide) x.Test64RegReg(RDX, RDX); else x.Test32RegReg(RDX, RDX);
                    x.U8(0x9F);                                         // lahf
                    x.And32Imm(RAX, X64RegPlan.FlagN | X64RegPlan.FlagZ);
                    x.And32Imm(Flags, X64RegPlan.FlagC | X64RegPlan.FlagV);
                    x.Or32RegReg(Flags, RAX);
                }

                private static void EmitMultiply(X64Emitter x, X64RegPlan p, uint raw, bool accumulate)
                {
                    Read(x, p, RDX, (int)(raw & 15));
                    Read(x, p, RCX, (int)((raw >> 8) & 15));
                    x.Imul32RegReg(RDX, RCX);
                    if (accumulate)
                    {
                        Read(x, p, RCX, (int)((raw >> 12) & 15));
                        x.Add32RegReg(RDX, RCX);
                    }
                    Write(x, (int)((raw >> 16) & 15), RDX);
                    if ((raw & 0x00100000u) != 0) EmitProductFlags(x, false);
                    X86BlockEmitter.EmitRetireCount(p);
                }

                private static void EmitLongMultiply(X64Emitter x, X64RegPlan p, uint raw, bool signed, bool accumulate)
                {
                    int low = (int)((raw >> 12) & 15), high = (int)((raw >> 16) & 15);
                    Read(x, p, RDX, (int)(raw & 15));
                    Read(x, p, RCX, (int)((raw >> 8) & 15));
                    if (signed)
                    {
                        x.Movsxd32To64(RDX, RDX);
                        x.Movsxd32To64(RCX, RCX);
                    }
                    x.Imul64RegReg(RDX, RCX);
                    if (accumulate)
                    {
                        Read(x, p, RCX, high);
                        x.Shl64Imm(RCX, 32);
                        Read(x, p, R8, low);
                        x.Or64RegReg(RCX, R8);
                        x.Add64RegReg(RDX, RCX);
                    }
                    x.MovReg64Reg64(RCX, RDX);
                    x.Shr64Imm(RCX, 32);
                    Write(x, low, RDX);
                    Write(x, high, RCX);
                    if ((raw & 0x00100000u) != 0) EmitProductFlags(x, true);
                    X86BlockEmitter.EmitRetireCount(p);
                }

                public static void Emitx86_MUL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMultiply(x, p, op.Raw32, false);
                public static void Emitx86_MLA(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMultiply(x, p, op.Raw32, true);
                public static void Emitx86_UMULL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLongMultiply(x, p, op.Raw32, false, false);
                public static void Emitx86_UMLAL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLongMultiply(x, p, op.Raw32, false, true);
                public static void Emitx86_SMULL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLongMultiply(x, p, op.Raw32, true, false);
                public static void Emitx86_SMLAL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLongMultiply(x, p, op.Raw32, true, true);
            }

            // Loads and stores. Aligned wave memory is accessed here; everything else -- the AICA's
            // registers, misaligned words, stores into words that hold code -- is the opcode's rare
            // path, which does the whole opcode from the bank and goes on through the link, because
            // a device may have raised the FIQ and a store may have replaced the code ahead.
            public static class Memory
            {
                private const X64Reg Wave = X64RegPlan.WaveRam, Code = X64RegPlan.CodeWords;
                private const int WordMaskBytes = RAM.SIZE_AICA_RAM - 4, ByteMask = RAM.SIZE_AICA_RAM - 1;

                // EDX = the address accessed, R8 = the base afterwards (when 'writeBack'). Uses RCX.
                private static void EmitAddress(X64Emitter x, X64RegPlan p, uint raw, bool writeBack)
                {
                    bool pre = (raw & 0x01000000u) != 0, up = (raw & 0x00800000u) != 0;
                    Read(x, p, RDX, (int)((raw >> 16) & 15));
                    if ((raw & 0x02000000u) == 0)
                    {
                        int offset = (int)(raw & 0xFFF);
                        if (!up) offset = -offset;
                        if (writeBack) x.Lea32(R8, RDX, offset);
                        if (pre && offset != 0) { if (writeBack) x.MovReg32Reg32(RDX, R8); else x.Add32Imm(RDX, offset); }
                        return;
                    }
                    int amount = (int)((raw >> 7) & 31);
                    Read(x, p, RCX, (int)(raw & 15));
                    switch ((raw >> 5) & 3)
                    {
                        case 0: if (amount != 0) x.Shl32Imm(RCX, (byte)amount); break;
                        case 1: if (amount == 0) x.Xor32RegReg(RCX, RCX); else x.Shr32Imm(RCX, (byte)amount); break;
                        case 2: x.Sar32Imm(RCX, (byte)(amount == 0 ? 31 : amount)); break;
                        default:
                            if (amount == 0) { x.Bt32Imm(Flags, 8); x.Rotate32Imm(3, RCX, 1); }     // rcr
                            else x.Rotate32Imm(1, RCX, (byte)amount);
                            break;
                    }
                    X64Reg target = pre ? RDX : R8;
                    if (!pre)
                    {
                        if (!writeBack) return;
                        x.MovReg32Reg32(R8, RDX);
                    }
                    if (up) x.Add32RegReg(target, RCX); else x.Sub32RegReg(target, RCX);
                    if (pre && writeBack) x.MovReg32Reg32(R8, RDX);
                }

                private static bool WritesBack(uint raw) =>
                    ((raw & 0x01000000u) == 0 || (raw & 0x00200000u) != 0) && ((raw >> 16) & 15) != PC;

                private static void EmitLoad(X64Emitter x, X64RegPlan p, uint raw, bool word)
                {
                    int rd = (int)((raw >> 12) & 15), rn = (int)((raw >> 16) & 15);
                    bool writeBack = WritesBack(raw);
                    if (rn == PC && (raw & 0x03000000u) == 0x01000000u)
                    {
                        // A literal: the address is known. The word is read every time, so it may change.
                        uint at = (raw & 0x00800000u) != 0 ? p.ProgramCounter + (raw & 0xFFF) : p.ProgramCounter - (raw & 0xFFF);
                        if ((at & WaveDeviceBit) == 0 && (!word || (at & 3) == 0))
                        {
                            if (word) x.Mov32(RAX, Wave, (int)(at & ByteMask)); else x.Movzx32FromMem8(RAX, Wave, (int)(at & ByteMask));
                            Finish(x, p, rd);
                            return;
                        }
                    }
                    EmitAddress(x, p, raw, writeBack);
                    x.Test32Imm(RDX, word ? WaveDeviceBit | 3 : WaveDeviceBit);
                    int rare = x.JnzRel32Placeholder();
                    x.And32Imm(RDX, ByteMask);
                    if (word) x.Mov32BaseIndex(RAX, Wave, RDX); else x.Movzx32FromMem8BaseIndex(RAX, Wave, RDX);
                    if (writeBack) x.MovMem32(Bank, Off(rn), R8);
                    Finish(x, p, rd);
                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(rare, c =>
                    {
                        p.Resume(owed);
                        c.CallAbsoluteRel32(word ? _chainLoad32Ptr : _chainLoad8Ptr);
                        c.MovMem32(X64Reg.RSP, ChainScratchRsp, RAX);
                        EmitAddress(c, p, raw, writeBack);
                        if (word)
                        {
                            // A misaligned word load rotates the addressed byte into the low lane.
                            c.MovReg32Reg32(RCX, RDX);
                            c.And32Imm(RCX, 3);
                            c.Shl32Imm(RCX, 3);
                        }
                        c.Mov32(RAX, X64Reg.RSP, ChainScratchRsp);
                        if (word) { c.U8(0xD3); c.U8(0xC8); }           // ror eax, cl
                        if (writeBack) c.MovMem32(Bank, Off(rn), R8);
                        if (rd == PC)
                        {
                            Control.EmitSetProgramCounter(c, RAX);
                            X86BlockEmitter.EmitRegisterJumpExitBlock(c, p);
                            return;
                        }
                        c.MovMem32(Bank, Off(rd), RAX);
                        X86BlockEmitter.EmitContinuation(c, p);
                    });
                }

                private static void Finish(X64Emitter x, X64RegPlan p, int rd)
                {
                    if (rd == PC)
                    {
                        Control.EmitSetProgramCounter(x, RAX);
                        X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                        return;
                    }
                    x.MovMem32(Bank, Off(rd), RAX);
                    X86BlockEmitter.EmitRetireCount(p);
                }

                // R9 = the word EDX is in; the jump taken when code was made of it.
                private static int EmitCodeCheck(X64Emitter x)
                {
                    x.MovReg32Reg32(R9, RDX);
                    x.Shr32Imm(R9, 2);
                    x.CmpMem8Imm8BaseIndex(Code, R9, 0);
                    return x.JnzRel32Placeholder();
                }

                private static void EmitStore(X64Emitter x, X64RegPlan p, uint raw, bool word)
                {
                    int rd = (int)((raw >> 12) & 15), rn = (int)((raw >> 16) & 15);
                    bool writeBack = WritesBack(raw);
                    EmitAddress(x, p, raw, writeBack);
                    Read(x, p, RAX, rd, 4);                             // a stored R15 is 12 ahead
                    x.Test32Imm(RDX, WaveDeviceBit);
                    int device = x.JnzRel32Placeholder();
                    x.And32Imm(RDX, word ? WordMaskBytes : ByteMask);
                    int holdsCode = EmitCodeCheck(x);
                    if (word) x.MovMem32BaseIndex(Wave, RDX, RAX); else x.MovMem8FromReg8BaseIndex(Wave, RDX, RAX);
                    if (writeBack) x.MovMem32(Bank, Off(rn), R8);
                    X86BlockEmitter.EmitRetireCount(p);
                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(device, c =>
                    {
                        c.PatchRel32(holdsCode, c.Position);
                        p.Resume(owed);
                        // EDX still addresses the same bytes, EAX holds the value.
                        if (writeBack) c.MovMem32(X64Reg.RSP, ChainScratchRsp, R8);
                        c.CallAbsoluteRel32(word ? _chainStore32Ptr : _chainStore8Ptr);
                        if (writeBack)
                        {
                            c.Mov32(R8, X64Reg.RSP, ChainScratchRsp);
                            c.MovMem32(Bank, Off(rn), R8);
                        }
                        X86BlockEmitter.EmitContinuation(c, p);
                    });
                }

                public static void Emitx86_LDR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, op.Raw32, true);
                public static void Emitx86_LDRB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, op.Raw32, false);
                public static void Emitx86_STR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, op.Raw32, true);
                public static void Emitx86_STRB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, op.Raw32, false);

                //============================================================ Block transfers
                // EDX = the lowest address, word aligned; R8 = the base afterwards.
                private static void EmitBlockAddress(X64Emitter x, X64RegPlan p, uint raw)
                {
                    int bytes = System.Numerics.BitOperations.PopCount(raw & 0xFFFF) * 4;
                    bool pre = (raw & 0x01000000u) != 0, up = (raw & 0x00800000u) != 0;
                    Read(x, p, RDX, (int)((raw >> 16) & 15));
                    x.Lea32(R8, RDX, up ? bytes : -bytes);
                    int start = up ? (pre ? 4 : 0) : (pre ? 0 : 4) - bytes;
                    if (start != 0) x.Add32Imm(RDX, start);
                    x.And32Imm(RDX, ~3);
                }

                // S without R15 in a load transfers the User bank: R10 and R11 are what to add to the
                // bank offsets of R8-R12 and R13-R14 in the current mode. Uses ECX.
                private static void EmitUserBankOffsets(X64Emitter x)
                {
                    x.Mov32(RCX, Bank, StatusOffset);
                    x.And32Imm(RCX, 0x1F);
                    x.Xor32RegReg(R10, R10);
                    x.Xor32RegReg(R11, R11);
                    x.Cmp32Imm(RCX, (int)MODE_FIQ);
                    int notFiq = x.JnzRel32Placeholder();
                    x.MovReg32Imm32(R10, (USR_HIGH - 8) * 4);
                    x.PatchRel32(notFiq, x.Position);
                    var banked = new System.Collections.Generic.List<int>();
                    foreach (uint mode in new[] { MODE_FIQ, MODE_SVC, MODE_ABT, MODE_IRQ, MODE_UND })
                    {
                        x.Cmp32Imm(RCX, (int)mode);
                        banked.Add(x.JzRel32Placeholder());
                    }
                    int done = x.JmpRel32Placeholder();
                    foreach (int jump in banked) x.PatchRel32(jump, x.Position);
                    x.MovReg32Imm32(R11, (BANK_USR - SP) * 4);
                    x.PatchRel32(done, x.Position);
                }

                private static void ReadListed(X64Emitter x, int k, bool userBank)
                {
                    if (userBank && k is >= 8 and <= 14) x.Mov32BaseIndexDisp(RAX, Bank, k <= 12 ? R10 : R11, Off(k));
                    else x.Mov32(RAX, Bank, Off(k));
                }

                private static void WriteListed(X64Emitter x, int k, bool userBank)
                {
                    if (userBank && k is >= 8 and <= 14) x.MovMem32BaseIndexDisp(Bank, k <= 12 ? R10 : R11, Off(k), RAX);
                    else x.MovMem32(Bank, Off(k), RAX);
                }

                public static void Emitx86_LDM(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    uint raw = op.Raw32, list = raw & 0xFFFF;
                    int rn = (int)((raw >> 16) & 15), bytes = System.Numerics.BitOperations.PopCount(list) * 4;
                    bool writeBack = (raw & 0x00200000u) != 0 && rn != PC, psr = (raw & 0x00400000u) != 0;
                    bool toProgramCounter = (list & 0x8000u) != 0, userBank = psr && !toProgramCounter;
                    EmitBlockAddress(x, p, raw);
                    x.Test32Imm(RDX, WaveDeviceBit);
                    int device = x.JnzRel32Placeholder();
                    x.And32Imm(RDX, ByteMask);
                    x.Cmp32Imm(RDX, RAM.SIZE_AICA_RAM - bytes);
                    int wraps = x.JaRel32Placeholder();
                    x.Add64RegReg(RDX, Wave);
                    // The base is written first: a listed base takes the loaded value.
                    if (writeBack) x.MovMem32(Bank, Off(rn), R8);
                    if (userBank) EmitUserBankOffsets(x);
                    int at = 0;
                    for (int k = 0; k < 15; k++)
                    {
                        if ((list & (1u << k)) == 0) continue;
                        if (!userBank && k < 14 && (list & (2u << k)) != 0)
                        {
                            x.Mov64(RAX, RDX, at);
                            x.MovMem64(Bank, Off(k), RAX);
                            at += 8;
                            k++;
                            continue;
                        }
                        x.Mov32(RAX, RDX, at);
                        WriteListed(x, k, userBank);
                        at += 4;
                    }
                    if (toProgramCounter) x.Mov32(RAX, RDX, at);
                    EndLoad(x, p, toProgramCounter, psr, toLink: false);

                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(device, c =>
                    {
                        c.PatchRel32(wraps, c.Position);
                        p.Resume(owed);
                        EmitBlockAddress(c, p, raw);
                        c.MovMem32(X64Reg.RSP, ChainAddressRsp, RDX);
                        if (writeBack) c.MovMem32(Bank, Off(rn), R8);
                        int offset = 0;
                        for (int k = 0; k < 16; k++)
                        {
                            if ((list & (1u << k)) == 0) continue;
                            c.Mov32(RDX, X64Reg.RSP, ChainAddressRsp);
                            if (offset != 0) c.Add32Imm(RDX, offset);
                            c.CallAbsoluteRel32(_chainLoad32Ptr);
                            if (k != PC)
                            {
                                if (userBank) EmitUserBankOffsets(c);
                                WriteListed(c, k, userBank);
                            }
                            offset += 4;
                        }
                        EndLoad(c, p, toProgramCounter, psr, toLink: true);
                    });
                }

                // EAX = the loaded R15, if any.
                private static void EndLoad(X64Emitter x, X64RegPlan p, bool toProgramCounter, bool psr, bool toLink)
                {
                    if (toProgramCounter)
                    {
                        Control.EmitSetProgramCounter(x, RAX);
                        if (psr) Control.EmitRestoreStatus(x);
                        X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                    }
                    else if (toLink) X86BlockEmitter.EmitContinuation(x, p);
                    else X86BlockEmitter.EmitRetireCount(p);
                }

                public static void Emitx86_STM(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    uint raw = op.Raw32, list = raw & 0xFFFF;
                    int rn = (int)((raw >> 16) & 15), count = System.Numerics.BitOperations.PopCount(list), bytes = count * 4;
                    bool writeBack = (raw & 0x00200000u) != 0, userBank = (raw & 0x00400000u) != 0;
                    int firstListed = System.Numerics.BitOperations.TrailingZeroCount(list);
                    // The base is stored as written back unless it is the first register.
                    bool storesFinal(int k) => k == rn && writeBack && k != firstListed;
                    EmitBlockAddress(x, p, raw);
                    x.Test32Imm(RDX, WaveDeviceBit);
                    int device = x.JnzRel32Placeholder();
                    x.And32Imm(RDX, ByteMask);
                    x.Cmp32Imm(RDX, RAM.SIZE_AICA_RAM - bytes);
                    int wraps = x.JaRel32Placeholder();
                    x.MovReg32Reg32(R9, RDX);
                    x.Shr32Imm(R9, 2);
                    x.Add64RegReg(R9, Code);
                    var holdsCode = new System.Collections.Generic.List<int>();
                    for (int n = 0; n < count;)
                    {
                        int left = count - n, step = left >= 4 ? 4 : left >= 2 ? 2 : 1;
                        if (step == 4) x.CmpMem32Imm8(R9, n, 0); else if (step == 2) x.CmpMem16Imm8(R9, n, 0); else x.CmpMem8Imm8(R9, n, 0);
                        holdsCode.Add(x.JnzRel32Placeholder());
                        n += step;
                    }
                    x.Add64RegReg(RDX, Wave);
                    if (userBank) EmitUserBankOffsets(x);
                    int at = 0;
                    for (int k = 0; k < 16; k++)
                    {
                        if ((list & (1u << k)) == 0) continue;
                        if (!userBank && k < 14 && (list & (2u << k)) != 0 && !storesFinal(k) && !storesFinal(k + 1))
                        {
                            x.Mov64(RAX, Bank, Off(k));
                            x.MovMem64(RDX, at, RAX);
                            at += 8;
                            k++;
                            continue;
                        }
                        if (storesFinal(k)) x.MovMem32(RDX, at, R8);
                        else if (k == PC) x.MovMem32Imm32(RDX, at, (int)(p.Address + 12));
                        else { ReadListed(x, k, userBank); x.MovMem32(RDX, at, RAX); }
                        at += 4;
                    }
                    if (writeBack) Write(x, rn, R8);
                    X86BlockEmitter.EmitRetireCount(p);

                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(device, c =>
                    {
                        c.PatchRel32(wraps, c.Position);
                        foreach (int jump in holdsCode) c.PatchRel32(jump, c.Position);
                        p.Resume(owed);
                        EmitBlockAddress(c, p, raw);
                        c.MovMem32(X64Reg.RSP, ChainAddressRsp, RDX);
                        c.MovMem32(X64Reg.RSP, ChainScratchRsp, R8);
                        int offset = 0;
                        for (int k = 0; k < 16; k++)
                        {
                            if ((list & (1u << k)) == 0) continue;
                            if (storesFinal(k)) c.Mov32(RAX, X64Reg.RSP, ChainScratchRsp);
                            else if (k == PC) c.MovReg32Imm32(RAX, (int)(p.Address + 12));
                            else
                            {
                                if (userBank) EmitUserBankOffsets(c);
                                ReadListed(c, k, userBank);
                            }
                            c.Mov32(RDX, X64Reg.RSP, ChainAddressRsp);
                            if (offset != 0) c.Add32Imm(RDX, offset);
                            c.CallAbsoluteRel32(_chainStore32Ptr);
                            offset += 4;
                        }
                        if (writeBack)
                        {
                            c.Mov32(R8, X64Reg.RSP, ChainScratchRsp);
                            Write(c, rn, R8);
                        }
                        X86BlockEmitter.EmitContinuation(c, p);
                    });
                }

                //============================================================ Swap
                private static void EmitSwap(X64Emitter x, X64RegPlan p, uint raw, bool word)
                {
                    int rd = (int)((raw >> 12) & 15), rn = (int)((raw >> 16) & 15), rm = (int)(raw & 15);
                    Read(x, p, RDX, rn);
                    x.Test32Imm(RDX, word ? WaveDeviceBit | 3 : WaveDeviceBit);
                    int device = x.JnzRel32Placeholder();
                    x.And32Imm(RDX, ByteMask);
                    int holdsCode = EmitCodeCheck(x);
                    Read(x, p, RCX, rm);
                    if (word)
                    {
                        x.Mov32BaseIndex(RAX, Wave, RDX);
                        x.MovMem32BaseIndex(Wave, RDX, RCX);
                    }
                    else
                    {
                        x.Movzx32FromMem8BaseIndex(RAX, Wave, RDX);
                        x.MovMem8FromReg8BaseIndex(Wave, RDX, RCX);
                    }
                    Write(x, rd, RAX);
                    X86BlockEmitter.EmitRetireCount(p);
                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(device, c =>
                    {
                        c.PatchRel32(holdsCode, c.Position);
                        p.Resume(owed);
                        Read(c, p, RDX, rn);
                        c.CallAbsoluteRel32(word ? _chainLoad32Ptr : _chainLoad8Ptr);
                        c.MovMem32(X64Reg.RSP, ChainScratchRsp, RAX);
                        Read(c, p, RAX, rm);
                        Read(c, p, RDX, rn);
                        c.CallAbsoluteRel32(word ? _chainStore32Ptr : _chainStore8Ptr);
                        c.Mov32(RAX, X64Reg.RSP, ChainScratchRsp);
                        if (word)
                        {
                            Read(c, p, RCX, rn);
                            c.And32Imm(RCX, 3);
                            c.Shl32Imm(RCX, 3);
                            c.U8(0xD3); c.U8(0xC8);                     // ror eax, cl
                        }
                        Write(c, rd, RAX);
                        X86BlockEmitter.EmitContinuation(c, p);
                    });
                }

                public static void Emitx86_SWP(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSwap(x, p, op.Raw32, true);
                public static void Emitx86_SWPB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSwap(x, p, op.Raw32, false);
            }

            // Branches, the status registers and the supervisor call.
            public static class Control
            {
                // R15 = 'value' (lost), word aligned: where the link goes next.
                internal static void EmitSetProgramCounter(X64Emitter x, X64Reg value)
                {
                    x.Shr32Imm(value, 2);
                    x.MovMem32(State, RunStateGlobalIndexOffset, value);
                }

                // CPSR = the current mode's SPSR, where it has one.
                internal static void EmitRestoreStatus(X64Emitter x)
                {
                    x.Mov64(RCX, State, RunStateSpsrOffset);
                    x.Test64RegReg(RCX, RCX);
                    int none = x.JzRel32Placeholder();
                    x.Mov32(RAX, RCX, 0);
                    x.CallAbsoluteRel32(_chainWriteStatusPtr);
                    x.PatchRel32(none, x.Position);
                }

                public static void Emitx86_B(X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, BranchTarget(p.CurrentInstructionIndex, op.Raw32));

                public static void Emitx86_BL(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    x.MovMem32Imm32(Bank, Off(LR), (int)(p.Address + 4));
                    X86BlockEmitter.EmitTerminalBranchExitBlock(x, p, BranchTarget(p.CurrentInstructionIndex, op.Raw32));
                }

                // Supervisor mode with IRQ masked, the old CPSR in its SPSR, vector 0x08.
                public static void Emitx86_SWI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    X86BlockEmitter.EmitReadStatus(x);
                    x.MovMem32(X64Reg.RSP, ChainScratchRsp, RAX);
                    x.And32Imm(RAX, ~0x1F);
                    x.Or32Imm(RAX, (int)(MODE_SVC | I));
                    x.CallAbsoluteRel32(_chainWriteStatusPtr);
                    x.Mov64(RCX, State, RunStateSpsrOffset);
                    x.Mov32(RDX, X64Reg.RSP, ChainScratchRsp);
                    x.MovMem32(RCX, 0, RDX);
                    x.MovMem32Imm32(Bank, Off(LR), (int)(p.Address + 4));
                    x.MovMem32Imm32(State, RunStateGlobalIndexOffset, 0x08 >> 2);
                    X86BlockEmitter.EmitRegisterJumpExitBlock(x, p);
                }

                public static void Emitx86_MRS(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    X86BlockEmitter.EmitReadStatus(x);
                    if ((op.Raw32 & 0x00400000u) != 0)
                    {
                        // A mode without an SPSR reads the CPSR.
                        x.Mov64(RCX, State, RunStateSpsrOffset);
                        x.Test64RegReg(RCX, RCX);
                        int none = x.JzRel32Placeholder();
                        x.Mov32(RAX, RCX, 0);
                        x.PatchRel32(none, x.Position);
                    }
                    Write(x, (int)((op.Raw32 >> 12) & 15), RAX);
                    X86BlockEmitter.EmitRetireCount(p);
                }

                public static void Emitx86_MSR(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
                {
                    uint raw = op.Raw32;
                    uint mask = ((raw & 0x00080000u) != 0 ? 0xFF000000u : 0) | ((raw & 0x00010000u) != 0 ? 0x000000FFu : 0);
                    if ((raw & 0x02000000u) != 0)
                        x.MovReg32Imm32(RDX, (int)System.Numerics.BitOperations.RotateRight(raw & 0xFF, (int)((raw >> 8) & 15) * 2));
                    else
                        Read(x, p, RDX, (int)(raw & 15));
                    if ((raw & 0x00400000u) != 0)
                    {
                        x.Mov64(R9, State, RunStateSpsrOffset);
                        x.Test64RegReg(R9, R9);
                        int none = x.JzRel32Placeholder();
                        x.And32Imm(RDX, (int)mask);
                        x.Mov32(RAX, R9, 0);
                        x.And32Imm(RAX, (int)~mask);
                        x.Or32RegReg(RAX, RDX);
                        x.MovMem32(R9, 0, RAX);
                        x.PatchRel32(none, x.Position);
                        X86BlockEmitter.EmitRetireCount(p);
                        return;
                    }

                    X86BlockEmitter.EmitReadStatus(x);
                    bool control = (mask & 0xFF) != 0;
                    if (!control)
                    {
                        x.And32Imm(RDX, (int)mask);
                        x.And32Imm(RAX, (int)~mask);
                        x.Or32RegReg(RAX, RDX);
                        x.MovMem32(Bank, StatusOffset, RAX);
                        X86BlockEmitter.EmitLoadFlags(x);
                        X86BlockEmitter.EmitRetireCount(p);
                        return;
                    }
                    // User mode can only change the condition flags.
                    x.MovReg32Imm32(R8, (int)mask);
                    x.MovReg32Reg32(RCX, RAX);
                    x.And32Imm(RCX, 0x1F);
                    x.Cmp32Imm(RCX, (int)MODE_USR);
                    int privileged = x.JnzRel32Placeholder();
                    x.And32Imm(R8, unchecked((int)0xFF000000u));
                    x.PatchRel32(privileged, x.Position);
                    x.And32RegReg(RDX, R8);
                    x.Not32(R8);
                    x.And32RegReg(RAX, R8);
                    x.Or32RegReg(RAX, RDX);
                    // Usually only an interrupt mask changes; another mode changes the banks.
                    x.MovReg32Reg32(RDX, RAX);
                    x.And32Imm(RDX, 0x1F);
                    x.Cmp32RegReg(RDX, RCX);
                    int otherMode = x.JnzRel32Placeholder();
                    x.MovMem32(Bank, StatusOffset, RAX);
                    X86BlockEmitter.EmitLoadFlags(x);
                    int written = x.Position;
                    x.AddColdPath(otherMode, c =>
                    {
                        c.CallAbsoluteRel32(_chainWriteStatusPtr);
                        c.PatchRel32(c.JmpRel32Placeholder(), written);
                    });
                    X86BlockEmitter.EmitRetireCount(p);
                    // The FIQ may be unmasked now.
                    x.CmpMem8Imm8(State, RunStateFIQLineOffset, 0);
                    X64RegPlan.InstructionState owed = p.Current;
                    x.AddColdPath(x.JnzRel32Placeholder(), c =>
                    {
                        p.Resume(owed);
                        X86BlockEmitter.EmitContinuation(c, p);
                    });
                }
            }
        }
    }
}
