using Assembly = PX86.x86ia32;
using Op = PX86.x86ia32.OpIndexes;

namespace PX86.XBOXEmulator.CPU
{
    internal sealed unsafe partial class X64Emitter
    {
        internal static bool CanEmit(in Assembly.ICacheEntry op, CPU cpu)
        {
            if (!cpu.FirmwareMode && op.Segment != 0) return false;
            if (op.Lock != 0 && (op.Memory == 0 || op.WritesMemory == 0 || op.Index is not
                (Op.ASM_CMPXCHG8B or Op.ASM_BTS or Op.ASM_BTR or Op.ASM_BTC or Op.ASM_ADC or Op.ASM_ADD or Op.ASM_AND or Op.ASM_CMPXCHG or Op.ASM_DEC or Op.ASM_INC or Op.ASM_NEG or Op.ASM_NOT or Op.ASM_OR or Op.ASM_SBB or Op.ASM_SUB or Op.ASM_XADD or Op.ASM_XCHG or Op.ASM_XOR))) return false;
            if (op.Repeat != 0 && op.Index is not (Op.ASM_INS or Op.ASM_OUTS or Op.ASM_CMPS or Op.ASM_LODS or Op.ASM_MOVS or Op.ASM_SCAS or Op.ASM_STOS) &&
                !(op.Repeat == 0xF3 && op.Index is (Op.ASM_NOP or Op.ASM_RET))) return false;
            if ((InstructionFlags[op.Index] & 1) != 0) return cpu.FirmwareMode;
            if (cpu.FirmwareMode && (op.Index is Op.ASM_CALL or Op.ASM_RET or Op.ASM_PUSH or Op.ASM_POP) && (!cpu.StackFlat32 || cpu.CSBase != 0)) return false;
            if (cpu.FirmwareMode && op.Index == Op.ASM_JMP && op.HasModRM != 0 && (cpu.CSBase != 0 || op.OperandSize != 32)) return false;
            // 16-bit effective addresses are supported in the flat 32-bit map;
            // segment overrides require actual descriptor/segment state.
            
            if ((op.Index is Op.ASM_CALL or Op.ASM_RET) && op.OperandSize != 32) return false;
            if (op.Index == Op.ASM_BSWAP && op.OperandSize != 32) return false;
            if (op.Index is Op.ASM_MOVSX or Op.ASM_MOVZX)
            {
                if ((op.Opcode & 1) != 0 && op.OperandSize == 16) return false;
            }
            return true;
        }
        // Compiler metadata: bit 0 requires firmware state; bit 1 terminates the block.
        private static readonly byte[] InstructionFlags =
        [
            0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0, 0, 2,
            0, 0, 0, 0, 0, 3, 0, 0, 3, 0, 0, 3, 2, 2, 3,
            0, 0, 0, 3, 3, 3, 3, 2, 2, 3, 0, 3, 3, 2, 3,
            0, 0, 0, 0, 0, 0, 0, 3, 0, 3, 3, 0, 3, 3, 0,
            0, 2, 0, 2, 0, 0, 0, 0, 0, 2, 0, 3, 0, 0, 0,
            0, 3, 3, 3, 0, 0, 2, 3, 0, 0, 0, 2, 0, 0, 0,
            2, 2, 2, 2, 0, 0, 0, 0, 0,
            3, 3, 3, 3, 3,
            0, 0, 0, 0, 0, 0,
            0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 2, 2,
            3, 3, 3, 3, 3, 3, 3, 0,
            2, 3,
        ];
        internal static bool FloatingPointOperation(int index) => (EmitterKinds[index] & KindFloatingPoint) != 0;
        internal static bool Terminal(in Assembly.ICacheEntry op) => op.Index switch
        {
            Op.ASM_CMPS or Op.ASM_LODS or Op.ASM_MOVS or Op.ASM_SCAS or Op.ASM_STOS => op.Repeat != 0,
            Op.ASM_POPA or Op.ASM_PUSHF or Op.ASM_PUSHSEG => false,
            _ => (InstructionFlags[op.Index] & 2) != 0
        };
        private static int MemoryWidth(in Assembly.ICacheEntry op) => op.Index is Op.ASM_MOVSX or Op.ASM_MOVZX
            ? ((op.Opcode & 1) == 0 ? 1 : 2) : op.Width / 8;
        private static bool Group(in Assembly.ICacheEntry op) => op.Extended == 0
            ? op.Opcode is 0x80 or 0x81 or 0x83 or 0xC0 or 0xC1 or 0xC6 or 0xC7 or 0xD0 or 0xD1 or 0xD2 or 0xD3 or 0xF6 or 0xF7 or 0xFE or 0xFF
            : op.Index == Op.ASM_SETCC;

