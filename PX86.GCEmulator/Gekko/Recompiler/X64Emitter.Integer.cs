using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public sealed partial class X64Emitter
    {
        // These instructions are generated entirely as x64 ALU/bit operations.
        // The register bank is pinned in RCX; spill-free helper scratch registers
        // are RAX, RDX, R8-R11. Shift count temporarily uses ECX, restored below.
        private bool EmitIntegerExtended(ref Assembly.ICacheEntry op)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_CNTLZW:
                {
                    LoadEax(op.Rd);
                    if (System.Runtime.Intrinsics.X86.Lzcnt.IsSupported)
                    {
                        Bytes(0xf3, 0x0f, 0xbd, 0xc0); // lzcnt eax,eax; zero -> 32
                    }
                    else
                    {
                        Bytes(0x85, 0xc0);             // test eax,eax
                        int zero = Near(0x84);
                        Bytes(0x0f, 0xbd, 0xc0);       // bsr eax,eax
                        Bytes(0x83, 0xf0, 0x1f);
                        int done = LongJump();
                        Patch(zero, length);
                        ImmEax(32);
                        Patch(done, length);
                    }
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_RLWNM:
                {
                    LoadEax(op.Rd);
                    SaveBankR11();
                    Byte(0x8b); GprSource(1, op.Rb); // mov ecx,[rcx+RB]
                    Bytes(0xd3, 0xc0);                   // rol eax,cl
                    Imm(0x25, unchecked((int)RotateMask(op.MB, op.ME)));
                    RestoreBankR11();
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_SRAWI:
                {
                    // Immediate count: CA = negative source with nonzero
                    // shifted-out bits. No count register is needed.
                    uint lost = ((1u << op.SH) - 1) | 0x80000000;
                    LoadEax(op.Rd);
                    Bytes(0x41, 0x89, 0xc1);                 // mov r9d,eax (original)
                    if (op.SH != 0) Bytes(0xc1, 0xf8, op.SH); // sar eax,SH
                    Bytes(0x41, 0x81, 0xe1); Dword(unchecked((int)lost)); // and r9d,sign|lost
                    Bytes(0x41, 0x81, 0xc1); Dword(0x7fffffff);           // add r9d,2^31-1: carry when both are set
                    CaptureCarry(false);
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_SRAW:
                {
                    if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
                    {
                        // The sign fills bits 63..32, so counts up to 63 need no clamp.
                        LoadEdx(op.Rb);
                        LoadEax(op.Rd);
                        Bytes(0x4c, 0x63, 0xc8);                   // movsxd r9,eax
                        Bytes(0xc4, 0xc2, 0xea, 0xf7, 0xc1);       // sarx rax,r9,rdx
                        Bytes(0xc4, 0x62, 0xe9, 0xf7, 0xc0);       // shlx r8,rax,rdx
                        Bytes(0x45, 0x31, 0xd2);                   // xor r10d,r10d
                        Bytes(0x4d, 0x39, 0xc8);                   // cmp r8,r9
                        Bytes(0x41, 0x0f, 0x95, 0xc2);             // setne r10b: bits lost
                        Bytes(0x49, 0xc1, 0xe9, 63);               // shr r9,63
                        Bytes(0x45, 0x21, 0xd1);                   // and r9d,r10d
                        Bytes(0x41, 0xf7, 0xd9);                   // neg r9d: carry when set
                        CaptureCarry(false);
                        Bytes(0x89, 0xc0);                         // mov eax,eax
                        StoreEax(op.Ra);
                        if (op.Record != 0) RecordCr0();
                        return true;
                    }
                    // Preserve original source and register-shift before any
                    // architectural destination is changed. Clamped arithmetic
                    // shift and XER.CA match the 32-bit PowerPC rule.
                    LoadEax(op.Rd);
                    Bytes(0x41, 0x89, 0xc1); // mov r9d,eax (original)
                    Byte(0x8b); GprSource(2, op.Rb); // mov edx,[rcx+RB]
                    Bytes(0x83, 0xe2, 0x3f); // and edx,63
                    SaveBankR11();
                    Bytes(0x89, 0xd1); // mov ecx,edx
                    Bytes(0x83, 0xf9, 0x1f); // cmp ecx,31
                    int clamp = Near(0x86); // jbe shift
                    Bytes(0xb9); Dword(31);
                    Patch(clamp, length);
                    Bytes(0xd3, 0xf8); // sar eax,cl
                    Bytes(0x45, 0x31, 0xc0); // xor r8d,r8d (new CA)
                    Bytes(0x45, 0x85, 0xc9); // test r9d,r9d
                    int noCarrySign = Near(0x89); // jns
                    Bytes(0x85, 0xd2); // test edx,edx
                    int noCarryZero = Near(0x84); // jz
                    Bytes(0x83, 0xfa, 0x20); // cmp edx,32
                    int lostBits = Near(0x83); // jae (all negative shift>=32 carry)
                    Bytes(0x41, 0x89, 0xc2); // mov r10d,eax
                    Bytes(0x41, 0xd3, 0xe2); // shl r10d,cl
                    Bytes(0x45, 0x39, 0xca); // cmp r10d,r9d
                    int noCarryBits = Near(0x84); // je
                    Patch(lostBits, length);
                    Bytes(0x41, 0xb8); Dword(unchecked((int)Gekko.XER_CA)); // mov r8d,CA
                    Patch(noCarrySign, length);
                    Patch(noCarryZero, length);
                    Patch(noCarryBits, length);
                    RestoreBankR11();
                    // RAX still contains the result; XER is updated before CR0.
                    LoadEdx(160 + Gekko.XER);
                    Bytes(0x81, 0xe2); Dword(unchecked((int)~Gekko.XER_CA));
                    Bytes(0x44, 0x09, 0xc2); // or edx,r8d
                    StoreEdx(160 + Gekko.XER);
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_SLW:
                case Assembly.OpIndexes.ASM_SRW:
                {
                    if (System.Runtime.Intrinsics.X86.Bmi2.X64.IsSupported)
                    {
                        // 64-bit shifts: a count of 32..63 leaves zero in the low word.
                        LoadEdx(op.Rb);
                        LoadEax(op.Rd);
                        if (op.Index == Assembly.OpIndexes.ASM_SLW)
                        {
                            Bytes(0xc4, 0xe2, 0xe9, 0xf7, 0xc0);   // shlx rax,rax,rdx
                            Bytes(0x89, 0xc0);                     // mov eax,eax
                        }
                        else Bytes(0xc4, 0xe2, 0xeb, 0xf7, 0xc0);  // shrx rax,rax,rdx
                        StoreEax(op.Ra);
                        if (op.Record != 0) RecordCr0();
                        return true;
                    }
                    LoadEax(op.Rd);
                    SaveBankR11();
                    Byte(0x8b); GprSource(1, op.Rb); // mov ecx,[rcx+RB]
                    Bytes(0x83, 0xe1, 0x3f);            // and ecx,63
                    Bytes(0x83, 0xf9, 0x20);            // cmp ecx,32
                    int overshift = Near(0x83);         // jae
                    Bytes(0xd3, op.Index == Assembly.OpIndexes.ASM_SLW ? (byte)0xe0 : (byte)0xe8);
                    int end = LongJump();
                    Patch(overshift, length);
                    ZeroEax();
                    Patch(end, length);
                    RestoreBankR11();
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_ADDIC:
                case Assembly.OpIndexes.ASM_ADDIC_:
                {
                    if (op.Ra == op.Rd && eaxSource != op.Ra)
                    {
                        // In-place arithmetic preserves exactly the same host
                        // carry flag for XER.CA; Rc needs a result load only.
                        AluGprImm(0, op.Ra, op.Displacement);
                        CaptureCarry(false);
                        if (op.Index == Assembly.OpIndexes.ASM_ADDIC_)
                        {
                            LoadEax(op.Rd);
                            RecordCr0();
                        }
                    }
                    else
                    {
                        LoadEax(op.Ra);
                        Imm(0x05, op.Displacement);
                        CaptureCarry(false);
                        StoreEax(op.Rd);
                        if (op.Index == Assembly.OpIndexes.ASM_ADDIC_) RecordCr0();
                    }
                    return true;
                }
                case Assembly.OpIndexes.ASM_SUBFIC:
                {
                    ImmEax(op.Displacement);
                    Byte(0x2b); GprSource(0, op.Ra); // sub eax,[rcx+RA]
                    CaptureCarry(true); // PowerPC CA = no unsigned borrow
                    StoreEax(op.Rd);
                    return true;
                }
                case Assembly.OpIndexes.ASM_ADDC:
                case Assembly.OpIndexes.ASM_SUBFC:
                {
                    if (op.OE != 0) return false;
                    LoadEax(op.Index == Assembly.OpIndexes.ASM_ADDC ? op.Ra : op.Rb);
                    LoadEdx(op.Index == Assembly.OpIndexes.ASM_ADDC ? op.Rb : op.Ra);
                    Bytes(op.Index == Assembly.OpIndexes.ASM_ADDC ? (byte)0x01 : (byte)0x29, 0xd0);
                    CaptureCarry(op.Index == Assembly.OpIndexes.ASM_SUBFC);
                    StoreEax(op.Rd);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_MULHW:
                case Assembly.OpIndexes.ASM_MULHWU:
                {
                    LoadEax(op.Ra);
                    Byte(0xf7); GprSource(op.Index == Assembly.OpIndexes.ASM_MULHW ? 5 : 4, op.Rb); // imul/mul dword [rcx+RB], high word in EDX
                    StoreEdx(op.Rd);
                    if (op.Record != 0)
                    {
                        Bytes(0x89, 0xd0); // mov eax,edx
                        RecordCr0();
                    }
                    return true;
                }
                case Assembly.OpIndexes.ASM_DIVW:
                case Assembly.OpIndexes.ASM_DIVWU:
                {
                    if (op.OE != 0) return false;
                    LoadEax(op.Ra);
                    LoadR9d(op.Rb);
                    Bytes(0x45, 0x85, 0xc9); // test r9d,r9d
                    int zero = Near(0x84);
                    int minOverflow = -1;
                    if (op.Index == Assembly.OpIndexes.ASM_DIVW)
                    {
                        Bytes(0x3d); Dword(int.MinValue); // cmp eax,INT_MIN
                        int normal = Near(0x85);
                        Bytes(0x41, 0x83, 0xf9, 0xff); // cmp r9d,-1
                        minOverflow = Near(0x84);
                        Patch(normal, length);
                        Bytes(0x99);                   // cdq
                        Bytes(0x41, 0xf7, 0xf9);       // idiv r9d
                    }
                    else
                    {
                        Bytes(0x31, 0xd2);            // xor edx,edx
                        Bytes(0x41, 0xf7, 0xf1);       // div r9d
                    }
                    int done = LongJump();
                    Patch(zero, length);
                    if (minOverflow != -1) Patch(minOverflow, length);
                    ZeroEax();
                    Patch(done, length);
                    StoreEax(op.Rd);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_MTCRF:
                {
                    uint fields = (uint)(((op.Ra & 15) << 4) | (op.Rb >> 1));
                    LoadEax(op.Rd);
                    if (fields == 0xff) { SplitCrEax(); return true; }
                    for (int field = 0; field < 8; field++)
                    {
                        if ((fields & (0x80u >> field)) == 0) continue;
                        Bytes(0x89, 0xc2);                                   // mov edx,eax
                        if (field != 7) Bytes(0xc1, 0xea, (byte)(28 - field * 4));
                        Bytes(0x83, 0xe2, 15);
                        StoreCrFieldDl(field);
                    }
                    return true;
                }
                case Assembly.OpIndexes.ASM_MCRF:
                    LoadCrFieldEax(op.Ra >> 2);
                    StoreCrFieldAl(op.Rd >> 2);
                    return true;
                case Assembly.OpIndexes.ASM_CRAND:
                case Assembly.OpIndexes.ASM_CRANDC:
                case Assembly.OpIndexes.ASM_CREQV:
                case Assembly.OpIndexes.ASM_CRNAND:
                case Assembly.OpIndexes.ASM_CRNOR:
                case Assembly.OpIndexes.ASM_CROR:
                case Assembly.OpIndexes.ASM_CRORC:
                case Assembly.OpIndexes.ASM_CRXOR:
                {
                    // Bit positions within a field.
                    int sa = 3 - (op.Ra & 3), sb = 3 - (op.Rb & 3), sd = 3 - (op.Rd & 3);
                    int target = CrFieldOffset(op.Rd >> 2);
                    byte mask = (byte)(1 << sd);
                    var kind = op.Index;
                    if (op.Ra == op.Rb)
                    {
                        // x op x: constant (crclr/crset) or a copy/complement.
                        if (kind is Assembly.OpIndexes.ASM_CRXOR or Assembly.OpIndexes.ASM_CRANDC)
                        { Byte(0x80); RbxOperand(4, target); Byte((byte)~mask); return true; }
                        if (kind is Assembly.OpIndexes.ASM_CREQV or Assembly.OpIndexes.ASM_CRORC)
                        { Byte(0x80); RbxOperand(1, target); Byte(mask); return true; }
                        if (kind is Assembly.OpIndexes.ASM_CRAND or Assembly.OpIndexes.ASM_CROR && op.Ra == op.Rd)
                            return true;                                    // bit unchanged
                    }
                    // Shift bits a and b onto bit d, combine, insert bit d.
                    LoadCrFieldEax(op.Ra >> 2);
                    LoadCrFieldEdx(op.Rb >> 2);
                    if (sa != sd) Bytes(0xc1, sa > sd ? (byte)0xe8 : (byte)0xe0, (byte)Math.Abs(sa - sd));
                    if (sb != sd) Bytes(0xc1, sb > sd ? (byte)0xea : (byte)0xe2, (byte)Math.Abs(sb - sd));
                    switch (kind)
                    {
                        case Assembly.OpIndexes.ASM_CRAND: Bytes(0x21, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CRANDC: Bytes(0xf7, 0xd2, 0x21, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CREQV: Bytes(0x31, 0xd0, 0xf7, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CRNAND: Bytes(0x21, 0xd0, 0xf7, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CRNOR: Bytes(0x09, 0xd0, 0xf7, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CROR: Bytes(0x09, 0xd0); break;
                        case Assembly.OpIndexes.ASM_CRORC: Bytes(0xf7, 0xd2, 0x09, 0xd0); break;
                        default: Bytes(0x31, 0xd0); break;
                    }
                    Bytes(0x83, 0xe0, mask);
                    Bytes(0x0f, 0xb6); RbxOperand(2, target);
                    Bytes(0x83, 0xe2, (byte)(15 ^ mask), 0x09, 0xd0);                // eax |= the other bits
                    StoreCrFieldAl(op.Rd >> 2);
                    return true;
                }
                case Assembly.OpIndexes.ASM_MCRXR:
                {
                    LoadSpecialEax(Gekko.XER);
                    Bytes(0xc1, 0xe8, 0x1c);
                    StoreCrFieldAl(op.Rd >> 2);
                    LoadSpecialEax(Gekko.XER);
                    Imm(0x25, 0x0FFFFFFF);
                    StoreSpecialEax(Gekko.XER);
                    return true;
                }
                default: return false;
            }
        }

        // Register-count shifts keep the bank pointer in R11 while ECX holds the count.
        private void SaveBankR11() => Bytes(0x49, 0x89, 0xcb);    // mov r11,rcx
        private void RestoreBankR11() => Bytes(0x4c, 0x89, 0xd9); // mov rcx,r11

        private void CaptureCarry(bool subtract)
        {
            // Preserve EAX, merge x86 CF into XER.CA through EDX:
            // XER ^= (XER ^ -CF) & CA. For subtract, x86 CF=borrow whereas
            // PowerPC CA=no borrow.
            if (subtract) Byte(0xf5);                          // cmc
            Bytes(0x19, 0xd2);                                 // sbb edx,edx
            Bytes(0x33, 0x91); Dword((160 + Gekko.XER) * 4);  // xor edx,[XER]
            Bytes(0x81, 0xe2); Dword(unchecked((int)Gekko.XER_CA)); // and edx,CA
            Bytes(0x31, 0x91); Dword((160 + Gekko.XER) * 4);  // xor [XER],edx
        }
    }
}
