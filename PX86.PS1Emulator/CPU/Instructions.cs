using PX86;
using PX86.PS1Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

using ICacheEntry = PX86.R3000A.ICacheEntry;
namespace PX86.PS1Emulator.CPU
{
    public unsafe partial class CPU
    {
        private static readonly uint[] Cop0WriteMask =
        {
            0x00000000, // 0  N/A
            0x00000000, // 1  N/A
            0x00000000, // 2  N/A
            0xFFFFFFFF, // 3  BPC
            0x00000000, // 4  N/A
            0xFFFFFFFF, // 5  BDA
            0x00000000, // 6  JUMPDEST
            0xFFC0F03F, // 7  DCIC
            0x00000000, // 8  BadVAddr
            0xFFFFFFFF, // 9  BDAM
            0x00000000, // 10 N/A
            0xFFFFFFFF, // 11 BPCM
            0xF04FFF3F, // 12 SR
            0x00000300, // 13 CAUSE
            0xFFFFFFFF, // 14 EPC
            0x00000000  // 15 PRID
        };

        //------------------------------------------------------------------------------- Math
        public static int _ASM_ADD(CPU cpu, ref ICacheEntry op) // add
        {
            //add rd, rs, rt
            //3-> rs, rt, rd
            int rd = op.Rd;
            int a = cpu.GPr[op.Rs].s32;
            int b = cpu.GPr[op.Rt].s32;
            int r = a + b;

            // Overflow detection: (a ^ r) & (b ^ r) < 0
            if (((a ^ r) & (b ^ r)) < 0)
                return EXC_Overflow;

            if (rd != 0)
            {
                if (cpu.runState->LoadReg == rd) cpu.runState->LoadReg = 0;
                cpu.GPr[rd].s32 = r;
            }
            return 0;
        }

        public static int _ASM_ADDI(CPU cpu, ref ICacheEntry op) // addi
        {
            //addi rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            int a = cpu.GPr[op.Rs].s32;
            int imm = op.Imm;   // signed immediate
            int r = a + imm;

            if (((a ^ r) & (imm ^ r)) < 0)
                return EXC_Overflow;

            if (rt != 0)
            {
                if (cpu.runState->LoadReg == rt) cpu.runState->LoadReg = 0;
                cpu.GPr[rt].s32 = r;
            }
            return 0;
        }

        public static int _ASM_ADDIU(CPU cpu, ref ICacheEntry op) // addiu
        {
            //addiu rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            int r = cpu.GPr[op.Rs].s32 + op.Imm; // signed add, no overflow trap

            if (cpu.runState->LoadReg == rt) cpu.runState->LoadReg = 0;
            cpu.GPr[rt].s32 = r;
            return 0;
        }

        public static int _ASM_ADDU(CPU cpu, ref ICacheEntry op) // addu
        {
            //addu rd, rs, rt
            //3-> rs, rt, rd
            int rd = op.Rd;
            if (rd == 0) return 0;

            int r = cpu.GPr[op.Rs].s32 + cpu.GPr[op.Rt].s32;

            if (cpu.runState->LoadReg == rd) cpu.runState->LoadReg = 0;
            cpu.GPr[rd].s32 = r;
            return 0;
        }

        public static int _ASM_AND(CPU cpu, ref ICacheEntry op) // and
        {
            //and rd, rs, rt
            //3-> rs, rt, rd
            int rd = op.Rd;
            if (rd == 0) return 0;

            uint r = cpu.GPr[op.Rs].u32 & cpu.GPr[op.Rt].u32;

            if (cpu.runState->LoadReg == rd) cpu.runState->LoadReg = 0;
            cpu.GPr[rd].u32 = r;
            return 0;
        }

        public static int _ASM_ANDI(CPU cpu, ref ICacheEntry op) // andi
        {
            //andi rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            uint r = cpu.GPr[op.Rs].u32 & op.uImm;

            if (cpu.runState->LoadReg == rt) cpu.runState->LoadReg = 0;
            cpu.GPr[rt].u32 = r;
            return 0;
        }
        //------------------------------------------------------------------------------- Branching
        public static int _ASM_BC0F(CPU cpu, ref ICacheEntry op) // bc0f
        {
            if ((cpu.CPr[12] & 0x10000000u) == 0)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            cpu.runState->isBranching = 1;
            cpu.runState->BranchTaken = 1;
            cpu.runState->GlobalNewIndex = op.bTarget;
            return 0;
        }

        public static int _ASM_BC0T(CPU cpu, ref ICacheEntry op) // bc0t
        {
            if ((cpu.CPr[12] & 0x10000000u) == 0)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            cpu.runState->isBranching = 1;
            cpu.runState->BranchTaken = 0;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            return 0;
        }

