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
        private void LoadEax(int r)
        {
            if ((uint)r < 32) Bytes(0x8b, 0x41, (byte)(r * 4));
            else { Bytes(0x8b, 0x81); Dword(r * 4); }
        }
        private void LoadEdx(int r)
        {
            if ((uint)r < 32) Bytes(0x8b, 0x51, (byte)(r * 4));
            else { Bytes(0x8b, 0x91); Dword(r * 4); }
        }
        private void StoreEax(int r)
        {
            if ((uint)r < 32) Bytes(0x89, 0x41, (byte)(r * 4));
            else { Bytes(0x89, 0x81); Dword(r * 4); }
        }
        private void ZeroEax() { Byte(0x31); Byte(0xc0); }
        private void Imm(byte opcode, int value) { Byte(opcode); Dword(value); }

        public void Finish() => Byte(0xc3);

        private void RecordCr0()
        {
            // CR0 = LT/GT/EQ from signed EAX and SO from XER. Neither source
            // is read from x86 condition flags after another arithmetic op.
            Byte(0x85); Byte(0xc0);                // test eax,eax
            if (SoAssumed)
            {
                Byte(0xba); Dword(4 << 28);        // mov edx,GT
                CmovCrBits(0x48, 0);               // cmovs edx,LT
                CmovCrBits(0x44, 16);              // cmovz edx,EQ
                Bytes(0x81, 0xA1); Dword(1200 * 4); Dword(0x0FFFFFFF);
                Bytes(0x09, 0x91); Dword(1200 * 4);
                return;
            }
            Byte(0xba); Dword(4);                  // mov edx,4 (GT)
            Byte(0x41); Byte(0xb9); Dword(8);      // mov r9d,8 (LT)
            Byte(0x41); Byte(0x0f); Byte(0x48); Byte(0xd1); // cmovs edx,r9d
            Byte(0x41); Byte(0xb9); Dword(2);      // mov r9d,2 (EQ)
            Byte(0x41); Byte(0x0f); Byte(0x44); Byte(0xd1); // cmovz edx,r9d
            // XER.SO is bit 31. Add it as the low bit of CR0 before
            // shifting the entire nibble; no separate mask is necessary.
            Byte(0x44); Byte(0x8b); Byte(0x89); Dword(160 * 4 + Gekko.XER * 4);
            Byte(0x41); Byte(0xc1); Byte(0xe9); Byte(31); // shr r9d,31
            Byte(0x44); Byte(0x09); Byte(0xca); // or edx,r9d
            Byte(0xc1); Byte(0xe2); Byte(28); // shl edx,28
            // Merge into CR with two native memory operations instead of
            // loading CR into a register, masking, ORing and storing it.
            Bytes(0x81, 0xA1); Dword(1200 * 4); Dword(0x0FFFFFFF);
            Bytes(0x09, 0x91); Dword(1200 * 4); // or [CR],edx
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
                        Bytes(0xc7, 0x81); Dword(op.Rd * 4); Dword(unchecked((int)value));
                    }
                    else if (op.Rd == op.Ra)
                    {
                        if (immediate != 0)
                        {
                            Bytes(0x81, 0x81); Dword(op.Rd * 4); Dword(immediate); // add [GPR],imm32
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
                        Bytes(0xc7, 0x81); Dword(op.Ra * 4); Dword(unchecked((int)value));
                    }
                    else if (op.Ra == op.Rd)
                    {
                        if (imm != 0)
                        {
                            Bytes(0x81, or ? (byte)0x89 : (byte)0xB1); Dword(op.Ra * 4); Dword(imm);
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
                    if (op.Ra == op.Rd)
                    {
                        // In-place AND: one native memory instruction and one
                        // result load for CR0, rather than load/AND/store.
                        Bytes(0x81, 0xA1); Dword(op.Ra * 4); Dword(immediate);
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
                    if (op.Record == 0 && (op.Rd == op.Ra ||
                        (op.Index == Assembly.OpIndexes.ASM_ADD && op.Rd == op.Rb) ||
                        (op.Index == Assembly.OpIndexes.ASM_SUBF && op.Rd == op.Rb)))
                    {
                        // In-place memory ALU: one GPR read plus one RMW,
                        // rather than load/ALU/store. SUBF is RB-RA, so the
                        // in-place case is valid only for RD==RB.
                        if (op.Index == Assembly.OpIndexes.ASM_ADD)
                        {
                            LoadEax(op.Rd == op.Ra ? op.Rb : op.Ra);
                            Bytes(0x01, 0x81); Dword(op.Rd * 4); // add [RD],eax
                        }
                        else if (op.Rd == op.Rb)
                        {
                            LoadEax(op.Ra);
                            Bytes(0x29, 0x81); Dword(op.Rd * 4); // sub [RD],eax
                        }
                        else
                        {
                            LoadEax(op.Rb);
                            Bytes(0x2B, 0x81); Dword(op.Ra * 4);
                            StoreEax(op.Rd);
                        }
                    }
                    else
                    {
                        LoadEax(op.Index == Assembly.OpIndexes.ASM_ADD ? op.Ra : op.Rb);
                        Bytes(op.Index == Assembly.OpIndexes.ASM_ADD ? (byte)0x03 : (byte)0x2b,
                            0x81); // add/sub eax,[rcx+source]
                        Dword((op.Index == Assembly.OpIndexes.ASM_ADD ? op.Rb : op.Ra) * 4);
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
                    if (op.Record == 0 && op.Index is
                        (Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_OR or Assembly.OpIndexes.ASM_XOR))
                    {
                        if (op.Rd == op.Rb)
                        {
                            if (op.Index == Assembly.OpIndexes.ASM_XOR)
                            {
                                Bytes(0xc7, 0x81); Dword(op.Ra * 4); Dword(0);
                            }
                            else if (op.Ra != op.Rd)
                            {
                                LoadEax(op.Rd);
                                StoreEax(op.Ra);
                            }
                            return true;
                        }
                        if (op.Ra == op.Rd || op.Ra == op.Rb)
                        {
                            LoadEax(op.Ra == op.Rd ? op.Rb : op.Rd);
                            Bytes(op.Index == Assembly.OpIndexes.ASM_AND ? (byte)0x21 :
                                  op.Index == Assembly.OpIndexes.ASM_OR ? (byte)0x09 : (byte)0x31,
                                  0x81);
                            Dword(op.Ra * 4);
                            return true;
                        }
                    }
                    LoadEax(op.Rd);
                    if (op.Index is Assembly.OpIndexes.ASM_ANDC or Assembly.OpIndexes.ASM_ORC)
                    {
                        LoadEdx(op.Rb);
                        Bytes(0xf7, 0xd2); // not edx: complemented source
                        Bytes(op.Index == Assembly.OpIndexes.ASM_ANDC ? (byte)0x21 : (byte)0x09,
                            0xd0); // and/or eax,edx
                    }
                    else
                    {
                        Bytes(op.Index is Assembly.OpIndexes.ASM_AND or Assembly.OpIndexes.ASM_NAND ? (byte)0x23 :
                              op.Index is Assembly.OpIndexes.ASM_OR or Assembly.OpIndexes.ASM_NOR ? (byte)0x0b : (byte)0x33,
                              0x81); // and/or/xor eax,[rcx+source]
                        Dword(op.Rb * 4);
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
                        Bytes(0xc7, 0x81); Dword(op.Ra * 4); Dword(unchecked((int)value));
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
                    Byte(0x0f); Byte(op.Index == Assembly.OpIndexes.ASM_EXTSB ? (byte)0xbe : (byte)0xbf);
                    Byte(0x81); Dword(op.Rd * 4); // movsx eax, [rcx + RS*4]
                    StoreEax(op.Ra);
                    if (op.Record != 0) RecordCr0();
                    return true;
                case Assembly.OpIndexes.ASM_MULLI:
                    // IMUL EAX, dword ptr [RCX+RA*4], sign-extended immediate.
                    Byte(0x69); Byte(0x81); Dword(op.Ra * 4); Dword(op.Displacement);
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
