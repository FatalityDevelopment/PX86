using RSPAssembly = PX86.RSP;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class RSP
    {
        private static void _ASM_ADD(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = unchecked((uint)((int)a + (int)b));
        }
        private static void _ASM_ADDU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = unchecked(a + b);
        }
        private static void _ASM_SUB(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = unchecked((uint)((int)a - (int)b));
        }
        private static void _ASM_SUBU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = unchecked(a-b);
        }
        private static void _ASM_AND(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = a & b;
        }
        private static void _ASM_OR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = a | b;
        }
        private static void _ASM_XOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = a ^ b;
        }
        private static void _ASM_NOR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = ~(a | b);
        }
        private static void _ASM_SLT(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = (int)a < (int)b ? 1u : 0;
        }
        private static void _ASM_SLTU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = a < b ? 1u : 0;
        }
        private static void _ASM_SLL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = b << c.Sa;
        }
        private static void _ASM_SRL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = b >> c.Sa;
        }
        private static void _ASM_SRA(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = (uint)((int)b >> c.Sa);
        }
        private static void _ASM_SLLV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = b << (int)(a & 31);
        }
        private static void _ASM_SRLV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = b >> (int)(a & 31);
        }
        private static void _ASM_SRAV(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[d] = (uint)((int)b >> (int)(a & 31));
        }
        private static void _ASM_ADDI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = unchecked(a + (uint)c.Imm);
        }
        private static void _ASM_ADDIU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = unchecked(a + (uint)c.Imm);
        }
        private static void _ASM_ANDI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = a & c.uImm;
        }
        private static void _ASM_ORI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = a | c.uImm;
        }
        private static void _ASM_XORI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = a ^ c.uImm;
        }
        private static void _ASM_SLTI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = (int)a < c.Imm ? 1u : 0;
        }
        private static void _ASM_SLTIU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = a < unchecked((uint)c.Imm) ? 1u : 0;
        }
        private static void _ASM_LUI(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = (uint)c.uImm << 16;
        }
        private static void _ASM_LB(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = unchecked((uint)(sbyte)Bus.Read_RSP(a + (uint)c.Imm, 8));
        }
        private static void _ASM_LBU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = Bus.Read_RSP(a + (uint)c.Imm, 8);
        }
        private static void _ASM_LH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = unchecked((uint)(short)Bus.Read_RSP(a + (uint)c.Imm, 16));
        }
        private static void _ASM_LHU(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = Bus.Read_RSP(a + (uint)c.Imm, 16);
        }
        private static void _ASM_LW(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = Bus.Read_RSP(a + (uint)c.Imm, 32);
        }
        private static void _ASM_SB(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            Bus.Write_RSP(a + (uint)c.Imm, b, 8);
        }
        private static void _ASM_SH(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            Bus.Write_RSP(a + (uint)c.Imm, b, 16);
        }
        private static void _ASM_SW(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            Bus.Write_RSP(a + (uint)c.Imm, b, 32);
        }
        private static void _ASM_BEQ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if (r.gpr[c.Rs] == r.gpr[c.Rt])
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BNE(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if (r.gpr[c.Rs] != r.gpr[c.Rt])
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BLEZ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if ((int)r.gpr[c.Rs] <= 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BGTZ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if ((int)r.gpr[c.Rs] > 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BLTZ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if ((int)r.gpr[c.Rs] < 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BGEZ(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            if ((int)r.gpr[c.Rs] >= 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BLTZAL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int value = (int)r.gpr[c.Rs];
            r.gpr[31] = (r.State->PC + 4) & 0xffc;
            if (value < 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_BGEZAL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            int value = (int)r.gpr[c.Rs];
            r.gpr[31] = (r.State->PC + 4) & 0xffc;
            if (value >= 0)
            {
                r.State->BranchTarget = (r.State->PC + ((uint)(c.Imm << 2))) & 0xffc;
                r.State->IsBranching = 1;
            }
        }
        private static void _ASM_J(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            r.State->BranchTarget = (c.Target << 2) & 0xffc;
            r.State->IsBranching = 1;
        }
        private static void _ASM_JAL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            r.gpr[31] = (r.State->PC + 4) & 0xffc;
            r.State->BranchTarget = (c.Target << 2) & 0xffc;
            r.State->IsBranching = 1;
        }
        private static void _ASM_JR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            r.State->BranchTarget = (r.gpr[c.Rs]) & 0xffc;
            r.State->IsBranching = 1;
        }
        private static void _ASM_JALR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint target = r.gpr[c.Rs];
            r.gpr[c.Rd] = (r.State->PC + 4) & 0xffc;
            r.State->BranchTarget = (target) & 0xffc;
            r.State->IsBranching = 1;
        }
        private static void _ASM_BREAK(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.State->Status |= 3;
        }
        private static void _ASM_MFC0(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.gpr[t] = r.sp.ReadCOP0(d);
        }
        private static void _ASM_MTC0(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint a = r.gpr[c.Rs];
            uint b = r.gpr[c.Rt];
            int d = c.Rd;
            int t = c.Rt;
            r.sp.WriteCOP0(d, b);
            // COP0 register 9 is DPC_END. Yield only when a submission is
            // actually produced, without probing every executed opcode.
            if (d == 9 && r.sp.RDPSubmissionPending)
                r.sliceLimit = r.executed + 1;
        }

        // RSP data memory is big endian. Unaligned transfers preserve the
        // register bytes outside the selected portion of the aligned word.
        private static void _ASM_LWL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = r.gpr[c.Rs] + (uint)c.Imm;
            uint aligned = address & ~3u;
            uint value = r.gpr[c.Rt];
            for (uint i = 0; i <= (address & 3); i++)
            {
                int shift = 24 - (int)(i * 8);
                value = (value & ~(0xffu << shift)) | (Bus.Read_RSP(aligned + i, 8) << shift);
            }
            r.gpr[c.Rt] = value;
        }
        private static void _ASM_LWR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = r.gpr[c.Rs] + (uint)c.Imm;
            uint aligned = address & ~3u;
            uint value = r.gpr[c.Rt];
            for (uint i = address & 3; i < 4; i++)
            {
                int shift = 24 - (int)(i * 8);
                value = (value & ~(0xffu << shift)) | (Bus.Read_RSP(aligned + i, 8) << shift);
            }
            r.gpr[c.Rt] = value;
        }
        private static void _ASM_SWL(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = r.gpr[c.Rs] + (uint)c.Imm;
            uint aligned = address & ~3u;
            uint value = r.gpr[c.Rt];
            for (uint i = 0; i <= (address & 3); i++)
                Bus.Write_RSP(aligned + i, value >> (24 - (int)(i * 8)), 8);
        }
        private static void _ASM_SWR(RSP r, ref RSPAssembly.ICacheEntry c)
        {
            uint address = r.gpr[c.Rs] + (uint)c.Imm;
            uint aligned = address & ~3u;
            uint value = r.gpr[c.Rt];
            for (uint i = address & 3; i < 4; i++)
                Bus.Write_RSP(aligned + i, value >> (24 - (int)(i * 8)), 8);
        }
    }
}