        public static int _ASM_BEQ(CPU cpu, ref ICacheEntry op) // beq
        {
            //beq rs, rt, %i
            //3-> rs, rt, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 == cpu.GPr[op.Rt].s32)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BGEZ(CPU cpu, ref ICacheEntry op) // bgez
        {
            //bgez rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 >= 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BGEZAL(CPU cpu, ref ICacheEntry op) // bgezal
        {
            //bgezal rs, %i
            //2-> rs, %i
            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 >= 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }

            if (cpu.runState->LoadReg == 31) cpu.runState->LoadReg = 0;
            cpu.GPr[31].s32 = unchecked(cpu.Position + 8);
            return 0;
        }

        public static int _ASM_BGTZ(CPU cpu, ref ICacheEntry op) // bgtz
        {
            //bgtz rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 > 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLEZ(CPU cpu, ref ICacheEntry op) // blez
        {
            //blez rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 <= 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLTZ(CPU cpu, ref ICacheEntry op) // bltz
        {
            //bltz rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 < 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLTZAL(CPU cpu, ref ICacheEntry op) // bltzal
        {
            //bltzal rs, %i
            //2-> rs, %i
            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 < 0)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }

            if (cpu.runState->LoadReg == 31) cpu.runState->LoadReg = 0;
            cpu.GPr[31].s32 = unchecked(cpu.Position + 8);
            return 0;
        }

        public static int _ASM_BNE(CPU cpu, ref ICacheEntry op) // bne
        {
            //bne rs, rt, %i
            //3-> rs, rt, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.runState->BranchTaken = 0;
            if (cpu.GPr[op.Rs].s32 != cpu.GPr[op.Rt].s32)
            {
                cpu.runState->BranchTaken = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BREAK(CPU cpu, ref ICacheEntry op) // break
        {
            //break (%d)
            //1-> %d

            // CPU break instruction triggers Breakpoint exception.
            return EXC_Breakpoint;
        }

        public static int _ASM_CACHE(CPU cpu, ref ICacheEntry op) // cache
        {
            //cache cvar, %i(base)
            //3-> base, cvar, %i

            return UnknownInstruction;
        }

        public static int _ASM_DIV(CPU cpu, ref ICacheEntry op) // div
        {
            //div rs, rt
            //2-> rs, rt

            int rs = cpu.GPr[op.Rs].s32;
            int rt = cpu.GPr[op.Rt].s32;

            if (rt == 0)
            {
                cpu.HIloSA[0].s32 = rs;
                cpu.HIloSA[1].s32 = (rs >= 0) ? -1 : 1;
                return 0;
            }

            if (rs == int.MinValue && rt == -1)
            {
                cpu.HIloSA[1].s32 = int.MinValue;
                cpu.HIloSA[0].s32 = 0;
                return 0;
            }

            cpu.HIloSA[1].s32 = rs / rt;
            cpu.HIloSA[0].s32 = rs % rt;
            return 0;
        }

        public static int _ASM_DIVU(CPU cpu, ref ICacheEntry op) // divu
        {
            //divu rs, rt
            //2-> rs, rt

            uint rs = cpu.GPr[op.Rs].u32;
            uint rt = cpu.GPr[op.Rt].u32;

            if (rt == 0)
            {
                cpu.HIloSA[0].u32 = rs;         // HI
                cpu.HIloSA[1].u32 = 0xFFFFFFFF; // LO
                return 0;
            }

            cpu.HIloSA[1].u32 = rs / rt; // LO
            cpu.HIloSA[0].u32 = rs % rt; // HI
            return 0;
        }

        public static int _ASM_J(CPU cpu, ref ICacheEntry op) // j
        {
            uint targetAddr = ((unchecked((uint)cpu.Position) + 4) & 0xF0000000u) | ((op.u32 & 0x03FFFFFFu) << 2);
            cpu.runState->isBranching = 2;
            cpu.runState->BranchTaken = 1;
            uint gi = 0;
            int rt = cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = rt < 0 ? (byte)2 : cpu.newRAM == RAM.MainRAM ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi >> 2);
            return 0;
        }

        public static int _ASM_JAL(CPU cpu, ref ICacheEntry op) // jal
        {
            uint targetAddr = ((unchecked((uint)cpu.Position) + 4) & 0xF0000000u) | ((op.u32 & 0x03FFFFFFu) << 2);
            cpu.runState->isBranching = 2;
            cpu.runState->BranchTaken = 1;
            uint gi = 0;
            int rt = cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = rt < 0 ? (byte)2 : cpu.newRAM == RAM.MainRAM ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi >> 2);
            if (cpu.runState->LoadReg == 31) cpu.runState->LoadReg = 0;
            cpu.GPr[31].s32 = unchecked(cpu.Position + 8);
            return 0;
        }

        public static int _ASM_JALR(CPU cpu, ref ICacheEntry op) // jalr
        {
            //jalr rs
            //rd, rs
            //2-> rs, rd
            cpu.runState->isBranching = 2;
            cpu.runState->BranchTaken = 1;

            uint targetAddr = cpu.GPr[op.Rs].u32;

            if ((targetAddr & 3) != 0)
            {
                cpu.runState->NewRam = 2;
                cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
                if (op.Rd != 0)
                {
                    if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                    cpu.GPr[op.Rd].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);
                }
                return 0;
            }

            uint gi = 0;
            int rc = cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = rc < 0 ? (byte)2 : cpu.newRAM == RAM.MainRAM ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            if (op.Rd > 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);
            }

            return 0;
        }

