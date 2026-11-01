using PX86;
using System;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // Post-build x86-64 length decoder used only on the finalized native block.
        // It does not participate in emission and therefore adds zero emitter/runtime hot-path overhead.
        internal static class X64InstructionDecoder
        {
            private const byte DecodeHasModRm = 0x01;
            private const byte DecodeImm8 = 0x02;
            private const byte DecodeImm16 = 0x04;
            private const byte DecodeImmOperand = 0x08;
            private const byte DecodeImm32 = 0x10;

            private static readonly byte[] PrefixKinds = BuildPrefixKinds();
            private static readonly byte[] OneByteKinds = BuildOneByteKinds();
            private static readonly byte[] Map0FKinds = BuildMap0FKinds();

            private static byte[] BuildPrefixKinds()
            {
                byte[] table = new byte[256];
                table[0xF0] = 1; table[0xF2] = 1; table[0xF3] = 1;
                table[0x2E] = 1; table[0x36] = 1; table[0x3E] = 1;
                table[0x26] = 1; table[0x64] = 1; table[0x65] = 1;
                table[0x66] = 2;
                table[0x67] = 3;
                return table;
            }

            private static byte[] BuildOneByteKinds()
            {
                byte[] table = new byte[256];
                for (int op = 0; op <= 0x3F; op++)
                    if ((op & 7) <= 3)
                        table[op] |= DecodeHasModRm;

                int[] modRm =
                {
                    0x62,0x63,0x69,0x6B,
                    0x80,0x81,0x82,0x83,0x84,0x85,0x86,0x87,
                    0x88,0x89,0x8A,0x8B,0x8C,0x8D,0x8E,0x8F,
                    0xC0,0xC1,0xC6,0xC7,0xD0,0xD1,0xD2,0xD3,
                    0xF6,0xF7,0xFE,0xFF
                };
                for (int i = 0; i < modRm.Length; i++) table[modRm[i]] |= DecodeHasModRm;

                int[] imm8 = { 0x04,0x0C,0x14,0x1C,0x24,0x2C,0x34,0x3C,0x6A,0xA8,0xCD,0xEB,0x6B,0x80,0x82,0x83,0xC0,0xC1,0xC6 };
                for (int i = 0; i < imm8.Length; i++) table[imm8[i]] |= DecodeImm8;
                int[] imm16 = { 0xC2,0xCA };
                for (int i = 0; i < imm16.Length; i++) table[imm16[i]] |= DecodeImm16;
                int[] immOperand = { 0x05,0x0D,0x15,0x1D,0x25,0x2D,0x35,0x3D,0x68,0x69,0x81,0xA9,0xC7 };
                for (int i = 0; i < immOperand.Length; i++) table[immOperand[i]] |= DecodeImmOperand;
                table[0xE8] |= DecodeImm32;
                table[0xE9] |= DecodeImm32;
                return table;
            }

            private static byte[] BuildMap0FKinds()
            {
                byte[] table = new byte[256];
                for (int op = 0; op < 256; op++) table[op] = DecodeHasModRm;
                for (int op = 0x80; op <= 0x8F; op++) table[op] = DecodeImm32;
                int[] noModRm = { 0x05,0x07,0x0B,0x31,0x32,0x34,0x35,0x77,0xA0,0xA1,0xA2,0xA8,0xA9 };
                for (int i = 0; i < noModRm.Length; i++) table[noModRm[i]] = 0;
                int[] imm8 = { 0x70,0x71,0x72,0x73,0xA4,0xAC,0xBA,0xC2,0xC4,0xC5,0xC6 };
                for (int i = 0; i < imm8.Length; i++) table[imm8[i]] |= DecodeImm8;
                return table;
            }

            internal static int CountInstructions(X64Emitter.NativeCodeBuffer code, int codeLength)
            {
                if (code == null || codeLength <= 0)
                    return 0;

                int count = 0;
                int offset = 0;
                while (offset < codeLength)
                {
                    int length = DecodeLength(code, offset, codeLength);
                    if (length <= 0 || length > 15 || offset + length > codeLength)
                        throw new InvalidOperationException($"Invalid x86-64 instruction at native block offset 0x{offset:X}.");
                    offset += length;
                    count++;
                }

                if (offset != codeLength)
                    throw new InvalidOperationException($"x86-64 decoder stopped at {offset} of {codeLength} bytes.");
                return count;
            }

            private static int DecodeLength(X64Emitter.NativeCodeBuffer code, int start, int end)
            {
                int p = start;
                bool operand16 = false;
                bool address32 = false;
                bool rexW = false;

                // Legacy prefixes + REX. The JIT currently emits legacy/SSE encodings only,
                // but the decoder also recognizes VEX/EVEX lengths so finished blocks cannot
                // silently desynchronize if those encodings are introduced later.
                for (;;)
                {
                    if (p >= end) return 0;
                    byte b = code[p];
                    byte prefixKind = PrefixKinds[b];
                    if (prefixKind != 0)
                    {
                        if (prefixKind == 2) operand16 = true;
                        else if (prefixKind == 3) address32 = true;
                        p++;
                        continue;
                    }
                    if ((b & 0xF0) == 0x40)
                    {
                        rexW |= (b & 0x08) != 0;
                        p++;
                        continue;
                    }
                    break;
                }

                if (p >= end) return 0;
                byte op = code[p++];

                // VEX2 / VEX3 / EVEX. Not currently emitted, but decode structurally.
                if (op == 0xC5)
                {
                    if (p + 1 >= end) return 0;
                    p++; // VEX2 payload
                    byte vexOp = code[p++];
                    return FinishMappedOpcode(code, start, p, end, 1, vexOp, operand16, address32, rexW);
                }
                if (op == 0xC4)
                {
                    if (p + 2 >= end) return 0;
                    byte map = (byte)(code[p] & 0x1F);
                    p += 2;
                    byte vexOp = code[p++];
                    return FinishMappedOpcode(code, start, p, end, map, vexOp, operand16, address32, rexW);
                }
                if (op == 0x62)
                {
                    if (p + 3 >= end) return 0;
                    byte map = (byte)(code[p] & 0x03);
                    p += 3;
                    byte evexOp = code[p++];
                    return FinishMappedOpcode(code, start, p, end, map, evexOp, operand16, address32, rexW);
                }

                if (op == 0x0F)
                {
                    if (p >= end) return 0;
                    byte op2 = code[p++];
                    if (op2 == 0x38 || op2 == 0x3A)
                    {
                        if (p >= end) return 0;
                        byte op3 = code[p++];
                        int map = op2 == 0x38 ? 2 : 3;
                        return FinishMappedOpcode(code, start, p, end, map, op3, operand16, address32, rexW);
                    }
                    return FinishMappedOpcode(code, start, p, end, 1, op2, operand16, address32, rexW);
                }

                byte oneByteKind = OneByteKinds[op];
                bool hasModRm = (oneByteKind & DecodeHasModRm) != 0;
                int imm = ImmediateBytes(oneByteKind, operand16);

                // Opcode-embedded register forms.
                if (op >= 0x50 && op <= 0x5F) hasModRm = false; // push/pop
                if (op >= 0x70 && op <= 0x7F) { hasModRm = false; imm = 1; } // short Jcc
                if (op >= 0xB0 && op <= 0xB7) { hasModRm = false; imm = 1; }
                if (op >= 0xB8 && op <= 0xBF) { hasModRm = false; imm = rexW ? 8 : (operand16 ? 2 : 4); }

                int modrmReg = -1;
                if (hasModRm)
                {
                    int modrmPos = p;
                    p = SkipModRm(code, p, end, address32);
                    if (p <= modrmPos) return 0;
                    modrmReg = (code[modrmPos] >> 3) & 7;

                    // Group immediates whose size depends on /reg.
                    if (op == 0xF6 && (modrmReg == 0 || modrmReg == 1)) imm = 1;
                    else if (op == 0xF7 && (modrmReg == 0 || modrmReg == 1)) imm = operand16 ? 2 : 4;
                }

                if (p + imm > end) return 0;
                p += imm;
                return p - start;
            }

            private static int FinishMappedOpcode(X64Emitter.NativeCodeBuffer code, int start, int p, int end, int map, byte op, bool operand16, bool address32, bool rexW)
            {
                byte mappedKind = map == 1 ? Map0FKinds[op] : DecodeHasModRm;
                if (map == 3)
                    mappedKind |= DecodeImm8;
                bool hasModRm = (mappedKind & DecodeHasModRm) != 0;
                int imm = ImmediateBytes(mappedKind, operand16);

                if (hasModRm)
                {
                    int old = p;
                    p = SkipModRm(code, p, end, address32);
                    if (p <= old) return 0;
                }
                if (p + imm > end) return 0;
                p += imm;
                return p - start;
            }

            private static int ImmediateBytes(byte kind, bool operand16)
            {
                if ((kind & DecodeImm8) != 0) return 1;
                if ((kind & DecodeImm16) != 0) return 2;
                if ((kind & DecodeImm32) != 0) return 4;
                if ((kind & DecodeImmOperand) != 0) return operand16 ? 2 : 4;
                return 0;
            }

            private static int SkipModRm(X64Emitter.NativeCodeBuffer code, int p, int end, bool address32)
            {
                if (p >= end) return 0;
                byte modrm = code[p++];
                int mod = modrm >> 6;
                int rm = modrm & 7;

                if (mod == 3)
                    return p;

                // In 64-bit mode, 67h switches to 32-bit addressing. Both use SIB for r/m=4.
                if (rm == 4)
                {
                    if (p >= end) return 0;
                    byte sib = code[p++];
                    int baseReg = sib & 7;
                    if (mod == 0 && baseReg == 5)
                    {
                        if (p + 4 > end) return 0;
                        p += 4;
                    }
                }
                else if (mod == 0 && rm == 5)
                {
                    if (p + 4 > end) return 0;
                    p += 4;
                }

                if (mod == 1)
                {
                    if (p + 1 > end) return 0;
                    p += 1;
                }
                else if (mod == 2)
                {
                    if (p + 4 > end) return 0;
                    p += 4;
                }
                return p;
            }
        }
    }
}