        // Indexed compiler dispatch. Only the compiler invokes these delegates;
        // generated guest code never reads or dispatches through this table.
        private delegate void NativeEmitter(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired);
        private static readonly NativeEmitter[] Emitters =
        [
            Emitx86_Encoding, // ADC
            Emitx86_Encoding, // ADD
            Emitx86_Encoding, // AND
            Emitx86_Encoding, // BSF
            Emitx86_Encoding, // BSR
            Emitx86_BSWAP, // BSWAP
            Emitx86_CALL, // CALL
            Emitx86_Encoding, // CBW
            Emitx86_Encoding, // CLC
            Emitx86_Direction, // CLD
            Emitx86_CLI, // CLI
            Emitx86_Encoding, // CMC
            Emitx86_Encoding, // CMOVCC
            Emitx86_Encoding, // CMP
            Emitx86_CMPS, // CMPS
            Emitx86_Encoding, // CMPXCHG
            Emitx86_CPUID, // CPUID
            Emitx86_Encoding, // CWD
            Emitx86_Encoding, // DEC
            Emitx86_Encoding, // DIV
            Emitx86_HLT, // HLT
            Emitx86_Encoding, // IDIV
            Emitx86_Encoding, // IMUL
            Emitx86_IN, // IN
            Emitx86_Encoding, // INC
            Emitx86_Cache, // INVD
            Emitx86_INVLPG, // INVLPG
            Emitx86_JCC, // JCC
            Emitx86_JMP, // JMP
            Emitx86_JMPF, // JMPF
            Emitx86_Encoding, // LAHF
            Emitx86_LEA, // LEA
            Emitx86_LEAVE, // LEAVE
            Emitx86_LoadTable, // LGDT
            Emitx86_LoadTable, // LIDT
            Emitx86_LoadSelector, // LLDT
            Emitx86_LMSW, // LMSW
            Emitx86_LODS, // LODS
            Emitx86_LOOP, // LOOP
            Emitx86_LoadSelector, // LTR
            Emitx86_Encoding, // MOV
            Emitx86_MOVCR, // MOVCR
            Emitx86_MOVDR, // MOVDR
            Emitx86_LODS, // MOVS
            Emitx86_MOVSEG, // MOVSEG
            Emitx86_Encoding, // MOVSX
            Emitx86_Encoding, // MOVZX
            Emitx86_Encoding, // MUL
            Emitx86_Encoding, // NEG
            Emitx86_NOP, // NOP
            Emitx86_Encoding, // NOT
            Emitx86_Encoding, // OR
            Emitx86_OUT, // OUT
            Emitx86_POP, // POP
            Emitx86_POPF, // POPF
            Emitx86_POPSEG, // POPSEG
            Emitx86_PUSH, // PUSH
            Emitx86_PUSHF, // PUSHF
            Emitx86_PUSHSEG, // PUSHSEG
            Emitx86_Encoding, // RCL
            Emitx86_Encoding, // RCR
            Emitx86_MSR, // RDMSR
            Emitx86_RDTSC, // RDTSC
            Emitx86_RET, // RET
            Emitx86_Encoding, // ROL
            Emitx86_Encoding, // ROR
            Emitx86_Encoding, // SAHF
            Emitx86_Encoding, // SAR
            Emitx86_Encoding, // SBB
            Emitx86_CMPS, // SCAS
            Emitx86_Encoding, // SETCC
            Emitx86_StoreTable, // SGDT
            Emitx86_Encoding, // SHL
            Emitx86_Encoding, // SHLD
            Emitx86_Encoding, // SHR
            Emitx86_Encoding, // SHRD
            Emitx86_StoreTable, // SIDT
            Emitx86_StoreSelector, // SLDT
            Emitx86_StoreSelector, // SMSW
            Emitx86_Encoding, // STC
            Emitx86_Direction, // STD
            Emitx86_LODS, // STOS
            Emitx86_StoreSelector, // STR
            Emitx86_Encoding, // SUB
            Emitx86_Encoding, // TEST
            Emitx86_Cache, // WBINVD
            Emitx86_MSR, // WRMSR
            Emitx86_Encoding, // XADD
            Emitx86_Encoding, // XCHG
            Emitx86_Encoding, // XOR
            Emitx86_StringIO, Emitx86_StringIO, Emitx86_PUSHA, Emitx86_POPA, Emitx86_Bit, Emitx86_Bit, Emitx86_Bit, Emitx86_Bit, Emitx86_XLAT,
            Emitx86_STI, Emitx86_IRET, Emitx86_INT, Emitx86_INT, Emitx86_INT,
            Emitx86_AAA, Emitx86_AAD, Emitx86_AAM, Emitx86_AAA, Emitx86_DAA, Emitx86_DAA,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint, Emitx86_FloatingPoint,
            Emitx86_FloatingPoint, Emitx86_BOUND, Emitx86_ARPL, Emitx86_CMPXCHG8B, Emitx86_UD2, Emitx86_CLTS,
            Emitx86_FarLoad, Emitx86_FarLoad, Emitx86_FarLoad, Emitx86_FarLoad, Emitx86_FarLoad, Emitx86_CALLF, Emitx86_RETF, Emitx86_FloatingPoint,
            Emitx86_ENTER,
            Emitx86_INT1,
        ];
        private const byte KindFloatingPoint = 1, KindEncoding = 2, KindTransparent = 4, KindLEA = 8, KindNOP = 16;
        private static readonly byte[] EmitterKinds = ClassifyEmitters();
        private static byte[] ClassifyEmitters()
        {
            var kinds = new byte[Emitters.Length];
            for (int index = 0; index < kinds.Length; index++)
            {
                NativeEmitter emitter = Emitters[index];
                if (emitter == (NativeEmitter)Emitx86_FloatingPoint)
                    kinds[index] = (byte)(KindFloatingPoint | (index is Op.ASM_FXSAVE or Op.ASM_FXRSTOR ? 0 : KindTransparent));
                else if (emitter == (NativeEmitter)Emitx86_Encoding) kinds[index] = KindEncoding | KindTransparent;
                else if (emitter == (NativeEmitter)Emitx86_LEA) kinds[index] = KindLEA | KindTransparent;
                else if (emitter == (NativeEmitter)Emitx86_NOP) kinds[index] = KindNOP | KindTransparent;
                else if (emitter == (NativeEmitter)Emitx86_PUSH || emitter == (NativeEmitter)Emitx86_POP ||
                    emitter == (NativeEmitter)Emitx86_BSWAP || emitter == (NativeEmitter)Emitx86_CALL ||
                    emitter == (NativeEmitter)Emitx86_RET || emitter == (NativeEmitter)Emitx86_JMP ||
                    emitter == (NativeEmitter)Emitx86_LEAVE) kinds[index] = KindTransparent;
            }
            return kinds;
        }
        internal void Instruction(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            currentPC = pc; currentNext = cpu!.NextPC(pc, op.Length);
            if (!emittingSlow) CallIdleBoundary(pc);
            FlagsBefore(op);
            instructionStart = Position;
            keepR10 = false;
            trackedPC = trackPC; tracked = PendingTrack;
            Emitters[op.Index](this, op, pc, retired);
            FlagsAfter(op);
        }
        // The six decimal-adjust opcodes are valid IA-32, but #UD in long mode.
        // Emit their arithmetic inline; never execute the original opcode on x64.
        private static void Emitx86_AAD(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.Mov(10, 0); x.ShiftI(10, 5, 8); x.GroupI(4, 10, 0xFF);
            // IMUL R10D,R10D,imm32 (base is unsigned, including 0 and 128..255).
            x.Emit(0x45, 0x69, 0xD2); x.U32(op.Immediate);
            x.RR(0x00, 10, 0, 8); // ADD AL,R10B
            x.Emit(0xB4, 0x00, 0x84, 0xC0); // MOV AH,0; TEST AL,AL (SF/ZF/PF)
        }
        private static void Emitx86_AAM(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Immediate == 0)
            {
                // #DE before any register/flag changes; use the existing guest fault path.
                x.SaveFlags(); x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.DivideFault); return;
            }
            x.Emit(0xB4, 0x00); // AH=0: dividend is the original unsigned AL
            x.MovI(10, op.Immediate, 8);
            x.Emit(0x41, 0xF6, 0xF2); // DIV R10B; AL=quotient, AH=remainder, cannot overflow
            x.Emit(0x86, 0xE0, 0x84, 0xC0); // XCHG AL,AH; TEST AL,AL
        }
        private static void Emitx86_AAA(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            bool subtract = op.Index == Op.ASM_AAS;
            x.SaveFlags(); x.Mov(10, 0); x.GroupI(4, 10, 0xF); x.GroupI(7, 10, 9);
            int digit = x.Jcc(7); // unsigned low nibble > 9
            x.Emit(0x41, 0xF7, 0xC3); x.U32(0x1000); // TEST R11D, saved AF
            int noAdjust = x.Jcc(4);
            x.Patch(digit, x.Position);
            x.Emit(0x66, subtract ? (byte)0x2D : (byte)0x05, 0x06, 0x01); // AX +/- 0x106
            x.GroupI(1, 11, 0x1100); int done = x.Jump(); // CF=AF=1
            x.Patch(noAdjust, x.Position); x.GroupI(4, 11, ~0x1100u);
            x.Patch(done, x.Position); x.Emit(0x24, 0x0F); // AL &= 0xF; AH unchanged by mask
            x.RestoreFlags(); // undefined SF/ZF/PF/OF retain their prior values
        }
        private static void Emitx86_DAA(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            bool subtract = op.Index == Op.ASM_DAS;
            x.SaveFlags(); x.RR(0xB6, 9, 0, 32, true); // MOVZX R9D,AL (original AL)
            x.Mov(10, 9); x.GroupI(4, 10, 0xF); x.GroupI(7, 10, 9);
            int digit = x.Jcc(7);
            x.Emit(0x41, 0xF7, 0xC3); x.U32(0x1000); int noLow = x.Jcc(4);
            x.Patch(digit, x.Position);
            x.Emit(subtract ? (byte)0x2C : (byte)0x04, 0x06);
            x.GroupI(1, 11, 0x1000); int lowDone = x.Jump();
            x.Patch(noLow, x.Position); x.GroupI(4, 11, ~0x1000u);
            x.Patch(lowDone, x.Position);
            x.GroupI(7, 9, 0x99); int high = x.Jcc(7);
            x.Emit(0x41, 0xF7, 0xC3); x.U32(0x100); int noHigh = x.Jcc(4);
            x.Patch(high, x.Position);
            x.Emit(subtract ? (byte)0x2C : (byte)0x04, 0x60);
            x.GroupI(1, 11, 0x100); int highDone = x.Jump();
            x.Patch(noHigh, x.Position); x.GroupI(4, 11, ~0x100u);
            if (subtract)
            {
                // DAS can borrow during the low correction even when old AL <= 99h.
                x.Emit(0x41, 0xF7, 0xC3); x.U32(0x1000); int noBorrow = x.Jcc(4);
                x.GroupI(7, 9, 6); int noUnderflow = x.Jcc(3);
                x.GroupI(1, 11, 0x100);
                x.Patch(noBorrow, x.Position); x.Patch(noUnderflow, x.Position);
            }
            x.Patch(highDone, x.Position);
            x.Mov(9, 11); x.Emit(0x84, 0xC0); x.SaveFlags(); // result SF/ZF/PF
            x.GroupI(4, 9, 0x1100); x.GroupI(4, 11, 0xC600);
            x.RR(0x09, 9, 11); x.RestoreFlags(); // merge decimal AF/CF, OF undefined
        }
        private static void Emitx86_StringIO(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = width / 8, count = retired + 1;
            bool input = op.Index == Op.ASM_INS;
            int empty = -1;
            if (op.Repeat != 0)
            {
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); empty = x.Jcc(4); x.RestoreFlags();
            }
            Assembly.ICacheEntry access = op;
            if (input)
            {
                // Validate the complete destination before consuming port data.
                access.Segment = 0x26; access.WritesMemory = 1;
                if (op.AddressSize == 16) x.Emit(0x44, 0x0F, 0xB7, 0xCF); else x.Mov(9, 7);
                x.CheckData(access, pc, size, retired);
                x.SaveFlags(); x.StateMem(0x8B, 10, 676); x.GroupI(7, 10, 1); int ready = x.Jcc(4);
                x.Mov(10, 2); x.GroupI(4, 10, 0xFFFF); x.StateMem(0x89, 10, 92); x.StateI(664, (uint)width);
                x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.PortRead);
                x.Patch(ready, x.Position);
                x.StateI(676, 0); x.StateMem(0x8B, 10, 88); x.RestoreFlags();
                x.MemoryOp(width == 8 ? (byte)0x88 : (byte)0x89, 10, width, false);
            }
            else
            {
                // A successful port write resumes at this instruction to commit
                // SI/CX, rather than repeating a side-effectful bus transaction.
                x.SaveFlags(); x.StateMem(0x8B, 10, 676); x.GroupI(7, 10, 2); int ready = x.Jcc(4);
                x.RestoreFlags(); access.WritesMemory = 0;
                if (op.AddressSize == 16) x.Emit(0x44, 0x0F, 0xB7, 0xCE); else x.Mov(9, 6);
                x.CheckData(access, pc, size, retired);
                x.MemoryOp(width == 8 ? (byte)0x8A : (byte)0x8B, 10, width, false);
                x.StateMem(0x89, 10, 88);
                x.SaveFlags(); x.Mov(10, 2); x.GroupI(4, 10, 0xFFFF); x.StateMem(0x89, 10, 92); x.StateI(664, (uint)width);
                x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.PortWriteResume);
                x.Patch(ready, x.Position); x.StateI(676, 0); x.RestoreFlags();
            }
            x.AdvanceStringIndices(op.AddressSize, size, !input, input);
            if (op.Repeat != 0)
            {
                x.Prefix(op.AddressSize); x.Emit(0x8D, 0x49, 0xFF);
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); int done = x.Jcc(4); x.RestoreFlags();
                if (input) x.CheckCodeWrite(size, pc, count, repeat: true);
                x.Finish(pc, count, repeat: true);
                x.Patch(done, x.Position); x.RestoreFlags();
            }
            if (input) x.CheckCodeWrite(size, next, count);
            x.Finish(next, count);
            if (empty >= 0) { x.Patch(empty, x.Position); x.RestoreFlags(); x.Finish(next, count); }
        }

        private static void Emitx86_PUSHA(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int size = op.OperandSize / 8;
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            // Resolve all stack bytes before storing anything. Stack address size
            // is SS.B, independent of the instruction's address-size prefix.
            bool split = x.splitBlock; x.splitBlock = false;
            for (int reg = 0; reg < 8; reg++)
            {
                x.StackAddress((reg + 1) * size);
                if (!x.cpu!.Stack32) x.Emit(0x45, 0x0F, 0xB7, 0xC9);
                x.SegmentAddress(ss, pc, size, retired); x.StateMem(0x89, 9, 336);
                for (int b = 0; b < size; b++)
                {
                    x.StateMem(0x8B, 9, 336);
                    if (b != 0) { x.Emit(0x45, 0x8D, 0x49, (byte)b); }
                    x.CheckMemory(pc, 1, retired, write: true);
                    x.StateMem(0x89, 9, 208 + (reg * size + b) * 4);
                }
            }
            x.SaveFlags(); x.StateMem(0x8B, 13, 48, true);
            for (int reg = 0; reg < 8; reg++)
            {
                x.Mov(10, Map(reg, 32)); // original ESP remains resident until all stores commit
                for (int b = 0; b < size; b++)
                {
                    x.StateMem(0x8B, 9, 208 + (reg * size + b) * 4);
                    x.MemoryOp(0x88, 10, 8, false);
                    if (b + 1 < size) x.ShiftI(10, 5, 8);
                }
            }
            x.AdvanceSystemStack(-size * 8); x.StateI(68, (uint)(size * 8));
            x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.StackWrite);
            x.splitBlock = split;
        }

        private static void Emitx86_POPA(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int size = op.OperandSize / 8;
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            bool split = x.splitBlock; x.splitBlock = false;
            for (int reg = 7; reg >= 0; reg--)
            {
                if (reg == 4) continue; // ESP slot is skipped, not read or restored.
                x.StackAddress(-(7 - reg) * size);
                if (!x.cpu!.Stack32) x.Emit(0x45, 0x0F, 0xB7, 0xC9);
                x.SegmentAddress(ss, pc, size, retired); x.StateMem(0x89, 9, 336);
                for (int b = 0; b < size; b++)
                {
                    x.StateMem(0x8B, 9, 336);
                    if (b != 0) x.Emit(0x45, 0x8D, 0x49, (byte)b);
                    x.CheckMemory(pc, 1, retired); x.MemoryOp(0x8A, 10, 8, false);
                    x.StateMem(0x88, 10, 176 + reg * 4 + b);
                }
            }
            for (int reg = 0; reg < 8; reg++)
            {
                if (reg == 4) continue;
                x.StateMem(0x8B, 10, 176 + reg * 4); x.Mov(Map(reg, op.OperandSize), 10, op.OperandSize);
            }
            x.AdvanceSystemStack(size * 8); x.splitBlock = split;

        }

        private static void Emitx86_Bit(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.Width, size = width / 8;
            if (op.Memory == 0)
            {
                int reg = op.ImmediateSize != 0 ? op.Reg : Map(op.Reg, width);
                x.RR(op.Opcode, reg, Map(op.Rm, width), width, true);
                x.Imm(op.Immediate, op.ImmediateSize); return;
            }
            x.EffectiveAddress(op);
            if (op.ImmediateSize == 0)
            {
                // A register bit offset can address another word/dword, including
                // negative offsets. Resolve that address before the host bit op.
                x.SaveFlags();
                if (width == 16) x.RR(0xBF, 10, Map(op.Reg, 16), 32, true); else x.Mov(10, Map(op.Reg, 32));
                x.Mov(15, 10); x.ShiftI(15, 7, width == 16 ? (byte)4 : (byte)5);
                x.Rex(false, 9, 15, 9); x.Emit(0x8D, 0x0C, (byte)((size == 2 ? 0x40 : 0x80) | 0x39));
                if (op.AddressSize == 16) x.Emit(0x45, 0x0F, 0xB7, 0xC9);
                x.GroupI(4, 10, (uint)(width - 1)); x.RestoreFlags();
                x.CheckData(op, pc, size, retired, preserve: true);
                x.MemoryOp(op.Opcode, 10, width, true, locked: op.Lock != 0);
            }
            else
            {
                x.CheckData(op, pc, size, retired);
                x.MemoryOp(0xBA, op.Reg, width, true, locked: op.Lock != 0);
                x.Emit((byte)(op.Immediate & (uint)(width - 1)));
            }
            if (op.WritesMemory != 0) x.CheckCodeWrite(size, x.cpu!.NextPC(pc, op.Length), retired + 1);
        }

        private static void Emitx86_XLAT(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.Emit(0x44, 0x0F, 0xB6, 0xC8); // MOVZX R9D,AL
            x.Rex(false, 9, 9, 3); x.Emit(0x8D, 0x0C, 0x0B); // LEA R9D,[EBX+R9D]
            if (op.AddressSize == 16) x.Emit(0x45, 0x0F, 0xB7, 0xC9);
            x.CheckData(op, pc, 1, retired); x.MemoryOp(0x8A, 0, 8, false);
        }

        // Compiler-only flag: no runtime branch or state field is emitted for this choice.
        internal bool InlineConditionalFallthrough;

        private static void Emitx86_LOOP(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int count = retired + 1;
            byte opcode = op.Opcode;
            // LOOP/JCXZ preserve arithmetic flags. Address size selects CX/ECX.
            if (opcode != 0xE3)
            {
                x.Prefix(op.AddressSize); x.Emit(0x8D, 0x49, 0xFF); // LEA ECX,[RCX-1], or CX
            }
            int condition = opcode == 0xE0 ? x.Jcc(4) : opcode == 0xE1 ? x.Jcc(5) : -1;
            x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); int branch = x.Jcc(opcode == 0xE3 ? 4 : 5);
            x.RestoreFlags();
            if (x.InlineConditionalFallthrough)
            {
                // On fallthrough the original arithmetic flags are already restored.
                int fallthrough = x.Jump();
                x.Patch(branch, x.Position); x.RestoreFlags();
                x.Finish(x.cpu.BranchPC(pc, op), count);
                x.Patch(fallthrough, x.Position);
                if (condition >= 0) x.Patch(condition, x.Position);
                return;
            }
            if (condition >= 0) x.Patch(condition, x.Position);
            x.Finish(next, count);
            x.Patch(branch, x.Position); x.RestoreFlags(); x.Finish(x.cpu.BranchPC(pc, op), count); return;
        }

        // Emitter only: guest DF is read by string instructions, never by the
        // compiler. LEA preserves the index-width semantics and the saved
        // arithmetic flags; host DF remains clear for managed/native calls.
        private void AdvanceStringIndices(int addressSize, int size, bool source, bool destination)
        {
            SaveFlags();
            TestState(408, 0x400);
            int backward = Jcc(5);
            if (source) { Prefix(addressSize); Emit(0x8D, 0x76, (byte)size); }
            if (destination) { Prefix(addressSize); Emit(0x8D, 0x7F, (byte)size); }
            int done = Jump();
            Patch(backward, Position);
            if (source) { Prefix(addressSize); Emit(0x8D, 0x76, unchecked((byte)-size)); }
            if (destination) { Prefix(addressSize); Emit(0x8D, 0x7F, unchecked((byte)-size)); }
            Patch(done, Position);
            RestoreFlags();
        }

        private static void Emitx86_CMPS(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = MemoryWidth(op), count = retired + 1;
            // One restartable element per native dispatch, exactly like MOVS.
            // CX/ECX selects the count, SI/ESI and DI/EDI select the offsets.
            int compareEmpty = -1;
            if (op.Repeat != 0)
            {
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); compareEmpty = x.Jcc(4); x.RestoreFlags();
            }
            Assembly.ICacheEntry compare = op;
            compare.WritesMemory = 0;
            if (op.Index == Op.ASM_CMPS)
            {
                if (op.AddressSize == 16) x.Emit(0x44, 0x0F, 0xB7, 0xCE); else x.Mov(9, 6);
                x.CheckData(compare, pc, size, retired);
                x.MemoryOp(width == 8 ? (byte)0x8A : (byte)0x8B, 10, width, false);
            }
            if (op.AddressSize == 16) x.Emit(0x44, 0x0F, 0xB7, 0xCF); else x.Mov(9, 7);
            compare.Segment = 0x26;
            x.CheckData(compare, pc, size, retired, preserve: op.Index == Op.ASM_CMPS);
            // CMP source,destination, or accumulator,destination. No store.
            x.MemoryOp(width == 8 ? (byte)0x3A : (byte)0x3B, op.Index == Op.ASM_CMPS ? 10 : 0, width, false);
            x.AdvanceStringIndices(op.AddressSize, size, op.Index == Op.ASM_CMPS, true);
            if (op.Repeat != 0)
            {
                x.Prefix(op.AddressSize); x.Emit(0x8D, 0x49, 0xFF);
                // REPE stops on inequality; REPNE stops on equality.
                int compareStop = x.Jcc(op.Repeat == 0xF3 ? 5 : 4);
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); int compareDone = x.Jcc(4); x.RestoreFlags();
                x.Finish(pc, count, repeat: true);
                x.Patch(compareDone, x.Position); x.RestoreFlags();
                x.Patch(compareStop, x.Position);
            }
            if (op.Repeat != 0) x.Finish(next, count);
            if (compareEmpty >= 0) { x.Patch(compareEmpty, x.Position); x.RestoreFlags(); x.Finish(next, count); }
            return;
        }

        private static void Emitx86_LODS(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = MemoryWidth(op), count = retired + 1;
            int empty = -1;
            if (op.Repeat != 0)
            {
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); empty = x.Jcc(4); x.RestoreFlags();
                if (retired == 0 && op.Index is Op.ASM_MOVS or Op.ASM_STOS && op.AddressSize == 32 && size is 1 or 2 or 4 &&
                    x.FastString(op, size))
                    x.RepeatBulk(op.Index == Op.ASM_MOVS, size);
            }
            Assembly.ICacheEntry access = op;
            // String source uses DS (or override), destination is always ES.
            // Source loads can also address an actual device aperture.
            access.WritesMemory = 0;
            if (op.Index != Op.ASM_STOS)
            {
                if (op.AddressSize == 16) { x.Emit(0x44, 0x0F, 0xB7, 0xCE); } else x.Mov(9, 6);
                x.CheckData(access, pc, size, retired, stringReadRegister: op.Index == Op.ASM_LODS ? 0 : 10);
            }
            if (op.Index != Op.ASM_LODS)
            {
                if (op.AddressSize == 16) { x.Emit(0x44, 0x0F, 0xB7, 0xCF); } else x.Mov(9, 7);
                access.Segment = 0x26; access.WritesMemory = 1;
                x.CheckData(access, pc, size, retired, preserve: op.Index == Op.ASM_MOVS);
                x.MemoryOp(width == 8 ? (byte)0x88 : (byte)0x89, op.Index == Op.ASM_STOS ? 0 : 10, width, false);
            }
            x.AdvanceStringIndices(op.AddressSize, size, op.Index != Op.ASM_STOS, op.Index != Op.ASM_LODS);
            if (op.Repeat != 0)
            {
                x.Prefix(op.AddressSize); x.Emit(0x8D, 0x49, 0xFF);
                x.SaveFlags(); x.RR(0x85, 1, 1, op.AddressSize); int done = x.Jcc(4); x.RestoreFlags();
                if (op.Index != Op.ASM_LODS) x.CheckCodeWrite(size, pc, count, repeat: true);
                x.Finish(pc, count, repeat: true);
                x.Patch(done, x.Position); x.RestoreFlags();
            }
            if (op.Index != Op.ASM_LODS) x.CheckCodeWrite(size, next, count);
            if (op.Repeat != 0) x.Finish(next, count);
            if (empty >= 0) { x.Patch(empty, x.Position); x.RestoreFlags(); x.Finish(next, count); }
            return;
        }

        private static void Emitx86_JCC(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int count = retired + 1;
            byte opcode = op.Opcode;
            if (x.InlineConditionalFallthrough)
            {
                int fallthrough = x.GuestJcc((opcode & 15) ^ 1);
                x.Finish(x.cpu.BranchPC(pc, op), count);
                x.Patch(fallthrough, x.Position);
                return;
            }
            int taken = x.GuestJcc(opcode & 15);
            x.Finish(next, count);
            x.Patch(taken, x.Position); x.Finish(x.cpu.BranchPC(pc, op), count);
            return;
        }

        private static void Emitx86_JMP(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int count = retired + 1;
            if (op.HasModRM == 0) { x.Finish(x.cpu.BranchPC(pc, op), count); return; }
            if (op.OperandSize == 32 && (op.Memory == 0 || x.FastData(op, 4)))
            {
                if (op.Memory != 0)
                {
                    if (!x.GroupMember(0)) { x.FastAddress(op); x.OperandLookup(0, 4, false); }
                    x.MemoryOp(0x8B, 10, 32, false);
                    x.FastJoin(op, pc, retired);
                }
                else x.Mov(10, Map(op.Rm, 32));
                x.FinishDynamic(count, targetInR10: true);
                return;
            }
            x.FlagsToHost();
            {
                x.LoadOperand(op, pc, retired);
                if (op.OperandSize == 16) { x.SaveFlags(); x.GroupI(4, 10, 0xFFFF); x.RestoreFlags(); }
                x.StateMem(0x89, 10, 76); x.FinishDynamic(count);
            }
            return;
        }

        private static void Emitx86_CALL(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int count = retired + 1;
            uint target = op.HasModRM == 0 ? x.cpu.BranchPC(pc, op) : 0;
            if (x.FastEnabled(4) && (op.HasModRM == 0 || op.Memory == 0 || x.FastData(op, 4)))
            {
                // The indirect target is read before the return address is stored.
                if (op.HasModRM != 0)
                {
                    if (op.Memory != 0)
                    {
                        if (!x.GroupMember(0)) { x.FastAddress(op); x.OperandLookup(0, 4, false); }
                        x.MemoryOp(0x8B, 10, 32, false); x.pinned = false;
                    }
                    else x.Mov(10, Map(op.Rm, 32));
                }
                x.keepR10 = op.HasModRM != 0;
                x.StackLookup(1, 4, 4, true);
                x.MemoryOp(0xC7, 0, 32, false); x.U32(next); x.AdvanceStack(-4);
                x.FastJoin(op, pc, retired);
                if (op.HasModRM == 0) x.Finish(target, count, pushReturn: next);
                else x.FinishDynamic(count, pushReturn: next, targetInR10: true);
                return;
            }
            x.FlagsToHost();
            if (op.HasModRM != 0) { x.LoadOperand(op, pc, retired); x.StateMem(0x89, 10, 76); }
            x.StackAddress(4); x.CheckMemory(pc, 4, retired, write: true);
            x.MemoryOp(0xC7, 0, 32, false); x.U32(next); x.AdvanceStack(-4);
            if (op.HasModRM == 0)
            {
                x.CheckCodeWrite(4, target, count); x.Finish(target, count, pushReturn: next);
            }
            else
            {
                x.CheckCodeWrite(4, next, count, true); x.FinishDynamic(count, pushReturn: next);
            }
        }

        private static void Emitx86_RET(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int count = retired + 1;
            if (x.FastEnabled(4))
            {
                x.StackLookup(0, 0, 4, false); x.MemoryOp(0x8B, 15, 32, false);
                x.FastJoin(op, pc, retired);
                x.AdvanceStack(4 + (int)op.Immediate); x.FinishReturn(count, 4 + (int)op.Immediate); return;
            }
            x.FlagsToHost();
            x.StackAddress(0); x.CheckMemory(pc, 4, retired); x.MemoryOp(0x8B, 15, 32, false);
            x.AdvanceStack(4 + (int)op.Immediate); x.FinishReturn(count, 4 + (int)op.Immediate); return;
        }

        private static void Emitx86_PUSH(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = MemoryWidth(op), count = retired + 1;
            byte opcode = op.Opcode;
            bool fast = x.FastEnabled(size) && (op.HasModRM == 0 || op.Memory == 0 || x.FastData(op, size));
            if (!fast) x.FlagsToHost();
            if (fast && op.Memory != 0)
            {
                // Read the operand before the stack slot is written.
                if (!x.GroupMember(0)) { x.FastAddress(op); x.OperandLookup(0, size, false); }
                x.MemoryOp(0x8B, 10, width, false); x.pinned = false;
            }
            else if (op.HasModRM != 0) x.LoadOperand(op, pc, retired);
            else if (fast)
            {
                x.StackLookup(1, size, size, true);
                if (opcode is >= 0x50 and <= 0x57) x.MemoryOp(0x89, Map(opcode & 7, width), width, false);
                else { x.MemoryOp(0xC7, 0, width, false); x.Imm(opcode == 0x6A ? unchecked((uint)(int)(sbyte)op.Immediate) : op.Immediate, size); }
                x.AdvanceStack(-size); x.FastJoin(op, pc, retired); return;
            }
            else if (opcode is >= 0x50 and <= 0x57) x.Mov(10, Map(opcode & 7, width), width);
            else x.MovI(10, opcode == 0x6A ? unchecked((uint)(int)(sbyte)op.Immediate) : op.Immediate, width);
            if (fast)
            {
                x.keepR10 = true;
                x.StackLookup(1, size, size, true);
                x.MemoryOp(0x89, 10, width, false); x.AdvanceStack(-size);
                x.FastJoin(op, pc, retired); return;
            }
            x.StackAddress(size); x.CheckMemory(pc, size, retired, write: true, preserve: true);
            x.MemoryOp(0x89, 10, width, false); x.AdvanceStack(-size); x.CheckCodeWrite(size, next, count); return;
        }

        private static void Emitx86_POP(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = MemoryWidth(op), count = retired + 1;
            byte opcode = op.Opcode;
            if (!(op.Memory == 0 && x.FastEnabled(size))) x.FlagsToHost();
            if (op.Memory == 0 && x.FastEnabled(size))
            {
                int target = op.HasModRM != 0 ? op.Rm : opcode & 7;
                x.StackLookup(0, 0, size, false); x.MemoryOp(0x8B, target == 4 ? 10 : target, width, false);
                x.AdvanceStack(size); if (target == 4) x.Mov(8, 10, width);
                x.FastJoin(op, pc, retired); return;
            }
            x.StackAddress(0); x.CheckMemory(pc, size, retired); x.MemoryOp(0x8B, 10, width, false);
            if (op.Memory != 0)
            {
                // POP computes an ESP-based destination after the increment, but
                // must not commit ESP before a destination translation succeeds.
                Assembly.ICacheEntry destination = op;
                if (op.AddressSize == 32 && op.HasSIB != 0 && op.SIBBase == 4)
                    destination.Displacement = unchecked(destination.Displacement + size);
                x.EffectiveAddress(destination); x.CheckData(destination, pc, size, retired, preserve: true);
                x.MemoryOp(0x89, 10, width, false); x.AdvanceStack(size); x.CheckCodeWrite(size, next, count); return;
            }
            x.AdvanceStack(size); x.Mov(Map(op.HasModRM != 0 ? op.Rm : opcode & 7, width), 10, width); return;
        }

        private static void Emitx86_LEAVE(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.Width, size = MemoryWidth(op);
            // SS.B selects SP/ESP independently of instruction address size.
            // Validate and read the frame before changing either guest register.
            if (x.cpu.Stack32) { if (x.GroupRole(0) != 2) x.Mov(9, 5); }
            else x.Emit(0x44, 0x0F, 0xB7, 0xCD); // MOVZX R9D,BP
            Assembly.ICacheEntry frame = op;
            frame.Segment = 0x36;
            if (x.cpu.Stack32 && x.FastData(frame, size))
            {
                if (!x.GroupMember(0)) x.OperandLookup(0, size, false);
                x.MemoryOp(0x8B, 10, width, false);
                x.Emit(0x44, 0x8D, 0x45, (byte)size); // LEA R8D,[RBP+size]
                x.Mov(5, 10, width);
                x.FastJoin(op, pc, retired); return;
            }
            x.FlagsToHost();
            x.SegmentAddress(frame, pc, size, retired);
            x.CheckMemory(pc, size, retired); x.MemoryOp(0x8B, 10, width, false);
            if (!x.cpu.Stack32) x.Emit(0x66);
            x.Emit(0x44, 0x8D, 0x45, (byte)size); // LEA R8D/R8W,[RBP+size]
            x.Mov(5, 10, width); return;
        }

        private static void Emitx86_LEA(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.Width;
            if (width == 32) x.EffectiveAddress(op, Map(op.Reg, 32));
            else { x.EffectiveAddress(op); x.Mov(Map(op.Reg, width), 9, width); }
            return;
        }

        private static void Emitx86_NOP(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
        }

        private static void Emitx86_BSWAP(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            byte opcode = op.Opcode;
            int bswap = Map(opcode & 7, 32); x.Rex(false, 0, 0, bswap); x.Emit(0x0F, (byte)(0xC8 | (bswap & 7))); return;
        }

        private static void Emitx86_Encoding(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int width = op.Width, size = MemoryWidth(op), count = retired + 1;
            byte opcode = op.Opcode;
            bool fast = op.Memory != 0 && op.Index is not (Op.ASM_DIV or Op.ASM_IDIV) && x.FastData(op, size);
            if (!fast && (op.Memory != 0 || op.Index is Op.ASM_DIV or Op.ASM_IDIV)) x.FlagsToHost();
            if (fast)
            {
                if (!x.GroupMember(0))
                {
                    x.FastAddress(op);
                    x.OperandLookup(0, size, op.WritesMemory != 0, constant: ConstantAddress(op, out uint absolute) ? absolute : null);
                }
                x.HostFlagsFor(op);
                x.MemoryInstruction(op, pc, retired);
                x.FastJoin(op, pc, retired);
                return;
            }
            if (op.Memory != 0)
            {
                // MOV stores do not read or alter arithmetic flags. Keep the
                // saved guest flags live through address checks, the store and
                // code ownership checks, then restore once. The MMIO path
                // restores independently before executing its guest operation.
                bool keep = x.cpu.FirmwareMode && !x.splitBlock && op.Index == Op.ASM_MOV && op.WritesMemory != 0;
                // ADD/SUB/CMP read forms overwrite all six arithmetic flags.
                // The pre-instruction flags must remain saved for fault paths,
                // but restoring them on a successful RAM read is redundant.
                // Do not include ADC/SBB, partial-flag ops or read-modify-write.
                bool overwriteFlags = x.cpu.FirmwareMode && !x.splitBlock && op.WritesMemory == 0 &&
                    op.Index is (Op.ASM_ADD or Op.ASM_SUB or Op.ASM_CMP);
                x.EffectiveAddress(op); x.CheckData(op, pc, size, retired, memoryInstruction: true, keepFlagsSaved: keep || overwriteFlags);
                x.MemoryInstruction(op, pc, retired);
                if (x.pendingColdBus >= 0)
                {
                    int pending = x.pendingColdBus;
                    x.coldBus[pending] = x.coldBus[pending] with { After = x.Position };
                    x.pendingColdBus = -1;
                }
                if (x.mmioContinuation >= 0)
                {
                    x.Patch(x.mmioContinuation, x.Position);
                    x.mmioContinuation = -1;
                }
                if (op.WritesMemory != 0) x.CheckCodeWrite(size, next, count, flagsSaved: keep);
                return;
            }
            if (op.Index is Op.ASM_DIV or Op.ASM_IDIV)
            {
                x.Divide(op, pc, retired); return;
            }
            if (op.HasModRM != 0)
            {
                bool grouped = Group(op);
                int reg = grouped ? (op.Index == Op.ASM_SETCC ? 0 : op.Reg) : Map(op.Reg, width);
                int rmWidth = op.Index is Op.ASM_MOVSX or Op.ASM_MOVZX ? size * 8 : width;
                if (op.Index is (Op.ASM_MOVSX or Op.ASM_MOVZX) && rmWidth == 8 && op.Rm >= 4 && op.Reg == 4)
                {
            x.Mov(10, 0); x.RR(opcode, 0, op.Rm, width, true); x.Mov(8, 0, width); x.Mov(0, 10); return;
                }
                x.RR(opcode, reg, Map(op.Rm, rmWidth), width, op.Extended != 0);
                x.Imm(op.Immediate, op.ImmediateSize); return;
            }
            if (opcode is >= 0x40 and <= 0x4F)
            {
                // The one-byte IA-32 INC/DEC encodings are REX prefixes on x64.
                x.RR(0xFF, opcode >= 0x48 ? 1 : 0, Map(opcode & 7, width), width); return;
            }
            if (opcode is >= 0xB0 and <= 0xBF)
            { x.MovI(Map(opcode & 7, width), op.Immediate, width); return; }
            if (opcode is >= 0x91 and <= 0x97)
            {
                int reg = Map(opcode & 7, width);
                x.Prefix(width); x.Rex(false, 0, 0, reg); x.Emit((byte)(0x90 | (reg & 7))); return;
            }
            // Whitelisted accumulator immediates, CBW/CWDE, CWD/CDQ, CLC/CMC/STC.
            x.Prefix(width); x.Opcode(opcode, op.Extended != 0); x.Imm(op.Immediate, op.ImmediateSize);
        }

        private static void Emitx86_HLT(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags(); x.StateI(696, 1); x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.Halted);
        }
        private static void Emitx86_IN(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags();
            x.StateMem(0x8B, 10, 676); x.GroupI(7, 10, 1); int ready = x.Jcc(4);
            if (op.ImmediateSize == 0) { x.Mov(10, 2); x.GroupI(4, 10, 0xFFFF); }
            else x.MovI(10, op.Immediate & 0xFFFF);
            x.StateMem(0x89, 10, 92); x.StateI(664, op.Width);
            x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.PortRead);
            x.Patch(ready, x.Position);
            x.StateI(676, 0); x.StateMem(0x8B, 10, 88); x.Mov(0, 10, op.Width);
            x.RestoreFlags(); x.Finish(x.cpu!.NextPC(pc, op.Length), retired + 1);
        }
        private static void Emitx86_OUT(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags();
            if (op.ImmediateSize == 0) { x.Mov(10, 2); x.GroupI(4, 10, 0xFFFF); }
            else x.MovI(10, op.Immediate & 0xFFFF);
            x.StateMem(0x89, 10, 92); x.StateI(664, op.Width); x.StateMem(0x89, 0, 88);
            x.StateI(668, pc); x.StateI(672, 1);
            x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.PortWrite);
        }
        // A contiguous descriptor needs one translation, not one per byte.
        // At a linear page boundary retain the exact byte-wise fault path.
        private void DescriptorRead(uint pc, int retired, int address, int bytes)
        {
            bool split = splitBlock; splitBlock = false;
            StateMem(0x8B, 9, address);
            Mov(15, 9); GroupI(4, 15, 0xFFF); GroupI(7, 15, (uint)(4096 - bytes));
            int crosses = Jcc(7);
            RestoreFlags();
            CheckData(default, pc, bytes, retired, linear: true);
            MemoryOp(0x8B, 10, 32, false); StateMem(0x89, 10, 616);
            Emit(0x45, 0x8D, 0x49, 4);
            if (bytes == 8)
            {
                MemoryOp(0x8B, 10, 32, false); StateMem(0x89, 10, 620);
            }
            else
            {
                MemoryOp(0xB7, 10, 32, true);
                Emit(0x66); StateMem(0x89, 10, 620);
            }
            int done = Jump();
            Patch(crosses, Position);
            ReadStagedBytes(pc, retired, address, 616, bytes, allowROM: true);
            Patch(done, Position);
            splitBlock = split;
        }
        private static void Emitx86_LoadTable(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int table = op.Index == Op.ASM_LGDT ? 592 : 600;
            x.EffectiveAddress(op); x.SegmentAddress(op, pc, 6, retired);
            x.StateMem(0x89, 9, 608); x.SaveFlags(); x.DescriptorRead(pc, retired, 608, 6);
            x.StateMem(0x8B, 10, 616); x.GroupI(4, 10, 0xFFFF); x.StateMem(0x89, 10, table + 4);
            x.StateMem(0x8B, 10, 618);
            if (op.OperandSize == 16) x.GroupI(4, 10, 0xFFFFFF);
            x.StateMem(0x89, 10, table); x.RestoreFlags(); x.Finish(x.cpu!.NextPC(pc, op.Length), retired + 1);
        }
        private static void Emitx86_StoreTable(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int table = op.Index == Op.ASM_SGDT ? 592 : 600;
            x.EffectiveAddress(op); x.SegmentAddress(op, pc, 6, retired); x.StateMem(0x89, 9, 608); x.SaveFlags();
            Assembly.ICacheEntry write = default; write.WritesMemory = 1;
            bool split = x.splitBlock; x.splitBlock = false;
            // Translate every destination before the first byte is committed.
            for (int i = 0; i < 6; i++)
            {
                x.StateMem(0x8B, 9, 608); if (i != 0) x.GroupI(0, 9, (uint)i); x.RestoreFlags();
                x.CheckData(write, pc, 1, retired, linear: true); x.StateMem(0x89, 9, 636 + i * 4);
            }
            x.StateMem(0x8B, 10, table + 4); x.StateMem(0x89, 10, 616);
            x.StateMem(0x8B, 10, table);
            if (op.OperandSize == 16) x.GroupI(4, 10, 0xFFFFFF);
            x.Emit(0x66); x.StateMem(0x89, 10, 618); x.ShiftI(10, 5, 16); x.Emit(0x66); x.StateMem(0x89, 10, 620);
            x.StateMem(0x8B, 13, 48, true);
            for (int i = 0; i < 6; i++)
            {
                x.StateMem(0x8B, 9, 636 + i * 4); x.StateMem(0x8A, 10, 616 + i); x.MemoryOp(0x88, 10, 8, false);
            }
            x.splitBlock = split; x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.DescriptorWrite);
        }
        private void SelectorOperand(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Memory != 0)
            {
                Assembly.ICacheEntry source = op; source.WritesMemory = 0;
                EffectiveAddress(source); CheckData(source, pc, 2, retired); MemoryOp(0xB7, 10, 32, true);
            }
            else { Mov(10, Map(op.Rm, 32)); SaveFlags(); GroupI(4, 10, 0xFFFF); RestoreFlags(); }
            StateMem(0x89, 10, 612);
        }
        private static void Emitx86_LMSW(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SelectorOperand(op, pc, retired); x.SaveFlags(); x.GroupI(4, 10, 15);
            x.StateMem(0x8B, 9, 412); x.GroupI(4, 9, ~14u); x.RR(0x09, 10, 9); x.StateMem(0x89, 9, 412); x.FPPermissionsChanged();
            x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.TranslationChanged);
        }
        private static void Emitx86_StoreSelector(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Index != Op.ASM_SMSW && !x.cpu!.ProtectedMode)
            { x.SaveFlags(); x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.DescriptorFault); return; }
            int source = op.Index == Op.ASM_SMSW ? 412 : 464 + (op.Index == Op.ASM_STR ? 7 : 6) * 16;
            x.StoreSelectorOperand(op, pc, retired, source);
        }
        private void StoreSelectorOperand(in Assembly.ICacheEntry op, uint pc, int retired, int source)
        {
            StateMem(0x8B, 10, source); SaveFlags(); GroupI(4, 10, 0xFFFF); RestoreFlags();
            if (op.Memory == 0) Mov(Map(op.Rm, op.OperandSize), 10, op.OperandSize);
            else
            {
                Assembly.ICacheEntry dest = op; dest.WritesMemory = 1;
                EffectiveAddress(dest); CheckData(dest, pc, 2, retired, preserve: true);
                MemoryOp(0x89, 10, 16, false); CheckCodeWrite(2, cpu!.NextPC(pc, op.Length), retired + 1);
            }
            Finish(cpu!.NextPC(pc, op.Length), retired + 1);
        }
        private static void Emitx86_MOVSEG(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Reg >= 6 || op.Opcode == 0x8E && op.Reg == 1)
            { x.SaveFlags(); x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.DescriptorFault); return; }
            if (op.Opcode == 0x8E)
            {
                x.SelectorOperand(op, pc, retired); x.LoadDescriptor(op, pc, retired, op.Reg);
            }
            else x.StoreSelectorOperand(op, pc, retired, 464 + op.Reg * 16);
        }
        private static void Emitx86_LoadSelector(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SelectorOperand(op, pc, retired); x.LoadDescriptor(op, pc, retired, op.Index == Op.ASM_LTR ? 7 : 6);
        }
        private static void Emitx86_JMPF(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.FarPointer(op, pc, retired); x.LoadDescriptor(op, pc, retired, 1);
        }
        // Compile-time emitter: cache descriptor data only after every check
        // and the accessed/busy-bit store has succeeded. CPL0 behavior is
        // retained from the old implementation; unsupported privilege forms
        // produce an explicit architectural fault until exception delivery exists.
        private void LoadDescriptor(in Assembly.ICacheEntry op, uint pc, int retired, int index)
        {
            SaveFlags();
            bool iret = op.Index == Op.ASM_IRET;
            StateI(12788, 0); StateI(12792, 0);
            if (iret) StateI(68, 0); // descriptor write width, if any
            bool farCall = op.Index == Op.ASM_CALLF, farReturn = op.Index == Op.ASM_RETF;
            bool farLoad = op.Index is Op.ASM_LES or Op.ASM_LDS or Op.ASM_LSS or Op.ASM_LFS or Op.ASM_LGS;
            int* faults = stackalloc int[32];
            int faultsCount = 0;
            int nullSelector = -1, normal = -1;
            bool task = index == 7, localTable = index == 6, system = index >= 6;
            if (!cpu!.ProtectedMode)
            {
                if (system) { MovI(15, pc); Charge(retired); Exit(CPU.DescriptorFault); return; }
                StateMem(0x8B, 10, 612); ShiftI(10, 4, 4); StateMem(0x89, 10, 624);
                StateI(628, 0xFFFF); StateI(632, 0);
                if (index == 1)
                {
                    StateMem(0x8B, 10, 176); GroupI(7, 10, 0xFFFF); faults[faultsCount++] = Jcc(7);
                }
            }
            else
            {
                StateMem(0x8B, 10, 612); Mov(9, 10); GroupI(4, 9, 0xFFFC); GroupI(7, 9, 0);
                if (index != 1 && index != 2 && !task) nullSelector = Jcc(4);
                else faults[faultsCount++] = Jcc(4);
                Mov(9, 10); GroupI(4, 9, 3); faults[faultsCount++] = Jcc(5);
                Mov(9, 10); GroupI(4, 9, 0xFFF8); StateMem(0x89, 9, 660);
                Mov(9, 10); GroupI(4, 9, 4); int gdt = Jcc(4);
                if (system) { faults[faultsCount++] = Jump(); }
                else
                {
                    StateMem(0x8B, 10, 464 + 6 * 16); GroupI(7, 10, 0); faults[faultsCount++] = Jcc(4);
                    StateMem(0x8B, 10, 660); GroupI(0, 10, 7); StateMem(0x3B, 10, 464 + 6 * 16 + 8); faults[faultsCount++] = Jcc(7);
                    StateMem(0x8B, 10, 660); StateMem(0x03, 10, 464 + 6 * 16 + 4); StateMem(0x89, 10, 660);
                    normal = Jump();
                }
                Patch(gdt, Position);
                StateMem(0x8B, 10, 660); GroupI(7, 10, 0); faults[faultsCount++] = Jcc(4);
                GroupI(0, 10, 7); StateMem(0x3B, 10, 596); faults[faultsCount++] = Jcc(7);
                StateMem(0x8B, 10, 660); StateMem(0x03, 10, 592); StateMem(0x89, 10, 660);
                if (normal >= 0) Patch(normal, Position);
                RestoreFlags(); DescriptorRead(pc, retired, 660, 8);
                // R10 = access byte, R9 = masked type/privilege test.
                StateMem(0x8B, 10, 620); ShiftI(10, 5, 8); GroupI(4, 10, 0xFF);
                Mov(9, 10); GroupI(4, 9, system ? 0x90u : 0xF4u); GroupI(7, 9, system ? 0x80u : 0x90u); faults[faultsCount++] = Jcc(5);
                Mov(9, 10); GroupI(4, 9, 15);
                if (task)
                {
                    GroupI(7, 9, 1); int tss16 = Jcc(4); GroupI(7, 9, 9); faults[faultsCount++] = Jcc(5);
                    StateI(632, 1); int tssDone = Jump(); Patch(tss16, Position); StateI(632, 0); Patch(tssDone, Position);
                }
                else if (localTable) { GroupI(7, 9, 2); faults[faultsCount++] = Jcc(5); StateI(632, 0); }
                else
                {
                    if (index == 1) { GroupI(4, 9, 8); faults[faultsCount++] = Jcc(4); }
                    else if (index == 2) { GroupI(4, 9, 10); GroupI(7, 9, 2); faults[faultsCount++] = Jcc(5); }
                    else { GroupI(4, 9, 10); GroupI(7, 9, 8); faults[faultsCount++] = Jcc(4); }
                    StateMem(0x8B, 10, 620); ShiftI(10, 5, 22); GroupI(4, 10, 1); StateMem(0x89, 10, 632);
                }
                StateMem(0x8B, 10, 616); GroupI(4, 10, 0xFFFF);
                StateMem(0x8B, 9, 620); GroupI(4, 9, 0xF0000); RR(0x09, 9, 10);
                StateMem(0x8B, 9, 620); GroupI(4, 9, 0x800000); int small = Jcc(4);
                ShiftI(10, 4, 12); GroupI(1, 10, 0xFFF); Patch(small, Position); StateMem(0x89, 10, 628);
                if (index == 1)
                {
                    StateMem(0x3B, 10, 176);
                    faults[faultsCount++] = Jcc(2);
                }
                StateMem(0x8B, 10, 616); ShiftI(10, 5, 16);
                StateMem(0x8B, 9, 620); GroupI(4, 9, 0xFF); ShiftI(9, 4, 16); RR(0x09, 9, 10);
                StateMem(0x8B, 9, 620); GroupI(4, 9, 0xFF000000); RR(0x09, 9, 10); StateMem(0x89, 10, 624);
                if (!localTable)
                {
                    int accessed = -1;
                    StateMem(0x8B, 10, 620); ShiftI(10, 5, 8); GroupI(4, 10, 0xFF);
                    if (!task) { Mov(9, 10); GroupI(4, 9, 1); accessed = Jcc(5); }
                    GroupI(1, 10, task ? 2u : 1u); StateMem(0x89, 10, 684);
                    StateMem(0x8B, 9, 660); GroupI(0, 9, 5); RestoreFlags();
                    Assembly.ICacheEntry write = default; write.WritesMemory = 1;
                    bool split = splitBlock; splitBlock = false;
                    CheckData(write, pc, 1, retired, linear: true);
                    StateMem(0x8B, 10, 684); MemoryOp(0x88, 10, 8, false); splitBlock = split;
                    StateMem(0x89, 9, 12784); StateI(12788, 1);
                    if (iret) StateI(68, 1);
                    if (accessed >= 0) Patch(accessed, Position);
                }
                if (nullSelector >= 0)
                {
                    int commit = Jump(); Patch(nullSelector, Position);
                    StateI(624, 0); StateI(628, 0); StateI(632, localTable ? 0u : 2u);
                    if (localTable) StateI(612, 0);
                    Patch(commit, Position);
                }
            }
            // Commit the cached descriptor. Only code with affected compile-time
            // dependencies is unpublished by the mode-change callback.
            if (farCall)
            {
                // All stack bytes were translated before descriptor validation.
                // Preserve old CS:EIP until the descriptor is accepted.
                StateMem(0x8B, 13, 48, true);
                int size = op.OperandSize / 8;
                for (int slot = 0; slot < 2; slot++)
                {
                    if (slot == 0) StateMem(0x8B, 10, 480); // old CS selector
                    else MovI(10, unchecked(cpu.NextPC(pc, op.Length) - cpu.CSBase));
                    for (int b = 0; b < size; b++)
                    {
                        StateMem(0x8B, 9, 208 + (slot * size + b) * 4); MemoryOp(0x88, 10, 8, false);
                        if (b + 1 < size) ShiftI(10, 5, 8);
                    }
                }
                StateI(12792, (uint)(2 * size));
                AdvanceSystemStack(-2 * size);
            }
            if (farReturn) AdvanceSystemStack(2 * (op.OperandSize / 8) + (int)op.Immediate);
            if (farLoad) { StateMem(0x8B, 10, 176); Mov(Map(op.Reg, op.OperandSize), 10, op.OperandSize); }
            int dest = 464 + index * 16;
            for (int i = 0; i < 4; i++)
            {
                StateMem(0x8B, 10, i == 0 ? 612 : 620 + i * 4); StateMem(0x89, 10, dest + i * 4);
            }
            if (iret)
            {
                StateMem(0x8B, 10, 184);
                Mov(9, 10); GroupI(4, 9, ~CPU.ArithmeticFlags & 0x003F7FD5u); StateMem(0x89, 9, 408);
                Mov(11, 10); GroupI(4, 11, 0xD5); GroupI(1, 11, 2); ShiftI(11, 4, 8);
                ShiftI(10, 5, 11); GroupI(4, 10, 1); RR(0x09, 10, 11);
                AdvanceSystemStack(3 * (op.OperandSize / 8));
            }
            if (op.Index == Op.ASM_POPSEG) AdvanceSystemStack(op.OperandSize / 8);
            if (index == 1)
            {
                StateMem(0x8B, 15, 624);
                StateMem(0x03, 15, 176);
            }
            else MovI(15, cpu.NextPC(pc, op.Length));
            if (index == 2)
            {
                RetiredAhead(retired + 2);
            }
            Charge(retired + 1);
            if (iret)
            {
                // IF/TF are consumed by the dispatcher, not compiled into blocks.
                // Retain code for a same-context return with no descriptor store.
                int* changed = stackalloc int[32];
            int changedCount = 0;
                StateMem(0x8B, 10, 68); GroupI(7, 10, 0); changed[changedCount++] = Jcc(5);
                StateMem(0x8B, 10, 480); GroupI(7, 10, cpu.CSSel); changed[changedCount++] = Jcc(5);
                StateMem(0x8B, 10, 484); GroupI(7, 10, cpu.CSBase); changed[changedCount++] = Jcc(5);
                StateMem(0x8B, 10, 488); GroupI(7, 10, cpu.CSLimit); changed[changedCount++] = Jcc(5);
                StateMem(0x8B, 10, 492); GroupI(7, 10, cpu.Code32 ? 1u : 0u); changed[changedCount++] = Jcc(5);
                Exit(CPU.InterruptBoundary);
                for (int i = 0; i < changedCount; i++) Patch(changed[i], Position);
            }
            if (!iret && !farCall && !farReturn && index is 0 or 3 or 4 or 5)
            {
                SegmentDependencies |= 1 << index;
                // Selector/base changes used at runtime do not invalidate code.
                // Limits, usability and non-FS/GS specialized bases still do.
                TestState(12788, uint.MaxValue); int stored = Jcc(5);
                StateMem(0x8B, 10, dest + 8); GroupI(7, 10, cpu.runState->Segment[index * 4 + 2]); int limitChanged = Jcc(5);
                StateMem(0x8B, 10, dest + 12); GroupI(7, 10, cpu.runState->Segment[index * 4 + 3]); int flagsChanged = Jcc(5);
                int baseChanged = -1;
                if (index < 4)
                {
                    StateMem(0x8B, 10, dest + 4); GroupI(7, 10, cpu.runState->Segment[index * 4 + 1]); baseChanged = Jcc(5);
                }
                Exit(CPU.InterruptBoundary);
                Patch(stored, Position); Patch(limitChanged, Position); Patch(flagsChanged, Position);
                if (baseChanged >= 0) Patch(baseChanged, Position);
            }
            Exit(CPU.ModeChanged);
            for (int i = 0; i < faultsCount; i++) Patch(faults[i], Position);
            if (faultsCount != 0) { MovI(15, pc); Charge(retired); Exit(CPU.DescriptorFault); }
        }
        private void SystemStackAddress(in Assembly.ICacheEntry op, uint pc, int retired, bool push, bool preserve = false)
        {
            int bytes = op.OperandSize / 8;
            StackAddress(push ? bytes : 0);
            if (!cpu!.Stack32) Emit(0x45, 0x0F, 0xB7, 0xC9);
            Assembly.ICacheEntry ss = op; ss.Segment = 0x36;
            SegmentAddress(ss, pc, bytes, retired); CheckMemory(pc, bytes, retired, push, preserve);
        }
        private void AdvanceSystemStack(int bytes)
        {
            if (!cpu!.Stack32) Emit(0x66);
            AdvanceStack(bytes);
        }
        private static void Emitx86_POPSEG(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SystemStackAddress(op, pc, retired, false); x.MemoryOp(0xB7, 10, 32, true); x.StateMem(0x89, 10, 612);
            x.LoadDescriptor(op, pc, retired, op.Reg);
        }
        private static void Emitx86_PUSHSEG(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.StateMem(0x8B, 10, 464 + op.Reg * 16); x.PushSystemValue(op, pc, retired);
        }
        private void PackEflags()
        {
            // Arithmetic flags are held in R11, system flags in the guest state.
            Mov(10, 11); ShiftI(10, 5, 8); GroupI(4, 10, 0xD5);
            Mov(9, 11); GroupI(4, 9, 1); ShiftI(9, 4, 11); RR(0x09, 9, 10);
            StateMem(0x0B, 10, 408); GroupI(1, 10, 2);
        }
        private static void Emitx86_PUSHF(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags(); x.PackEflags(); x.GroupI(4, 10, 0x00FCFFFF); x.RestoreFlags(); x.PushSystemValue(op, pc, retired);
        }
        private void PushSystemValue(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int bytes = op.OperandSize / 8; uint next = cpu!.NextPC(pc, op.Length);
            SystemStackAddress(op, pc, retired, true, true); MemoryOp(0x89, 10, op.OperandSize, false);
            AdvanceSystemStack(-bytes); CheckCodeWrite(bytes, next, retired + 1);
        }
        private static void Emitx86_POPF(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SystemStackAddress(op, pc, retired, false);
            if (op.OperandSize == 16) x.MemoryOp(0xB7, 10, 32, true); else x.MemoryOp(0x8B, 10, 32, false);
            x.StateMem(0x89, 10, 684); x.SaveFlags(); x.PackEflags();
            uint mask = op.OperandSize == 16 ? 0x7FD5u : 0x247FD5u;
            x.GroupI(4, 10, ~mask); x.StateMem(0x8B, 9, 684); x.GroupI(4, 9, mask); x.RR(0x09, 9, 10);
            x.Mov(9, 10); x.GroupI(4, 9, ~CPU.ArithmeticFlags & 0x003F7FD5u); x.StateMem(0x89, 9, 408);
            x.Mov(11, 10); x.GroupI(4, 11, 0xD5); x.GroupI(1, 11, 2); x.ShiftI(11, 4, 8);
            x.ShiftI(10, 5, 11); x.GroupI(4, 10, 1); x.RR(0x09, 10, 11);
            x.AdvanceSystemStack(op.OperandSize / 8); x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1);
            // IF/TF can change interrupt delivery. DF no longer specializes code.
            x.Exit(CPU.InterruptBoundary);
        }

        // [R12+688] = the retired count once this many more have retired.
        private void RetiredAhead(int count)
        {
            StateMem(0x8B, 9, 96, true);
            Emit(0x4D, 0x63, 0xD6); RR(0x29, 10, 9, 64); // MOVSXD R10,R14D; SUB R9,R10
            Emit(0x49, 0x81, 0xC1); U32((uint)count);
            StateMem(0x89, 9, 688, true);
        }
        private static void Emitx86_STI(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags(); x.TestState(408, 0x200); int alreadyEnabled = x.Jcc(5);
            // The next instruction must retire before a pending maskable IRQ.
            x.RetiredAhead(retired + 2);
            x.Patch(alreadyEnabled, x.Position);
            x.StateGroupI(1, 408, 0x200);
            x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1);
            // No host callback on an idle STI. Devices advance between slices;
            // the CPU owns the FIFO publication lock during this chain.
            x.TestState(12724, uint.MaxValue); int pending = x.Jcc(5);
            x.TestState(12772, uint.MaxValue); int trace = x.Jcc(5);
            x.TestState(408, 0x100); int trap = x.Jcc(5);
            int target = x.tailBlock ? -1 : x.CFGTarget(x.cpu.NextPC(pc, op.Length));
            if (x.tailBlock) x.Exit(CPU.TailComplete);
            else if (target >= 0) x.CFGEdge(x.cpu.NextPC(pc, op.Length), target, false); // fallthrough: no quota test
            else x.Jump(x.dispatcher);
            x.Patch(pending, x.Position); x.Patch(trace, x.Position); x.Patch(trap, x.Position);
            x.Exit(CPU.InterruptBoundary);
        }
        private static void Emitx86_INT(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            uint next = x.cpu!.NextPC(pc, op.Length);
            int skip = op.Index == Op.ASM_INTO ? x.Jcc(1) : -1;
            x.SaveFlags(); x.StateI(700, op.Index == Op.ASM_INT3 ? 3u : op.Index == Op.ASM_INTO ? 4u : op.Immediate);
            x.StateI(668, pc); x.MovI(15, next); x.Charge(retired + 1); x.Exit(CPU.SoftwareInterrupt);
            if (skip >= 0) { x.Patch(skip, x.Position); x.Finish(next, retired + 1); }
        }
        private static void Emitx86_INT1(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            // ICEBP is a debug trap, not INT imm8: the IDT gate DPL is
            // not checked and DR6 is unchanged. Never execute host ICEBP.
            x.SaveFlags();
            x.StateI(700, 1);
            x.MovI(15, x.cpu!.NextPC(pc, op.Length));
            x.Charge(retired + 1);
            x.Exit(CPU.GuestFault);
        }
        private static void Emitx86_IRET(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int bytes = op.OperandSize / 8;
            x.ReadReturnFrame(op, pc, retired, 3);
            x.SaveFlags();
            // Same-privilege return; task and VM86 returns require their own event semantics.
            x.StateMem(0x8B, 10, 408); x.GroupI(4, 10, 0x24000); int task = x.Jcc(5);
            x.StateMem(0x8B, 10, 184); x.GroupI(4, 10, 0x24000); int vm = x.Jcc(5);
            if (bytes == 2)
            {
                x.StateMem(0x8B, 10, 408); x.GroupI(4, 10, 0xFFFF0000); x.StateMem(0x0B, 10, 184); x.StateMem(0x89, 10, 184);
            }
            x.StateMem(0x8B, 10, 180); x.GroupI(4, 10, 0xFFFF); x.StateMem(0x89, 10, 612);
            x.RestoreFlags(); x.LoadDescriptor(op, pc, retired, 1);
            x.Patch(task, x.Position); x.Patch(vm, x.Position); x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.DescriptorFault);
        }
        private static void Emitx86_CLI(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags(); x.StateGroupI(4, 408, ~0x200u); x.RestoreFlags();
        }
        private static void Emitx86_Direction(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            bool set = op.Index == Op.ASM_STD;
            x.SaveFlags(); x.StateGroupI(set ? 1 : 4, 408, set ? 0x400u : ~0x400u);
            x.RestoreFlags();
        }
        private static void Emitx86_Cache(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            // No separately emulated dirty CPU cache. Never execute host INVD/WBINVD.
        }
        private static void Emitx86_CPUID(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags(); x.GroupI(7, 0, 0); int vendor = x.Jcc(4);
            x.GroupI(7, 0, 1); int identity = x.Jcc(4);
            // P6 returns its highest basic leaf for input beyond the maximum.
            // One descriptor pass; 16 KiB L1 I/D, 128 KiB L2 (32-byte lines).
            x.MovI(0, 0x410C0801); x.MovI(1, 0); x.MovI(2, 0); x.MovI(3, 0);
            int cacheDone = x.Jump();
            x.Patch(vendor, x.Position);
            x.MovI(0, 2); x.MovI(3, 0x756E6547); x.MovI(2, 0x49656E69); x.MovI(1, 0x6C65746E);
            int done = x.Jump();
            x.Patch(identity, x.Position);
            x.MovI(0, 0x68A); x.MovI(1, 0); x.MovI(2, 0x0383F9FF); x.MovI(3, 0);
            x.Patch(cacheDone, x.Position); x.Patch(done, x.Position);
            x.RestoreFlags();
        }
        private static void Emitx86_RDTSC(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags();
            x.StateMem(0x8B, 10, 160, true); x.Mov(9, 14); x.RR(0x29, 9, 10, 64);
            if (retired != 0) { x.Emit(0x49, 0x81, 0xC2); x.U32((uint)retired); }
            x.StateMem(0x03, 10, 168, true);
            x.Mov(0, 10); x.Emit(0x49, 0xC1, 0xEA, 0x20); x.Mov(2, 10); x.RestoreFlags();
        }
        private static void Emitx86_MSR(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            bool write = op.Index == Op.ASM_WRMSR;
            x.SaveFlags();
            int* faults = stackalloc int[32];
            int faultsCount = 0;
            int* done = stackalloc int[32];
            int doneCount = 0;
            // Privileged access. No host RDMSR/WRMSR instruction is emitted.
            x.StateMem(0x8B, 10, 464 + 16); x.GroupI(4, 10, 3); faults[faultsCount++] = x.Jcc(5);
            x.GroupI(7, 1, 0x10); int notTSC = x.Jcc(5);
            x.StateMem(0x8B, 10, 160, true); x.Mov(9, 14); x.RR(0x29, 9, 10, 64);
            if (retired != 0) { x.Emit(0x49, 0x81, 0xC2); x.U32((uint)retired); }
            if (write)
            {
                x.Mov(9, 2); x.Emit(0x49, 0xC1, 0xE1, 0x20); x.Mov(15, 0); x.RR(0x09, 15, 9, 64);
                x.RR(0x29, 10, 9, 64); x.StateMem(0x89, 9, 168, true);
            }
            else { x.StateMem(0x03, 10, 168, true); x.Mov(0, 10); x.Emit(0x49, 0xC1, 0xEA, 0x20); x.Mov(2, 10); }
            done[doneCount++] = x.Jump();
            x.Patch(notTSC, x.Position);
            x.GroupI(7, 1, 0x414); faults[faultsCount++] = x.Jcc(3); // unsigned index bounds
            // MOVZX R10D, BYTE PTR [R12+RCX+9056]
            x.Emit(0x45, 0x0F, 0xB6, 0x94, 0x0C); x.U32(9056);
            x.Mov(9, 10); x.GroupI(4, 9, write ? 2u : 1u); faults[faultsCount++] = x.Jcc(4);
            if (write)
            {
                // Microcode trigger: no host update, and no applied revision is claimed.
                x.GroupI(7, 1, 0x79); done[doneCount++] = x.Jcc(4);
                x.GroupI(7, 1, 0x1B); int normal = x.Jcc(5);
                // Retail model uses the legacy PIC. Accept a disabled APIC base,
                // preserving the read-only BSP flag; do not pretend to enable a LAPIC.
                x.Mov(9, 0); x.GroupI(4, 9, 0xEFF); faults[faultsCount++] = x.Jcc(5);
                x.GroupI(7, 2, 0xF); faults[faultsCount++] = x.Jcc(7);
                x.Mov(9, 0); x.GroupI(4, 9, 0xFFFFF000); x.GroupI(1, 9, 0x100);
                x.StateMem(0x89, 9, 704 + 0x1B * 8); x.StateMem(0x89, 2, 708 + 0x1B * 8);
                done[doneCount++] = x.Jump(); x.Patch(normal, x.Position);
                // STATUS / BIOS_SIGN_ID may be cleared, not populated by guest writes.
                x.GroupI(4, 10, 4); int ordinary = x.Jcc(4);
                x.Mov(9, 0); x.RR(0x09, 2, 9); faults[faultsCount++] = x.Jcc(5);
                x.Patch(ordinary, x.Position);
                // MOV [R12+RCX*8+704],EAX / MOV [R12+RCX*8+708],EDX
                x.Emit(0x41, 0x89, 0x84, 0xCC); x.U32(704);
                x.Emit(0x41, 0x89, 0x94, 0xCC); x.U32(708);
            }
            else
            {
                // MOV EAX,[R12+RCX*8+704] / MOV EDX,[R12+RCX*8+708]
                x.Emit(0x41, 0x8B, 0x84, 0xCC); x.U32(704);
                x.Emit(0x41, 0x8B, 0x94, 0xCC); x.U32(708);
            }
            done[doneCount++] = x.Jump();
            for (int i = 0; i < faultsCount; i++) x.Patch(faults[i], x.Position);
            x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.MSRFault);
            for (int i = 0; i < doneCount; i++) x.Patch(done[i], x.Position);
            x.RestoreFlags(); x.Finish(x.cpu!.NextPC(pc, op.Length), retired + 1);
        }
        private static void Emitx86_MOVCR(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int offset = op.Reg switch { 0 => 412, 2 => 416, 3 => 420, 4 => 424, _ => -1 };
            int reg = Map(op.Rm, 32);
            uint next = x.cpu!.NextPC(pc, op.Length);
            if (offset < 0)
            { x.SaveFlags(); x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.ControlFault); return; }
            if (op.Opcode == 0x20)
            { x.StateMem(0x8B, reg, offset); x.Finish(next, retired + 1); return; }
            x.SaveFlags();
            int* fault = stackalloc int[32];
            int faultCount = 0;
            x.Mov(10, reg);
            if (op.Reg == 0)
            {
                // Reject invalid PG/PE combinations and unsupported protected-to-real transitions.
                x.Mov(9, 10); x.GroupI(4, 9, 0x80000001); x.GroupI(7, 9, 0x80000000); fault[faultCount++] = x.Jcc(4);
                x.Mov(9, 10); x.GroupI(4, 9, 1); int protectedMode = x.Jcc(5);
                x.StateMem(0x8B, 9, 412); x.GroupI(4, 9, 1); fault[faultCount++] = x.Jcc(5); x.Patch(protectedMode, x.Position);
                x.GroupI(1, 10, 0x10);
            }
            else if (op.Reg == 4)
            {
                x.Mov(9, 10); x.GroupI(4, 9, 0x20); fault[faultCount++] = x.Jcc(5); // Non-PAE only.
            }
            if (op.Reg is 0 or 4)
            {
                // MP/EM/TS/NE and SSE-control changes do not invalidate
                // address translations. Preserve the required FP context refresh.
                x.FPPermissionsChanged();
                x.StateMem(0x8B, 9, offset); x.RR(0x31, 10, 9);
                x.GroupI(4, 9, op.Reg == 0 ? ~0x2Eu : ~0x600u);
                int translation = x.Jcc(5);
                x.StateMem(0x89, 10, offset);
                x.MovI(15, next); x.Charge(retired + 1); x.Exit(CPU.ModeChanged);
                x.Patch(translation, x.Position);
            }
            x.StateMem(0x89, 10, offset);
            if (op.Reg == 2) { x.RestoreFlags(); x.Finish(next, retired + 1); }
            else { x.MovI(15, next); x.Charge(retired + 1); x.Exit(CPU.TranslationChanged); }
            if (faultCount != 0)
            {
                for (int i = 0; i < faultCount; i++) x.Patch(fault[i], x.Position);
                x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.ControlFault);
            }
        }
        private static void Emitx86_MOVDR(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.SaveFlags();
            int index = op.Reg, reg = Map(op.Rm, 32);
            int* fault = stackalloc int[32];
            int faultCount = 0;
            if (index is 4 or 5)
            {
                x.StateMem(0x8B, 10, 424); x.GroupI(4, 10, 8); fault[faultCount++] = x.Jcc(5); index += 2;
            }
            x.StateMem(0x8B, 10, 428 + 7 * 4); x.GroupI(4, 10, 0x2000); fault[faultCount++] = x.Jcc(5);
            if (op.Opcode == 0x21) x.StateMem(0x8B, reg, 428 + index * 4);
            else
            {
                x.Mov(10, reg);
                if (index == 7)
                {
                    x.Mov(9, 10); x.GroupI(4, 9, 0x20FF); fault[faultCount++] = x.Jcc(5);
                    x.GroupI(4, 10, 0xFFFF23FF); x.GroupI(1, 10, 0x400);
                }
                else if (index == 6) { x.GroupI(4, 10, 0xE00F); x.GroupI(1, 10, 0xFFFF0FF0); }
                x.StateMem(0x89, 10, 428 + index * 4);
            }
            x.RestoreFlags(); x.Finish(x.cpu!.NextPC(pc, op.Length), retired + 1);
            for (int i = 0; i < faultCount; i++) x.Patch(fault[i], x.Position);
            x.MovI(15, pc); x.Charge(retired); x.Exit(CPU.DebugFault);
        }
        private static void Emitx86_INVLPG(X64Emitter x, in Assembly.ICacheEntry op, uint pc, int retired)
        {
            x.EffectiveAddress(op); x.SegmentAddress(op, pc, 1, retired);
            x.SaveFlags(); x.StateMem(0x89, 9, 72);
            x.MovI(15, x.cpu!.NextPC(pc, op.Length)); x.Charge(retired + 1); x.Exit(CPU.InvalidatePage);
        }
        // Compilation only: use the identical native encoding for direct RAM
        // and the isolated device operand. No runtime call is emitted.
        private void MemoryInstruction(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Index is Op.ASM_DIV or Op.ASM_IDIV)
            {
                Divide(op, pc, retired); return;
            }
            byte opcode = op.Opcode;
            int width = op.Width;
            if (op.HasModRM == 0)
            {
                MemoryOp(opcode switch { 0xA0 => (byte)0x8A, 0xA1 => (byte)0x8B, 0xA2 => (byte)0x88, _ => (byte)0x89 }, 0, width, false);
                return;
            }
            bool grouped = Group(op);
            int reg = grouped ? (op.Index == Op.ASM_SETCC ? 0 : op.Reg) : Map(op.Reg, width);
            bool high = !grouped && width == 8 && op.Reg >= 4;
            if (op.Index == Op.ASM_XCHG && memBase == 15 && !high && op.Extended == 0)
            {
                // Host XCHG with memory is implicitly locked (a full bus lock).
                // One emulated CPU and no other host writer of guest RAM: the
                // plain load/store swap is the same operation. Flags unchanged.
                MemoryOp(width == 8 ? (byte)0x8A : (byte)0x8B, 10, width, false);
                MemoryOp(width == 8 ? (byte)0x88 : (byte)0x89, reg, width, false);
                Mov(reg, 10, width);
                return;
            }
            MemoryOp(opcode, reg, width, op.Extended != 0, high, op.Lock != 0);
            Imm(op.Immediate, op.ImmediateSize);
        }
        // Native integer division. Widen the dividend/divisor to 64 bits
        // and check zero, the signed host overflow case and guest quotient
        // range. A guest divide error cannot raise a host processor exception.
        private void Divide(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            int width = op.Width;
            bool signed = op.Index == Op.ASM_IDIV;
            SaveFlags();
            if (op.Memory != 0)
            {
                if (width == 32) MemoryOp(0x8B, 10, 32, false);
                else MemoryOp(width == 8 ? (signed ? (byte)0xBE : (byte)0xB6) : (signed ? (byte)0xBF : (byte)0xB7), 10, 32, true);
            }
            else if (width == 8 && op.Rm >= 4)
            {
                Mov(10, op.Rm - 4); ShiftI(10, 5, 8);
                RR(signed ? (byte)0xBE : (byte)0xB6, 10, 10, 32, true);
            }
            else if (width == 32) Mov(10, Map(op.Rm, 32));
            else RR(width == 8 ? (signed ? (byte)0xBE : (byte)0xB6) : (signed ? (byte)0xBF : (byte)0xB7), 10, Map(op.Rm, width), 32, true);
            if (signed) Emit(0x4D, 0x63, 0xD2); // MOVSXD R10,R10D
            Mov(9, 0); Mov(15, 2); // original guest EAX, EDX
            RR(0x85, 10, 10); int zero = Jcc(4);
            int overflow = -1;
            if (signed && width == 32)
            {
                GroupI(7, 10, uint.MaxValue); int notMinusOne = Jcc(5);
                GroupI(7, 15, 0x80000000); int notMinimum = Jcc(5);
                RR(0x85, 9, 9); overflow = Jcc(4);
                Patch(notMinusOne, Position); Patch(notMinimum, Position);
            }
            switch (width)
            {
                case 8:
                    RR(signed ? (byte)0xBF : (byte)0xB7, 0, 0, 32, true); // AX dividend
                    if (signed) Emit(0x48, 0x98); // CDQE
                    break;
                case 16:
                    Mov(0, 2); ShiftI(0, 4, 16); RR(0xB7, 2, 9, 32, true);
                    RR(0x09, 2, 0); // DX:AX dividend
                    if (signed) Emit(0x48, 0x98);
                    break;
                case 32:
                    Mov(0, 2); Emit(0x48, 0xC1, 0xE0, 0x20); RR(0x09, 9, 0, 64); // EDX:EAX dividend
                    break;
            }
            if (signed) Emit(0x48, 0x99); // CQO
            else RR(0x31, 2, 2);
            RR(0xF7, signed ? 7 : 6, 10, 64); // IDIV/DIV R10
            switch (width)
            {
                case 8: RR(signed ? (byte)0xBE : (byte)0xB6, 10, 0, 32, true); break;
                case 16: RR(signed ? (byte)0xBF : (byte)0xB7, 10, 0, 32, true); break;
                case 32: Mov(10, 0); break;
            }
            if (signed) Emit(0x4D, 0x63, 0xD2);
            RR(0x39, 10, 0, 64); int range = Jcc(5);
            switch (width)
            {
                case 8:
                    GroupI(4, 0, 0xFF); GroupI(4, 2, 0xFF); ShiftI(2, 4, 8);
                    RR(0x09, 2, 0); GroupI(4, 9, 0xFFFF0000); RR(0x09, 9, 0); Mov(2, 15);
                    break;
                case 16:
                    GroupI(4, 0, 0xFFFF); GroupI(4, 2, 0xFFFF);
                    GroupI(4, 9, 0xFFFF0000); GroupI(4, 15, 0xFFFF0000);
                    RR(0x09, 9, 0); RR(0x09, 15, 2);
                    break;
                case 32: Mov(0, 0); Mov(2, 2); break;
            }
            // Arithmetic flags are undefined by DIV/IDIV. Preserve the guest
            // flags on success and retain all pre-instruction state on #DE.
            RestoreFlags(); int done = Jump();
            Patch(zero, Position); if (overflow >= 0) Patch(overflow, Position); Patch(range, Position);
            Mov(0, 9); Mov(2, 15); MovI(15, pc); Charge(retired); Exit(CPU.DivideFault);
            Patch(done, Position);
        }
        private void LoadOperand(in Assembly.ICacheEntry op, uint pc, int retired)
        {
            if (op.Memory != 0)
            {
                EffectiveAddress(op); CheckData(op, pc, op.Width / 8, retired);
                MemoryOp(0x8B, 10, op.Width, false);
            }
            else Mov(10, Map(op.Rm, op.Width), op.Width);
        }
        private void AdvanceStack(int amount)
        {
            if (amount is >= -128 and <= 127) Emit(0x45, 0x8D, 0x40, unchecked((byte)amount)); // LEA R8D,[R8+n]
            else { Emit(0x45, 0x8D, 0x80); U32((uint)amount); }
        }
    }
}