        public static int _ASM_JR(CPU cpu, ref ICacheEntry op) // jr
        {
            //jr rs
            //1-> rs
            cpu.runState->isBranching = 2;
            cpu.runState->BranchTaken = 1;
            uint targetAddr = cpu.GPr[op.Rs].u32;

            if ((targetAddr & 3) != 0)
            {
                cpu.runState->NewRam = 2;
                cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
                return 0;
            }

            uint gi = 0;
            int rc = cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = rc < 0 ? (byte)2 : cpu.newRAM == RAM.MainRAM ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            return 0;
        }

        public static int _ASM_LB(CPU cpu, ref ICacheEntry op) // lb
        {
            //lb rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 8);
        }

        public static int _ASM_LBU(CPU cpu, ref ICacheEntry op) // lbu
        {
            //lbu rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 9);
        }

        public static int _ASM_LH(CPU cpu, ref ICacheEntry op) // lh
        {
            //lh rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 16);
        }

        public static int _ASM_LHU(CPU cpu, ref ICacheEntry op) // lhu
        {
            //lhu rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 17);
        }

        public static int _ASM_LUI(CPU cpu, ref ICacheEntry op) // lui
        {
            //lui rt, %i
            //2-> rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            if (cpu.runState->LoadReg == rt) cpu.runState->LoadReg = 0;
            cpu.GPr[rt].u32 = (uint)(op.uImm << 16);
            return 0;
        }

        public static int _ASM_LW(CPU cpu, ref ICacheEntry op) // lw
        {
            //lw rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 32);
        }

        public static int _ASM_LWL(CPU cpu, ref ICacheEntry op) // lwl
        {
            //lwl rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -32);
        }
        public static int _ASM_LWR(CPU cpu, ref ICacheEntry op) // lwr
        {
            //lwr rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -33);
        }


        public static int _ASM_MFHI(CPU cpu, ref ICacheEntry op) // mfhi
        {
            //mfhi rd
            //1-> rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.HIloSA[0].s32;
            }

            return 0;
        }


        public static int _ASM_MFLO(CPU cpu, ref ICacheEntry op) // mflo
        {
            //mflo rd
            //1-> rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.HIloSA[1].s32;
            }

