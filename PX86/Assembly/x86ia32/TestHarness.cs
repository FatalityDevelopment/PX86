namespace PX86
{
    public static unsafe partial class x86ia32
    {
        // The tool under tools/X86ia32Tests calls this without console hardware.
        public static int TestDecode(out string error)
        {
            (byte[] Bytes, bool Mode32, ushort Index, int Width, int Address, int Disp, int Imm)[] tests =
            [
                ([0xD9,0xE8], true, OpIndexes.ASM_FLD1, 32, 32, 0, 0),
                ([0xD8,0xC1], true, OpIndexes.ASM_FADD, 32, 32, 0, 0),
                ([0xDB,0x2D,0x00,0x10,0,0], true, OpIndexes.ASM_FLD, 32, 32, 4, 0),
                ([0xDF,0xE0], true, OpIndexes.ASM_FNSTSW, 32, 32, 0, 0),
                ([0x0F,0x77], true, OpIndexes.ASM_EMMS, 32, 32, 0, 0),
                ([0x0F,0xFC,0xC1], true, OpIndexes.ASM_PADDB, 32, 32, 0, 0),
                ([0x0F,0x71,0xF0,0x03], true, OpIndexes.ASM_PSLLW, 32, 32, 0, 1),
                ([0x0F,0x58,0xC0], true, OpIndexes.ASM_ADDPS, 32, 32, 0, 0),
                ([0xF3,0x0F,0x58,0xC0], true, OpIndexes.ASM_ADDSS, 32, 32, 0, 0),
                ([0xF3,0x0F,0x2A,0xC4], true, OpIndexes.ASM_CVTSI2SS, 32, 32, 0, 0),
                ([0x0F,0xAE,0x07], true, OpIndexes.ASM_FXSAVE, 32, 32, 0, 0),
                ([0x0F,0xAE,0x0F], true, OpIndexes.ASM_FXRSTOR, 32, 32, 0, 0),
                ([0x0F,0xAE,0xF8], true, OpIndexes.ASM_SFENCE, 32, 32, 0, 0),
                ([0x0F,0xF7,0xC1], true, OpIndexes.ASM_MASKMOVQ, 32, 32, 0, 0),
                ([0x62,0x03], true, OpIndexes.ASM_BOUND, 32, 32, 0, 0),
                ([0x63,0xC8], true, OpIndexes.ASM_ARPL, 16, 32, 0, 0),
                ([0xF0,0x0F,0xC7,0x0E], true, OpIndexes.ASM_CMPXCHG8B, 32, 32, 0, 0),
                ([0xC8,0x20,0,0x02], true, OpIndexes.ASM_ENTER, 32, 32, 0, 3),
                ([0x9A,0x12,0x34,0x08,0], false, OpIndexes.ASM_CALLF, 16, 16, 0, 2),
                ([0xFF,0x1B], true, OpIndexes.ASM_CALLF, 32, 32, 0, 0),
                ([0xFF,0x2B], true, OpIndexes.ASM_JMPF, 32, 32, 0, 0),
                ([0xCA,0x08,0], true, OpIndexes.ASM_RETF, 32, 32, 0, 2),
                ([0x0F,0xB4,0x03], true, OpIndexes.ASM_LFS, 32, 32, 0, 0),
                ([0xFB], true, OpIndexes.ASM_STI, 32, 32, 0, 0),
                ([0xCD,0x30], true, OpIndexes.ASM_INT, 32, 32, 0, 1),
                ([0xCC], true, OpIndexes.ASM_INT3, 32, 32, 0, 0),
                ([0xF1], true, OpIndexes.ASM_INT1, 32, 32, 0, 0),
                ([0xF1], false, OpIndexes.ASM_INT1, 16, 16, 0, 0),
                ([0xCE], true, OpIndexes.ASM_INTO, 32, 32, 0, 0),
                ([0x37], true, OpIndexes.ASM_AAA, 8, 32, 0, 0),
                ([0xD5,0x0A], true, OpIndexes.ASM_AAD, 8, 32, 0, 1),
                ([0xD5,0xFF], false, OpIndexes.ASM_AAD, 8, 16, 0, 1),
                ([0x66,0xD4,0x00], true, OpIndexes.ASM_AAM, 8, 32, 0, 1),
                ([0x3F], false, OpIndexes.ASM_AAS, 8, 16, 0, 0),
                ([0x27], true, OpIndexes.ASM_DAA, 8, 32, 0, 0),
                ([0x2F], true, OpIndexes.ASM_DAS, 8, 32, 0, 0),
                ([0xCF], true, OpIndexes.ASM_IRET, 32, 32, 0, 0),
                ([0x66,0xCF], true, OpIndexes.ASM_IRET, 16, 32, 0, 0),
                ([0x6E], true, OpIndexes.ASM_OUTS, 8, 32, 0, 0),
                ([0xF3,0x6F], true, OpIndexes.ASM_OUTS, 32, 32, 0, 0),
                ([0xF3,0x66,0x67,0x6F], true, OpIndexes.ASM_OUTS, 16, 16, 0, 0),
                ([0x6C], true, OpIndexes.ASM_INS, 8, 32, 0, 0),
                ([0xF3,0x6D], true, OpIndexes.ASM_INS, 32, 32, 0, 0),
                ([0x66,0x6D], true, OpIndexes.ASM_INS, 16, 32, 0, 0),
                ([0x60], true, OpIndexes.ASM_PUSHA, 32, 32, 0, 0),
                ([0x66,0x61], true, OpIndexes.ASM_POPA, 16, 32, 0, 0),
                ([0x0F,0xA3,0xCB], true, OpIndexes.ASM_BT, 32, 32, 0, 0),
                ([0x0F,0xAB,0x0B], true, OpIndexes.ASM_BTS, 32, 32, 0, 0),
                ([0x66,0x0F,0xBA,0xF3,0x0F], true, OpIndexes.ASM_BTR, 16, 32, 0, 1),
                ([0x0F,0xBA,0xFB,0x1F], true, OpIndexes.ASM_BTC, 32, 32, 0, 1),
                ([0x67,0xD7], true, OpIndexes.ASM_XLAT, 8, 16, 0, 0),
                ([0x0F,0xA1], true, OpIndexes.ASM_POPSEG, 32, 32, 0, 0),
                ([0x66,0x0F,0xA9], true, OpIndexes.ASM_POPSEG, 16, 32, 0, 0),
                ([0x0F,0xA0], true, OpIndexes.ASM_PUSHSEG, 32, 32, 0, 0),
                ([0x17], false, OpIndexes.ASM_POPSEG, 16, 16, 0, 0),
                ([0x1E], true, OpIndexes.ASM_PUSHSEG, 32, 32, 0, 0),
                ([0x0F,0x00,0xD8], true, OpIndexes.ASM_LTR, 32, 32, 0, 0),
                ([0x0F,0x00,0x1D,0x00,0x30,0x00,0x00], true, OpIndexes.ASM_LTR, 32, 32, 4, 0),
                ([0x0F,0x00,0xC8], true, OpIndexes.ASM_STR, 32, 32, 0, 0),
                ([0x0F,0x00,0xD0], true, OpIndexes.ASM_LLDT, 32, 32, 0, 0),
                ([0x0F,0x00,0xC0], true, OpIndexes.ASM_SLDT, 32, 32, 0, 0),
                ([0x0F,0x01,0x00], true, OpIndexes.ASM_SGDT, 32, 32, 0, 0),
                ([0x0F,0x01,0x08], true, OpIndexes.ASM_SIDT, 32, 32, 0, 0),
                ([0x0F,0x01,0xE0], true, OpIndexes.ASM_SMSW, 32, 32, 0, 0),
                ([0x0F,0x01,0xF0], true, OpIndexes.ASM_LMSW, 32, 32, 0, 0),
                ([0x0F,0x01,0x38], true, OpIndexes.ASM_INVLPG, 32, 32, 0, 0),
                ([0x0F,0x23,0xF8], true, OpIndexes.ASM_MOVDR, 32, 32, 0, 0),
                ([0x9C], true, OpIndexes.ASM_PUSHF, 32, 32, 0, 0),
                ([0x66,0x9D], true, OpIndexes.ASM_POPF, 16, 32, 0, 0),
                ([0xEA,0x00,0x01,0x08,0x00], false, OpIndexes.ASM_JMPF, 16, 16, 0, 2),
                ([0x2E,0x66,0x0F,0x01,0x16,0xC0,0xFF], false, OpIndexes.ASM_LGDT, 32, 16, 2, 0),
                ([0x0F,0x20,0xC0], false, OpIndexes.ASM_MOVCR, 16, 16, 0, 0),
                ([0x66,0xEF], false, OpIndexes.ASM_OUT, 32, 16, 0, 0),
                ([0xF3,0xA6], true, OpIndexes.ASM_CMPS, 8, 32, 0, 0),
                ([0xF2,0xA7], true, OpIndexes.ASM_CMPS, 32, 32, 0, 0),
                ([0xF3,0x66,0xA7], true, OpIndexes.ASM_CMPS, 16, 32, 0, 0),
                ([0xF2,0x67,0xAE], true, OpIndexes.ASM_SCAS, 8, 16, 0, 0),
                ([0xF3,0xAF], true, OpIndexes.ASM_SCAS, 32, 32, 0, 0),
                ([0xF2,0xAF], false, OpIndexes.ASM_SCAS, 16, 16, 0, 0),
                ([0xF3,0x90], true, OpIndexes.ASM_NOP, 32, 32, 0, 0),
                ([0xF3,0xC3], true, OpIndexes.ASM_RET, 32, 32, 0, 0),
                ([0xC9], true, OpIndexes.ASM_LEAVE, 32, 32, 0, 0),
                ([0xC9], false, OpIndexes.ASM_LEAVE, 16, 16, 0, 0),
                ([0x66,0xC9], true, OpIndexes.ASM_LEAVE, 16, 32, 0, 0),
                ([0x67,0xC9], true, OpIndexes.ASM_LEAVE, 32, 16, 0, 0),
                ([0x8F,0x44,0x24,0x08], true, OpIndexes.ASM_POP, 32, 32, 1, 0),
                ([0x66,0x50], true, OpIndexes.ASM_PUSH, 16, 32, 0, 0),
                ([0x9E], true, OpIndexes.ASM_SAHF, 32, 32, 0, 0),
                ([0x9F], true, OpIndexes.ASM_LAHF, 32, 32, 0, 0),
                ([0x0F,0xBC,0xC3], true, OpIndexes.ASM_BSF, 32, 32, 0, 0),
                ([0x0F,0xBD,0xC3], true, OpIndexes.ASM_BSR, 32, 32, 0, 0),
                ([0x0F,0xA4,0xC8,0x08], true, OpIndexes.ASM_SHLD, 32, 32, 0, 1),
                ([0x66,0x0F,0xAC,0xC8,0x08], true, OpIndexes.ASM_SHRD, 16, 32, 0, 1),
                ([0x0F,0xAD,0xC8], true, OpIndexes.ASM_SHRD, 32, 32, 0, 0),
                ([0xF0,0x0F,0xB1,0x08], true, OpIndexes.ASM_CMPXCHG, 32, 32, 0, 0),
                ([0xF0,0x0F,0xC0,0x20], true, OpIndexes.ASM_XADD, 8, 32, 0, 0),
                ([0x40], true, OpIndexes.ASM_INC, 32, 32, 0, 0),
                ([0x40], false, OpIndexes.ASM_INC, 16, 16, 0, 0),
                ([0x66,0xB8,0x34,0x12], true, OpIndexes.ASM_MOV, 16, 32, 0, 2),
                ([0x8B,0x44,0x8B,0xFC], true, OpIndexes.ASM_MOV, 32, 32, 1, 0),
                ([0x67,0x8B,0x06,0x34,0x12], true, OpIndexes.ASM_MOV, 32, 16, 2, 0),
                ([0x83,0xD8,0xFF], true, OpIndexes.ASM_SBB, 32, 32, 0, 1),
                ([0x0F,0xB6,0xC4], true, OpIndexes.ASM_MOVZX, 32, 32, 0, 0),
                ([0x0F,0x85,0x01,0x02,0x03,0x04], true, OpIndexes.ASM_JCC, 32, 32, 0, 4),
                ([0xF7,0xD0], true, OpIndexes.ASM_NOT, 32, 32, 0, 0),
                ([0xF7,0xC0,0x01,0x02,0x03,0x04], true, OpIndexes.ASM_TEST, 32, 32, 0, 4)
            ];
            Span<byte> encoded = stackalloc byte[15];
            foreach (var t in tests)
            {
                ICacheEntry op = default;
                fixed (byte* p = t.Bytes)
                {
                    int index = Fetch(p, t.Bytes.Length, t.Mode32, t.Mode32, ref op);
                    if (index != t.Index || FetchRegs(p, t.Bytes.Length, index, ref op) != t.Bytes.Length ||
                        op.Index != t.Index || op.Width != t.Width || op.AddressSize != t.Address ||
                        op.DisplacementSize != t.Disp || op.ImmediateSize != t.Imm ||
                        Assemble(op, t.Mode32, t.Mode32, encoded) != t.Bytes.Length ||
                        !encoded[..t.Bytes.Length].SequenceEqual(t.Bytes))
                    { error = "Decode/encode: " + Convert.ToHexString(t.Bytes); return -1; }
                }
            }
            byte[] invalidPop = [0x8F, 0xC8]; // /1 is not POP
            fixed (byte* p = invalidPop)
            {
                ICacheEntry op = default;
                if (Fetch(p, invalidPop.Length, true, true, ref op) != INVALID)
                { error = "Invalid POP group accepted."; return -1; }
            }
            byte[] shortInstruction = [0x8B, 0x44];
            ICacheEntry incomplete = default;
            fixed (byte* p = shortInstruction)
                if (Decode(p, shortInstruction.Length, true, true, ref incomplete) != Truncated)
                { error = "Truncated instruction accepted."; return -1; }
            byte* formBytes = stackalloc byte[8];
            formBytes[0] = 0x8B;
            for (int modrm = 0; modrm < 256; modrm++)
            {
                formBytes[1] = (byte)modrm;
                for (int i = 2; i < 8; i++) formBytes[i] = 0;
                int sibCount = (modrm & 7) == 4 && (modrm >> 6) != 3 ? 256 : 1;
                for (int sib = 0; sib < sibCount; sib++)
                {
                    formBytes[2] = (byte)sib;
                    ICacheEntry op = default;
                    int index = Fetch(formBytes, 8, true, true, ref op);
                    if (index != OpIndexes.ASM_MOV || FetchRegs(formBytes, 8, index, ref op) < 0 ||
                        op.Reg != ((modrm >> 3) & 7) || op.Rm != (modrm & 7) || op.Mod != (modrm >> 6) ||
                        (sibCount == 256 && (op.SIBBase != (sib & 7) || op.SIBIndex != ((sib >> 3) & 7) || op.SIBScale != (sib >> 6))))
                    { error = "ModRM/SIB extraction failed."; return -1; }
                }
            }
            byte[] adc = [0x11, 0xC8];
            fixed (byte* p = adc)
            {
                ICacheEntry op = default;
                if (Fetch(p, adc.Length, true, true, ref op) != 0 || FetchRegs(p, adc.Length, 0, ref op) != 2 || op.Index != OpIndexes.ASM_ADC)
                { error = "Zero-based ADC decode failed."; return -1; }
            }
            // Every declared encoding must be reachable via the static tables and
            // match the decoder/assembler in both default operand/address modes.
            Span<byte> probe = stackalloc byte[MaximumLength];
            for (int mode = 0; mode < 2; mode++)
            {
                bool mode32 = mode != 0;
                for (int index = 0; index < Instructions.Length; index++)
                {
                    AssemblyForm[] forms = Instructions[index].Syntaxes;
                    for (int encoding = 0; encoding < forms.Length; encoding++)
                    {
                        ref readonly AssemblyForm form = ref forms[encoding];
                        probe.Clear();
                        int prefix = form.MandatoryPrefix != 0 ? 1 : 0;
                        if (prefix != 0) probe[0] = form.MandatoryPrefix;
                        for (int i = 0; i < form.FixedLength; i++) probe[prefix + i] = (byte)(form.u32Value >> (i * 8));
                        // Pick a register ModR/M when allowed; memory-only forms use [BX+SI]/[EAX].
                        if ((form.Form & M) != 0 && form.ModConstraint != 1)
                            probe[prefix + form.FixedLength - 1] |= 0xC0;
                        ICacheEntry op = default;
                        fixed (byte* source = probe)
                        {
                            int result = Decode(source, MaximumLength, mode32, mode32, ref op);
                            if (result <= 0 || op.Index != index || op.Encoding != encoding ||
                                Assemble(op, mode32, mode32, encoded) != result ||
                                !encoded[..result].SequenceEqual(probe[..result]))
                            { error = "Encoding definition mismatch: " + form.Syntax; return -1; }
                        }
                    }
                }
            }
            error = string.Empty; return 0;
        }
    }
}
