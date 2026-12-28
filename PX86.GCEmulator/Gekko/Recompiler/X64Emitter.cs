using System;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    // Gekko x64 code generation. RCX = pinned Gekko register bank;
    // the full native-chain entry also supplies the execution context in RDX.
    // Ordinary integer operations emit native instructions without callbacks.
    public sealed partial class X64Emitter
    {
        // Host-only native emission workspace; no guest mapping.
        private byte[] code;
        public X64Emitter(int capacity = 16 * 1024) { code = new byte[capacity]; }
        private int length;
        // Compile-time GPR values on the current straight-line CFG path.
        // Guest registers are still written through to their existing backing.
        private uint constantGprs;
        private readonly uint[] constantValues = new uint[32];
        // Compile-time forwarding between adjacent cache-aware instructions.
        // Architectural GPR writes remain write-through, as in EE.
        private int eaxSource = -1, eaxResult = -1;
        private bool recordCr0Emitted, cr0ResultInEax;
        public int Length => length;
        public ReadOnlySpan<byte> Code => code.AsSpan(0, length);
        internal void Truncate(int size) => length = size;

        private void Byte(byte value)
        {
            if (length == code.Length) Array.Resize(ref code, code.Length * 2);
            code[length++] = value;
        }
        private void Dword(int value)
        {
            if (code.Length - length < 4) Array.Resize(ref code, code.Length * 2);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(code.AsSpan(length), value);
            length += 4;
        }
        // Guest GPR cache: one guest register per block (CachedGpr) lives in
        // EBP as well as in the bank. Writes go through to the bank, so every
        // exit, handler and host callback sees the bank as it always did;
        // reads use EBP. Each block head and entry stub loads EBP, and an op
        // that may write the register other than through the helpers below
        // is followed by a reload (X86BlockCompiler). EBP is nonvolatile.
        internal int CachedGpr = -1;
        private bool IsCached(int r) => r == CachedGpr && (uint)r < 32;
        // Ops lowered by EmitInteger: every GPR write goes through StoreEax /
        // StoreEdx / StoreR9d / MovGprImm / AluGprImm, which update EBP.
        internal static bool WritesGprThroughCache(in Assembly.ICacheEntry op) => op.Index is
            Assembly.OpIndexes.ASM_ADD or Assembly.OpIndexes.ASM_ADDC or Assembly.OpIndexes.ASM_ADDE or
            Assembly.OpIndexes.ASM_ADDI or Assembly.OpIndexes.ASM_ADDIC or Assembly.OpIndexes.ASM_ADDIC_ or
            Assembly.OpIndexes.ASM_ADDIS or Assembly.OpIndexes.ASM_ADDME or Assembly.OpIndexes.ASM_ADDZE or
            Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_ANDC or Assembly.OpIndexes.ASM_ANDI_ or
            Assembly.OpIndexes.ASM_ANDIS_ or Assembly.OpIndexes.ASM_CNTLZW or Assembly.OpIndexes.ASM_DIVW or
            Assembly.OpIndexes.ASM_DIVWU or Assembly.OpIndexes.ASM_EQV or Assembly.OpIndexes.ASM_EXTSB or
            Assembly.OpIndexes.ASM_EXTSH or Assembly.OpIndexes.ASM_MULHW or Assembly.OpIndexes.ASM_MULHWU or
            Assembly.OpIndexes.ASM_MULLI or Assembly.OpIndexes.ASM_MULLW or Assembly.OpIndexes.ASM_NAND or
            Assembly.OpIndexes.ASM_NEG or Assembly.OpIndexes.ASM_NOR or Assembly.OpIndexes.ASM_OR or
            Assembly.OpIndexes.ASM_ORC or Assembly.OpIndexes.ASM_ORI or Assembly.OpIndexes.ASM_ORIS or
            Assembly.OpIndexes.ASM_RLWIMI or Assembly.OpIndexes.ASM_RLWINM or Assembly.OpIndexes.ASM_RLWNM or
            Assembly.OpIndexes.ASM_SLW or Assembly.OpIndexes.ASM_SRAW or Assembly.OpIndexes.ASM_SRAWI or
            Assembly.OpIndexes.ASM_SRW or Assembly.OpIndexes.ASM_SUBF or Assembly.OpIndexes.ASM_SUBFC or
            Assembly.OpIndexes.ASM_SUBFE or Assembly.OpIndexes.ASM_SUBFIC or Assembly.OpIndexes.ASM_SUBFME or
            Assembly.OpIndexes.ASM_SUBFZE or Assembly.OpIndexes.ASM_XOR or Assembly.OpIndexes.ASM_XORI or
            Assembly.OpIndexes.ASM_XORIS;
        // mov ebp,[GPR CachedGpr]
        internal void LoadCachedGpr() { if (CachedGpr >= 0) { Byte(0x8b); GprOperand(5, CachedGpr); } }
        private void LoadEax(int r)
        {
            bool retained = eaxSource == r;
            eaxSource = -1; // Later arithmetic may change EAX before another read.
            if (retained) return;
            if (IsCached(r)) Bytes(0x89, 0xe8);                   // mov eax,ebp
            else if ((uint)r < 32) Bytes(0x8b, 0x41, (byte)(r * 4));
            else { Bytes(0x8b, 0x81); Dword(r * 4); }
        }
        private void LoadEdx(int r)
        {
            if (eaxSource == r) { Bytes(0x89, 0xc2); return; }       // mov edx,eax
            if (IsCached(r)) Bytes(0x89, 0xea);                   // mov edx,ebp
            else if ((uint)r < 32) Bytes(0x8b, 0x51, (byte)(r * 4));
            else { Bytes(0x8b, 0x91); Dword(r * 4); }
        }
        private void StoreEax(int r)
        {
            eaxResult = (uint)r < 32 ? r : -1;
            if ((uint)r < 32) Bytes(0x89, 0x41, (byte)(r * 4));
            else { Bytes(0x89, 0x81); Dword(r * 4); }
            if (IsCached(r)) Bytes(0x89, 0xc5);                   // mov ebp,eax
        }
        // One memory instruction, unless the value is or will be wanted in EAX.
        internal uint NextGprReads;
        private bool UpdatesInPlace(int r) => eaxSource != r && (IsCached(r) || (NextGprReads & (1u << r)) == 0);
        private void ZeroEax() { Byte(0x31); Byte(0xc0); }
        private void Imm(byte opcode, int value)
        {
            // EAX-form group-1 ALU (add/or/adc/sbb/and/sub/xor/cmp eax,imm32):
            // an imm8-sized value uses the sign-extended 83 /n ib form.
            if ((opcode & 0xC7) == 0x05 && value is >= -128 and <= 127)
            {
                Bytes(0x83, (byte)(0xc0 | (opcode & 0x38)), (byte)value);
                return;
            }
            Byte(opcode); Dword(value);
        }
        // [rcx + r*4]: a GPR-bank operand, disp8 within the first 128 bytes.
        // reg is the ModRM reg field (register or /n opcode extension).
        // Always the bank: use it for writes (and reads that must see it).
        private void GprOperand(int reg, int r)
        {
            int disp = r * 4;
            if (disp is >= -128 and <= 127) { Byte((byte)(0x41 | (reg & 7) << 3)); Byte((byte)disp); }
            else { Byte((byte)(0x81 | (reg & 7) << 3)); Dword(disp); }
        }
        // A 32-bit r/m operand the instruction only reads: EBP for the cached
        // GPR, else the bank. Not for 8-bit r/m forms (EBP would encode CH).
        private void GprSource(int reg, int r)
        {
            if (IsCached(r)) Byte((byte)(0xc5 | (reg & 7) << 3));
            else GprOperand(reg, r);
        }
        // Group-1 ALU dword [rcx+r*4],imm (/0 add, /1 or, /4 and, /5 sub, /6 xor, /7 cmp).
        // The cached GPR: the same operation (same flags) on EBP, stored through.
        private void AluGprImm(int ext, int r, int imm)
        {
            bool shortImm = imm is >= -128 and <= 127;
            Byte(shortImm ? (byte)0x83 : (byte)0x81);
            if (IsCached(r)) Byte((byte)(0xc5 | (ext & 7) << 3)); else GprOperand(ext, r);
            if (shortImm) Byte((byte)imm); else Dword(imm);
            if (IsCached(r) && ext != 7) { Byte(0x89); GprOperand(5, r); } // mov [GPR],ebp
        }
        private void MovGprImm(int r, int value)
        {
            Byte(0xc7); GprOperand(0, r); Dword(value);
            if (IsCached(r)) { Byte(0xbd); Dword(value); }       // mov ebp,imm32
        }

        public void Finish() => Byte(0xc3);

        private void RecordCr0()
        {
            recordCr0Emitted = true;
            // CR0 = LT/GT/EQ from signed EAX and SO from XER. Neither source
            // is read from x86 condition flags after another arithmetic op.
            Byte(0x85); Byte(0xc0);                // test eax,eax
            if (SoAssumed)
            {
                Byte(0xba); Dword(4);              // mov edx,GT
                CmovCrBit(0x48, CrLt);             // cmovs
                CmovCrBit(0x44, CrEq);             // cmovz
                StoreCrFieldDl(0);
                return;
            }
            Byte(0xba); Dword(4);                  // mov edx,4 (GT)
            Byte(0x41); Byte(0xb9); Dword(8);      // mov r9d,8 (LT)
            Byte(0x41); Byte(0x0f); Byte(0x48); Byte(0xd1); // cmovs edx,r9d
            Byte(0x41); Byte(0xb9); Dword(2);      // mov r9d,2 (EQ)
            Byte(0x41); Byte(0x0f); Byte(0x44); Byte(0xd1); // cmovz edx,r9d
            // XER.SO is bit 31: the low bit of CR0.
            Byte(0x44); Byte(0x8b); Byte(0x89); Dword(160 * 4 + Gekko.XER * 4);
            Byte(0x41); Byte(0xc1); Byte(0xe9); Byte(31); // shr r9d,31
            Byte(0x44); Byte(0x09); Byte(0xca); // or edx,r9d
            StoreCrFieldDl(0);
        }

        private static uint RotateMask(byte begin, byte end)
        {
            uint mask = (uint.MaxValue >> begin) & (uint.MaxValue << (31 - end));
            return begin > end ? (uint.MaxValue >> begin) | (uint.MaxValue << (31 - end)) : mask;
        }

        // Only emit instructions whose complete architectural effects are
        // implemented. Unimplemented OE, carry, FPSCR and memory operations are
        // not silently ignored or routed to a managed interpreter.
        public bool Emit(ref Assembly.ICacheEntry op)
        {
            switch (op.Index)
            {
                case Assembly.OpIndexes.ASM_ADDI:
                case Assembly.OpIndexes.ASM_ADDIS:
                {
                    int immediate = op.Index == Assembly.OpIndexes.ASM_ADDI ? op.Displacement : op.Displacement << 16;
                    if (op.Ra == 0 || (constantGprs & (1u << op.Ra)) != 0)
                    {
                        // PowerPC ADDI/ADDIS with RA=0 takes an immediate base.
                        // Use one host store instead of zero/add/store.
                        uint value = unchecked((op.Ra == 0 ? 0 : constantValues[op.Ra]) + (uint)immediate);
                        MovGprImm(op.Rd, unchecked((int)value));
                    }
                    else if (op.Rd == op.Ra && UpdatesInPlace(op.Ra))
                    {
                        if (immediate != 0)
                        {
                            AluGprImm(0, op.Rd, immediate); // add [GPR],imm (EBP too when cached)
                        }
                    }
                    else
                    {
                        LoadEax(op.Ra);
                        if (immediate != 0) Imm(0x05, immediate);
                        StoreEax(op.Rd);
                    }
                    return true;
                }
                case Assembly.OpIndexes.ASM_ORI:
                case Assembly.OpIndexes.ASM_ORIS:
                case Assembly.OpIndexes.ASM_XORI:
                case Assembly.OpIndexes.ASM_XORIS:
                    int imm = op.Index is Assembly.OpIndexes.ASM_ORIS or Assembly.OpIndexes.ASM_XORIS
                        ? op.Immediate << 16 : op.Immediate;
                    bool or = op.Index is Assembly.OpIndexes.ASM_ORI or Assembly.OpIndexes.ASM_ORIS;
                    if ((constantGprs & (1u << op.Rd)) != 0)
                    {
                        uint value = or ? constantValues[op.Rd] | (uint)imm : constantValues[op.Rd] ^ (uint)imm;
                        MovGprImm(op.Ra, unchecked((int)value));
                    }
                    else if (op.Ra == op.Rd && UpdatesInPlace(op.Ra))
                    {
                        if (imm != 0)
                        {
                            AluGprImm(or ? 1 : 6, op.Ra, imm);
                        }
                    }
                    else
                    {
                        LoadEax(op.Rd);
                        if (imm != 0) Imm(or ? (byte)0x0d : (byte)0x35, imm);
                        StoreEax(op.Ra);
                    }
                    return true;
                case Assembly.OpIndexes.ASM_ANDI_:
                case Assembly.OpIndexes.ASM_ANDIS_:
                {
                    int immediate = op.Index == Assembly.OpIndexes.ASM_ANDI_ ? op.Immediate : op.Immediate << 16;
                    if (op.Ra == op.Rd && eaxSource != op.Rd)
                    {
                        // In-place AND: one native memory instruction and one
                        // result load for CR0, rather than load/AND/store
                        // (the cached GPR: AND on EBP, stored through).
                        AluGprImm(4, op.Ra, immediate);
                        LoadEax(op.Ra);
                    }
                    else
                    {
                        LoadEax(op.Rd);
                        Imm(0x25, immediate);
                        StoreEax(op.Ra);
                    }
                    RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_ADD:
                case Assembly.OpIndexes.ASM_SUBF:
                    if (op.OE != 0) return false;
                    if (op.Record == 0 && !IsCached(op.Rd) && (op.Rd == op.Ra ||
                        (op.Index == Assembly.OpIndexes.ASM_ADD && op.Rd == op.Rb) ||
                        (op.Index == Assembly.OpIndexes.ASM_SUBF && op.Rd == op.Rb)))
                    {
                        // In-place memory ALU: one GPR read plus one RMW,
                        // rather than load/ALU/store. SUBF is RB-RA, so the
                        // in-place case is valid only for RD==RB.
                        if (op.Index == Assembly.OpIndexes.ASM_ADD)
                        {
                            LoadEax(op.Rd == op.Ra ? op.Rb : op.Ra);
                            Byte(0x01); GprOperand(0, op.Rd); // add [RD],eax
                        }
                        else if (op.Rd == op.Rb)
                        {
                            LoadEax(op.Ra);
                            Byte(0x29); GprOperand(0, op.Rd); // sub [RD],eax
                        }
                        else
                        {
                            LoadEax(op.Rb);
                            Byte(0x2B); GprOperand(0, op.Ra);
                            StoreEax(op.Rd);
                        }
                    }
                    else
                    {
                        LoadEax(op.Index == Assembly.OpIndexes.ASM_ADD ? op.Ra : op.Rb);
                        Byte(op.Index == Assembly.OpIndexes.ASM_ADD ? (byte)0x03 : (byte)0x2b); // add/sub eax,[rcx+source]
                        GprSource(0, op.Index == Assembly.OpIndexes.ASM_ADD ? op.Rb : op.Ra);
                        StoreEax(op.Rd);
                    }
                    if (op.Record != 0) RecordCr0();
                    return true;
                case Assembly.OpIndexes.ASM_AND:
                case Assembly.OpIndexes.ASM_ANDC:
                case Assembly.OpIndexes.ASM_OR:
                case Assembly.OpIndexes.ASM_ORC:
                case Assembly.OpIndexes.ASM_XOR:
                case Assembly.OpIndexes.ASM_EQV:
                case Assembly.OpIndexes.ASM_NAND:
                case Assembly.OpIndexes.ASM_NOR:
                    // AND/OR/XOR are commutative. When one source aliases the
                    // destination, update the pinned GPR directly. These paths
                    // do not need scratch registers or flags when Rc=0.
                    if (op.Record == 0 && !IsCached(op.Ra) && op.Index is
                        (Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_OR or Assembly.OpIndexes.ASM_XOR))
                    {
                        if (op.Rd == op.Rb)
                        {
                            if (op.Index == Assembly.OpIndexes.ASM_XOR)
                            {
                                MovGprImm(op.Ra, 0);
                            }
                            else if (op.Ra != op.Rd)
                            {
                                LoadEax(op.Rd);
                                StoreEax(op.Ra);
                            }
                            return true;
                        }
                        if ((op.Ra == op.Rd || op.Ra == op.Rb) && UpdatesInPlace(op.Ra))
                        {
                            LoadEax(op.Ra == op.Rd ? op.Rb : op.Rd);
                            Bytes(op.Index == Assembly.OpIndexes.ASM_AND ? (byte)0x21 :
                                  op.Index == Assembly.OpIndexes.ASM_OR ? (byte)0x09 : (byte)0x31);
                            GprOperand(0, op.Ra);
                            return true;
                        }
                    }
                    bool complement = op.Index is Assembly.OpIndexes.ASM_ANDC or Assembly.OpIndexes.ASM_ORC;
                    if (complement) LoadEdx(op.Rb);
                    bool swap = !complement && eaxSource == op.Rb;
                    LoadEax(swap ? op.Rb : op.Rd);
                    if (complement)
                    {
                        Bytes(0xf7, 0xd2); // not edx: complemented source
                        Bytes(op.Index == Assembly.OpIndexes.ASM_ANDC ? (byte)0x21 : (byte)0x09,
                            0xd0); // and/or eax,edx
                    }
                    else
                    {
                        Bytes(op.Index is Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_NAND ? (byte)0x23 :
                              op.Index is Assembly.OpIndexes.ASM_OR or Assembly.OpIndexes.ASM_NOR ? (byte)0x0b : (byte)0x33); // and/or/xor eax,[rcx+source]
                        GprSource(0, swap ? op.Rd : op.Rb);
                    }
                    if (op.Index is Assembly.OpIndexes.ASM_EQV or Assembly.OpIndexes.ASM_NAND or Assembly.OpIndexes.ASM_NOR)
                    {
                        Byte(0xf7); Byte(0xd0); // not eax
                    }
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                case Assembly.OpIndexes.ASM_RLWINM:
                case Assembly.OpIndexes.ASM_RLWIMI:
                {
                    uint mask = RotateMask(op.MB, op.ME);
                    if (op.Index == Assembly.OpIndexes.ASM_RLWINM &&
                        (constantGprs & (1u << op.Rd)) != 0)
                    {
                        uint value = System.Numerics.BitOperations.RotateLeft(constantValues[op.Rd], op.SH) & mask;
                        MovGprImm(op.Ra, unchecked((int)value));
                        if (op.Record != 0) { ImmEax(unchecked((int)value)); RecordCr0(); }
                        return true;
                    }
                    LoadEax(op.Rd);
                    // Common rotate-and-mask forms are plain shifts. Their
                    // shifted-out bits supply the zeros required by the mask.
                    if (op.SH != 0 && mask == (uint.MaxValue << op.SH))
                        Bytes(0xc1, 0xe0, op.SH); // shl eax,SH
                    else if (op.SH != 0 && mask == (uint.MaxValue >> (32 - op.SH)))
                        Bytes(0xc1, 0xe8, (byte)(32 - op.SH)); // shr eax,32-SH
                    else
                    {
                        if (op.SH != 0) Bytes(0xc1, 0xc0, op.SH);
                        if (mask != uint.MaxValue) Imm(0x25, unchecked((int)mask));
                    }
                    if (op.Index == Assembly.OpIndexes.ASM_RLWIMI)
                    {
                        LoadEdx(op.Ra);
                        Byte(0x81); Byte(0xe2); Dword(unchecked((int)~mask));
                        Byte(0x09); Byte(0xd0); // or eax,edx
                    }
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                }
                case Assembly.OpIndexes.ASM_EXTSB:
                case Assembly.OpIndexes.ASM_EXTSH:
                    // movsx eax,bpl needs REX (without it r/m 5 is CH).
                    bool forwarded = eaxSource == op.Rd;
                    if (!forwarded && IsCached(op.Rd) && op.Index == Assembly.OpIndexes.ASM_EXTSB) Byte(0x40);
                    Byte(0x0f); Byte(op.Index == Assembly.OpIndexes.ASM_EXTSB ? (byte)0xbe : (byte)0xbf);
                    if (forwarded) Byte(0xc0);             // movsx eax,al / ax
                    else if (IsCached(op.Rd)) Byte(0xc5);  // movsx eax,bpl / bp
                    else GprOperand(0, op.Rd); // movsx eax, [rcx + RS*4]
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                case Assembly.OpIndexes.ASM_MULLI:
                    // IMUL EAX, dword ptr [RCX+RA*4], sign-extended immediate.
                    bool shortMul = op.Displacement is >= -128 and <= 127;
                    Byte(shortMul ? (byte)0x6b : (byte)0x69);
                    if (eaxSource == op.Ra) Byte(0xc0); else GprSource(0, op.Ra);
                    if (shortMul) Byte((byte)op.Displacement); else Dword(op.Displacement);
                    StoreEax(op.Rd);
                    return true;
                case Assembly.OpIndexes.ASM_MULLW:
                    if (op.OE != 0) return false;
                    LoadEax(op.Ra); LoadEdx(op.Rb);
                    Byte(0x0f); Byte(0xaf); Byte(0xc2); // IMUL EAX, EDX
                    StoreEax(op.Rd);
                    if (op.Record != 0) RecordCr0();
                    return true;
                case Assembly.OpIndexes.ASM_NEG:
                    if (op.OE != 0) return false;
                    LoadEax(op.Ra); Byte(0xf7); Byte(0xd8); // NEG EAX
                    StoreEax(op.Rd);
                    if (op.Record != 0) RecordCr0();
                    return true;
                default:
                    return false;
            }
        }
    }
}