            return 0;
        }

        public static int _ASM_MFC0(CPU cpu, ref ICacheEntry op) // mfc0
        {
            if ((cpu.CPr[12] & 0x10000002u) == 2)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            //mfc0 rt, reg
            //rt, reg, sel
            //3-> rt, reg, sel

            if (op.Rd is 0 or 1 or 2 or 4 or 10) return UnknownInstruction;
            if (op.Rd >= 16) return NotImplementedYet;
            cpu.runState->NextLoadReg = op.Rt;
            cpu.runState->NextLoadValue = cpu.CPr[op.Rd];

            return 0;
        }

        public static int _ASM_MTC0(CPU cpu, ref ICacheEntry op) // mtc0
        {
            if ((cpu.CPr[12] & 0x10000002u) == 2)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            //mtc0 rt, reg
            //rt, reg, sel
            //3-> rt, reg, sel

            int reg = op.Rd;
            if (reg is 0 or 1 or 2 or 4 or 10) return UnknownInstruction;
            if ((uint)reg >= (uint)Cop0WriteMask.Length) return NotImplementedYet;
            uint value = cpu.GPr[op.Rt].u32;

            uint mask = Cop0WriteMask[reg];

            uint next = (cpu.CPr[reg] & ~mask) | (value & mask);
            cpu.CPr[reg] = next;

            if (reg == 12) // SR / Status
            {
                cpu.tlb.IsolatedCacheMode = (cpu.CPr[12] & (1u << 16)) != 0;
            }

            return 0;
        }


        public static int _ASM_MTHI(CPU cpu, ref ICacheEntry op) // mthi
        {
            //mthi rs
            //1-> rs

            cpu.HIloSA[0].s32 = cpu.GPr[op.Rs].s32;

            return 0;
        }


        public static int _ASM_MTLO(CPU cpu, ref ICacheEntry op) // mtlo
        {
            //mtlo rs
            //1-> rs

            cpu.HIloSA[1].s32 = cpu.GPr[op.Rs].s32;

            return 0;
        }


        public static int _ASM_MULT(CPU cpu, ref ICacheEntry op) // mult
        {
            //mult rs, rt
            //rd, rs, rt
            //3-> rs, rt, rd

            long r = (long)cpu.GPr[op.Rs].s32 * (long)cpu.GPr[op.Rt].s32;

            cpu.HIloSA[1].u32 = (uint)r;         // LO
            cpu.HIloSA[0].u32 = (uint)(r >> 32); // HI

            return 0;
        }


        public static int _ASM_MULTU(CPU cpu, ref ICacheEntry op) // multu
        {
            //multu rs, rt
            //rd, rs, rt
            //3-> rs, rt, rd

            ulong r = (ulong)cpu.GPr[op.Rs].u32 * (ulong)cpu.GPr[op.Rt].u32;

            cpu.HIloSA[1].u32 = (uint)r;         // LO
            cpu.HIloSA[0].u32 = (uint)(r >> 32); // HI

            return 0;
        }
        public static int _ASM_NOR(CPU cpu, ref ICacheEntry op) // nor
        {
            //nor rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = ~(cpu.GPr[op.Rs].u32 | cpu.GPr[op.Rt].u32);
            }

            return 0;
        }


        public static int _ASM_OR(CPU cpu, ref ICacheEntry op) // or
        {
            //or rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rs].u32 | cpu.GPr[op.Rt].u32;
            }

            return 0;
        }


        public static int _ASM_ORI(CPU cpu, ref ICacheEntry op) // ori
        {
            //ori rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
            {
                if (cpu.runState->LoadReg == op.Rt) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rt].u32 = cpu.GPr[op.Rs].u32 | op.uImm;
            }

            return 0;
        }


        public static int _ASM_RFE(CPU cpu, ref ICacheEntry op) // rfe
        {
            if ((op.u32 & 0x01FFFFFFu) != 0x10u) return UnknownInstruction;
            if ((cpu.CPr[12] & 0x10000002u) == 2)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            uint sr = cpu.CPr[12];

            cpu.CPr[12] = (sr & ~0x0Fu) | ((sr >> 2) & 0x0Fu);

            cpu.runState->isInterrupted = false;
            return 0;
        }


        public static int _ASM_SB(CPU cpu, ref ICacheEntry op) // sb
        {
            //sb rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 8);
        }


        public static int _ASM_SH(CPU cpu, ref ICacheEntry op) // sh
        {
            //sh rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 16);
        }


        public static int _ASM_SLL(CPU cpu, ref ICacheEntry op) // sll
        {
            //sll rd, rt, sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 << op.Sa;
            }

            return 0;
        }


        public static int _ASM_SLLV(CPU cpu, ref ICacheEntry op) // sllv
        {
            //sllv rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 << (cpu.GPr[op.Rs].s32 & 31);
            }

            return 0;
        }


        public static int _ASM_SLT(CPU cpu, ref ICacheEntry op) // slt
        {
            //slt rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = (cpu.GPr[op.Rs].s32 < cpu.GPr[op.Rt].s32) ? 1 : 0;
            }

            return 0;
        }


        public static int _ASM_SLTI(CPU cpu, ref ICacheEntry op) // slti
        {
            //slti rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
            {
                if (cpu.runState->LoadReg == op.Rt) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rt].s32 = (cpu.GPr[op.Rs].s32 < op.Imm) ? 1 : 0;
            }

            return 0;
        }
        public static int _ASM_SLTIU(CPU cpu, ref ICacheEntry op) // sltiu
        {
            //sltiu rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
            {
                if (cpu.runState->LoadReg == op.Rt) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rt].u32 = (cpu.GPr[op.Rs].u32 < unchecked((uint)op.Imm)) ? 1u : 0u;
            }

            return 0;
        }


        public static int _ASM_SLTU(CPU cpu, ref ICacheEntry op) // sltu
        {
            //sltu rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = (cpu.GPr[op.Rs].u32 < cpu.GPr[op.Rt].u32) ? 1u : 0u;
            }

            return 0;
        }


        public static int _ASM_SRA(CPU cpu, ref ICacheEntry op) // sra
        {
            //sra rd, rt sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 >> op.Sa;
            }

            return 0;
        }


        public static int _ASM_SRAV(CPU cpu, ref ICacheEntry op) // srav
        {
            //srav rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 >> (cpu.GPr[op.Rs].s32 & 31);
            }

            return 0;
        }


        public static int _ASM_SRL(CPU cpu, ref ICacheEntry op) // srl
        {
            //srl rd, rt, sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rt].u32 >> op.Sa;
            }

            return 0;
        }


        public static int _ASM_SRLV(CPU cpu, ref ICacheEntry op) // srlv
        {
            //srlv rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rt].u32 >> (cpu.GPr[op.Rs].s32 & 31);
            }

            return 0;
        }


        public static int _ASM_SUB(CPU cpu, ref ICacheEntry op) // sub
        {
            //sub rd, rs, rt
            //3-> rs, rt, rd

            int rd = op.Rd;
            int a = cpu.GPr[op.Rs].s32;
            int b = cpu.GPr[op.Rt].s32;
            int r = a - b;
            if (((a ^ b) & (a ^ r)) < 0)
                return EXC_Overflow;
            if (rd != 0)
            {
                if (cpu.runState->LoadReg == rd) cpu.runState->LoadReg = 0;
                cpu.GPr[rd].s32 = r;
            }

            return 0;
        }


        public static int _ASM_SUBU(CPU cpu, ref ICacheEntry op) // subu
        {
            //subu rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rs].u32 - cpu.GPr[op.Rt].u32;
            }

            return 0;
        }


        public static int _ASM_SW(CPU cpu, ref ICacheEntry op) // sw
        {
            //sw rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 32);
        }


        public static int _ASM_SWL(CPU cpu, ref ICacheEntry op) // swl
        {
            //swl rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -32);
        }


        public static int _ASM_SWR(CPU cpu, ref ICacheEntry op) // swr
        {
            //swr rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -33);
        }


        public static int _ASM_SYSCALL(CPU cpu, ref ICacheEntry op) // syscall
        {
            //syscall (%d)
            //1-> %d
            //ConsoleOutput.PrintLine(ConsoleColor.White, $"Syscall #{cpu.GPr[R3000A.GetIOPRegVal("v0")].s32} executed at 0x{cpu.Position:X8}");
            return EXC_Syscall;
        }


        public static int _ASM_TEQ(CPU cpu, ref ICacheEntry op) // teq
        {
            //teq rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TEQI(CPU cpu, ref ICacheEntry op) // teqi
        {
            //teqi rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }


        public static int _ASM_TGE(CPU cpu, ref ICacheEntry op) // tge
        {
            //tge rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TGEI(CPU cpu, ref ICacheEntry op) // tgei
        {
            //tgei rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }
        public static int _ASM_TGEIU(CPU cpu, ref ICacheEntry op) // tgeiu
        {
            //tgeiu rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }


        public static int _ASM_TGEU(CPU cpu, ref ICacheEntry op) // tgeu
        {
            //tgeu rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TLT(CPU cpu, ref ICacheEntry op) // tlt
        {
            //tlt rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TLTI(CPU cpu, ref ICacheEntry op) // tlti
        {
            //tlti rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }


        public static int _ASM_TLTIU(CPU cpu, ref ICacheEntry op) // tltiu
        {
            //tltiu rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }


        public static int _ASM_TLTU(CPU cpu, ref ICacheEntry op) // tltu
        {
            //tltu rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TNE(CPU cpu, ref ICacheEntry op) // tne
        {
            //tne rs, rt (%d)
            //3-> rs, rt, %d

            return UnknownInstruction;
        }


        public static int _ASM_TNEI(CPU cpu, ref ICacheEntry op) // tnei
        {
            //tnei rs, %i
            //2-> rs, %i

            return UnknownInstruction;
        }


        public static int _ASM_XOR(CPU cpu, ref ICacheEntry op) // xor
        {
            //xor rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
            {
                if (cpu.runState->LoadReg == op.Rd) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rs].s32 ^ cpu.GPr[op.Rt].s32;
            }

            return 0;
        }


        public static int _ASM_XORI(CPU cpu, ref ICacheEntry op) // xori
        {
            //xori rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
            {
                if (cpu.runState->LoadReg == op.Rt) cpu.runState->LoadReg = 0;
                cpu.GPr[op.Rt].u32 = cpu.GPr[op.Rs].u32 ^ op.uImm;
            }

            return 0;
        }
    }
}
