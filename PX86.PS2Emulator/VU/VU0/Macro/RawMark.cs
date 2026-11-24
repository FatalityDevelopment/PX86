using OpIndexes = global::PX86.OpIndexes;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        // smartV2 carries VF in-range knowledge across pairs in its fast code; a run that
        // re-enters fast code checks RuntimeState.SmartVfMaybeRaw first. Every way the EE
        // writes a VF register therefore ORs in the registers the op may write: the JIT
        // after its macro gate (X86InstructionSet), the managed dispatch through this table.

        // The VF registers a COP2 macro op may write (a superset: every register field of
        // the word for the arithmetic/move forms), VF00 excluded.
        internal static uint MacroVfWriteMask(int macroIndex, uint word)
        {
            switch (macroIndex)
            {
                case OpIndexes.ASM_MACRO_BC2F: case OpIndexes.ASM_MACRO_BC2FL:
                case OpIndexes.ASM_MACRO_BC2T: case OpIndexes.ASM_MACRO_BC2TL:
                case OpIndexes.ASM_MACRO_CFC2: case OpIndexes.ASM_MACRO_CTC2:
                case OpIndexes.ASM_MACRO_QMFC2: case OpIndexes.ASM_MACRO_SQC2:
                case OpIndexes.ASM_MACRO_VCALLMS: case OpIndexes.ASM_MACRO_VCALLMSR:
                    return 0;
                case OpIndexes.ASM_MACRO_QMTC2:
                    return (1u << (int)((word >> 11) & 31u)) & ~1u;
                case OpIndexes.ASM_MACRO_LQC2:
                    return (1u << (int)((word >> 16) & 31u)) & ~1u;
            }
            // COP2 (opcode 0x12, CO=1) operation: exactly the VF it writes.
            if ((word >> 26) != 0x12u || (word & (1u << 25)) == 0)
                return ((1u << (int)((word >> 6) & 31u)) | (1u << (int)((word >> 11) & 31u)) |
                        (1u << (int)((word >> 16) & 31u))) & ~1u;
            uint fn = word & 63u;
            uint ft = (word >> 16) & 31u, fd = (word >> 6) & 31u;
            if (fn < 0x3Cu)
            {
                // Special1: 0x00-0x2F write FD (arithmetic, MAX/MINI, OPMSUB); the integer
                // ops (0x30-0x35) and VCALLMS* write no VF.
                return fn <= 0x2Fu ? (1u << (int)fd) & ~1u : 0u;
            }
            // Special2: index = (bits 6-10) << 2 | bits 0-1.
            uint i = (((word >> 6) & 31u) << 2) | (fn & 3u);
            bool writesFt = i is >= 16u and <= 23u   // VITOF*, VFTOI*
                || i == 29u                            // VABS
                || i == 48u || i == 49u                // VMOVE, VMR32
                || i == 52u || i == 54u                // VLQI, VLQD
                || i == 61u                            // VMFIR
                || i == 64u || i == 65u;               // VRNEXT, VRGET
            // Everything else writes ACC, a VI, Q, R, flags or memory -- no VF.
            return writesFt ? (1u << (int)ft) & ~1u : 0u;
        }

        // Every macro op but the four VF transfers and the BC2 branches may write a VU0 VI
        // (CTC2, the integer and flag forms, VCALLMS* starting a program).
        internal static bool MacroMayWriteVi(int macroIndex) => macroIndex is not
            (OpIndexes.ASM_MACRO_QMTC2 or OpIndexes.ASM_MACRO_QMFC2 or OpIndexes.ASM_MACRO_LQC2 or
             OpIndexes.ASM_MACRO_SQC2 or OpIndexes.ASM_MACRO_BC2F or OpIndexes.ASM_MACRO_BC2FL or
             OpIndexes.ASM_MACRO_BC2T or OpIndexes.ASM_MACRO_BC2TL);

        private delegate*<EE.EE, VU0, ref R5900.ICacheEntry, int>[] macroTableUnmarked;

        // Routes the managed macro dispatch (interpreter, JIT fallbacks) through MarkedMacro.
        private void MarkMacroTableWrites()
        {
            if (macroTableUnmarked != null)
                return;
            macroTableUnmarked = new delegate*<EE.EE, VU0, ref R5900.ICacheEntry, int>[MacroTable.Length];
            for (int i = 0; i < MacroTable.Length; i++)
            {
                macroTableUnmarked[i] = MacroTable[i];
                MacroTable[i] = &MarkedMacro;
            }
        }

        private static int MarkedMacro(EE.EE ee, VU0 vu0, ref R5900.ICacheEntry ic)
        {
            vu0.runState->SmartVfMaybeRaw |= MacroVfWriteMask(ic.MacroIndex, ic.u32);
            int result = vu0.macroTableUnmarked[ic.MacroIndex](ee, vu0, ref ic);
            // After the op: its own VU0 sync may have published a prediction.
            if (MacroMayWriteVi(ic.MacroIndex))
                vu0.runState->ParkRow = 0;
            return result;
        }
    }
}
