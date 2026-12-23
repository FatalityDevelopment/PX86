using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using OpIndexes = global::PX86.VR4300.OpIndexes;
    using ICacheEntry = global::PX86.VR4300.ICacheEntry;

    public static unsafe partial class JITx86_VR4300
    {
        // The emitters are the interpreter's instructions (CPU/Instructions.cs) in x64:
        // every register is the full 64-bit CPU.Register, every 32-bit result is
        // sign-extended, and each fault is the interpreter's exception code taken at the
        // faulting instruction.
        internal static X86InstructionSet CreateVR4300InstructionSet()
        {
            X86InstructionSet s = new X86InstructionSet("VR4300", 256);

            s.Set(OpIndexes.ASM_ADD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAdd32(x, p, op.Rs, op.Rt, op.Rd, true, false));
            s.Set(OpIndexes.ASM_ADDU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAdd32(x, p, op.Rs, op.Rt, op.Rd, false, false));
            s.Set(OpIndexes.ASM_SUB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAdd32(x, p, op.Rs, op.Rt, op.Rd, true, true));
            s.Set(OpIndexes.ASM_SUBU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAdd32(x, p, op.Rs, op.Rt, op.Rd, false, true));
            s.Set(OpIndexes.ASM_DADD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAdd64(x, p, op.Rs, op.Rt, op.Rd, true, false); });
            s.Set(OpIndexes.ASM_DADDU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAdd64(x, p, op.Rs, op.Rt, op.Rd, false, false); });
            s.Set(OpIndexes.ASM_DSUB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAdd64(x, p, op.Rs, op.Rt, op.Rd, true, true); });
            s.Set(OpIndexes.ASM_DSUBU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAdd64(x, p, op.Rs, op.Rt, op.Rd, false, true); });
            s.Set(OpIndexes.ASM_ADDI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAddImm32(x, p, op.Rs, op.Rt, op.Imm, true));
            s.Set(OpIndexes.ASM_ADDIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAddImm32(x, p, op.Rs, op.Rt, op.Imm, false));
            s.Set(OpIndexes.ASM_DADDI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAddImm64(x, p, op.Rs, op.Rt, op.Imm, true); });
            s.Set(OpIndexes.ASM_DADDIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitAddImm64(x, p, op.Rs, op.Rt, op.Imm, false); });

            s.Set(OpIndexes.ASM_AND, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogic(x, p, op.Rs, op.Rt, op.Rd, 0));
            s.Set(OpIndexes.ASM_OR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogic(x, p, op.Rs, op.Rt, op.Rd, 1));
            s.Set(OpIndexes.ASM_XOR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogic(x, p, op.Rs, op.Rt, op.Rd, 2));
            s.Set(OpIndexes.ASM_NOR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogic(x, p, op.Rs, op.Rt, op.Rd, 3));
            s.Set(OpIndexes.ASM_ANDI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogicImm(x, p, op.Rs, op.Rt, op.uImm, 0));
            s.Set(OpIndexes.ASM_ORI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogicImm(x, p, op.Rs, op.Rt, op.uImm, 1));
            s.Set(OpIndexes.ASM_XORI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLogicImm(x, p, op.Rs, op.Rt, op.uImm, 2));
            s.Set(OpIndexes.ASM_LUI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                if (op.Rt != 0)
                    x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(op.Rt), (int)((uint)op.uImm << 16));
            });

            s.Set(OpIndexes.ASM_SLT, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLess(x, p, op.Rs, op.Rt, op.Rd, 0x9C));
            s.Set(OpIndexes.ASM_SLTU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLess(x, p, op.Rs, op.Rt, op.Rd, 0x92));
            s.Set(OpIndexes.ASM_SLTI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLessImm(x, p, op.Rs, op.Rt, op.Imm, 0x9C));
            s.Set(OpIndexes.ASM_SLTIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLessImm(x, p, op.Rs, op.Rt, op.Imm, 0x92));

            s.Set(OpIndexes.ASM_SLL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32(x, p, op.Rt, op.Rd, op.Sa, 0));
            s.Set(OpIndexes.ASM_SRL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32(x, p, op.Rt, op.Rd, op.Sa, 1));
            s.Set(OpIndexes.ASM_SRA, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32(x, p, op.Rt, op.Rd, op.Sa, 2));
            s.Set(OpIndexes.ASM_SLLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32V(x, p, op.Rs, op.Rt, op.Rd, 0));
            s.Set(OpIndexes.ASM_SRLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32V(x, p, op.Rs, op.Rt, op.Rd, 1));
            s.Set(OpIndexes.ASM_SRAV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift32V(x, p, op.Rs, op.Rt, op.Rd, 2));
            s.Set(OpIndexes.ASM_DSLL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa, 0); });
            s.Set(OpIndexes.ASM_DSRL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa, 1); });
            s.Set(OpIndexes.ASM_DSRA, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa, 2); });
            s.Set(OpIndexes.ASM_DSLL32, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa + 32, 0); });
            s.Set(OpIndexes.ASM_DSRL32, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa + 32, 1); });
            s.Set(OpIndexes.ASM_DSRA32, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64(x, p, op.Rt, op.Rd, op.Sa + 32, 2); });
            s.Set(OpIndexes.ASM_DSLLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64V(x, p, op.Rs, op.Rt, op.Rd, 0); });
            s.Set(OpIndexes.ASM_DSRLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64V(x, p, op.Rs, op.Rt, op.Rd, 1); });
            s.Set(OpIndexes.ASM_DSRAV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitShift64V(x, p, op.Rs, op.Rt, op.Rd, 2); });

            s.Set(OpIndexes.ASM_MULT, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMult32(x, p, op.Rs, op.Rt, true));
            s.Set(OpIndexes.ASM_MULTU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMult32(x, p, op.Rs, op.Rt, false));
            s.Set(OpIndexes.ASM_DMULT, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitMult64(x, p, op.Rs, op.Rt, true); });
            s.Set(OpIndexes.ASM_DMULTU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitMult64(x, p, op.Rs, op.Rt, false); });
            s.Set(OpIndexes.ASM_DIV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitDiv32(x, p, op.Rs, op.Rt, true));
            s.Set(OpIndexes.ASM_DIVU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitDiv32(x, p, op.Rs, op.Rt, false));
            s.Set(OpIndexes.ASM_DDIV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitDiv64(x, p, op.Rs, op.Rt, true); });
            s.Set(OpIndexes.ASM_DDIVU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitDiv64(x, p, op.Rs, op.Rt, false); });

            s.Set(OpIndexes.ASM_MFHI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMoveHiLo(x, p, op.Rd, 0, true));
            s.Set(OpIndexes.ASM_MFLO, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMoveHiLo(x, p, op.Rd, 1, true));
            s.Set(OpIndexes.ASM_MTHI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMoveHiLo(x, p, op.Rs, 0, false));
            s.Set(OpIndexes.ASM_MTLO, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMoveHiLo(x, p, op.Rs, 1, false));

            s.Set(OpIndexes.ASM_TEQ, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x84));
            s.Set(OpIndexes.ASM_TNE, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x85));
            s.Set(OpIndexes.ASM_TGE, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x8D));
            s.Set(OpIndexes.ASM_TGEU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x83));
            s.Set(OpIndexes.ASM_TLT, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x8C));
            s.Set(OpIndexes.ASM_TLTU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, op.Rt, 0, false, 0x82));
            s.Set(OpIndexes.ASM_TEQI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x84));
            s.Set(OpIndexes.ASM_TNEI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x85));
            s.Set(OpIndexes.ASM_TGEI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x8D));
            s.Set(OpIndexes.ASM_TGEIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x83));
            s.Set(OpIndexes.ASM_TLTI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x8C));
            s.Set(OpIndexes.ASM_TLTIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitTrap(x, p, op.Rs, 0, op.Imm, true, 0x82));

            s.Set(OpIndexes.ASM_SYNC, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { });
            // The decoded cache self-validates (CPU._ASM_CACHE): CACHE has no effect.
            s.Set(OpIndexes.ASM_CACHE, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { });
            s.Set(OpIndexes.ASM_SYSCALL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                X86BlockEmitter.EmitExceptionExitBlock(x, p, p.CurrentIndex, CPU.Syscall));
            s.Set(OpIndexes.ASM_BREAK, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                X86BlockEmitter.EmitExceptionExitBlock(x, p, p.CurrentIndex, CPU.Breakpoint));

            s.Set(OpIndexes.ASM_MFC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitMoveFromCop0(x, p, op.Rt, op.Rd, false); });
            s.Set(OpIndexes.ASM_DMFC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitMoveFromCop0(x, p, op.Rt, op.Rd, true); });
            s.Set(OpIndexes.ASM_MTC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitMoveToCop0(x, p, op.Rt, op.Rd, false); });
            s.Set(OpIndexes.ASM_DMTC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitMoveToCop0(x, p, op.Rt, op.Rd, true); });
            s.Set(OpIndexes.ASM_ERET, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitEret(x, p); });
            s.Set(OpIndexes.ASM_TLBP, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitTlbOp(x, p, OpIndexes.ASM_TLBP); });
            s.Set(OpIndexes.ASM_TLBR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitTlbOp(x, p, OpIndexes.ASM_TLBR); });
            s.Set(OpIndexes.ASM_TLBWI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitTlbOp(x, p, OpIndexes.ASM_TLBWI); });
            s.Set(OpIndexes.ASM_TLBWR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitCop0Usable(x, p); EmitTlbOp(x, p, OpIndexes.ASM_TLBWR); });

            s.Set(OpIndexes.ASM_LB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 8, true));
            s.Set(OpIndexes.ASM_LBU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 8, false));
            s.Set(OpIndexes.ASM_LH, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 16, true));
            s.Set(OpIndexes.ASM_LHU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 16, false));
            s.Set(OpIndexes.ASM_LW, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 32, true));
            s.Set(OpIndexes.ASM_LWU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitLoad(x, p, ref op, 32, false); });
            s.Set(OpIndexes.ASM_LD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitLoad(x, p, ref op, 64, false); });
            s.Set(OpIndexes.ASM_LWL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoadPartial(x, p, ref op, 32, true));
            s.Set(OpIndexes.ASM_LWR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoadPartial(x, p, ref op, 32, false));
            s.Set(OpIndexes.ASM_LDL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitLoadPartial(x, p, ref op, 64, true); });
            s.Set(OpIndexes.ASM_LDR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitLoadPartial(x, p, ref op, 64, false); });
            s.Set(OpIndexes.ASM_LL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSlowMemory(x, p, ref op, false));
            s.Set(OpIndexes.ASM_LLD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitSlowMemory(x, p, ref op, false); });
            s.Set(OpIndexes.ASM_SB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 8));
            s.Set(OpIndexes.ASM_SH, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 16));
            s.Set(OpIndexes.ASM_SW, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 32));
            s.Set(OpIndexes.ASM_SD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitStore(x, p, ref op, 64); });
            s.Set(OpIndexes.ASM_SWL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStorePartial(x, p, ref op, 32, true));
            s.Set(OpIndexes.ASM_SWR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStorePartial(x, p, ref op, 32, false));
            s.Set(OpIndexes.ASM_SDL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitStorePartial(x, p, ref op, 64, true); });
            s.Set(OpIndexes.ASM_SDR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitStorePartial(x, p, ref op, 64, false); });
            s.Set(OpIndexes.ASM_SC, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSlowMemory(x, p, ref op, true));
            s.Set(OpIndexes.ASM_SCD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => { EmitAllow64(x, p); EmitSlowMemory(x, p, ref op, true); });

            RegisterCop1(s);
            return s;
        }

        // TLB changes remap what follows them; the builder leaves the block after one.
        private static bool IsBlockEndingInstruction(ref ICacheEntry op)
        {
            switch (op.Index)
            {
                case OpIndexes.ASM_TLBR:
                case OpIndexes.ASM_TLBWI:
                case OpIndexes.ASM_TLBWR:
                    return true;
                case OpIndexes.ASM_MTC0:
                case OpIndexes.ASM_DMTC0:
                    return op.Rd == CPU.EntryHi;
                default:
                    return false;
            }
        }

        // ------------------------------------------------------------------
        // Register file helpers. $zero reads as 0; writes to it are dropped (the
        // interpreter rezeroes it after every instruction).

        private static void LoadGpr(X64Emitter x, X64RegPlan p, int reg, X64Reg dst)
        {
            if ((reg & 31) == 0)
                x.Xor32RegReg(dst, dst);
            else if (p.TryGetConstGpr(reg, out ulong value) &&
                     value == unchecked((ulong)(long)(int)value))
            {
                // MOV preserves flags; unlike $zero's existing XOR path, a known
                // value in a normal GPR cannot alter an in-flight condition.
                x.MovReg64Imm32(dst, unchecked((int)value));
            }
            else
                x.Mov64(dst, p.GPrBase, X64RegPlan.GprOffset(reg & 31));
        }

        // Deferred memory exits are emitted after the block, when the compile-time
        // constant map no longer represents the instruction that took the exit.
        // Always read the architectural register on these paths.
        private static void LoadGprUntracked(X64Emitter x, X64RegPlan p, int reg, X64Reg dst)
        {
            if ((reg & 31) == 0) x.Xor32RegReg(dst, dst);
            else x.Mov64(dst, p.GPrBase, X64RegPlan.GprOffset(reg & 31));
        }

        private static void StoreGpr(X64Emitter x, X64RegPlan p, int reg, X64Reg src)
        {
            if ((reg & 31) != 0)
                x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(reg & 31), src);
        }

        private static void StoreGprSext32(X64Emitter x, X64RegPlan p, int reg, X64Reg src)
        {
            if ((reg & 31) == 0) return;
            x.Movsxd32To64(src, src);
            x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(reg & 31), src);
        }

        // An exception taken at the instruction being emitted.
        private static void AddException(X64Emitter x, X64RegPlan p, int entry, int code, int coprocessor = 0)
        {
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = DeferredException, Entry = entry, FaultIndex = p.CurrentIndex,
                DelaySlot = p.EmittingDelaySlot, ExceptionCode = code, Reg = coprocessor
            });
        }

        // 64-bit operations in 32-bit user or supervisor mode.
        private static void EmitAllow64(X64Emitter x, X64RegPlan p)
        {
            x.CmpMem8Imm8(p.IsBranchingBase, RunStateAllow64, 0);
            AddException(x, p, x.JeRel32Placeholder(), CPU.InstructionModeViolation);
        }

        private static void EmitCop0Usable(X64Emitter x, X64RegPlan p)
        {
            x.CmpMem8Imm8(p.IsBranchingBase, RunStateCop0Usable, 0);
            AddException(x, p, x.JeRel32Placeholder(), CPU.CoprocessorUnusable);
        }

        // ------------------------------------------------------------------
        // ALU

        // Compile-time values are always written to the architectural GPR. The
        // native chain never relies on a delayed write when entering an exit.
        private static void EmitConstantGpr(X64Emitter x, X64RegPlan p, int reg, ulong value)
        {
            if (reg == 0) return;
            if (value == unchecked((ulong)(long)(int)value))
                x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(reg), unchecked((int)value));
            else
            {
                x.MovReg64Imm64(X64Reg.RAX, unchecked((long)value));
                StoreGpr(x, p, reg, X64Reg.RAX);
            }
        }

        private static void EmitAdd32(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, bool trap, bool subtract)
        {
            if (!trap && p.TryGetConstGpr(rs, out ulong left) && p.TryGetConstGpr(rt, out ulong right))
            {
                uint value = subtract ? unchecked((uint)left - (uint)right) : unchecked((uint)left + (uint)right);
                EmitConstantGpr(x, p, rd, unchecked((ulong)(long)(int)value));
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            bool useHotRs = !trap && previous != 0 && previous == rs;
            bool useHotRt = !trap && !subtract && previous != 0 && previous == rt;
            if (!useHotRs && !useHotRt)
                LoadGpr(x, p, rs, X64Reg.RAX);
            int other = !useHotRs && useHotRt ? rs : rt;
            if ((other & 31) == 0)
            {
                // An ADD/SUB with zero cannot overflow. For trapping instructions,
                // still update OF before the exception branch.
                if (trap) x.Add32Imm(X64Reg.RAX, 0);
            }
            else if (subtract)
                x.Sub32(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(other & 31));
            else
                x.Add32(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(other & 31));
            if (trap)
                AddException(x, p, x.JoRel32Placeholder(), CPU.Overflow);
            StoreGprSext32(x, p, rd, X64Reg.RAX);
            if (!trap && rd != 0 && p.AllowHotAluReuse)
                p.HotAluGpr = rd;
        }

        private static void EmitAdd64(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, bool trap, bool subtract)
        {
            if (!trap && p.TryGetConstGpr(rs, out ulong left) && p.TryGetConstGpr(rt, out ulong right))
            {
                EmitConstantGpr(x, p, rd, subtract ? unchecked(left - right) : unchecked(left + right));
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            bool useHotRs = !trap && previous != 0 && previous == rs;
            bool useHotRt = !trap && !subtract && previous != 0 && previous == rt;
            if (!useHotRs && !useHotRt)
                LoadGpr(x, p, rs, X64Reg.RAX);
            int other = !useHotRs && useHotRt ? rs : rt;
            if ((other & 31) == 0)
            {
                if (trap) x.Add64Imm(X64Reg.RAX, 0);
            }
            else if (subtract)
                x.Sub64(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(other & 31));
            else
                x.Add64(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(other & 31));
            if (trap)
                AddException(x, p, x.JoRel32Placeholder(), CPU.Overflow);
            StoreGpr(x, p, rd, X64Reg.RAX);
            if (!trap && rd != 0 && p.AllowHotAluReuse)
                p.HotAluGpr = rd;
        }

        private static void EmitAddImm32(X64Emitter x, X64RegPlan p, int rs, int rt, int imm, bool trap)
        {
            if (!trap && rt == 0)
            {
                p.HotAluGpr = 0;
                return;
            }
            if (!trap && p.TryGetConstGpr(rs, out ulong known))
            {
                uint value = unchecked((uint)known + (uint)imm);
                EmitConstantGpr(x, p, rt, unchecked((ulong)(long)(int)value));
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            if (trap || previous == 0 || previous != rs)
                LoadGpr(x, p, rs, X64Reg.RAX);
            x.Add32Imm(X64Reg.RAX, imm);
            if (trap)
                AddException(x, p, x.JoRel32Placeholder(), CPU.Overflow);
            StoreGprSext32(x, p, rt, X64Reg.RAX);
            if (!trap && rt != 0 && p.AllowHotAluReuse)
                p.HotAluGpr = rt;
        }

        private static void EmitAddImm64(X64Emitter x, X64RegPlan p, int rs, int rt, int imm, bool trap)
        {
            if (!trap && rt == 0)
            {
                p.HotAluGpr = 0;
                return;
            }
            if (!trap && p.TryGetConstGpr(rs, out ulong known))
            {
                EmitConstantGpr(x, p, rt, unchecked(known + (ulong)(long)imm));
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            if (trap || previous == 0 || previous != rs)
                LoadGpr(x, p, rs, X64Reg.RAX);
            x.Add64Imm(X64Reg.RAX, imm);
            if (trap)
                AddException(x, p, x.JoRel32Placeholder(), CPU.Overflow);
            StoreGpr(x, p, rt, X64Reg.RAX);
            if (!trap && rt != 0 && p.AllowHotAluReuse)
                p.HotAluGpr = rt;
        }

        private static void EmitLogic(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int kind)
        {
            if ((rd & 31) == 0) return;
            if (p.TryGetConstGpr(rs, out ulong left) && p.TryGetConstGpr(rt, out ulong right))
            {
                ulong value = kind switch
                {
                    0 => left & right,
                    1 => left | right,
                    2 => left ^ right,
                    _ => ~(left | right)
                };
                EmitConstantGpr(x, p, rd, value);
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            bool useHotRs = previous != 0 && previous == rs;
            bool useHotRt = previous != 0 && previous == rt;
            if (!useHotRs && !useHotRt)
                LoadGpr(x, p, rs, X64Reg.RAX);
            int other = !useHotRs && useHotRt ? rs : rt;
            if ((other & 31) == 0)
            {
                if (kind == 0) x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                else if (kind == 3) x.Not64(X64Reg.RAX);
            }
            else
            {
                int offset = X64RegPlan.GprOffset(other & 31);
                switch (kind)
                {
                    case 0: x.And64(X64Reg.RAX, p.GPrBase, offset); break;
                    case 1: x.Or64(X64Reg.RAX, p.GPrBase, offset); break;
                    case 2: x.Xor64(X64Reg.RAX, p.GPrBase, offset); break;
                    default: x.Or64(X64Reg.RAX, p.GPrBase, offset); x.Not64(X64Reg.RAX); break;
                }
            }
            StoreGpr(x, p, rd, X64Reg.RAX);
            if (rd != 0 && kind != 3 && p.AllowHotAluReuse)
                p.HotAluGpr = rd;
        }

        private static void EmitLogicImm(X64Emitter x, X64RegPlan p, int rs, int rt, ushort imm, int kind)
        {
            if ((rt & 31) == 0)
            {
                p.HotAluGpr = 0;
                return;
            }
            if (p.TryGetConstGpr(rs, out ulong known))
            {
                EmitConstantGpr(x, p, rt, kind switch
                {
                    0 => known & imm,
                    1 => known | imm,
                    _ => known ^ imm
                });
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            if (previous == 0 || previous != rs)
                LoadGpr(x, p, rs, X64Reg.RAX);
            switch (kind)
            {
                case 0: x.And64Imm(X64Reg.RAX, imm); break;
                case 1: x.Or64Imm(X64Reg.RAX, imm); break;
                default: x.Xor64Imm(X64Reg.RAX, imm); break;
            }
            StoreGpr(x, p, rt, X64Reg.RAX);
            if (p.AllowHotAluReuse)
                p.HotAluGpr = rt;
        }

        // SETcc opcode (second byte): 0x9C = SETL (signed), 0x92 = SETB (unsigned).
        private static void EmitSetLess(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, byte setcc)
        {
            if ((rd & 31) == 0) return;
            if (p.TryGetConstGpr(rs, out ulong left) && p.TryGetConstGpr(rt, out ulong right))
            {
                bool less = setcc == 0x9C ? (long)left < (long)right : left < right;
                EmitConstantGpr(x, p, rd, less ? 1UL : 0UL);
                return;
            }
            LoadGpr(x, p, rs, X64Reg.RAX);
            if ((rt & 31) == 0)
                x.Cmp64Imm(X64Reg.RAX, 0);
            else
                x.Cmp64(X64Reg.RAX, p.GPrBase, X64RegPlan.GprOffset(rt & 31));
            x.SetccReg8(setcc, X64Reg.RAX);
            x.Movzx32FromReg8(X64Reg.RAX, X64Reg.RAX);
            StoreGpr(x, p, rd, X64Reg.RAX);
        }

        private static void EmitSetLessImm(X64Emitter x, X64RegPlan p, int rs, int rt, int imm, byte setcc)
        {
            if ((rt & 31) == 0) return;
            if (p.TryGetConstGpr(rs, out ulong left))
            {
                bool less = setcc == 0x9C ? (long)left < imm : left < unchecked((ulong)(long)imm);
                EmitConstantGpr(x, p, rt, less ? 1UL : 0UL);
                return;
            }
            LoadGpr(x, p, rs, X64Reg.RAX);
            x.Cmp64Imm(X64Reg.RAX, imm);
            x.SetccReg8(setcc, X64Reg.RAX);
            x.Movzx32FromReg8(X64Reg.RAX, X64Reg.RAX);
            StoreGpr(x, p, rt, X64Reg.RAX);
        }

        // kind: 0 = left, 1 = logical right, 2 = arithmetic right.
        private static void EmitShift32(X64Emitter x, X64RegPlan p, int rt, int rd, int sa, int kind)
        {
            if ((rd & 31) == 0) return;
            if (p.TryGetConstGpr(rt, out ulong known))
            {
                uint shifted = kind == 0 ? unchecked((uint)known << sa) :
                    kind == 1 ? (uint)known >> sa : unchecked((uint)((int)known >> sa));
                EmitConstantGpr(x, p, rd, unchecked((ulong)(long)(int)shifted));
                return;
            }
            LoadGpr(x, p, rt, X64Reg.RAX);
            if (sa != 0)
            {
                if (kind == 0) x.Shl32Imm(X64Reg.RAX, (byte)sa);
                else if (kind == 1) x.Shr32Imm(X64Reg.RAX, (byte)sa);
                else x.Sar32Imm(X64Reg.RAX, (byte)sa);
            }
            StoreGprSext32(x, p, rd, X64Reg.RAX);
        }

        private static void EmitShift32V(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int kind)
        {
            if ((rd & 31) == 0) return;
            LoadGpr(x, p, rs, X64Reg.RCX);
            LoadGpr(x, p, rt, X64Reg.RAX);
            if (kind == 0) x.Shl32Cl(X64Reg.RAX);
            else if (kind == 1) x.Shr32Cl(X64Reg.RAX);
            else x.Sar32Cl(X64Reg.RAX);
            StoreGprSext32(x, p, rd, X64Reg.RAX);
        }

        private static void EmitShift64(X64Emitter x, X64RegPlan p, int rt, int rd, int sa, int kind)
        {
            if ((rd & 31) == 0) return;
            if (p.TryGetConstGpr(rt, out ulong known))
            {
                ulong shifted = kind == 0 ? known << sa :
                    kind == 1 ? known >> sa : unchecked((ulong)((long)known >> sa));
                EmitConstantGpr(x, p, rd, shifted);
                return;
            }
            LoadGpr(x, p, rt, X64Reg.RAX);
            if (sa != 0)
            {
                if (kind == 0) x.Shl64Imm(X64Reg.RAX, (byte)sa);
                else if (kind == 1) x.Shr64Imm(X64Reg.RAX, (byte)sa);
                else x.Sar64Imm(X64Reg.RAX, (byte)sa);
            }
            StoreGpr(x, p, rd, X64Reg.RAX);
        }

        private static void EmitShift64V(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int kind)
        {
            if ((rd & 31) == 0) return;
            LoadGpr(x, p, rs, X64Reg.RCX);
            LoadGpr(x, p, rt, X64Reg.RAX);
            if (kind == 0) x.Shl64Cl(X64Reg.RAX);
            else if (kind == 1) x.Shr64Cl(X64Reg.RAX);
            else x.Sar64Cl(X64Reg.RAX);
            StoreGpr(x, p, rd, X64Reg.RAX);
        }

        // HI = HIlo[0], LO = HIlo[1].
        private static void EmitMult32(X64Emitter x, X64RegPlan p, int rs, int rt, bool signed)
        {
            LoadGpr(x, p, rs, X64Reg.RAX);
            LoadGpr(x, p, rt, X64Reg.RCX);
            if (signed) x.Imul32Reg(X64Reg.RCX);
            else x.Mul32Reg(X64Reg.RCX);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Movsxd32To64(X64Reg.RDX, X64Reg.RDX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RAX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RDX);
        }

        private static void EmitMult64(X64Emitter x, X64RegPlan p, int rs, int rt, bool signed)
        {
            LoadGpr(x, p, rs, X64Reg.RAX);
            LoadGpr(x, p, rt, X64Reg.RCX);
            if (signed) x.Imul64Reg(X64Reg.RCX);
            else x.Mul64Reg(X64Reg.RCX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RAX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RDX);
        }

        // The interpreter's defined results: x / 0 leaves HI = x and LO = (x < 0 ? 1 : -1)
        // (unsigned: -1); MIN / -1 leaves HI = 0, LO = MIN.
        private static void EmitDiv32(X64Emitter x, X64RegPlan p, int rs, int rt, bool signed)
        {
            LoadGpr(x, p, rs, X64Reg.RAX);
            LoadGpr(x, p, rt, X64Reg.RCX);
            x.Test32RegReg(X64Reg.RCX, X64Reg.RCX);
            int byZero = x.JzRel32Placeholder();
            int minCase = 0;
            int notMin1 = 0, notMin2 = 0;
            if (signed)
            {
                x.Cmp32Imm(X64Reg.RCX, -1);
                notMin1 = x.JnzRel32Placeholder();
                x.Cmp32Imm(X64Reg.RAX, int.MinValue);
                minCase = x.JeRel32Placeholder();
                x.PatchRel32(notMin1, x.Position);
                x.Cdq();
                x.Idiv32Reg(X64Reg.RCX);
            }
            else
            {
                x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
                x.Div32Reg(X64Reg.RCX);
            }
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Movsxd32To64(X64Reg.RDX, X64Reg.RDX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RAX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RDX);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(byZero, x.Position);
            x.Movsxd32To64(X64Reg.RDX, X64Reg.RAX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RDX);
            x.MovReg64Imm32(X64Reg.RCX, -1);
            if (signed)
            {
                x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                int nonNegative = x.JgeRel32Placeholder();
                x.MovReg64Imm32(X64Reg.RCX, 1);
                x.PatchRel32(nonNegative, x.Position);
            }
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RCX);
            int done2 = x.JmpRel32Placeholder();

            if (signed)
            {
                x.PatchRel32(minCase, x.Position);
                x.MovMem64Imm32(p.HIloBase, X64RegPlan.HiLoOffset(0), 0);
                x.MovMem64Imm32(p.HIloBase, X64RegPlan.HiLoOffset(1), int.MinValue);
            }
            x.PatchRel32(done, x.Position);
            x.PatchRel32(done2, x.Position);
            _ = notMin2;
        }

        private static void EmitDiv64(X64Emitter x, X64RegPlan p, int rs, int rt, bool signed)
        {
            LoadGpr(x, p, rs, X64Reg.RAX);
            LoadGpr(x, p, rt, X64Reg.RCX);
            x.Test64RegReg(X64Reg.RCX, X64Reg.RCX);
            int byZero = x.JzRel32Placeholder();
            int minCase = 0;
            if (signed)
            {
                x.Cmp64Imm(X64Reg.RCX, -1);
                int notMinusOne = x.JnzRel32Placeholder();
                x.MovReg64Imm64(X64Reg.RDX, long.MinValue);
                x.Cmp64RegReg(X64Reg.RAX, X64Reg.RDX);
                minCase = x.JeRel32Placeholder();
                x.PatchRel32(notMinusOne, x.Position);
                x.Cqo();
                x.Idiv64Reg(X64Reg.RCX);
            }
            else
            {
                x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
                x.Div64Reg(X64Reg.RCX);
            }
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RAX);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RDX);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(byZero, x.Position);
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(0), X64Reg.RAX);
            x.MovReg64Imm32(X64Reg.RCX, -1);
            if (signed)
            {
                x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                int nonNegative = x.JgeRel32Placeholder();
                x.MovReg64Imm32(X64Reg.RCX, 1);
                x.PatchRel32(nonNegative, x.Position);
            }
            x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RCX);
            int done2 = x.JmpRel32Placeholder();

            if (signed)
            {
                x.PatchRel32(minCase, x.Position);
                x.MovMem64Imm32(p.HIloBase, X64RegPlan.HiLoOffset(0), 0);
                x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(1), X64Reg.RAX);
            }
            x.PatchRel32(done, x.Position);
            x.PatchRel32(done2, x.Position);
        }

        private static void EmitMoveHiLo(X64Emitter x, X64RegPlan p, int reg, int slot, bool fromHiLo)
        {
            if (fromHiLo)
            {
                if ((reg & 31) == 0) return;
                x.Mov64(X64Reg.RAX, p.HIloBase, X64RegPlan.HiLoOffset(slot));
                StoreGpr(x, p, reg, X64Reg.RAX);
            }
            else
            {
                LoadGpr(x, p, reg, X64Reg.RAX);
                x.MovMem64(p.HIloBase, X64RegPlan.HiLoOffset(slot), X64Reg.RAX);
            }
        }

        // Jcc opcode (second byte of 0F xx) that is taken when the trap fires.
        private static void EmitTrap(X64Emitter x, X64RegPlan p, int rs, int rt, int imm, bool immediate, byte jcc)
        {
            LoadGpr(x, p, rs, X64Reg.RAX);
            if (immediate)
                x.Cmp64Imm(X64Reg.RAX, imm);
            else
            {
                LoadGpr(x, p, rt, X64Reg.RCX);
                x.Cmp64RegReg(X64Reg.RAX, X64Reg.RCX);
            }
            AddException(x, p, x.JccRel32Placeholder(jcc), CPU.Trap);
        }

        // ------------------------------------------------------------------
        // COP0. COUNT lives in R15 as ticks and Random is folded from ticks on demand,
        // so their reads and writes go through the chain's routines.

        private static void EmitCallChainRoutine(X64Emitter x, IntPtr routine)
        {
            x.MovReg64Imm64(X64Reg.R9, (long)routine);
            x.CallReg(X64Reg.R9);
        }

        private static void EmitMoveFromCop0(X64Emitter x, X64RegPlan p, int rt, int rd, bool wide)
        {
            if (rd == CPU.Random)
                EmitCallChainRoutine(x, RandomSyncPtr);
            if ((rt & 31) == 0)
                return;
            if (rd == CPU.Count)
            {
                x.MovReg64Reg64(X64Reg.RAX, p.Count);
                x.Shr64Imm(X64Reg.RAX, 1);
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.RAX);
            }
            else
                x.Mov64(X64Reg.RAX, p.CPrBase, X64RegPlan.CprOffset(rd));
            if (wide) StoreGpr(x, p, rt, X64Reg.RAX);
            else StoreGprSext32(x, p, rt, X64Reg.RAX);
        }

        private static void EmitMoveToCop0(X64Emitter x, X64RegPlan p, int rt, int rd, bool wide)
        {
            ulong mask = CPU.CP0WriteMasks[rd & 31];
            if (rd == CPU.Wired || rd == CPU.Count)
                EmitCallChainRoutine(x, RandomSyncPtr);

            // value = MTC0 ? (long)GPr[rt].s32 : GPr[rt]
            if ((rt & 31) == 0) x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            else if (wide) x.Mov64(X64Reg.RDX, p.GPrBase, X64RegPlan.GprOffset(rt & 31));
            else x.Movsxd64FromMem32(X64Reg.RDX, p.GPrBase, X64RegPlan.GprOffset(rt & 31));

            if (mask != 0)
            {
                x.Mov64(X64Reg.RAX, p.CPrBase, X64RegPlan.CprOffset(rd));
                x.MovReg64Imm64(X64Reg.RCX, unchecked((long)~mask));
                x.And64RegReg(X64Reg.RAX, X64Reg.RCX);
                x.MovReg64Imm64(X64Reg.RCX, unchecked((long)mask));
                x.And64RegReg(X64Reg.RDX, X64Reg.RCX);
                x.Or64RegReg(X64Reg.RAX, X64Reg.RDX);
                x.MovMem64(p.CPrBase, X64RegPlan.CprOffset(rd), X64Reg.RAX);
            }

            switch (rd)
            {
                case CPU.Compare:
                    x.Mov64(X64Reg.RAX, p.CPrBase, X64RegPlan.CprOffset(CPU.Cause));
                    x.And64Imm(X64Reg.RAX, ~0x8000);
                    x.MovMem64(p.CPrBase, X64RegPlan.CprOffset(CPU.Cause), X64Reg.RAX);
                    EmitCallChainRoutine(x, CompareRefreshPtr);
                    EmitCallChainRoutine(x, InterruptCheckPtr);
                    break;
                case CPU.Wired:
                    x.MovMem64Imm32(p.CPrBase, X64RegPlan.CprOffset(CPU.Random), 31);
                    break;
                case CPU.Count:
                    // ticks = COUNT * 2 + phase: rebase R15 and everything measured in it.
                    x.Mov32(X64Reg.RAX, p.CPrBase, X64RegPlan.CprOffset(CPU.Count));
                    x.Add64RegReg(X64Reg.RAX, X64Reg.RAX);
                    x.MovReg32Reg32(X64Reg.RCX, p.Count);
                    x.And32Imm(X64Reg.RCX, 1);
                    x.Or64RegReg(X64Reg.RAX, X64Reg.RCX);
                    x.MovReg64Reg64(X64Reg.RCX, X64Reg.RAX);
                    x.Sub64RegReg(X64Reg.RCX, p.Count);
                    x.Mov64(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
                    x.Add64RegReg(X64Reg.RDX, X64Reg.RCX);
                    x.MovMem64(X64Reg.RSP, ChainCountStartRsp, X64Reg.RDX);
                    x.Mov64(X64Reg.RDX, X64Reg.RSP, ChainStopTickRsp);
                    x.Add64RegReg(X64Reg.RDX, X64Reg.RCX);
                    x.MovMem64(X64Reg.RSP, ChainStopTickRsp, X64Reg.RDX);
                    x.MovReg64Reg64(p.Count, X64Reg.RAX);
                    x.MovMem64(p.IsBranchingBase, RunStateRandomAnchor, p.Count);
                    EmitCallChainRoutine(x, CompareRefreshPtr);
                    EmitCallChainRoutine(x, InterruptCheckPtr);
                    break;
                case CPU.Status:
                    EmitCallChainRoutine(x, StatusRefreshPtr);
                    EmitCallChainRoutine(x, InterruptCheckPtr);
                    break;
                case CPU.Cause:
                    EmitCallChainRoutine(x, InterruptCheckPtr);
                    break;
                case CPU.EntryHi:
                    x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<void>)&TlbInvalidate);
                    x.CallReg(X64Reg.RAX);
                    break;
            }
        }

        // ERET: return to ErrorEPC (ERL) or EPC (EXL), clearing that level; LL breaks.
        private static void EmitEret(X64Emitter x, X64RegPlan p)
        {
            int status = X64RegPlan.CprOffset(CPU.Status);
            x.Mov64(X64Reg.RAX, p.CPrBase, status);
            x.Test32Imm(X64Reg.RAX, 4);
            int fromEpc = x.JzRel32Placeholder();
            x.Mov64(X64Reg.RCX, p.CPrBase, X64RegPlan.CprOffset(CPU.ErrorEPC));
            x.And64Imm(X64Reg.RAX, ~4);
            int join = x.JmpRel32Placeholder();
            x.PatchRel32(fromEpc, x.Position);
            x.Mov64(X64Reg.RCX, p.CPrBase, X64RegPlan.CprOffset(CPU.EPC));
            x.And64Imm(X64Reg.RAX, ~2);
            x.PatchRel32(join, x.Position);
            x.MovMem64(p.CPrBase, status, X64Reg.RAX);
            x.Shr64Imm(X64Reg.RCX, 2);
            x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RCX);
            x.MovMem8Imm8(p.IsBranchingBase, RunStateLinked, 0);
            EmitCallChainRoutine(x, StatusRefreshPtr);
            EmitCallChainRoutine(x, InterruptCheckPtr);
            X86BlockEmitter.EmitRetireCount(x, p);
            X86BlockEmitter.EmitReturnBlock(x, p, 0);
        }

        private static void EmitTlbOp(X64Emitter x, X64RegPlan p, int op)
        {
            if (op == OpIndexes.ASM_TLBWR)
                EmitCallChainRoutine(x, RandomSyncPtr);
            x.MovReg32Imm32(X64Reg.RCX, op);
            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<int, void>)&TlbOperation);
            x.CallReg(X64Reg.RAX);
        }

        // The TLB's entries and its host page map are the TLB model's (Memory/TLB).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void TlbInvalidate()
        {
            _cpu.tlb.Refresh();
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void TlbOperation(int op)
        {
            CPU cpu = _cpu;
            ulong* cpr = cpu.CPr;
            switch (op)
            {
                case OpIndexes.ASM_TLBP:
                {
                    cpr[CPU.Index] = 0x80000000;
                    ulong requested = cpr[CPU.EntryHi];
                    for (int i = 0; i < cpu.tlb.Entries.Length; i++)
                    {
                        ref TLB.Entry entry = ref cpu.tlb.Entries[i];
                        if (entry.Defined == 0) continue;
                        ulong mask = (ulong)entry.PageMask | 0x1fff;
                        if ((entry.EntryHi & ~(mask | 0xffUL)) != (requested & ~(mask | 0xffUL)))
                            continue;
                        bool global = (entry.EntryLo0 & entry.EntryLo1 & 1) != 0;
                        if (!global && (entry.EntryHi & 0xff) != (requested & 0xff))
                            continue;
                        cpr[CPU.Index] = (uint)i;
                        break;
                    }
                    return;
                }
                case OpIndexes.ASM_TLBR:
                {
                    ref TLB.Entry entry = ref cpu.tlb.Entries[cpr[CPU.Index] & 31];
                    cpr[CPU.PageMask] = entry.PageMask;
                    cpr[CPU.EntryHi] = entry.EntryHi & ~(ulong)entry.PageMask;
                    cpr[CPU.EntryLo0] = entry.EntryLo0;
                    cpr[CPU.EntryLo1] = entry.EntryLo1;
                    cpu.tlb.Refresh();
                    return;
                }
                default:
                {
                    ulong slot = op == OpIndexes.ASM_TLBWI ? cpr[CPU.Index] : cpr[CPU.Random];
                    ref TLB.Entry entry = ref cpu.tlb.Entries[slot & 31];
                    entry.PageMask = (uint)cpr[CPU.PageMask] & 0x01ffe000;
                    entry.EntryHi = cpr[CPU.EntryHi] & 0xc00000ffffffe0ff & ~(ulong)entry.PageMask;
                    entry.EntryLo0 = (uint)cpr[CPU.EntryLo0] & 0x03ffffff;
                    entry.EntryLo1 = (uint)cpr[CPU.EntryLo1] & 0x03ffffff;
                    entry.Defined = 1;
                    cpu.tlb.Refresh();
                    return;
                }
            }
        }

        // ------------------------------------------------------------------
        // Loads and stores. The common case -- a 32-bit compatibility address on a
        // present, valid, accessible RDRAM page -- runs inline against the host page
        // map (RBP). RDRAM is stored as native 32-bit words: byte lane ^3, halfword ^2,
        // and a doubleword is its high word first. Everything else (hardware, the SP
        // memories, ROM, misalignment, TLB faults, LL/SC) takes the slow path, which
        // performs the access through the bus exactly as the interpreter does.

        // RCX = the 64-bit effective address. Jumps to a slow path unless it is a
        // compatibility address (and aligned to alignMask + 1). RAX = &map entry.
        private static void EmitAddressAndPage(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int alignMask, int slowKind)
        {
            // A compile-time address can skip the GPR load, 64-bit compatibility
            // test and alignment branch. The live page flags must still be checked:
            // TLB mappings, permissions and invalidation are runtime state.
            bool constantAddress = p.TryGetConstGpr(op.Rs, out ulong baseAddress);
            ulong address = unchecked(baseAddress + (ulong)(long)op.Imm);
            bool directAddress = constantAddress &&
                address == unchecked((ulong)(long)(int)address) &&
                (((uint)address & (uint)alignMask) == 0);
            int wide = 0;
            int misaligned = 0;
            if (directAddress)
            {
                x.MovReg32Imm32(X64Reg.RCX, unchecked((int)address));
                // This guest page number is known for the entire compiled block.
                // Its map entry is stable even when TLB permissions or backing
                // change; those live flags are still checked immediately below.
                long entry = MapTablePtr + ((long)((uint)address >> 12) << 4);
                x.MovReg64Imm64(X64Reg.RAX, entry);
            }
            else
            {
                LoadGpr(x, p, op.Rs, X64Reg.RCX);
                if (op.Imm != 0)
                    x.Add64Imm(X64Reg.RCX, op.Imm);
                x.Movsxd32To64(X64Reg.RAX, X64Reg.RCX);
                x.Cmp64RegReg(X64Reg.RAX, X64Reg.RCX);
                wide = x.JnzRel32Placeholder();
                if (alignMask != 0)
                {
                    x.Test32Imm(X64Reg.RCX, alignMask);
                    misaligned = x.JnzRel32Placeholder();
                }
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
                x.Shr32Imm(X64Reg.RAX, 12);
                x.Shl64Imm(X64Reg.RAX, 4);
                x.Add64RegReg(X64Reg.RAX, p.TlbMapBase);
            }
            x.Mov32(X64Reg.RDX, X64Reg.RAX, MapEntryFlagsOffset);
            bool store = slowKind == DeferredStoreSlow;
            x.And32(X64Reg.RDX, p.IsBranchingBase, store ? RunStateStoreMask : RunStateLoadMask);
            x.Cmp32(X64Reg.RDX, p.IsBranchingBase, store ? RunStateStoreExpect : RunStateLoadExpect);
            int notFast = x.JnzRel32Placeholder();
            _slowEntry0 = wide;
            _slowEntry1 = misaligned;
            _slowEntry2 = notFast;
        }

        [ThreadStatic] private static int _slowEntry0, _slowEntry1, _slowEntry2;

        // The slow path of the instruction just emitted, resuming at the current position.
        private static void AddSlowPath(X64Emitter x, X64RegPlan p, ref ICacheEntry op, byte kind)
        {
            int resume = x.Position;
            if (_slowEntry0 != 0)
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = kind, Entry = _slowEntry0, Entry1 = _slowEntry1, Resume = resume,
                    FaultIndex = p.CurrentIndex, DelaySlot = p.EmittingDelaySlot,
                    Op = op.Index, Base = op.Rs, Imm = op.Imm, Reg = op.Rt
                });
            if (_slowEntry2 != 0)
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = kind, Entry = _slowEntry2, Resume = resume,
                    FaultIndex = p.CurrentIndex, DelaySlot = p.EmittingDelaySlot,
                    Op = op.Index, Base = op.Rs, Imm = op.Imm, Reg = op.Rt
                });
            _slowEntry0 = _slowEntry1 = _slowEntry2 = 0;
        }

        // Polling loops read VI_CURRENT and PI_STATUS through constant
        // KSEG0/KSEG1 addresses, millions of times a second. Those registers are plain
        // words whose reads have no side effects (VI and PI advance only between
        // CPU slices), so the load reads the word itself instead of leaving compiled
        // code for MemoryLoad -> Read_CPU -> Translate -> ReadHardware. SP_STATUS is
        // not read here: the RSP runs behind the CPU within a slice, and the bus brings
        // it up to the reading instruction first. The page's live flags are still tested: a mode that cannot reach the kernel segments takes
        // the ordinary slow path and raises its exception there.
        private static uint* HardwareRegisterWord(uint physical)
        {
            Bus bus = _cpu.bus;
            if (physical - 0x04400000u < (uint)bus.vi.Registers.Length * 4)
                return (uint*)Unsafe.AsPointer(ref bus.vi.Registers[(physical - 0x04400000u) >> 2]);
            if (physical - 0x04600000u < (uint)bus.pi.Registers.Length * 4)
                return (uint*)Unsafe.AsPointer(ref bus.pi.Registers[(physical - 0x04600000u) >> 2]);
            return null;
        }

        private static bool TryEmitHardwareRegisterLoad(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool signExtend)
        {
            if (!p.TryGetConstGpr(op.Rs, out ulong baseAddress))
                return false;
            ulong address = unchecked(baseAddress + (ulong)(long)op.Imm);
            if (address < 0xffffffff80000000UL || address >= 0xffffffffc0000000UL || (address & 3) != 0)
                return false;
            uint* word = HardwareRegisterWord((uint)address & 0x1fffffffu);
            if (word == null)
                return false;
            // The RDRAM fast path's test with the backing type Hardware (0) in place of
            // BackingRAM (1): present, valid and accessible in the current mode.
            x.MovReg64Imm64(X64Reg.RAX, MapTablePtr + ((long)((uint)address >> 12) << 4));
            x.Mov32(X64Reg.RDX, X64Reg.RAX, MapEntryFlagsOffset);
            x.And32(X64Reg.RDX, p.IsBranchingBase, RunStateLoadMask);
            x.Add32Imm(X64Reg.RDX, 0x10000);
            x.Cmp32(X64Reg.RDX, p.IsBranchingBase, RunStateLoadExpect);
            int notFast = x.JnzRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RAX, (long)word);
            if (signExtend) x.Movsxd64FromMem32(X64Reg.RAX, X64Reg.RAX, 0);
            else x.Mov32(X64Reg.RAX, X64Reg.RAX, 0);
            StoreGpr(x, p, op.Rt, X64Reg.RAX);
            _slowEntry0 = 0;
            _slowEntry1 = 0;
            _slowEntry2 = notFast;
            AddSlowPath(x, p, ref op, DeferredLoadSlow);
            return true;
        }

        // The slow path's native front for a word load whose address is only known at
        // run time (a polling loop's base register set in an earlier block). RCX = the
        // effective address. Reads the same registers as HardwareRegisterWord and
        // jumps to resume; any other address falls through to MemoryLoad. Clobbers
        // RAX and RDX.
        private static void EmitHardwareRegisterSlowLoad(X64Emitter x, X64RegPlan p, bool signExtend, int rt, int resume)
        {
            Bus bus = _cpu.bus;
            // A sign-extended, word-aligned KSEG0/KSEG1 address.
            x.Movsxd32To64(X64Reg.RDX, X64Reg.RCX);
            x.Cmp64RegReg(X64Reg.RDX, X64Reg.RCX);
            int notCompatible = x.JnzRel32Placeholder();
            x.Test32Imm(X64Reg.RCX, 3);
            int misaligned = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.Add32Imm(X64Reg.RDX, int.MinValue);
            x.Cmp32Imm(X64Reg.RDX, 0x40000000);
            int notKernelSegment = x.JaeRel32Placeholder();
            // The page is a present, valid Hardware page in the current mode.
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.Shr32Imm(X64Reg.RDX, 12);
            x.Shl64Imm(X64Reg.RDX, 4);
            x.Add64RegReg(X64Reg.RDX, p.TlbMapBase);
            x.Mov32(X64Reg.RDX, X64Reg.RDX, MapEntryFlagsOffset);
            x.And32(X64Reg.RDX, p.IsBranchingBase, RunStateLoadMask);
            x.Add32Imm(X64Reg.RDX, 0x10000);
            x.Cmp32(X64Reg.RDX, p.IsBranchingBase, RunStateLoadExpect);
            int notHardware = x.JnzRel32Placeholder();
            // VI and PI register words, then SP_STATUS.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, 0x1fffffff);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.Add32Imm(X64Reg.RDX, -0x04400000);
            x.Cmp32Imm(X64Reg.RDX, bus.vi.Registers.Length * 4);
            int isVi = x.JbRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.Add32Imm(X64Reg.RDX, -0x04600000);
            x.Cmp32Imm(X64Reg.RDX, bus.pi.Registers.Length * 4);
            int isPi = x.JbRel32Placeholder();
            // Anything else (SP_STATUS included: the bus first synchronizes the RSP
            // to this instruction) goes to MemoryLoad.
            int notStatus = x.JmpRel32Placeholder();
            x.PatchRel32(isVi, x.Position);
            x.MovReg64Imm64(X64Reg.RAX, (long)Unsafe.AsPointer(ref bus.vi.Registers[0]));
            int haveVi = x.JmpRel32Placeholder();
            x.PatchRel32(isPi, x.Position);
            x.MovReg64Imm64(X64Reg.RAX, (long)Unsafe.AsPointer(ref bus.pi.Registers[0]));
            x.PatchRel32(haveVi, x.Position);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RDX);
            if (signExtend) x.Movsxd64FromMem32(X64Reg.RAX, X64Reg.RAX, 0);
            else x.Mov32(X64Reg.RAX, X64Reg.RAX, 0);
            StoreGpr(x, p, rt, X64Reg.RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), resume);
            int toBus = x.Position;
            x.PatchRel32(notCompatible, toBus);
            x.PatchRel32(misaligned, toBus);
            x.PatchRel32(notKernelSegment, toBus);
            x.PatchRel32(notHardware, toBus);
            x.PatchRel32(notStatus, toBus);
        }

        private static void EmitLoad(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool signExtend, bool fpu = false)
        {
            if (bits == 32 && !fpu && TryEmitHardwareRegisterLoad(x, p, ref op, signExtend))
                return;
            EmitAddressAndPage(x, p, ref op, (bits >> 3) - 1, DeferredLoadSlow);
            x.Mov64(X64Reg.RAX, X64Reg.RAX, MapEntryMemoryOffset);
            x.And32Imm(X64Reg.RCX, 0xfff);
            switch (bits)
            {
                case 8:
                    x.Xor32Imm(X64Reg.RCX, 3);
                    if (signExtend) x.Movsx64FromMem8BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    else x.Movzx32FromMem8BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    break;
                case 16:
                    x.Xor32Imm(X64Reg.RCX, 2);
                    if (signExtend) x.Movsx64FromMem16BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    else x.Movzx32FromMem16BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    break;
                case 32:
                    if (signExtend) x.Movsxd64FromMem32BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    else x.Mov32BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    break;
                default:
                    x.Mov64BaseIndex(X64Reg.RAX, X64Reg.RAX, X64Reg.RCX);
                    x.Rol64Imm(X64Reg.RAX, 32);
                    break;
            }
            if (fpu) EmitStoreFpr(x, p, op.Rt, bits == 64, X64Reg.RAX);
            else StoreGpr(x, p, op.Rt, X64Reg.RAX);
            AddSlowPath(x, p, ref op, DeferredLoadSlow);
        }

        // LWL/LWR/LDL/LDR: merge the aligned word's bytes into rt.
        //   left:  value = (W << sh) | (rt & ~(-1 << sh)),        sh = (a & n) * 8
        //   right: value = (W >> sh) | (rt & ~(-1 >>> sh)),       sh = (n - (a & n)) * 8
        private static void EmitLoadPartial(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool left)
        {
            EmitAddressAndPage(x, p, ref op, 0, DeferredLoadSlow);
            int laneMask = (bits >> 3) - 1;
            x.Mov64(X64Reg.RAX, X64Reg.RAX, MapEntryMemoryOffset);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.And32Imm(X64Reg.RCX, 0xfff & ~laneMask);
            if (bits == 32) x.Mov32BaseIndex(X64Reg.R8, X64Reg.RAX, X64Reg.RCX);
            else { x.Mov64BaseIndex(X64Reg.R8, X64Reg.RAX, X64Reg.RCX); x.Rol64Imm(X64Reg.R8, 32); }
            // CL = shift
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.And32Imm(X64Reg.RCX, laneMask);
            if (!left) x.Xor32Imm(X64Reg.RCX, laneMask);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            LoadGpr(x, p, op.Rt, X64Reg.RAX);
            if (bits == 32)
            {
                if (left) { x.Shl32Cl(X64Reg.R8); x.Shl32Cl(X64Reg.R9); }
                else { x.Shr32Cl(X64Reg.R8); x.Shr32Cl(X64Reg.R9); }
                x.Not32(X64Reg.R9);
                x.And32RegReg(X64Reg.RAX, X64Reg.R9);
                x.Or32RegReg(X64Reg.RAX, X64Reg.R8);
                StoreGprSext32(x, p, op.Rt, X64Reg.RAX);
            }
            else
            {
                if (left) { x.Shl64Cl(X64Reg.R8); x.Shl64Cl(X64Reg.R9); }
                else { x.Shr64Cl(X64Reg.R8); x.Shr64Cl(X64Reg.R9); }
                x.Not64(X64Reg.R9);
                x.And64RegReg(X64Reg.RAX, X64Reg.R9);
                x.Or64RegReg(X64Reg.RAX, X64Reg.R8);
                StoreGpr(x, p, op.Rt, X64Reg.RAX);
            }
            AddSlowPath(x, p, ref op, DeferredLoadSlow);
        }

        // After the page test: RAX = &map entry, RCX = the address. Leaves RAX = the
        // page's host memory, RCX = the offset in the page, and runs the invalidation
        // footer first when a word written holds decoded code.
        private static void EmitStoreTarget(X64Emitter x, X64RegPlan p, int words, int laneMask)
        {
            x.And32Imm(X64Reg.RCX, 0xfff & ~laneMask);
            x.Mov32(X64Reg.RDX, X64Reg.RAX, MapEntryPhysicalOffset);
            x.Or32RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Shr32Imm(X64Reg.RDX, 2);
            x.MovReg64Imm64(X64Reg.R8, (long)CodeValid);
            if (words == 2) x.Movzx32FromMem16BaseIndex(X64Reg.R8, X64Reg.R8, X64Reg.RDX);
            else x.Movzx32FromMem8BaseIndex(X64Reg.R8, X64Reg.R8, X64Reg.RDX);
            x.Test32RegReg(X64Reg.R8, X64Reg.R8);
            int code = x.JnzRel32Placeholder();
            int back = x.Position;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = DeferredInvalidate, Entry = code, Resume = back, Bits = words
            });
            x.Mov64(X64Reg.RAX, X64Reg.RAX, MapEntryMemoryOffset);
        }

        private static void EmitStore(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool fpu = false)
        {
            EmitAddressAndPage(x, p, ref op, (bits >> 3) - 1, DeferredStoreSlow);
            int lane = (bits >> 3) - 1;
            // The lane bits stay in the offset (the byte/halfword lane swap uses them).
            x.And32Imm(X64Reg.RCX, 0xfff);
            x.Mov32(X64Reg.RDX, X64Reg.RAX, MapEntryPhysicalOffset);
            x.Or32RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Shr32Imm(X64Reg.RDX, 2);
            x.MovReg64Imm64(X64Reg.R8, (long)CodeValid);
            if (bits == 64) x.Movzx32FromMem16BaseIndex(X64Reg.R8, X64Reg.R8, X64Reg.RDX);
            else x.Movzx32FromMem8BaseIndex(X64Reg.R8, X64Reg.R8, X64Reg.RDX);
            x.Test32RegReg(X64Reg.R8, X64Reg.R8);
            int code = x.JnzRel32Placeholder();
            int back = x.Position;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = DeferredInvalidate, Entry = code, Resume = back, Bits = bits == 64 ? 2 : 1
            });
            x.Mov64(X64Reg.RAX, X64Reg.RAX, MapEntryMemoryOffset);
            if (fpu) EmitLoadFpr(x, p, op.Rt, bits == 64, X64Reg.R8);
            else LoadGpr(x, p, op.Rt, X64Reg.R8);
            switch (bits)
            {
                case 8:
                    x.Xor32Imm(X64Reg.RCX, 3);
                    x.MovMem8FromReg8BaseIndex(X64Reg.RAX, X64Reg.RCX, X64Reg.R8);
                    break;
                case 16:
                    x.Xor32Imm(X64Reg.RCX, 2);
                    x.MovMem16FromReg16BaseIndex(X64Reg.RAX, X64Reg.RCX, X64Reg.R8);
                    break;
                case 32:
                    x.MovMem32BaseIndex(X64Reg.RAX, X64Reg.RCX, X64Reg.R8);
                    break;
                default:
                    x.Rol64Imm(X64Reg.R8, 32);
                    x.MovMem64BaseIndex(X64Reg.RAX, X64Reg.RCX, X64Reg.R8);
                    break;
            }
            _ = lane;
            x.MovMem8Imm8(p.IsBranchingBase, RunStateLinked, 0);
            AddSlowPath(x, p, ref op, DeferredStoreSlow);
        }

        // SWL/SWR/SDL/SDR: merge rt's bytes into the aligned word.
        //   left:  W = (W & ~(-1 >>> sh)) | (rt >>> sh),          sh = (a & n) * 8
        //   right: W = (W & ~(-1 << sh)) | (rt << sh),            sh = (n - (a & n)) * 8
        private static void EmitStorePartial(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool left)
        {
            EmitAddressAndPage(x, p, ref op, 0, DeferredStoreSlow);
            int laneMask = (bits >> 3) - 1;
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);   // the unaligned address's lanes
            EmitStoreTarget(x, p, bits == 64 ? 2 : 1, laneMask);
            // RAX = memory, RCX = aligned offset.
            if (bits == 32) x.Mov32BaseIndex(X64Reg.R8, X64Reg.RAX, X64Reg.RCX);
            else { x.Mov64BaseIndex(X64Reg.R8, X64Reg.RAX, X64Reg.RCX); x.Rol64Imm(X64Reg.R8, 32); }
            x.MovReg64Reg64(X64Reg.R11, X64Reg.RCX);   // keep the offset; CL is the shift
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.R10);
            x.And32Imm(X64Reg.RCX, laneMask);
            if (!left) x.Xor32Imm(X64Reg.RCX, laneMask);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            LoadGpr(x, p, op.Rt, X64Reg.RDX);
            if (bits == 32)
            {
                if (left) { x.Shr32Cl(X64Reg.R9); x.Shr32Cl(X64Reg.RDX); }
                else { x.Shl32Cl(X64Reg.R9); x.Shl32Cl(X64Reg.RDX); }
                x.Not32(X64Reg.R9);
                x.And32RegReg(X64Reg.R8, X64Reg.R9);
                x.Or32RegReg(X64Reg.R8, X64Reg.RDX);
                x.MovMem32BaseIndex(X64Reg.RAX, X64Reg.R11, X64Reg.R8);
            }
            else
            {
                if (left) { x.Shr64Cl(X64Reg.R9); x.Shr64Cl(X64Reg.RDX); }
                else { x.Shl64Cl(X64Reg.R9); x.Shl64Cl(X64Reg.RDX); }
                x.Not64(X64Reg.R9);
                x.And64RegReg(X64Reg.R8, X64Reg.R9);
                x.Or64RegReg(X64Reg.R8, X64Reg.RDX);
                x.Rol64Imm(X64Reg.R8, 32);
                x.MovMem64BaseIndex(X64Reg.RAX, X64Reg.R11, X64Reg.R8);
            }
            x.MovMem8Imm8(p.IsBranchingBase, RunStateLinked, 0);
            AddSlowPath(x, p, ref op, DeferredStoreSlow);
        }

        // LL/LLD/SC/SCD always go through the bus (the link address is physical).
        private static void EmitSlowMemory(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool store)
        {
            int slow = x.JmpRel32Placeholder();
            _slowEntry0 = slow;
            _slowEntry1 = 0;
            _slowEntry2 = 0;
            AddSlowPath(x, p, ref op, store ? DeferredStoreSlow : DeferredLoadSlow);
        }

        // The bus access of a load the inline path refused: CPU/Instructions.cs's own
        // sequence, result to rt. 0, the exception code, or < 0 for a failure.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int MemoryLoad(ulong address, int op, int rt)
        {
            CPU cpu = _cpu;
            Bus bus = cpu.bus;
            CPU.Register* gpr = cpu.GPr;
            int result;
            switch (op)
            {
                case OpIndexes.ASM_LB:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 8)) != 0) return result;
                    gpr[rt].u64 = unchecked((ulong)(long)(sbyte)gpr[CPU.DATA].u64);
                    break;
                case OpIndexes.ASM_LBU:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 8)) != 0) return result;
                    gpr[rt].u64 = gpr[CPU.DATA].u64;
                    break;
                case OpIndexes.ASM_LH:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 16)) != 0) return result;
                    gpr[rt].u64 = unchecked((ulong)(long)(short)gpr[CPU.DATA].u64);
                    break;
                case OpIndexes.ASM_LHU:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 16)) != 0) return result;
                    gpr[rt].u64 = gpr[CPU.DATA].u64;
                    break;
                case OpIndexes.ASM_LW:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 32)) != 0) return result;
                    gpr[rt].u64 = unchecked((ulong)(long)(int)gpr[CPU.DATA].u64);
                    break;
                case OpIndexes.ASM_LWU:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 32)) != 0) return result;
                    gpr[rt].u64 = gpr[CPU.DATA].u64;
                    break;
                case OpIndexes.ASM_LD:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 64)) != 0) return result;
                    gpr[rt].u64 = gpr[CPU.DATA].u64;
                    break;
                case OpIndexes.ASM_LL:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 32, linked: true)) != 0) return result;
                    gpr[rt].u64 = unchecked((ulong)(long)gpr[CPU.DATA].s32);
                    break;
                case OpIndexes.ASM_LLD:
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 64, linked: true)) != 0) return result;
                    gpr[rt].u64 = gpr[CPU.DATA].u64;
                    break;
                case OpIndexes.ASM_LWL:
                case OpIndexes.ASM_LWR:
                {
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 32, unaligned: true)) != 0) return result;
                    uint value;
                    if (op == OpIndexes.ASM_LWL)
                    {
                        int shift = (int)(address & 3) * 8;
                        uint preserved = shift == 0 ? 0 : gpr[rt].u32 & (uint.MaxValue >> (32 - shift));
                        value = (gpr[CPU.DATA].u32 << shift) | preserved;
                    }
                    else
                    {
                        int shift = (3 - (int)(address & 3)) * 8;
                        uint preserved = shift == 0 ? 0 : gpr[rt].u32 & (uint.MaxValue << (32 - shift));
                        value = (gpr[CPU.DATA].u32 >> shift) | preserved;
                    }
                    gpr[rt].u64 = unchecked((ulong)(long)(int)value);
                    break;
                }
                case OpIndexes.ASM_LDL:
                case OpIndexes.ASM_LDR:
                {
                    if ((result = bus.Read_CPU(cpu, address, CPU.DATA, 64, unaligned: true)) != 0) return result;
                    if (op == OpIndexes.ASM_LDL)
                    {
                        int shift = (int)(address & 7) * 8;
                        ulong preserved = shift == 0 ? 0 : gpr[rt].u64 & (ulong.MaxValue >> (64 - shift));
                        gpr[rt].u64 = (gpr[CPU.DATA].u64 << shift) | preserved;
                    }
                    else
                    {
                        int shift = (7 - (int)(address & 7)) * 8;
                        ulong preserved = shift == 0 ? 0 : gpr[rt].u64 & (ulong.MaxValue << (64 - shift));
                        gpr[rt].u64 = (gpr[CPU.DATA].u64 >> shift) | preserved;
                    }
                    break;
                }
                default:
                    return MemoryLoadCop1(cpu, address, op, rt);
            }
            gpr[0].u64 = 0;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int MemoryStore(ulong address, int op, int rt)
        {
            CPU cpu = _cpu;
            Bus bus = cpu.bus;
            CPU.Register* gpr = cpu.GPr;
            int result;
            switch (op)
            {
                case OpIndexes.ASM_SB: result = bus.Write_CPU(cpu, address, rt, 8); break;
                case OpIndexes.ASM_SH: result = bus.Write_CPU(cpu, address, rt, 16); break;
                case OpIndexes.ASM_SW: result = bus.Write_CPU(cpu, address, rt, 32); break;
                case OpIndexes.ASM_SD: result = bus.Write_CPU(cpu, address, rt, 64); break;
                case OpIndexes.ASM_SC: result = bus.Write_CPU(cpu, address, rt, 32, conditional: true); break;
                case OpIndexes.ASM_SCD: result = bus.Write_CPU(cpu, address, rt, 64, conditional: true); break;
                case OpIndexes.ASM_SWL:
                {
                    int shift = (int)(address & 3) * 8;
                    gpr[CPU.DATA].u64 = gpr[rt].u32 >> shift;
                    result = bus.Write_CPU(cpu, address, CPU.DATA, 32, writeMask: uint.MaxValue >> shift);
                    break;
                }
                case OpIndexes.ASM_SWR:
                {
                    int shift = (3 - (int)(address & 3)) * 8;
                    gpr[CPU.DATA].u64 = gpr[rt].u32 << shift;
                    result = bus.Write_CPU(cpu, address, CPU.DATA, 32, writeMask: uint.MaxValue << shift);
                    break;
                }
                case OpIndexes.ASM_SDL:
                {
                    int shift = (int)(address & 7) * 8;
                    gpr[CPU.DATA].u64 = gpr[rt].u64 >> shift;
                    result = bus.Write_CPU(cpu, address, CPU.DATA, 64, writeMask: ulong.MaxValue >> shift);
                    break;
                }
                case OpIndexes.ASM_SDR:
                {
                    int shift = (7 - (int)(address & 7)) * 8;
                    gpr[CPU.DATA].u64 = gpr[rt].u64 << shift;
                    result = bus.Write_CPU(cpu, address, CPU.DATA, 64, writeMask: ulong.MaxValue << shift);
                    break;
                }
                default:
                    return MemoryStoreCop1(cpu, address, op, rt);
            }
            gpr[0].u64 = 0;
            return result;
        }

        // ------------------------------------------------------------------
        // The out-of-line paths, placed after the block's code.
        internal static void EmitSpecialMemoryFooter(X64Emitter x)
        {
            X64RegPlan p = x.DeferredMemoryPlan;
            for (int i = 0; i < x.DeferredMemoryPathCount; i++)
            {
                X64Emitter.DeferredMemoryPath path = x.DeferredMemoryPaths[i];
                int start = x.Position;
                x.PatchRel32(path.Entry, start);
                if (path.Entry1 != 0)
                    x.PatchRel32(path.Entry1, start);
                long faultIndex = unchecked((long)(p.BaseIndex + (ulong)(long)path.FaultIndex));
                switch (path.Kind)
                {
                    case DeferredInstructionCheck:
                    {
                        // Keep the preceding ALU result intact if the deadline
                        // callback returns without taking an interrupt.
                        x.MovMem64(X64Reg.RSP, ChainNopRunRsp, X64Reg.RAX);
                        EmitCallChainRoutine(x, InterruptCheckPtr);
                        x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                        int interruptPending = x.JnzRel32Placeholder();
                        x.Mov64(X64Reg.RAX, X64Reg.RSP, ChainNopRunRsp);
                        int resume = x.JmpRel32Placeholder();
                        x.PatchRel32(resume, path.Resume);
                        x.PatchRel32(interruptPending, x.Position);
                        if (path.DelaySlot)
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
                        x.MovReg64Imm64(X64Reg.RAX, faultIndex);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        x.MovReg64Imm64(X64Reg.R9, (long)InterruptLinkPtr);
                        x.JmpReg(X64Reg.R9);
                        break;
                    }
                    case DeferredNopRunCheck:
                    {
                        // i = max(0, Deadline - R15): the NOP of the run the interrupt is
                        // due before. The NOPs ahead of it retire.
                        x.Mov64(X64Reg.RAX, p.IsBranchingBase, RunStateDeadline);
                        x.Sub64RegReg(X64Reg.RAX, p.Count);
                        x.Xor32RegReg(X64Reg.RCX, X64Reg.RCX);
                        x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                        x.Cmovl64RegReg(X64Reg.RAX, X64Reg.RCX);
                        x.MovMem64(X64Reg.RSP, ChainNopRunRsp, X64Reg.RAX);
                        x.Add64RegReg(p.Count, X64Reg.RAX);
                        EmitCallChainRoutine(x, InterruptCheckPtr);
                        x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                        int take = x.JnzRel32Placeholder();
                        x.Sub64(p.Count, X64Reg.RSP, ChainNopRunRsp);
                        int back = x.JmpRel32Placeholder();
                        x.PatchRel32(back, path.Resume);
                        x.PatchRel32(take, x.Position);
                        x.MovReg64Imm64(X64Reg.RAX, faultIndex);
                        x.Add64(X64Reg.RAX, X64Reg.RSP, ChainNopRunRsp);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        x.MovReg64Imm64(X64Reg.R9, (long)InterruptLinkPtr);
                        x.JmpReg(X64Reg.R9);
                        break;
                    }
                    case DeferredException:
                    {
                        if (path.DelaySlot)
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
                        if (path.Reg != 0)
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateExceptionCoprocessor, (byte)path.Reg);
                        x.MovReg64Imm64(X64Reg.RAX, faultIndex);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        x.MovEaxImm32(path.ExceptionCode);
                        X86BlockEmitter.EmitReturnEaxBlock(x, p);
                        break;
                    }
                    case DeferredSelfBranch:
                    {
                        x.MovReg64Imm64(X64Reg.RAX, faultIndex);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<void>)&ReportSelfBranch);
                        x.CallReg(X64Reg.RAX);
                        x.MovEaxImm32(CPU.CriticalError);
                        X86BlockEmitter.EmitReturnEaxBlock(x, p);
                        break;
                    }
                    case DeferredInvalidate:
                    {
                        // RDX = the first written word's region index. The footer
                        // clobbers RAX, RDX, R10 and R11; the store needs them after.
                        x.Push(X64Reg.R10);
                        x.Push(X64Reg.R11);
                        x.Push(X64Reg.RAX);
                        x.Push(X64Reg.RCX);
                        x.Push(X64Reg.RDX);
                        x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
                        X86BlockEmitter.EmitNativeInvalidationCall(x);
                        if (path.Bits == 2)
                        {
                            x.Mov64(X64Reg.RCX, X64Reg.RSP, 0);
                            x.Add32Imm(X64Reg.RCX, 1);
                            X86BlockEmitter.EmitNativeInvalidationCall(x);
                        }
                        x.Pop(X64Reg.RDX);
                        x.Pop(X64Reg.RCX);
                        x.Pop(X64Reg.RAX);
                        x.Pop(X64Reg.R11);
                        x.Pop(X64Reg.R10);
                        int back = x.JmpRel32Placeholder();
                        x.PatchRel32(back, path.Resume);
                        break;
                    }
                    case DeferredLoadSlow:
                    case DeferredStoreSlow:
                    {
                        LoadGprUntracked(x, p, path.Base, X64Reg.RCX);
                        if (path.Imm != 0)
                            x.Add64Imm(X64Reg.RCX, path.Imm);
                        if (path.Kind == DeferredLoadSlow && (path.Op == OpIndexes.ASM_LW || path.Op == OpIndexes.ASM_LWU))
                            EmitHardwareRegisterSlowLoad(x, p, path.Op == OpIndexes.ASM_LW, path.Reg, path.Resume);
                        // Instructions retired this slice before this access, for the bus's
                        // RCP synchronization (MTC0 Count rebases R15 and CountStart alike).
                        if (p.Count == X64Reg.R15)
                        {
                            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R15);
                            x.Sub64(X64Reg.RAX, X64Reg.RSP, ChainCountStartRsp);
                            x.MovMem64(p.IsBranchingBase, RunStateSliceTicks, X64Reg.RAX);
                        }
                        x.MovReg32Imm32(X64Reg.RDX, path.Op);
                        x.MovReg32Imm32(X64Reg.R8, path.Reg);
                        if (path.Kind == DeferredLoadSlow)
                            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<ulong, int, int, int>)&MemoryLoad);
                        else
                            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<ulong, int, int, int>)&MemoryStore);
                        x.CallReg(X64Reg.RAX);
                        x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
                        int ok = x.JzRel32Placeholder();
                        x.PatchRel32(ok, path.Resume);
                        // A debugger memory watch stopped the access: the machine holds before
                        // this instruction, the ones ahead retired; a delay slot's holds at its
                        // branch, which gives back its tick (when it retired in this run).
                        x.Cmp32Imm(X64Reg.RAX, CPU.BreakPointOperation);
                        int notWatch = x.JnzRel32Placeholder();
                        if (path.DelaySlot)
                        {
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 0);
                            x.Cmp64(p.Count, p.IsBranchingBase, RunStateRandomAnchor);
                            int notThisRun = x.JbeRel32Placeholder();
                            x.Add64Imm(p.Count, -1);
                            x.PatchRel32(notThisRun, x.Position);
                        }
                        x.MovReg64Imm64(X64Reg.RAX, path.DelaySlot ? faultIndex - 1 : faultIndex);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        x.MovEaxImm32(CPU.BreakPointOperation);
                        X86BlockEmitter.EmitReturnEaxBlock(x, p);
                        x.PatchRel32(notWatch, x.Position);
                        if (path.DelaySlot)
                            x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
                        x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
                        x.MovReg64Imm64(X64Reg.RAX, faultIndex);
                        x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                        // A failure (< 0, not an exception): name the access.
                        x.Test32RegReg(X64Reg.R8, X64Reg.R8);
                        int exception = x.JnsRel32Placeholder();
                        x.MovMem64(X64Reg.RSP, ChainNopRunRsp, X64Reg.R8);
                        LoadGprUntracked(x, p, path.Base, X64Reg.RCX);
                        if (path.Imm != 0)
                            x.Add64Imm(X64Reg.RCX, path.Imm);
                        x.MovReg32Imm32(X64Reg.RDX, path.Op);
                        x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<ulong, int, int, void>)&ReportBusFailure);
                        x.CallReg(X64Reg.RAX);
                        x.Mov64(X64Reg.R8, X64Reg.RSP, ChainNopRunRsp);
                        x.PatchRel32(exception, x.Position);
                        x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                        X86BlockEmitter.EmitReturnEaxBlock(x, p);
                        break;
                    }
                    default:
                        throw new InvalidOperationException("VR4300 JIT: unknown deferred path kind " + path.Kind + ".");
                }
            }
            x.DeferredMemoryPathCount = 0;
        }

        // A load or store the bus cannot perform (an unmodelled register or width).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ReportBusFailure(ulong address, int op, int result)
        {
            CPU cpu = _cpu;
            if (cpu.LastError.Length != 0)
                return;
            string name = (uint)op < (uint)global::PX86.VR4300.Instructions.Length ? global::PX86.VR4300.Instructions[op].Name : op.ToString();
            uint physical = 0;
            cpu.tlb.Translate(address, false, out physical, out _, out _);
            cpu.LastError = $"N64 bus: {name} at 0x{address:X16} (physical 0x{physical:X8}) is not handled by the bus ({result}); " +
                $"PC 0x{cpu.runState->GlobalIndex << 2:X16}.";
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ReportSelfBranch()
        {
            CPU cpu = _cpu;
            ulong address = cpu.runState->GlobalIndex << 2;
            uint word = 0;
            if (cpu.tlb.Translate(address, false, out _, out byte* memory, out _) == 0 && memory != null)
                word = *(uint*)memory;
            cpu.LastError = $"N64 VR4300 critical system halt: self-branch at PC=0x{address:X16}, instruction=0x{word:X8}, " +
                $"Status=0x{cpu.CPr[CPU.Status]:X8}, Cause=0x{cpu.CPr[CPU.Cause]:X8}, MI=0x{cpu.bus.mi.Pending:X8}, mask=0x{cpu.bus.mi.Mask:X8}.";
        }
    }
}
