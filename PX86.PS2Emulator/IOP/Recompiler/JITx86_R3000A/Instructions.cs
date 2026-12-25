using OpIndexes = global::PX86.R3000A.OpIndexes;
using System.Collections.Generic;
using PX86;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        public static X86InstructionSet CreateR3000AInstructionSet()
        {
            X86InstructionSet set = new X86InstructionSet("IOP-R3000A");

            set.Set(global::PX86.R3000A.OpIndexes.ASM_ADD, Emit_ASM_ADD);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_ADDI, Emit_ASM_ADDI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_ADDIU, Emit_ASM_ADDIU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_ADDU, Emit_ASM_ADDU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_AND, Emit_ASM_AND);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_ANDI, Emit_ASM_ANDI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BC0F, Emit_ASM_BC0F);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BC0T, Emit_ASM_BC0T);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BEQ, Emit_ASM_BEQ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BGEZ, Emit_ASM_BGEZ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BGEZAL, Emit_ASM_BGEZAL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BGTZ, Emit_ASM_BGTZ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BLEZ, Emit_ASM_BLEZ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BLTZ, Emit_ASM_BLTZ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BLTZAL, Emit_ASM_BLTZAL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BNE, Emit_ASM_BNE);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_BREAK, Emit_ASM_BREAK);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_CACHE, Emit_ASM_CACHE);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_DIV, Emit_ASM_DIV);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_DIVU, Emit_ASM_DIVU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_J, Emit_ASM_J);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_JAL, Emit_ASM_JAL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_JALR, Emit_ASM_JALR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_JR, Emit_ASM_JR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LB, Emit_ASM_LB);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LBU, Emit_ASM_LBU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LH, Emit_ASM_LH);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LHU, Emit_ASM_LHU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LUI, Emit_ASM_LUI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LW, Emit_ASM_LW);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LWL, Emit_ASM_LWL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_LWR, Emit_ASM_LWR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MFC0, Emit_ASM_MFC0);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MFHI, Emit_ASM_MFHI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MFLO, Emit_ASM_MFLO);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MTC0, Emit_ASM_MTC0);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MTHI, Emit_ASM_MTHI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MTLO, Emit_ASM_MTLO);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MULT, Emit_ASM_MULT);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_MULTU, Emit_ASM_MULTU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_NOR, Emit_ASM_NOR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_OR, Emit_ASM_OR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_ORI, Emit_ASM_ORI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_RFE, Emit_ASM_RFE);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SB, Emit_ASM_SB);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SH, Emit_ASM_SH);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLL, Emit_ASM_SLL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLLV, Emit_ASM_SLLV);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLT, Emit_ASM_SLT);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLTI, Emit_ASM_SLTI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLTIU, Emit_ASM_SLTIU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SLTU, Emit_ASM_SLTU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SRA, Emit_ASM_SRA);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SRAV, Emit_ASM_SRAV);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SRL, Emit_ASM_SRL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SRLV, Emit_ASM_SRLV);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SUB, Emit_ASM_SUB);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SUBU, Emit_ASM_SUBU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SW, Emit_ASM_SW);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SWL, Emit_ASM_SWL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SWR, Emit_ASM_SWR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_SYSCALL, Emit_ASM_SYSCALL);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TEQ, Emit_ASM_TEQ);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TEQI, Emit_ASM_TEQI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TGE, Emit_ASM_TGE);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TGEI, Emit_ASM_TGEI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TGEIU, Emit_ASM_TGEIU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TGEU, Emit_ASM_TGEU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TLT, Emit_ASM_TLT);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TLTI, Emit_ASM_TLTI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TLTIU, Emit_ASM_TLTIU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TLTU, Emit_ASM_TLTU);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TNE, Emit_ASM_TNE);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_TNEI, Emit_ASM_TNEI);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_XOR, Emit_ASM_XOR);
            set.Set(global::PX86.R3000A.OpIndexes.ASM_XORI, Emit_ASM_XORI);

            return set;
        }

        private static int Gpr(int reg) => X64RegPlan.GprOffset(reg & 31);
        private static int Hi() => X64RegPlan.HiLoSaOffset(0);
        private static int Lo() => X64RegPlan.HiLoSaOffset(1);
        private static int Cpr(int reg) => X64RegPlan.CprOffset(reg & 31);
        private static readonly uint[] IopCop0WriteMask =
        {
            0x00000000, 0x00000000, 0x00000000, 0xFFFFFFFF,
            0x00000000, 0xFFFFFFFF, 0x00000000, 0xFFC0F03F,
            0x00000000, 0xFFFFFFFF, 0x00000000, 0xFFFFFFFF,
            0xFFFFFFFF, 0x00000300, 0xFFFFFFFF, 0x00000000
        };

        private static bool Emit_ALU_RRR(X64Emitter x, X64RegPlan p, ref ICacheEntry op, byte mode)
        {
            // The previous straight-line ALU may still have its write-through
            // result in RAX. It is always mirrored to the guest backing, so all
            // exits, exceptions and callbacks still see the exact GPR state.
            int priorHot = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            if (op.Rd == 0)
                return true;

            if (p.TryGetConstGpr(op.Rs, out uint constRs) &&
                p.TryGetConstGpr(op.Rt, out uint constRt))
            {
                uint value = mode switch
                {
                    0 => unchecked(constRs + constRt),
                    1 => unchecked(constRs - constRt),
                    2 => constRs & constRt,
                    3 => constRs | constRt,
                    _ => constRs ^ constRt
                };
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)value));
                return true;
            }

            // Fold architectural-zero and same-source identities at compile time.
            // These alter neither flags visible to the guest nor exception behavior.
            if (mode == 0) // ADDU
            {
                if (op.Rs == 0 || op.Rt == 0)
                {
                    int src = op.Rs == 0 ? op.Rt : op.Rs;
                    if (src == 0)
                        x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), 0);
                    else if (op.Rd != src)
                    {
                        x.Mov32(p.T0, p.GPrBase, Gpr(src));
                        x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    }
                    return true;
                }
            }
            else if (mode == 1) // SUBU
            {
                if (op.Rs == op.Rt)
                {
                    x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), 0);
                    return true;
                }
                if (op.Rt == 0)
                {
                    if (op.Rd != op.Rs)
                    {
                        x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
                        x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    }
                    return true;
                }
                if (op.Rs == 0)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
                    x.Neg32(p.T0);
                    x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    return true;
                }
            }
            else if (mode == 2) // AND
            {
                if (op.Rs == 0 || op.Rt == 0)
                {
                    x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), 0);
                    return true;
                }
                if (op.Rs == op.Rt)
                {
                    if (op.Rd != op.Rs)
                    {
                        x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
                        x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    }
                    return true;
                }
            }
            else if (mode == 3) // OR
            {
                if (op.Rs == 0 || op.Rt == 0 || op.Rs == op.Rt)
                {
                    int src = op.Rs == 0 ? op.Rt : op.Rs;
                    if (src == 0)
                        x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), 0);
                    else if (op.Rd != src)
                    {
                        x.Mov32(p.T0, p.GPrBase, Gpr(src));
                        x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    }
                    return true;
                }
            }
            else if (mode == 4) // XOR
            {
                if (op.Rs == op.Rt)
                {
                    x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), 0);
                    return true;
                }
                if (op.Rs == 0 || op.Rt == 0)
                {
                    int src = op.Rs == 0 ? op.Rt : op.Rs;
                    if (op.Rd != src)
                    {
                        x.Mov32(p.T0, p.GPrBase, Gpr(src));
                        x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                    }
                    return true;
                }
            }

            // When the destination is also a source, operate on the architectural
            // GPR backing directly. This removes the load/store pair around the ALU
            // operation without changing any guest-visible state or exception behavior.
            if (op.Rd == op.Rs)
            {
                x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
                switch (mode)
                {
                    case 0: x.AddMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 1: x.SubMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 2: x.AndMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 3: x.OrMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 4: x.XorMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                }
            }
            if (mode != 1 && op.Rd == op.Rt)
            {
                x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
                switch (mode)
                {
                    case 0: x.AddMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 2: x.AndMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 3: x.OrMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                    case 4: x.XorMem32Reg(p.GPrBase, Gpr(op.Rd), p.T0); return true;
                }
            }

            bool cachedRs = priorHot != 0 && op.Rs == priorHot;
            bool cachedRt = priorHot != 0 && op.Rt == priorHot && mode != 1;
            if (!cachedRs && !cachedRt)
                x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            // For commutative operators, when Rt is hot, reverse operand order.
            // SUBU always keeps the original Rs-Rt ordering.
            int other = !cachedRs && cachedRt ? op.Rs : op.Rt;
            switch (mode)
            {
                case 0: x.Add32(p.T0, p.GPrBase, Gpr(other)); break;
                case 1: x.Sub32(p.T0, p.GPrBase, Gpr(other)); break;
                case 2: x.And32(p.T0, p.GPrBase, Gpr(other)); break;
                case 3: x.Or32(p.T0, p.GPrBase, Gpr(other)); break;
                case 4: x.Xor32(p.T0, p.GPrBase, Gpr(other)); break;
            }
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            if (p.AllowHotAluReuse)
                p.HotAluGpr = op.Rd;
            return true;
        }

        private static bool Emit_ASM_ADD(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Add32(p.T0, p.GPrBase, Gpr(op.Rt));
            int success = x.JnoRel32Placeholder();
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_Overflow);
            x.PatchRel32(success, x.Position);
            if (op.Rd != 0) x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }
        private static bool Emit_ASM_ADDU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ALU_RRR(x, p, ref op, 0);
        private static bool Emit_ASM_SUB(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Sub32(p.T0, p.GPrBase, Gpr(op.Rt));
            int success = x.JnoRel32Placeholder();
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_Overflow);
            x.PatchRel32(success, x.Position);
            if (op.Rd != 0) x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }
        private static bool Emit_ASM_SUBU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ALU_RRR(x, p, ref op, 1);
        private static bool Emit_ASM_AND(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ALU_RRR(x, p, ref op, 2);
        private static bool Emit_ASM_OR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ALU_RRR(x, p, ref op, 3);

        private static bool Emit_ASM_XOR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ALU_RRR(x, p, ref op, 4);

        private static bool Emit_ASM_NOR(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constRs) &&
                p.TryGetConstGpr(op.Rt, out uint constRt))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)~(constRs | constRt)));
                return true;
            }
            if (op.Rs == 0 || op.Rt == 0 || op.Rs == op.Rt)
            {
                int src = op.Rs == 0 ? op.Rt : op.Rs;
                if (src == 0)
                {
                    x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), -1);
                    return true;
                }
                if (op.Rd == src)
                {
                    x.NotMem32(p.GPrBase, Gpr(op.Rd));
                    return true;
                }
                x.Mov32(p.T0, p.GPrBase, Gpr(src));
                x.Not32(p.T0);
                x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Or32(p.T0, p.GPrBase, Gpr(op.Rt));
            x.Not32(p.T0);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_ADDI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Add32Imm(p.T0, op.Imm);
            int success = x.JnoRel32Placeholder();
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_Overflow);
            x.PatchRel32(success, x.Position);
            if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }
        private static bool Emit_ASM_ADDIU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_AddImm(x, p, ref op);
        private static bool Emit_AddImm(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;

            if (p.TryGetConstGpr(op.Rs, out uint constBase))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)(constBase + (uint)op.Imm)));
                return true;
            }

            if (op.Rt == op.Rs)
            {
                if (op.Imm == 0)
                    return true;
                if (op.Imm >= sbyte.MinValue && op.Imm <= sbyte.MaxValue)
                    x.AddMem32Imm8(p.GPrBase, Gpr(op.Rt), unchecked((sbyte)op.Imm));
                else
                    x.AddMem32Imm32(p.GPrBase, Gpr(op.Rt), op.Imm);
                return true;
            }

            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            if (op.Imm != 0)
                x.Add32Imm(p.T0, op.Imm);
            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_ANDI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constSrc))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)(constSrc & (uint)op.uImm)));
                return true;
            }
            if (op.uImm == 0)
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), 0);
                return true;
            }
            if (op.Rt == op.Rs)
            {
                x.AndMem32Imm32(p.GPrBase, Gpr(op.Rt), op.uImm);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.And32Imm(p.T0, op.uImm);
            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_ORI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constSrc))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)(constSrc | (uint)op.uImm)));
                return true;
            }
            if (op.uImm == 0)
            {
                if (op.Rt != op.Rs)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
                    x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
                }
                return true;
            }
            if (op.Rt == op.Rs)
            {
                x.OrMem32Imm32(p.GPrBase, Gpr(op.Rt), op.uImm);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Or32Imm(p.T0, op.uImm);
            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_XORI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constSrc))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)(constSrc ^ (uint)op.uImm)));
                return true;
            }
            if (op.uImm == 0)
            {
                if (op.Rt != op.Rs)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
                    x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
                }
                return true;
            }
            if (op.Rt == op.Rs)
            {
                x.XorMem32Imm32(p.GPrBase, Gpr(op.Rt), op.uImm);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Xor32Imm(p.T0, op.uImm);
            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_LUI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rt == 0)
                return true;
            x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)(op.uImm << 16)));
            return true;
        }

        private static bool Emit_ASM_SLL(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.u32 == 0)
                return true;

            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rt, out uint constValue))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)(constValue << op.Sa)));
                return true;
            }
            if (op.Sa == 0)
            {
                if (op.Rd != op.Rt)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
                    x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                }
                return true;
            }
            if (op.Rd == op.Rt)
            {
                x.ShlMem32Imm(p.GPrBase, Gpr(op.Rd), op.Sa);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
            x.Shl32Imm(p.T0, op.Sa);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_SRL(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rt, out uint constValue))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)(constValue >> op.Sa)));
                return true;
            }
            if (op.Sa == 0)
            {
                if (op.Rd != op.Rt)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
                    x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                }
                return true;
            }
            if (op.Rd == op.Rt)
            {
                x.ShrMem32Imm(p.GPrBase, Gpr(op.Rd), op.Sa);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
            x.Shr32Imm(p.T0, op.Sa);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_SRA(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rt, out uint constValue))
            {
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)(unchecked((uint)((int)constValue >> op.Sa)))));
                return true;
            }
            if (op.Sa == 0)
            {
                if (op.Rd != op.Rt)
                {
                    x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
                    x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
                }
                return true;
            }
            if (op.Rd == op.Rt)
            {
                x.SarMem32Imm(p.GPrBase, Gpr(op.Rd), op.Sa);
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
            x.Sar32Imm(p.T0, op.Sa);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_SLLV(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ShiftVariable(x, p, ref op, 0);
        private static bool Emit_ASM_SRLV(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ShiftVariable(x, p, ref op, 1);
        private static bool Emit_ASM_SRAV(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_ShiftVariable(x, p, ref op, 2);
        private static bool Emit_ShiftVariable(X64Emitter x, X64RegPlan p, ref ICacheEntry op, byte mode)
        {
            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rt, out uint constValue) &&
                p.TryGetConstGpr(op.Rs, out uint constShift))
            {
                int shift = (int)(constShift & 31);
                uint value = mode == 0 ? constValue << shift
                           : mode == 1 ? constValue >> shift
                           : unchecked((uint)((int)constValue >> shift));
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)value));
                return true;
            }
            x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rs));
            if (op.Rd == op.Rt)
            {
                if (mode == 0) x.ShlMem32Cl(p.GPrBase, Gpr(op.Rd));
                else if (mode == 1) x.ShrMem32Cl(p.GPrBase, Gpr(op.Rd));
                else x.SarMem32Cl(p.GPrBase, Gpr(op.Rd));
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
            if (mode == 0) x.Shl32Cl(p.T0);
            else if (mode == 1) x.Shr32Cl(p.T0);
            else x.Sar32Cl(p.T0);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_SLT(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_SltReg(x, p, ref op, true);
        private static bool Emit_ASM_SLTU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_SltReg(x, p, ref op, false);
        private static bool Emit_SltReg(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool signedCompare)
        {
            if (op.Rd == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constRs) &&
                p.TryGetConstGpr(op.Rt, out uint constRt))
            {
                uint value = signedCompare
                    ? ((int)constRs < (int)constRt ? 1u : 0u)
                    : (constRs < constRt ? 1u : 0u);
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rd), unchecked((int)value));
                return true;
            }
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Cmp32(p.T0, p.GPrBase, Gpr(op.Rt));
            x.SetccReg8(signedCompare ? (byte)0x9C : (byte)0x92, p.T0);
            x.Movzx32FromReg8(p.T0, p.T0);
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_SLTI(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_SltImm(x, p, ref op, true);
        private static bool Emit_ASM_SLTIU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_SltImm(x, p, ref op, false);
        private static bool Emit_SltImm(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool signedCompare)
        {
            if (op.Rt == 0)
                return true;
            if (p.TryGetConstGpr(op.Rs, out uint constRs))
            {
                uint value = signedCompare
                    ? ((int)constRs < op.Imm ? 1u : 0u)
                    : (constRs < unchecked((uint)op.Imm) ? 1u : 0u);
                x.MovMem32Imm32(p.GPrBase, Gpr(op.Rt), unchecked((int)value));
                return true;
            }
            x.CmpMem32Imm(p.GPrBase, Gpr(op.Rs), op.Imm);
            x.SetccReg8(signedCompare ? (byte)0x9C : (byte)0x92, p.T0);
            x.Movzx32FromReg8(p.T0, p.T0);
            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_MFHI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rd == 0)
                return true;
            x.Mov32(p.T0, p.HIloSABase, Hi());
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_MFLO(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            if (op.Rd == 0)
                return true;
            x.Mov32(p.T0, p.HIloSABase, Lo());
            x.MovMem32(p.GPrBase, Gpr(op.Rd), p.T0);
            return true;
        }

        private static bool Emit_ASM_MTHI(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.MovMem32(p.HIloSABase, Hi(), p.T0);
            return true;
        }

        private static bool Emit_ASM_MTLO(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.MovMem32(p.HIloSABase, Lo(), p.T0);
            return true;
        }

        private static void EmitCop0Usability(X64Emitter x, X64RegPlan p, int faultIndex)
        {
            x.Mov32(p.T0, p.CPrBase, Cpr(12));
            x.And32Imm(p.T0, 0x10000002);
            x.Cmp32Imm(p.T0, 2);
            int usable = x.JnzRel32Placeholder();
            x.Mov32(p.T0, p.CPrBase, Cpr(13));
            x.And32Imm(p.T0, unchecked((int)~0x30000000u));
            x.MovMem32(p.CPrBase, Cpr(13), p.T0);
            X86BlockEmitter.EmitExceptionExitBlock(x, p, faultIndex, EXC_CoprocessorUnusable);
            x.PatchRel32(usable, x.Position);
        }

        private static bool Emit_ASM_MFC0(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            EmitCop0Usability(x, p, op.iIndex);
            if (op.Rt == 0)
                return true;

            if (p.CompileMode == X86CompileMode.Chain && (op.Rd & 31) == 9)
                x.MovReg32Reg32(p.T0, p.Count);
            else
                x.Mov32(p.T0, p.CPrBase, Cpr(op.Rd));

            x.MovMem32(p.GPrBase, Gpr(op.Rt), p.T0);
            return true;
        }

        private static bool Emit_ASM_MTC0(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            EmitCop0Usability(x, p, op.iIndex);
            uint mask = op.Rd < IopCop0WriteMask.Length ? IopCop0WriteMask[op.Rd] : 0u;
            if (mask == 0)
                return true;

            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rt));
            if (mask != 0xFFFFFFFFu)
            {
                x.And32Imm(p.T0, unchecked((int)mask));
                x.Mov32(p.T1, p.CPrBase, Cpr(op.Rd));
                x.And32Imm(p.T1, unchecked((int)~mask));
                x.Or32RegReg(p.T0, p.T1);
            }
            if ((op.Rd & 31) == 9)
            {
                // The IOP timers are owed COUNT - LastIOPCount: move it by the same jump.
                x.MovReg32Reg32(p.T1, p.T0);
                if (p.CompileMode == X86CompileMode.Chain)
                    x.Sub32RegReg(p.T1, p.Count);
                else
                    x.Sub32(p.T1, p.CPrBase, Cpr(op.Rd));
                x.MovReg64Imm64(p.T2, (long)PX86.PS2Emulator.HWController.IOPTimers.LastIOPCountAddress);
                x.AddMem32Reg(p.T2, 0, p.T1);
            }
            if (p.CompileMode == X86CompileMode.Chain && (op.Rd & 31) == 9)
            {
                // The chain measures its work as COUNT - the COUNT it was entered with: move that
                // by the jump too, or a guest that sets COUNT back (the BIOS clears it while it
                // boots) makes the slice's length negative, which is an error's return value.
                x.AddMem32Reg(X64Reg.RSP, ChainCountStartRsp, p.T1);
                x.MovReg32Reg32(p.Count, p.T0);
            }
            else
                x.MovMem32(p.CPrBase, Cpr(op.Rd), p.T0);

            // SR bit 16 drives the JIT's pinned isolated-cache mirror.
            if ((op.Rd & 15) == 12)
            {
                x.MovReg32Reg32(p.T1, p.T0);
                x.Shr32Imm(p.T1, 16);
                x.And32Imm(p.T1, 1);
                x.MovReg64Imm64(X64Reg.RAX, (long)IsolatedCacheModePtr);
                x.MovMem32(X64Reg.RAX, 0, p.T1);
            }
            return true;
        }

        // BC0F/BC0T never branch on the IOP (no COP0 condition line, interpreter
        // parity: _ASM_BC0F/_ASM_BC0T return 0) — they are NOPs, not control flow.
        private static bool Emit_ASM_BC0F(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => true;
        private static bool Emit_ASM_BC0T(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => true;
        private static bool Emit_ASM_CACHE(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => true;

        // Control flow is owned by the stream emitter (inline branches, jumps,
        // register jumps).  These table entries must never emit through ordinary
        // dispatch: silently emitting nothing would drop a branch.

        private static bool Emit_ASM_BEQ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BGEZ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BGEZAL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BGTZ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BLEZ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BLTZ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BLTZAL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_BNE(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_J(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_JAL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_JALR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;
        private static bool Emit_ASM_JR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => false;

        private static bool Emit_ASM_LB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 8, false, true);
        private static bool Emit_ASM_LBU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 8, false, false);
        private static bool Emit_ASM_LH(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 16, false, true);
        private static bool Emit_ASM_LHU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 16, false, false);
        private static bool Emit_ASM_LW(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 32, false, false);
        private static bool Emit_ASM_LWL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, -32, false, false);
        private static bool Emit_ASM_LWR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, -33, false, false);
        private static bool Emit_ASM_SB(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 8, true, false);
        private static bool Emit_ASM_SH(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 16, true, false);
        private static bool Emit_ASM_SW(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, 32, true, false);
        private static bool Emit_ASM_SWL(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, -32, true, false);
        private static bool Emit_ASM_SWR(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMemoryAccess(x, p, ref op, -33, true, false);

        private static void EmitSpecialMemoryCall(X64Emitter x, X64RegPlan p, int rt, int bits, bool store, bool ramTypeInR8)
        {
            if (ramTypeInR8)
                x.MovReg32Reg32(X64Reg.R11, X64Reg.R8);

            // Footer ABI:
            //   RCX = Register32* GPR
            //   RDX = physical address/region offset
            //   R8D = target GPR index
            //   R11D = resolved ramType
            // Width/store are compile-time footer keys; they are no longer
            // materialized or redispatched at every guest memory access.
            x.MovReg64Reg64(X64Reg.RCX, p.GPrBase);
            x.MovReg64Imm32(X64Reg.R8, rt & 31);
            // Hardware/MMIO callbacks must observe architectural COUNT at the
            // point immediately before this guest memory instruction retires.
            X86BlockEmitter.EmitPublishCount(x, p);
            int patch = x.CallRel32Placeholder();
            X86BlockEmitter.EmitReloadCount(x, p);
            int key = (store ? 0x10000 : 0) | (bits & 0xFFFF);
            x.GetSpecialMemoryPatches(key).Add(patch);
        }

        private readonly struct SpecialTarget
        {
            public readonly int Bits;
            public readonly long Ptr;
            public SpecialTarget(int bits, long ptr) { Bits = bits; Ptr = ptr; }
        }

        private readonly struct SpecialRegion
        {
            public readonly int RamType;
            public readonly SpecialTarget[] Targets;
            public SpecialRegion(int ramType, params SpecialTarget[] targets) { RamType = ramType; Targets = targets; }
        }

        private static void EmitManagedHardwareTarget(X64Emitter x, long ptr)
        {
            // This footer is reached through an internal CALL. Remove that hidden
            // return slot before entering CLR code so RSP again matches the block's
            // registered fixed frame. Preserve the continuation outside the 32-byte
            // Win64 home area, then jump back after the managed handler returns.
            x.Pop(X64Reg.R11);
            x.MovMem64(X64Reg.RSP, 32, X64Reg.R11);
            x.MovReg64Imm64(X64Reg.RAX, ptr);
            x.CallReg(X64Reg.RAX);
            // .NET code may return with the upper vector halves in use (X64Emitter.Vzeroupper).
            x.Vzeroupper();
            x.Mov64(X64Reg.R11, X64Reg.RSP, 32);
            x.JmpReg(X64Reg.R11);
        }

        private static void EmitSpecialRegionBlock(X64Emitter x, SpecialRegion region, bool store)
        {
            Span<int> targetPatches = stackalloc int[region.Targets.Length];
            for (int i = 0; i < region.Targets.Length; i++)
            {
                x.Cmp32Imm(X64Reg.R9, region.Targets[i].Bits);
                targetPatches[i] = x.JeRel32Placeholder();
            }

            x.MovEaxImm32(EXC_BusError_Data);
            x.Ret();

            for (int i = 0; i < region.Targets.Length; i++)
            {
                x.PatchRel32(targetPatches[i], x.Position);

                // Direct native emission, or the managed thunk. Read while compiling;
                // x86Mode off, or a null entry, emits what this footer always emitted.
                if (_iop != null && _iop.tlb != null && _iop.tlb.x86Mode)
                {
                    long direct = region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF
                        ? (store ? (long)_iop.tlb.HWx86_Write_IOP : (long)_iop.tlb.HWx86_Read_IOP)
                        : region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW
                            ? (store ? (long)_iop.tlb.HWx86_Regs_Write_IOP : (long)_iop.tlb.HWx86_Regs_Read_IOP)
                            : 0;
                    if (direct != 0)
                    {
                        // Native TLB handler RETs directly to the guest continuation.
                        x.MovReg64Imm64(X64Reg.RAX, direct);
                        x.JmpReg(X64Reg.RAX);
                        continue;
                    }
                }

                EmitManagedHardwareTarget(x, region.Targets[i].Ptr);
            }
        }

        private static bool RegionSupportsBits(SpecialRegion region, int bits, out long ptr)
        {
            for (int i = 0; i < region.Targets.Length; i++)
            {
                if (region.Targets[i].Bits == bits)
                {
                    ptr = region.Targets[i].Ptr;
                    return true;
                }
            }
            ptr = 0;
            return false;
        }

        private static void EmitSpecializedRegionTarget(X64Emitter x, SpecialRegion region, int bits, bool store)
        {
            if (!RegionSupportsBits(region, bits, out long managedPtr))
            {
                x.MovEaxImm32(EXC_BusError_Data);
                x.Ret();
                return;
            }

            if (_iop.tlb.x86Mode)
            {
                long direct = region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF
                    ? (store ? (long)_iop.tlb.HWx86_Write_IOP : (long)_iop.tlb.HWx86_Read_IOP)
                    : region.RamType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW
                        ? (store ? (long)_iop.tlb.HWx86_Regs_Write_IOP : (long)_iop.tlb.HWx86_Regs_Read_IOP)
                        : 0;
                if (direct != 0)
                {
                    // The generic native HW handlers consume width/store in R9D/R10D.
                    x.MovReg64Imm32(X64Reg.R9, bits);
                    x.MovReg64Imm32(X64Reg.R10, store ? 1 : 0);
                    x.MovReg64Imm64(X64Reg.RAX, direct);
                    x.JmpReg(X64Reg.RAX);
                    return;
                }
            }

            EmitManagedHardwareTarget(x, managedPtr);
        }

        // The rarely-run memory paths recorded by this block's ops, each generated with
        // the values its op recorded (including whether it sat in a delay slot) and,
        // where it continues, ending in a jump back to that op's common path. Placed
        // after the block's exits, where nothing falls into them.
        internal static void EmitDeferredMemoryPaths(X64Emitter x, X64RegPlan p)
        {
            bool savedDelaySlot = p.EmittingDelaySlot;
            for (int i = 0; i < x.DeferredMemoryPathCount; i++)
            {
                X64Emitter.DeferredMemoryPath d = x.DeferredMemoryPaths[i];
                x.PatchRel32(d.Entry, x.Position);
                if (d.Entry1 != 0)
                    x.PatchRel32(d.Entry1, x.Position);
                p.EmittingDelaySlot = d.DelaySlot;
                if (d.Kind == 4)
                {
                    x.MovMem32(p.CPrBase, Cpr(8), X64Reg.RAX);
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, d.FaultIndex, d.ExceptionCode);
                    continue;
                }
                if (d.Kind == 6)
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p, d.FaultIndex, d.ExceptionCode);
                    continue;
                }
                if (d.Kind == 9)
                {
                    // Register jump to a misaligned or unmapped target: publish the raw
                    // address for the fault the delay slot is followed by.
                    x.MovMem32(p.IsBranchingBase, RunStateGlobalNewAddress, (X64Reg)d.Reg);
                    x.MovMem8Imm8(p.IsBranchingBase, RunStateNewRam, 2);
                    int badBack = x.JmpRel32Placeholder();
                    x.PatchRel32(badBack, d.Resume);
                    continue;
                }
                if (d.Kind == 10)
                {
                    // Register jump into ROM0.
                    x.MovMem8Imm8(p.IsBranchingBase, RunStateNewRam, 0);
                    int romBack = x.JmpRel32Placeholder();
                    x.PatchRel32(romBack, d.Resume);
                    continue;
                }
                if (d.Kind == 1)
                {
                    EmitFullResolve(x, p, d.FaultIndex, d.Store);
                    EmitSeedResolvedBase(x, d.Reg);
                }
                else if (d.Kind == 2)
                {
                    // A watched page's target re-translates: it gets the virtual address (still
                    // in EAX from the resolve) where the others get the offset in the backing.
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                    x.Cmp32Imm(X64Reg.R8, PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED);
                    int notWatched = x.JlRel32Placeholder();
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
                    x.PatchRel32(notWatched, x.Position);
                    EmitSpecialMemoryCall(x, p, d.Reg, d.Bits, d.Store, ramTypeInR8: true);
                    if (!d.Store && d.Reg == 0) x.MovMem32Imm32(p.GPrBase, 0, 0);
                    x.Cmp32Imm(X64Reg.RAX, 0);
                    int specialOk = x.JgeRel32Placeholder();
                    // A watch stop: before the access, at it -- or at the branch whose delay
                    // slot it is, so resuming runs the branch and then the slot (the branch's
                    // pending transfer, already armed, is cleared: it is taken again).
                    x.Cmp32Imm(X64Reg.RAX, global::PX86.PS2Emulator.IOP.IOP.BreakPointOperation);
                    int fault = x.JnzRel32Placeholder();
                    if (d.DelaySlot)
                        X86BlockEmitter.EmitWriteIsBranching(x, p, 0);
                    X86BlockEmitter.EmitPublishGlobalIndex(x, p, d.DelaySlot ? d.FaultIndex - 1 : d.FaultIndex);
                    X86BlockEmitter.EmitReturnEaxBlock(x, p);
                    x.PatchRel32(fault, x.Position);
                    X86BlockEmitter.EmitExceptionEaxExitBlock(x, p, d.FaultIndex);
                    x.PatchRel32(specialOk, x.Position);
                }
                else
                {
                    // Kind 5: the word index is R9 (dynamic) or a compile-time constant.
                    if (d.Reg < 0)
                        x.MovReg32Reg32(X64Reg.RCX, X64Reg.R9);
                    else
                        x.MovReg32Imm32(X64Reg.RCX, d.Reg);
                    X86BlockEmitter.EmitNativeInvalidationCall(x);
                }
                int back = x.JmpRel32Placeholder();
                x.PatchRel32(back, d.Resume);
            }
            x.DeferredMemoryPathCount = 0;
            p.EmittingDelaySlot = savedDelaySlot;
        }

        // The watched types (Debugger.MemoryWatches), last: they cost the other regions nothing.
        private static SpecialRegion WatchLoadRegion(int ramType) => new(ramType,
            new SpecialTarget(8, _watchRead8SPtr), new SpecialTarget(9, _watchRead8UPtr),
            new SpecialTarget(16, _watchRead16SPtr), new SpecialTarget(17, _watchRead16UPtr),
            new SpecialTarget(32, _watchRead32Ptr), new SpecialTarget(33, _watchRead32Ptr),
            new SpecialTarget(-32, _watchReadLwlPtr), new SpecialTarget(-33, _watchReadLwrPtr));
        private static SpecialRegion WatchStoreRegion(int ramType) => new(ramType,
            new SpecialTarget(8, _watchWrite8Ptr), new SpecialTarget(16, _watchWrite16Ptr), new SpecialTarget(32, _watchWrite32Ptr),
            new SpecialTarget(-32, _watchWriteSwlPtr), new SpecialTarget(-33, _watchWriteSwrPtr));

        internal static void EmitSpecialMemoryFooter(X64Emitter x)
        {
            // The block's deferred memory paths come first: they call into the footers
            // below (HW access, invalidation), whose patch lists must still be open.
            if (x.DeferredMemoryPathCount != 0)
                EmitDeferredMemoryPaths(x, x.DeferredMemoryPlan);

            if (x.SpecialMemoryCallPatchesByKey.Count == 0)
                return;

            SpecialRegion[] stores =
            {
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF,
                    new SpecialTarget(8, _sifWrite8Ptr), new SpecialTarget(16, _sifWrite16Ptr), new SpecialTarget(32, _sifWrite32Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW,
                    new SpecialTarget(8, _hwWrite8Ptr), new SpecialTarget(16, _hwWrite16Ptr), new SpecialTarget(32, _hwWrite32Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_SPU2,
                    new SpecialTarget(16, _spu2Write16Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD,
                    new SpecialTarget(8, _cdvdWrite8Ptr), new SpecialTarget(16, _cdvdWrite16Ptr), new SpecialTarget(32, _cdvdWrite32Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_DEV9,
                    new SpecialTarget(8, _dev9Write8Ptr), new SpecialTarget(16, _dev9Write16Ptr), new SpecialTarget(32, _dev9Write32Ptr),
                    new SpecialTarget(-32, _dev9WriteSwlPtr), new SpecialTarget(-33, _dev9WriteSwrPtr)),
                WatchStoreRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED),
                WatchStoreRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_UNCACHED),
                WatchStoreRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_SPECIAL)
            };

            SpecialRegion[] loads =
            {
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF,
                    new SpecialTarget(8, _sifRead8SPtr), new SpecialTarget(9, _sifRead8UPtr),
                    new SpecialTarget(16, _sifRead16Ptr), new SpecialTarget(17, _sifRead16Ptr),
                    new SpecialTarget(32, _sifRead32Ptr), new SpecialTarget(33, _sifRead32Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW,
                    new SpecialTarget(8, _hwRead8SPtr), new SpecialTarget(9, _hwRead8UPtr),
                    new SpecialTarget(16, _hwRead16SPtr), new SpecialTarget(17, _hwRead16UPtr),
                    new SpecialTarget(32, _hwRead32Ptr), new SpecialTarget(33, _hwRead32Ptr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_SPU2,
                    new SpecialTarget(16, _spu2Read16SPtr), new SpecialTarget(17, _spu2Read16UPtr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD,
                    new SpecialTarget(8, _cdvdRead8SPtr), new SpecialTarget(9, _cdvdRead8UPtr),
                    new SpecialTarget(16, _cdvdRead16SPtr), new SpecialTarget(17, _cdvdRead16UPtr),
                    new SpecialTarget(32, _cdvdRead32SPtr), new SpecialTarget(33, _cdvdRead32UPtr)),
                new SpecialRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_DEV9,
                    new SpecialTarget(8, _dev9Read8SPtr), new SpecialTarget(9, _dev9Read8UPtr),
                    new SpecialTarget(16, _dev9Read16SPtr), new SpecialTarget(17, _dev9Read16UPtr),
                    new SpecialTarget(32, _dev9Read32SPtr), new SpecialTarget(33, _dev9Read32UPtr),
                    new SpecialTarget(-32, _dev9ReadLwlPtr), new SpecialTarget(-33, _dev9ReadLwrPtr)),
                WatchLoadRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED),
                WatchLoadRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_UNCACHED),
                WatchLoadRegion(PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_SPECIAL)
            };

            foreach (var kv in x.SpecialMemoryCallPatchesByKey)
            {
                int key = kv.Key;
                bool store = (key & 0x10000) != 0;
                int bits = unchecked((short)(key & 0xFFFF));
                int footer = x.Position;
                X64Emitter.FixedPatchList patches = kv.Value;
                for (int i = 0; i < patches.Count; i++)
                    x.PatchRel32(patches[i], footer);

                SpecialRegion[] regions = store ? stores : loads;
                Span<int> targetPatches = stackalloc int[regions.Length];
                Span<int> targetRegions = stackalloc int[regions.Length];
                int targetCount = 0;
                for (int i = 0; i < regions.Length; i++)
                {
                    if (!RegionSupportsBits(regions[i], bits, out _))
                        continue;
                    x.Cmp32Imm(X64Reg.R11, regions[i].RamType);
                    targetPatches[targetCount] = x.JeRel32Placeholder();
                    targetRegions[targetCount++] = i;
                }
                x.MovEaxImm32(EXC_BusError_Data);
                x.Ret();

                for (int i = 0; i < targetCount; i++)
                {
                    x.PatchRel32(targetPatches[i], x.Position);
                    EmitSpecializedRegionTarget(x, regions[targetRegions[i]], bits, store);
                }
            }
            x.ReleaseSpecialMemoryPatches();
        }

        private static void EmitSeedResolvedBase(X64Emitter x, int baseReg)
        {
            // R10 is the authoritative MapEntry* left by EmitFullResolve.  Cache that
            // one stable pointer instead of copying four fields into the chain frame.
            X86BlockEmitter.StoreResolvedMapEntry(x, baseReg, X64Reg.R10);
        }

        private static void EmitResolveDynamicAddress(X64Emitter x, X64RegPlan p, int baseReg, int faultIndex, bool store)
        {
            uint bit = baseReg == 0 ? 0u : 1u << (baseReg & 31);
            bool cacheBase = (p.MemoryResolveCacheMask & bit) != 0;

            if (cacheBase)
            {
                if (p.NoteMemoryBaseCompileAccess(baseReg))
                    MemoryBaseReuseCompileCount++;

                X86BlockEmitter.LoadResolvedMapEntry(x, baseReg, X64Reg.R10);
                x.Test64RegReg(X64Reg.R10, X64Reg.R10);
                int fullResolveEmpty = x.JzRel32Placeholder();

                // The cached object is the MapEntry itself.  Validate the current EA
                // against its authoritative guest range, then materialize only the two
                // fields the memory footer actually consumes: mem32 and ramType.
                x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
                x.Sub32(X64Reg.RCX, X64Reg.R10, TlbMapEntryVBaseOffset);
                x.Cmp32(X64Reg.RCX, X64Reg.R10, TlbMapEntrySizeOffset);
                int fullResolveRange = x.JaeRel32Placeholder();
                x.Mov64(X64Reg.R9, X64Reg.R10, TlbMapEntryMem32Offset);
                x.Mov32(X64Reg.R8, X64Reg.R10, TlbMapEntryRamTypeOffset);

                // No slot yet, or the address left the cached mapping: resolve and seed
                // at the end of the block, then come back with the same registers.
                x.DeferredMemoryPlan = p;
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = 1, Entry = fullResolveEmpty, Entry1 = fullResolveRange, Resume = x.Position,
                    Reg = baseReg, Store = store, FaultIndex = faultIndex, DelaySlot = p.EmittingDelaySlot
                });
                return;
            }

            EmitFullResolve(x, p, faultIndex, store);
        }

        private static void EmitFullResolve(X64Emitter x, X64RegPlan p, int faultIndex, bool store)
        {
            // RAX = effective address. MapEntry table is emulator infrastructure and is
            // assumed initialized while native IOP execution is active.
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RAX);
            x.Shr32Imm(X64Reg.R10, 12);
            if (TlbMapEntrySize == 32)
                x.Shl64Imm(X64Reg.R10, 5);
            else if (TlbMapEntrySize == 20)
            {
                x.Lea64BaseIndexScale4(X64Reg.R10, X64Reg.R10, X64Reg.R10);
                x.Shl64Imm(X64Reg.R10, 2);
            }
            else
                x.Imul64RegImm32(X64Reg.R10, TlbMapEntrySize);
            if (p.UseTlbMapBase)
                x.Add64RegReg(X64Reg.R10, p.TlbMapBase);
            else
            {
                x.MovReg64Imm64(X64Reg.R9, (long)_iop.tlbMapTablePtr);
                x.Add64RegReg(X64Reg.R10, X64Reg.R9);
            }

            // mem32==null is the fast-map invalid-entry sentinel. No secondary size
            // validation is emitted in the JIT.
            x.Mov64(X64Reg.R9, X64Reg.R10, TlbMapEntryMem32Offset);
            x.Test64RegReg(X64Reg.R9, X64Reg.R9);
            x.DeferredMemoryPlan = p;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 6, Entry = x.JzRel32Placeholder(), FaultIndex = faultIndex,
                ExceptionCode = EXC_BusError_Data, DelaySlot = p.EmittingDelaySlot
            });

            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.Sub32(X64Reg.RCX, X64Reg.R10, TlbMapEntryVBaseOffset);
            x.Mov32(X64Reg.R8, X64Reg.R10, TlbMapEntryRamTypeOffset);
        }

        private static bool EmitMemoryAccess(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool store, bool signExtend)
        {
            int faultIndex = op.iIndex;
            int slowBits = bits == 8 ? (store ? 8 : (signExtend ? 8 : 9))
                         : bits == 16 ? (store ? 16 : (signExtend ? 16 : 17))
                         : bits;

            // Isolated cache mode is architectural CP0 SR bit 16. The CPr base is
            // already live, so do not materialize a separate host pointer per access.
            int isolatedDone = -1;
            if (!p.OmitIsolatedModeGuard)
            {
                x.TestMem32Imm(p.CPrBase, Cpr(12), 1 << 16);
                isolatedDone = x.JnzRel32Placeholder();
            }

            // Constant-address accesses do not need a runtime EA materialization at all.
            // With straight-line constant propagation enabled in the block builder this
            // removes the GPR load/add as well as the TLB lookup from common LUI/ORI
            // address sequences.
            if (p.TryGetConstGpr(op.Rs, out uint constBase) &&
                TryEmitMemoryAccessConst(x, p, ref op, bits, store, signExtend,
                    unchecked(constBase + (uint)(int)op.Imm), slowBits, isolatedDone))
                return true;

            x.Mov32(X64Reg.RAX, p.GPrBase, Gpr(op.Rs));
            if (op.Imm != 0)
                x.Add32Imm(X64Reg.RAX, op.Imm);

            // A misaligned address leaves through its address error at the end of the block.
            if (bits == 16 || bits == 32)
            {
                x.Test32Imm(X64Reg.RAX, bits == 16 ? 1 : 3);
                x.DeferredMemoryPlan = p;
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = 4, Entry = x.JnzRel32Placeholder(), FaultIndex = faultIndex,
                    ExceptionCode = store ? EXC_AddrError_Store : EXC_AddrError_LoadFetch,
                    DelaySlot = p.EmittingDelaySlot
                });
            }

            EmitResolveDynamicAddress(x, p, op.Rs, faultIndex, store);

            x.Cmp32Imm(X64Reg.R8, 0);
            int special = x.JgRel32Placeholder();

            EmitMemoryAtEntry(x, p, ref op, bits, store, signExtend);

            // The HW access runs at the end of the block and comes back here.
            x.DeferredMemoryPlan = p;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 2, Entry = special, Resume = x.Position, Reg = op.Rt, Bits = slowBits,
                Store = store, FaultIndex = faultIndex, DelaySlot = p.EmittingDelaySlot
            });
            if (isolatedDone >= 0) x.PatchRel32(isolatedDone, x.Position);
            return true;
        }

        // 5a.2: constant-address access.  The map entry, region, offset, merge
        // shifts/masks, and the store-invalidation word index are all known at
        // compile time; the emitted code is the bare access (plus the runtime
        // isolated-cache gate, which still diverts to the interpreter).
        // HW-class constant addresses call the same native hardware footer with a
        // compile-time ramType; no managed region/width dispatcher is used.
        private static bool TryEmitMemoryAccessConst(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool store, bool signExtend, uint ea, int slowBits, int isolatedDone)
        {
            IOP iop = _iop;
            int faultIndex = op.iIndex;

            // Static alignment.
            if ((bits == 16 && (ea & 1u) != 0) || (bits == 32 && (ea & 3u) != 0))
            {
                x.MovMem32Imm32(p.CPrBase, Cpr(8), unchecked((int)ea));
                X86BlockEmitter.EmitExceptionExitBlock(x, p, faultIndex, store ? EXC_AddrError_Store : EXC_AddrError_LoadFetch);
                if (isolatedDone >= 0) x.PatchRel32(isolatedDone, x.Position);
                return true;
            }

            int pageIndex = (int)(ea >> 12);
            ref PX86.PS2Emulator.Memory.TLB.MapEntry e = ref iop.tlb.table[pageIndex];
            uint off = ea - e.vBase;
            if (e.mem32 == null)
            {
                X86BlockEmitter.EmitExceptionExitBlock(x, p, faultIndex, EXC_BusError_Data);
                if (isolatedDone >= 0) x.PatchRel32(isolatedDone, x.Position);
                return true;
            }

            // A watched page takes the access path that tests its type at run time. A page compiled
            // as a constant address is recorded: watching it later drops the IOP's code.
            if (e.ramType >= PX86.PS2Emulator.Memory.TLB.RAM_TYPE_WATCH_CACHED)
                return false;
            PX86.PS2Emulator.Debugger.MemoryWatches.IopConstantPages[pageIndex] = 1;

            if (e.ramType > PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED)
            {
                EmitConstSpecialCall(x, p, ref op, off, slowBits, store, e.ramType, faultIndex);
                if (isolatedDone >= 0) x.PatchRel32(isolatedDone, x.Position);
                return true;
            }

            uint alignedOff = off & ~3u;
            ulong byteAddr = (ulong)e.mem32 + off;
            ulong wordAddr = (ulong)e.mem32 + alignedOff;
            int o = (int)(ea & 3u);
            bool merge = bits == -32 || bits == -33;

            if (!store)
            {
                if (!merge)
                {
                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)byteAddr));
                    EmitNativeLoad(x, p, ref op, bits, signExtend);
                }
                else
                {
                    // Interpreter merge with COMPILE-TIME shift/mask:
                    //   LWL: shift=(o^3)*8 mask=-1<<shift  rt=(rt&~mask)|(word<<shift)
                    //   LWR: shift=o*8     mask=-1>>shift  rt=(rt&~mask)|(word>>shift)
                    int shift = bits == -32 ? (o ^ 3) * 8 : o * 8;
                    uint mask = bits == -32 ? 0xFFFFFFFFu << shift : 0xFFFFFFFFu >> shift;

                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)wordAddr));
                    x.Mov32(X64Reg.RDX, X64Reg.R10, 0);
                    if (mask == 0xFFFFFFFFu)
                    {
                        if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), X64Reg.RDX);
                    }
                    else
                    {
                        if (shift != 0)
                        {
                            if (bits == -32) x.Shl32Imm(X64Reg.RDX, (byte)shift);
                            else x.Shr32Imm(X64Reg.RDX, (byte)shift);
                        }
                        x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rt));
                        x.And32Imm(X64Reg.RCX, unchecked((int)~mask));
                        x.Or32RegReg(X64Reg.RCX, X64Reg.RDX);
                        if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), X64Reg.RCX);
                    }
                }
            }
            else
            {
                if (!merge)
                {
                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)byteAddr));
                    EmitNativeStore(x, p, ref op, bits);
                }
                else
                {
                    // Interpreter merge with COMPILE-TIME shift/mask:
                    //   SWL: shift=(o^3)*8 mask=-1>>shift  mem=(word&~mask)|(rt>>shift)
                    //   SWR: shift=o*8     mask=-1<<shift  mem=(word&~mask)|(rt<<shift)
                    int shift = bits == -32 ? (o ^ 3) * 8 : o * 8;
                    uint mask = bits == -32 ? 0xFFFFFFFFu >> shift : 0xFFFFFFFFu << shift;

                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)wordAddr));
                    if (mask == 0xFFFFFFFFu)
                    {
                        x.Mov32(X64Reg.RDX, p.GPrBase, Gpr(op.Rt));
                        x.MovMem32(X64Reg.R10, 0, X64Reg.RDX);
                    }
                    else
                    {
                        x.Mov32(X64Reg.RDX, X64Reg.R10, 0);
                        x.And32Imm(X64Reg.RDX, unchecked((int)~mask));
                        x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rt));
                        if (shift != 0)
                        {
                            if (bits == -32) x.Shr32Imm(X64Reg.RCX, (byte)shift);
                            else x.Shl32Imm(X64Reg.RCX, (byte)shift);
                        }
                        x.Or32RegReg(X64Reg.RDX, X64Reg.RCX);
                        x.MovMem32(X64Reg.R10, 0, X64Reg.RDX);
                    }
                }

                // Only RAM_TYPE_CACHED stores invalidate. Uncached direct stores do not.
                if (e.ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CACHED &&
                    _nativeIopRamCacheValid != 0)
                {
                    uint wordIndex = alignedOff >> 2;
                    x.MovReg64Imm64(X64Reg.R10, unchecked((long)(_nativeIopRamCacheValid + wordIndex)));
                    x.CmpMem8Imm8(X64Reg.R10, 0, 0);
                    x.DeferredMemoryPlan = p;
                    x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                    {
                        Kind = 5, Entry = x.JnzRel32Placeholder(), Resume = x.Position, Reg = unchecked((int)wordIndex)
                    });
                }
            }

            if (isolatedDone >= 0) x.PatchRel32(isolatedDone, x.Position);
            return true;
        }

        private static bool TryResolveConstSpecialTarget(int ramType, int bits, bool store, out long target, out bool nativeTarget)
        {
            target = 0;
            nativeTarget = false;

            // SIF and the IOP HW register page have final native handlers when x86
            // mode is active. Constant-address accesses can call them directly and
            // avoid the shared ramType footer entirely.
            if (_iop != null && _iop.tlb != null && _iop.tlb.x86Mode)
            {
                long direct = ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF
                    ? (store ? (long)_iop.tlb.HWx86_Write_IOP : (long)_iop.tlb.HWx86_Read_IOP)
                    : ramType == PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW
                        ? (store ? (long)_iop.tlb.HWx86_Regs_Write_IOP : (long)_iop.tlb.HWx86_Regs_Read_IOP)
                        : 0;
                if (direct != 0)
                {
                    target = direct;
                    nativeTarget = true;
                    return true;
                }
            }

            switch (ramType)
            {
                case PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_SIF:
                    target = store
                        ? bits == 8 ? _sifWrite8Ptr : bits == 16 ? _sifWrite16Ptr : bits == 32 ? _sifWrite32Ptr : 0
                        : bits == 8 ? _sifRead8SPtr : bits == 9 ? _sifRead8UPtr :
                          (bits == 16 || bits == 17) ? _sifRead16Ptr :
                          (bits == 32 || bits == 33) ? _sifRead32Ptr : 0;
                    break;

                case PX86.PS2Emulator.Memory.TLB.RAM_TYPE_IOP_HW:
                    target = store
                        ? bits == 8 ? _hwWrite8Ptr : bits == 16 ? _hwWrite16Ptr : bits == 32 ? _hwWrite32Ptr : 0
                        : bits == 8 ? _hwRead8SPtr : bits == 9 ? _hwRead8UPtr :
                          bits == 16 ? _hwRead16SPtr : bits == 17 ? _hwRead16UPtr :
                          (bits == 32 || bits == 33) ? _hwRead32Ptr : 0;
                    break;

                case PX86.PS2Emulator.Memory.TLB.RAM_TYPE_SPU2:
                    target = store
                        ? bits == 16 ? _spu2Write16Ptr : 0
                        : bits == 16 ? _spu2Read16SPtr : bits == 17 ? _spu2Read16UPtr : 0;
                    break;

                case PX86.PS2Emulator.Memory.TLB.RAM_TYPE_CDVD:
                    target = store
                        ? bits == 8 ? _cdvdWrite8Ptr : bits == 16 ? _cdvdWrite16Ptr : bits == 32 ? _cdvdWrite32Ptr : 0
                        : bits == 8 ? _cdvdRead8SPtr : bits == 9 ? _cdvdRead8UPtr :
                          bits == 16 ? _cdvdRead16SPtr : bits == 17 ? _cdvdRead16UPtr :
                          bits == 32 ? _cdvdRead32SPtr : bits == 33 ? _cdvdRead32UPtr : 0;
                    break;

                case PX86.PS2Emulator.Memory.TLB.RAM_TYPE_DEV9:
                    target = store
                        ? bits == 8 ? _dev9Write8Ptr : bits == 16 ? _dev9Write16Ptr : bits == 32 ? _dev9Write32Ptr :
                          bits == -32 ? _dev9WriteSwlPtr : bits == -33 ? _dev9WriteSwrPtr : 0
                        : bits == 8 ? _dev9Read8SPtr : bits == 9 ? _dev9Read8UPtr :
                          bits == 16 ? _dev9Read16SPtr : bits == 17 ? _dev9Read16UPtr :
                          bits == 32 ? _dev9Read32SPtr : bits == 33 ? _dev9Read32UPtr :
                          bits == -32 ? _dev9ReadLwlPtr : bits == -33 ? _dev9ReadLwrPtr : 0;
                    break;
            }

            return target != 0;
        }

        private static void EmitConstSpecialCall(X64Emitter x, X64RegPlan p, ref ICacheEntry op, uint pAddr, int slowBits, bool store, int ramType, int faultIndex)
        {
            x.MovReg64Reg64(X64Reg.RCX, p.GPrBase);
            x.MovReg32Imm32(X64Reg.RDX, unchecked((int)pAddr));
            x.MovReg32Imm32(X64Reg.R8, op.Rt & 31);

            if (!TryResolveConstSpecialTarget(ramType, slowBits, store, out long target, out bool nativeTarget))
            {
                x.MovEaxImm32(EXC_BusError_Data);
            }
            else
            {
                if (nativeTarget)
                {
                    x.MovReg32Imm32(X64Reg.R9, slowBits);
                    x.MovReg32Imm32(X64Reg.R10, store ? 1 : 0);
                }

                // Direct call from the guest block: the normal block frame already
                // supplies Win64 home space/alignment, so no internal footer return
                // slot or ramType comparison is needed.
                X86BlockEmitter.EmitPublishCount(x, p);
                x.MovReg64Imm64(X64Reg.RAX, target);
                x.CallReg(X64Reg.RAX);
                X86BlockEmitter.EmitReloadCount(x, p);
            }

            if (!store && op.Rt == 0) x.MovMem32Imm32(p.GPrBase, 0, 0);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int ok = x.JgeRel32Placeholder();
            X86BlockEmitter.EmitExceptionEaxExitBlock(x, p, faultIndex);
            x.PatchRel32(ok, x.Position);
        }

        // Fast access through a resolved real TLB.MapEntry.
        // Entry: R10 = MapEntry*, RCX = byte offset (EA - vBase),
        // R8D = ramType, R9 = validated mem32 alias, RAX = effective address.
        // Fast access through resolved mapping state.
        // Entry: RCX = byte offset (EA-vBase), R8D = ramType, R9 = mem32 backing.
        private static void EmitMemoryAtEntry(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool store, bool signExtend)
        {
            bool merge = bits == -32 || bits == -33;

            if (!store)
            {
                if (merge)
                {
                    x.MovReg64Reg64(X64Reg.R10, X64Reg.R9);
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RDX, unchecked((int)~3u));
                    x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
                    EmitNativeLoadMerge(x, p, ref op, bits);
                    return;
                }

                // Plain widths read [mem32 + offset] directly.
                if (bits == 8)
                {
                    if (signExtend) x.Movsx64FromMem8BaseIndex(X64Reg.RAX, X64Reg.R9, X64Reg.RCX);
                    else x.Movzx32FromMem8BaseIndexSib(X64Reg.RAX, X64Reg.R9, X64Reg.RCX);
                }
                else if (bits == 16)
                {
                    if (signExtend) x.Movsx32FromMem16BaseIndex(X64Reg.RAX, X64Reg.R9, X64Reg.RCX);
                    else x.Movzx32FromMem16BaseIndex(X64Reg.RAX, X64Reg.R9, X64Reg.RCX);
                }
                else
                {
                    x.Mov32BaseIndex(X64Reg.RAX, X64Reg.R9, X64Reg.RCX);
                }
                if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), X64Reg.RAX);
                return;
            }

            if (merge)
            {
                x.MovReg64Reg64(X64Reg.R11, X64Reg.R9);
                x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                x.Shr32Imm(X64Reg.R9, 2);
                x.Push(X64Reg.R8);
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                x.And32Imm(X64Reg.RDX, unchecked((int)~3u));
                x.MovReg64Reg64(X64Reg.R10, X64Reg.R11);
                x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
                EmitNativeStoreMerge(x, p, ref op, bits);
                x.Pop(X64Reg.R8);
            }
            else
            {
                // Plain widths write [mem32 + offset] directly. Neither the value load
                // nor the store writes flags, so the ramType test before the HW exit
                // still decides the uncached exit below.
                if (p.TryGetConstGpr(op.Rt, out uint constStore))
                    x.MovReg32Imm32(X64Reg.RDX, unchecked((int)constStore));
                else
                    x.Mov32(X64Reg.RDX, p.GPrBase, Gpr(op.Rt));
                if (bits == 8)
                    x.MovMem8FromReg8BaseIndex(X64Reg.R9, X64Reg.RCX, X64Reg.RDX);
                else if (bits == 16)
                    x.MovMem16FromReg16BaseIndex(X64Reg.R9, X64Reg.RCX, X64Reg.RDX);
                else
                    x.MovMem32BaseIndex(X64Reg.R9, X64Reg.RCX, X64Reg.RDX);
                int uncachedPlain = x.JnzRel32Placeholder();
                x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                x.Shr32Imm(X64Reg.R9, 2);
                EmitValidMapGatedInvalidate(x, p);
                x.PatchRel32(uncachedPlain, x.Position);
                return;
            }

            x.Cmp32Imm(X64Reg.R8, 0);
            int uncached = x.JnzRel32Placeholder();
            EmitValidMapGatedInvalidate(x, p);
            x.PatchRel32(uncached, x.Position);
        }

        // Cache coherency for a store whose word index is in R9: the pinned
        // valid-map gates the managed invalidate call so clean words cost one
        // byte test.
        private static void EmitValidMapGatedInvalidate(X64Emitter x, X64RegPlan p)
        {
            // A word with live code jumps to the invalidation call at the end of the
            // block, which comes back here; a store over clean words falls through.
            x.MovReg64Imm64(X64Reg.R10, unchecked((long)_nativeIopRamCacheValid));
            x.CmpMem8Imm8BaseIndex(X64Reg.R10, X64Reg.R9, 0);
            x.DeferredMemoryPlan = p;
            x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
            {
                Kind = 5, Entry = x.JnzRel32Placeholder(), Resume = x.Position, Reg = -1
            });
        }

        private static void EmitMemoryAtBase(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool store, bool signExtend, ulong nativeBase, int offsetMask, bool invalidateStores)
        {
            x.MovReg64Imm64(X64Reg.R10, unchecked((long)nativeBase));
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.And32Imm(X64Reg.RCX, offsetMask);
            bool trackWord = store && invalidateStores && _nativeIopRamCacheValid != 0;
            if (bits == -32 || bits == -33)
            {
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                x.And32Imm(X64Reg.RDX, unchecked((int)~3u));
                if (trackWord)
                {
                    x.MovReg32Reg32(X64Reg.R9, X64Reg.RDX);
                    x.Shr32Imm(X64Reg.R9, 2);
                }
                x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
            }
            else
            {
                if (trackWord)
                {
                    x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                    x.Shr32Imm(X64Reg.R9, 2);
                }
                x.Add64RegReg(X64Reg.R10, X64Reg.RCX);
            }

            if (!store)
            {
                EmitNativeLoad(x, p, ref op, bits, signExtend);
                return;
            }

            EmitNativeStore(x, p, ref op, bits);

            if (!trackWord)
                return;

            // Cache coherency: an IOP RAM write over a word with a live decoded or
            // compiled cache entry must invalidate the overlapping blocks.  The
            // pinned valid-map gates the managed call so clean words cost one test.
            x.MovReg64Imm64(X64Reg.R10, unchecked((long)_nativeIopRamCacheValid));
            x.Movzx32FromMem8BaseIndex(X64Reg.RCX, X64Reg.R10, X64Reg.R9);
            x.Test32RegReg(X64Reg.RCX, X64Reg.RCX);
            int clean = x.JzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.R9);
            X86BlockEmitter.EmitNativeInvalidationCall(x);
            x.PatchRel32(clean, x.Position);
        }

        private static void EmitNativeLoad(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool signExtend)
        {
            if (bits == 8)
            {
                if (signExtend) x.Movsx64FromMem8(X64Reg.RAX, X64Reg.R10, 0);
                else x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R10, 0);
            }
            else if (bits == 16)
            {
                if (signExtend) x.Movsx32FromMem16(X64Reg.RAX, X64Reg.R10, 0);
                else x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R10, 0);
            }
            else if (bits == 32)
            {
                x.Mov32(X64Reg.RAX, X64Reg.R10, 0);
            }
            else
            {
                EmitNativeLoadMerge(x, p, ref op, bits);
                return;
            }

            if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), X64Reg.RAX);
        }

        private static void EmitNativeLoadMerge(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits)
        {
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.Mov32(X64Reg.RDX, X64Reg.R10, 0);
            x.And32Imm(X64Reg.RCX, 3);
            if (bits == -32)
            {
                x.Xor32Imm(X64Reg.RCX, 3);
                x.Shl32Imm(X64Reg.RCX, 3);
                x.MovReg32Imm32(X64Reg.RAX, -1);
                x.Shl32Cl(X64Reg.RAX);
                x.Shl32Cl(X64Reg.RDX);
            }
            else
            {
                x.Shl32Imm(X64Reg.RCX, 3);
                x.MovReg32Imm32(X64Reg.RAX, -1);
                x.Shr32Cl(X64Reg.RAX);
                x.Shr32Cl(X64Reg.RDX);
            }
            x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rt));
            x.Not32(X64Reg.RAX);
            x.And32RegReg(X64Reg.RCX, X64Reg.RAX);
            x.Or32RegReg(X64Reg.RCX, X64Reg.RDX);
            if (op.Rt != 0) x.MovMem32(p.GPrBase, Gpr(op.Rt), X64Reg.RCX);
        }

        private static void EmitNativeStore(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits)
        {
            if (p.TryGetConstGpr(op.Rt, out uint constStore))
            {
                if (constStore == 0) x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
                else x.MovReg32Imm32(X64Reg.RDX, unchecked((int)constStore));
            }
            else
            {
                x.Mov32(X64Reg.RDX, p.GPrBase, Gpr(op.Rt));
            }
            if (bits == 8)
                x.MovMem8FromReg8(X64Reg.R10, 0, X64Reg.RDX);
            else if (bits == 16)
                x.MovMem16FromReg16(X64Reg.R10, 0, X64Reg.RDX);
            else if (bits == 32)
                x.MovMem32(X64Reg.R10, 0, X64Reg.RDX);
            else
                EmitNativeStoreMerge(x, p, ref op, bits);
        }

        private static void EmitNativeStoreMerge(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits)
        {
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.Mov32(X64Reg.RAX, X64Reg.R10, 0);
            x.And32Imm(X64Reg.RCX, 3);
            if (bits == -32)
            {
                x.Xor32Imm(X64Reg.RCX, 3);
                x.Shl32Imm(X64Reg.RCX, 3);
                x.MovReg32Imm32(X64Reg.RDX, -1);
                x.Shr32Cl(X64Reg.RDX);
                if (p.TryGetConstGpr(op.Rt, out uint constStore))
                {
                    if (constStore == 0) x.Xor32RegReg(X64Reg.R8, X64Reg.R8);
                    else x.MovReg32Imm32(X64Reg.R8, unchecked((int)constStore));
                }
                else x.Mov32(X64Reg.R8, p.GPrBase, Gpr(op.Rt));
                x.Shr32Cl(X64Reg.R8);
            }
            else
            {
                x.Shl32Imm(X64Reg.RCX, 3);
                x.MovReg32Imm32(X64Reg.RDX, -1);
                x.Shl32Cl(X64Reg.RDX);
                if (p.TryGetConstGpr(op.Rt, out uint constStore))
                {
                    if (constStore == 0) x.Xor32RegReg(X64Reg.R8, X64Reg.R8);
                    else x.MovReg32Imm32(X64Reg.R8, unchecked((int)constStore));
                }
                else x.Mov32(X64Reg.R8, p.GPrBase, Gpr(op.Rt));
                x.Shl32Cl(X64Reg.R8);
            }
            x.Not32(X64Reg.RDX);
            x.And32RegReg(X64Reg.RAX, X64Reg.RDX);
            x.Or32RegReg(X64Reg.RAX, X64Reg.R8);
            x.MovMem32(X64Reg.R10, 0, X64Reg.RAX);
        }

        private static bool Emit_ASM_DIV(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(X64Reg.RAX, p.GPrBase, Gpr(op.Rs));
            x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rt));
            x.Cmp32Imm(X64Reg.RCX, 0);
            int divZero = x.JeRel32Placeholder();

            x.Cmp32Imm(X64Reg.RAX, int.MinValue);
            int normalA = x.JnzRel32Placeholder();
            x.Cmp32Imm(X64Reg.RCX, -1);
            int normalB = x.JnzRel32Placeholder();
            x.MovMem32Imm32(p.HIloSABase, Lo(), int.MinValue);
            x.MovMem32Imm32(p.HIloSABase, Hi(), 0);
            int doneOverflow = x.JmpRel32Placeholder();

            x.PatchRel32(normalA, x.Position);
            x.PatchRel32(normalB, x.Position);
            x.Cdq();
            x.Idiv32Reg(X64Reg.RCX);
            x.MovMem32(p.HIloSABase, Lo(), X64Reg.RAX);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RDX);
            int doneNormal = x.JmpRel32Placeholder();

            x.PatchRel32(divZero, x.Position);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int negDividend = x.JlRel32Placeholder();
            x.MovMem32Imm32(p.HIloSABase, Lo(), -1);
            int doneZero = x.JmpRel32Placeholder();
            x.PatchRel32(negDividend, x.Position);
            x.MovMem32Imm32(p.HIloSABase, Lo(), 1);

            int done = x.Position;
            x.PatchRel32(doneOverflow, done);
            x.PatchRel32(doneNormal, done);
            x.PatchRel32(doneZero, done);
            return true;
        }
        private static bool Emit_ASM_DIVU(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(X64Reg.RAX, p.GPrBase, Gpr(op.Rs));
            x.Mov32(X64Reg.RCX, p.GPrBase, Gpr(op.Rt));
            x.Cmp32Imm(X64Reg.RCX, 0);
            int divZero = x.JeRel32Placeholder();
            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            x.Div32Reg(X64Reg.RCX);
            x.MovMem32(p.HIloSABase, Lo(), X64Reg.RAX);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RDX);
            int doneNormal = x.JmpRel32Placeholder();
            x.PatchRel32(divZero, x.Position);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RAX);
            x.MovMem32Imm32(p.HIloSABase, Lo(), -1);
            x.PatchRel32(doneNormal, x.Position);
            return true;
        }
        private static bool Emit_ASM_MULT(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(X64Reg.RAX, p.GPrBase, Gpr(op.Rs));
            x.Imul32(p.GPrBase, Gpr(op.Rt));
            x.MovMem32(p.HIloSABase, Lo(), X64Reg.RAX);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RDX);
            return true;
        }

        private static bool Emit_ASM_MULTU(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            x.Mov32(X64Reg.RAX, p.GPrBase, Gpr(op.Rs));
            x.Mul32(p.GPrBase, Gpr(op.Rt));
            x.MovMem32(p.HIloSABase, Lo(), X64Reg.RAX);
            x.MovMem32(p.HIloSABase, Hi(), X64Reg.RDX);
            return true;
        }
        private static bool Emit_ASM_BREAK(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_Breakpoint);
            return true;
        }
        private static bool Emit_ASM_RFE(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            EmitCop0Usability(x, p, op.iIndex);
            x.Mov32(p.T0, p.CPrBase, Cpr(12));
            x.MovReg32Reg32(p.T1, p.T0);
            x.And32Imm(p.T0, unchecked((int)~0x0Fu));
            x.Shr32Imm(p.T1, 2);
            x.And32Imm(p.T1, 0x0F);
            x.Or32RegReg(p.T0, p.T1);
            x.MovMem32(p.CPrBase, Cpr(12), p.T0);

            x.MovReg64Imm64(p.T0, (long)_iop.runState);
            x.MovMem8Imm8(p.T0, RunStateIsInterrupted, 0);
            x.Movzx32FromMem8(p.T1, p.T0, RunStateWasPolling);
            x.MovMem8FromReg8(p.T0, RunStatePollingMode, p.T1);
            return true;
        }
        private static bool Emit_ASM_SYSCALL(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            X86BlockEmitter.EmitSyscallExitBlock(x, p, op.iIndex, delaySlot: p.EmittingDelaySlot);
            return true;
        }
        // These encodings are reserved on the MIPS-I IOP.
        private static bool Emit_Trap_CompareRegs(X64Emitter x, X64RegPlan p, ref ICacheEntry op, byte noTrapCc)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Cmp32(p.T0, p.GPrBase, Gpr(op.Rt));
            int noTrap = x.JccRel32Placeholder(noTrapCc);
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_ReservedInstruction);
            x.PatchRel32(noTrap, x.Position);
            return true;
        }

        private static bool Emit_Trap_CompareImm(X64Emitter x, X64RegPlan p, ref ICacheEntry op, byte noTrapCc)
        {
            x.Mov32(p.T0, p.GPrBase, Gpr(op.Rs));
            x.Cmp32Imm(p.T0, op.Imm);
            int noTrap = x.JccRel32Placeholder(noTrapCc);
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_ReservedInstruction);
            x.PatchRel32(noTrap, x.Position);
            return true;
        }

        private static bool Emit_Trap_Unconditional(X64Emitter x, X64RegPlan p, ref ICacheEntry op)
        {
            X86BlockEmitter.EmitExceptionExitBlock(x, p, op.iIndex, EXC_ReservedInstruction);
            return true;
        }

        private static bool Emit_ASM_TEQ(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TEQI(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TGE(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TGEI(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TGEIU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TGEU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TLT(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TLTI(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TLTIU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TLTU(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TNE(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
        private static bool Emit_ASM_TNEI(X64Emitter x, X64RegPlan p, ref ICacheEntry op) => Emit_Trap_Unconditional(x, p, ref op);
    }
}
