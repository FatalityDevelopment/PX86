using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Text;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        private static readonly uint[] IopCop0WriteMask =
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
            0xFFFFFFFF, // 12 SR
            0x00000300, // 13 CAUSE
            0xFFFFFFFF, // 14 EPC
            0x00000000  // 15 PRID
        };

        //------------------------------------------------------------------------------- Math
        public static int _ASM_ADD(IOP cpu, ref ICacheEntry op) // add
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

            if (rd != 0) cpu.GPr[rd].s32 = r;
            return 0;
        }

        public static int _ASM_ADDI(IOP cpu, ref ICacheEntry op) // addi
        {
            //addi rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            int a = cpu.GPr[op.Rs].s32;
            int imm = op.Imm;   // signed immediate
            int r = a + imm;

            if (((a ^ r) & (imm ^ r)) < 0)
                return EXC_Overflow;

            if (rt != 0) cpu.GPr[rt].s32 = r;
            return 0;
        }

        public static int _ASM_ADDIU(IOP cpu, ref ICacheEntry op) // addiu
        {
            //addiu rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            int r = cpu.GPr[op.Rs].s32 + op.Imm; // signed add, no overflow trap

            cpu.GPr[rt].s32 = r;
            return 0;
        }

        public static int _ASM_ADDU(IOP cpu, ref ICacheEntry op) // addu
        {
            //addu rd, rs, rt
            //3-> rs, rt, rd
            int rd = op.Rd;
            if (rd == 0) return 0;

            int r = cpu.GPr[op.Rs].s32 + cpu.GPr[op.Rt].s32;

            cpu.GPr[rd].s32 = r;
            return 0;
        }

        public static int _ASM_AND(IOP cpu, ref ICacheEntry op) // and
        {
            //and rd, rs, rt
            //3-> rs, rt, rd
            int rd = op.Rd;
            if (rd == 0) return 0;

            uint r = cpu.GPr[op.Rs].u32 & cpu.GPr[op.Rt].u32;

            cpu.GPr[rd].u32 = r;
            return 0;
        }

        public static int _ASM_ANDI(IOP cpu, ref ICacheEntry op) // andi
        {
            //andi rt, rs, %i
            //3-> rs, rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            uint r = cpu.GPr[op.Rs].u32 & op.uImm;

            cpu.GPr[rt].u32 = r;
            return 0;
        }
        //------------------------------------------------------------------------------- Branching
        public static int _ASM_BC0F(IOP cpu, ref ICacheEntry op) // bc0f
        {
            //bc0f %i
            //1-> %i

            // IOP R3000A has no COP0 condition flag.
            // bc0f never branches.
            return 0;
        }

        public static int _ASM_BC0T(IOP cpu, ref ICacheEntry op) // bc0t
        {
            //bc0t %i
            //1-> %i

            // IOP R3000A has no COP0 condition flag.
            // bc0t never branches.
            return 0;
        }

        public static int _ASM_BEQ(IOP cpu, ref ICacheEntry op) // beq
        {
            //beq rs, rt, %i
            //3-> rs, rt, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 == cpu.GPr[op.Rt].s32)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BGEZ(IOP cpu, ref ICacheEntry op) // bgez
        {
            //bgez rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 >= 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BGEZAL(IOP cpu, ref ICacheEntry op) // bgezal
        {
            //bgezal rs, %i
            //2-> rs, %i
            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.GPr[31].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);
            if (cpu.GPr[op.Rs].s32 >= 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }

            return 0;
        }

        public static int _ASM_BGTZ(IOP cpu, ref ICacheEntry op) // bgtz
        {
            //bgtz rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 > 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLEZ(IOP cpu, ref ICacheEntry op) // blez
        {
            //blez rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 <= 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLTZ(IOP cpu, ref ICacheEntry op) // bltz
        {
            //bltz rs, %i
            //2-> rs, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 < 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BLTZAL(IOP cpu, ref ICacheEntry op) // bltzal
        {
            //bltzal rs, %i
            //2-> rs, %i
            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            cpu.GPr[31].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);
            if (cpu.GPr[op.Rs].s32 < 0)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }

            return 0;
        }

        public static int _ASM_BNE(IOP cpu, ref ICacheEntry op) // bne
        {
            //bne rs, rt, %i
            //3-> rs, rt, %i

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iIndex + 2;
            if (cpu.GPr[op.Rs].s32 != cpu.GPr[op.Rt].s32)
            {
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _ASM_BREAK(IOP cpu, ref ICacheEntry op) // break
        {
            //break (%d)
            //1-> %d

            // IOP break instruction triggers Breakpoint exception.
            return EXC_Breakpoint;
        }

        public static int _ASM_CACHE(IOP cpu, ref ICacheEntry op) // cache
        {
            //cache cvar, %i(base)
            //3-> base, cvar, %i

            // IOP R3000A does not implement the cache instruction.
            // It is treated as a NOP on real hardware.
            return 0;
        }

        public static int _ASM_DIV(IOP cpu, ref ICacheEntry op) // div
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

        public static int _ASM_DIVU(IOP cpu, ref ICacheEntry op) // divu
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

        public static int _ASM_J(IOP cpu, ref ICacheEntry op) // j
        {
            //j target
            //1-> target

            if (op.iTarget == cpu.runState->GlobalIndex)
            {
                cpu.runState->isParked = true;
                return 0;
            }

            switch (cpu.ScanJumpHLE())
            {
                case 0: // HLE Reject
                    cpu.runState->isBranching = 1;
                    cpu.runState->GlobalNewIndex = op.iTarget;
                    break;

                case 1: // HLE Accept
                    {
                        // Return immediately
                        cpu.runState->isBranching = 2;
                        uint targetAddr = cpu.GPr[31].u32;

                        if ((targetAddr & 3) != 0) return EXC_AddrError_LoadFetch;

                        uint gi = 0;
                        cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
                        cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->BaseAddress);
                        cpu.runState->GlobalNewIndex = (int)(gi / 4);
                        break;
                    }

                case 2: // HLE Redirect
                    {
                        cpu.runState->isBranching = 2;
                        uint targetAddr = cpu.runState->redirectAddress;

                        if ((targetAddr & 3) != 0) return EXC_AddrError_LoadFetch;

                        uint gi = 0;
                        cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
                        cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->BaseAddress);
                        cpu.runState->GlobalNewIndex = (int)(gi / 4);
                        break;
                    }
            }

            return 0;
        }

        public static int _ASM_JAL(IOP cpu, ref ICacheEntry op) // jal
        {
            //jal target
            //1-> target

            cpu.runState->isBranching = 1;

            cpu.runState->GlobalNewIndex = op.iTarget;
            cpu.GPr[31].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);

            /*
            uint gi = 0;
            cpu.tlb.TranslateAddress((uint)(((op.u32 & 0x03FFFFFFu) * 4) | cpu.runState->BaseAddress), ref cpu.runState->BaseAddress, ref gi, ref cpu.newRAM);
            cpu.newRAM = cpu.execRAM;
            cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->BaseAddress);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            cpu.GPr[31].s32 = (int)(((cpu.runState->GlobalIndex + 2) * 4) | cpu.runState->BaseAddress);
            */

            return 0;
        }

        public static int _ASM_JALR(IOP cpu, ref ICacheEntry op) // jalr
        {
            //jalr rs
            //rd, rs
            //2-> rs, rd
            cpu.runState->isBranching = 2;

            uint targetAddr = cpu.GPr[op.Rs].u32;

            if ((targetAddr & 3) != 0)
            {
                cpu.runState->NewRam = 2;
                cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
                if (op.Rd != 0) cpu.GPr[op.Rd].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);
                return 0;
            }

            uint gi = 0;
            cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = cpu.newRAM == null ? (byte)2 : cpu.newRAM == RAM.IOP ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            if (op.Rd > 0)
                cpu.GPr[op.Rd].s32 = unchecked((int)(((uint)op.iIndex << 2) | cpu.runState->BaseAddress) + 8);

            return 0;
        }

        public static int _ASM_JR(IOP cpu, ref ICacheEntry op) // jr
        {
            //jr rs
            //1-> rs
            cpu.runState->isBranching = 2;
            uint targetAddr = cpu.GPr[op.Rs].u32;

            if ((targetAddr & 3) != 0)
            {
                cpu.runState->NewRam = 2;
                cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
                return 0;
            }

            uint gi = 0;
            cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->NewRam = cpu.newRAM == null ? (byte)2 : cpu.newRAM == RAM.IOP ? (byte)1 : (byte)0;
            cpu.runState->GlobalNewAddress = unchecked((int)targetAddr);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            return 0;
        }

        public static int _ASM_LB(IOP cpu, ref ICacheEntry op) // lb
        {
            //lb rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 8);
        }

        public static int _ASM_LBU(IOP cpu, ref ICacheEntry op) // lbu
        {
            //lbu rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 9);
        }

        public static int _ASM_LH(IOP cpu, ref ICacheEntry op) // lh
        {
            //lh rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 16);
        }

        public static int _ASM_LHU(IOP cpu, ref ICacheEntry op) // lhu
        {
            //lhu rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 17);
        }

        public static int _ASM_LUI(IOP cpu, ref ICacheEntry op) // lui
        {
            //lui rt, %i
            //2-> rt, %i
            int rt = op.Rt;
            if (rt == 0) return 0;

            cpu.GPr[rt].u32 = (uint)(op.uImm << 16);
            return 0;
        }

        public static int _ASM_LW(IOP cpu, ref ICacheEntry op) // lw
        {
            //lw rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 32);
        }

        public static int _ASM_LWL(IOP cpu, ref ICacheEntry op) // lwl
        {
            //lwl rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -32);
        }
        public static int _ASM_LWR(IOP cpu, ref ICacheEntry op) // lwr
        {
            //lwr rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Read_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -33);
        }


        public static int _ASM_MFHI(IOP cpu, ref ICacheEntry op) // mfhi
        {
            //mfhi rd
            //1-> rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.HIloSA[0].s32;

            return 0;
        }


        public static int _ASM_MFLO(IOP cpu, ref ICacheEntry op) // mflo
        {
            //mflo rd
            //1-> rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.HIloSA[1].s32;

            return 0;
        }

        public static int _ASM_MFC0(IOP cpu, ref ICacheEntry op) // mfc0
        {
            if ((cpu.CPr[12] & 0x10000002u) == 2)
            {
                cpu.CPr[13] &= ~0x30000000u;
                return EXC_CoprocessorUnusable;
            }
            //mfc0 rt, reg
            //rt, reg, sel
            //3-> rt, reg, sel

            if (op.Rt != 0)
                cpu.GPr[op.Rt].s32 = (int)cpu.CPr[op.Rd];

            return 0;
        }

        public static int _ASM_MTC0(IOP cpu, ref ICacheEntry op) // mtc0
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
            if ((uint)reg >= (uint)IopCop0WriteMask.Length) return 0;
            uint value = cpu.GPr[op.Rt].u32;

            uint mask = IopCop0WriteMask[reg];

            uint next = (cpu.CPr[reg] & ~mask) | (value & mask);
            // CPr[9] is the IOP clock the timers are owed COUNT - LastIOPCount against:
            // move that reference by the same jump.
            if (reg == 9)
                *(uint*)PX86.PS2Emulator.HWController.IOPTimers.LastIOPCountAddress += next - cpu.CPr[9];
            cpu.CPr[reg] = next;

            if (reg == 12) // SR / Status
            {
                cpu.tlb.IsolatedCacheMode = (cpu.CPr[12] & (1u << 16)) != 0;
                PX86.PS2Emulator.IOP.Recompiler.JITx86_R3000A.SetIsolatedCacheMode(cpu.tlb.IsolatedCacheMode);
            }

            return 0;
        }


        public static int _ASM_MTHI(IOP cpu, ref ICacheEntry op) // mthi
        {
            //mthi rs
            //1-> rs

            cpu.HIloSA[0].s32 = cpu.GPr[op.Rs].s32;

            return 0;
        }


        public static int _ASM_MTLO(IOP cpu, ref ICacheEntry op) // mtlo
        {
            //mtlo rs
            //1-> rs

            cpu.HIloSA[1].s32 = cpu.GPr[op.Rs].s32;

            return 0;
        }


        public static int _ASM_MULT(IOP cpu, ref ICacheEntry op) // mult
        {
            //mult rs, rt
            //rd, rs, rt
            //3-> rs, rt, rd

            long r = (long)cpu.GPr[op.Rs].s32 * (long)cpu.GPr[op.Rt].s32;

            cpu.HIloSA[1].u32 = (uint)r;         // LO
            cpu.HIloSA[0].u32 = (uint)(r >> 32); // HI

            return 0;
        }


        public static int _ASM_MULTU(IOP cpu, ref ICacheEntry op) // multu
        {
            //multu rs, rt
            //rd, rs, rt
            //3-> rs, rt, rd

            ulong r = (ulong)cpu.GPr[op.Rs].u32 * (ulong)cpu.GPr[op.Rt].u32;

            cpu.HIloSA[1].u32 = (uint)r;         // LO
            cpu.HIloSA[0].u32 = (uint)(r >> 32); // HI

            return 0;
        }
        public static int _ASM_NOR(IOP cpu, ref ICacheEntry op) // nor
        {
            //nor rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = ~(cpu.GPr[op.Rs].u32 | cpu.GPr[op.Rt].u32);

            return 0;
        }


        public static int _ASM_OR(IOP cpu, ref ICacheEntry op) // or
        {
            //or rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rs].u32 | cpu.GPr[op.Rt].u32;

            return 0;
        }


        public static int _ASM_ORI(IOP cpu, ref ICacheEntry op) // ori
        {
            //ori rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
                cpu.GPr[op.Rt].u32 = cpu.GPr[op.Rs].u32 | op.uImm;

            return 0;
        }


        public static int _ASM_RFE(IOP cpu, ref ICacheEntry op) // rfe
        {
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


        public static int _ASM_SB(IOP cpu, ref ICacheEntry op) // sb
        {
            //sb rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 8);
        }


        public static int _ASM_SH(IOP cpu, ref ICacheEntry op) // sh
        {
            //sh rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 16);
        }


        public static int _ASM_SLL(IOP cpu, ref ICacheEntry op) // sll
        {
            //sll rd, rt, sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 << op.Sa;

            return 0;
        }


        public static int _ASM_SLLV(IOP cpu, ref ICacheEntry op) // sllv
        {
            //sllv rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 << (cpu.GPr[op.Rs].s32 & 31);

            return 0;
        }


        public static int _ASM_SLT(IOP cpu, ref ICacheEntry op) // slt
        {
            //slt rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = (cpu.GPr[op.Rs].s32 < cpu.GPr[op.Rt].s32) ? 1 : 0;

            return 0;
        }


        public static int _ASM_SLTI(IOP cpu, ref ICacheEntry op) // slti
        {
            //slti rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
                cpu.GPr[op.Rt].s32 = (cpu.GPr[op.Rs].s32 < op.Imm) ? 1 : 0;

            return 0;
        }
        public static int _ASM_SLTIU(IOP cpu, ref ICacheEntry op) // sltiu
        {
            //sltiu rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
                cpu.GPr[op.Rt].u32 = (cpu.GPr[op.Rs].u32 < unchecked((uint)op.Imm)) ? 1u : 0u;

            return 0;
        }


        public static int _ASM_SLTU(IOP cpu, ref ICacheEntry op) // sltu
        {
            //sltu rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = (cpu.GPr[op.Rs].u32 < cpu.GPr[op.Rt].u32) ? 1u : 0u;

            return 0;
        }


        public static int _ASM_SRA(IOP cpu, ref ICacheEntry op) // sra
        {
            //sra rd, rt sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 >> op.Sa;

            return 0;
        }


        public static int _ASM_SRAV(IOP cpu, ref ICacheEntry op) // srav
        {
            //srav rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rt].s32 >> (cpu.GPr[op.Rs].s32 & 31);

            return 0;
        }


        public static int _ASM_SRL(IOP cpu, ref ICacheEntry op) // srl
        {
            //srl rd, rt, sa
            //3-> rt, rd, sa

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rt].u32 >> op.Sa;

            return 0;
        }


        public static int _ASM_SRLV(IOP cpu, ref ICacheEntry op) // srlv
        {
            //srlv rd, rt, rs
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rt].u32 >> (cpu.GPr[op.Rs].s32 & 31);

            return 0;
        }


        public static int _ASM_SUB(IOP cpu, ref ICacheEntry op) // sub
        {
            //sub rd, rs, rt
            //3-> rs, rt, rd

            int rd = op.Rd;
            int a = cpu.GPr[op.Rs].s32;
            int b = cpu.GPr[op.Rt].s32;
            int r = a - b;
            if (((a ^ b) & (a ^ r)) < 0)
                return EXC_Overflow;
            if (rd != 0) cpu.GPr[rd].s32 = r;

            return 0;
        }


        public static int _ASM_SUBU(IOP cpu, ref ICacheEntry op) // subu
        {
            //subu rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u32 = cpu.GPr[op.Rs].u32 - cpu.GPr[op.Rt].u32;

            return 0;
        }


        public static int _ASM_SW(IOP cpu, ref ICacheEntry op) // sw
        {
            //sw rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 32);
        }


        public static int _ASM_SWL(IOP cpu, ref ICacheEntry op) // swl
        {
            //swl rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -32);
        }


        public static int _ASM_SWR(IOP cpu, ref ICacheEntry op) // swr
        {
            //swr rt, %i(base)
            //3-> base, rt, %i

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32 + op.Imm;

            return cpu.tlb.TLB_Write_IOP(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -33);
        }


        public static int _ASM_SYSCALL(IOP cpu, ref ICacheEntry op) // syscall
        {
            //syscall (%d)
            //1-> %d
            //ConsoleOutput.PrintLine(ConsoleColor.White, $"Syscall #{cpu.GPr[R3000A.GetIOPRegVal("v0")].s32} executed at 0x{cpu.Position:X8}");
            cpu.ProcessException(EXC_Syscall); // Syscall exception
            return 0; // EXC_Syscall;
        }


        public static int _ASM_TEQ(IOP cpu, ref ICacheEntry op) // teq
        {
            //teq rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TEQI(IOP cpu, ref ICacheEntry op) // teqi
        {
            //teqi rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TGE(IOP cpu, ref ICacheEntry op) // tge
        {
            //tge rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TGEI(IOP cpu, ref ICacheEntry op) // tgei
        {
            //tgei rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }
        public static int _ASM_TGEIU(IOP cpu, ref ICacheEntry op) // tgeiu
        {
            //tgeiu rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TGEU(IOP cpu, ref ICacheEntry op) // tgeu
        {
            //tgeu rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TLT(IOP cpu, ref ICacheEntry op) // tlt
        {
            //tlt rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TLTI(IOP cpu, ref ICacheEntry op) // tlti
        {
            //tlti rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TLTIU(IOP cpu, ref ICacheEntry op) // tltiu
        {
            //tltiu rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TLTU(IOP cpu, ref ICacheEntry op) // tltu
        {
            //tltu rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TNE(IOP cpu, ref ICacheEntry op) // tne
        {
            //tne rs, rt (%d)
            //3-> rs, rt, %d

            return EXC_ReservedInstruction;
        }


        public static int _ASM_TNEI(IOP cpu, ref ICacheEntry op) // tnei
        {
            //tnei rs, %i
            //2-> rs, %i

            return EXC_ReservedInstruction;
        }


        public static int _ASM_XOR(IOP cpu, ref ICacheEntry op) // xor
        {
            //xor rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd != 0)
                cpu.GPr[op.Rd].s32 = cpu.GPr[op.Rs].s32 ^ cpu.GPr[op.Rt].s32;

            return 0;
        }


        public static int _ASM_XORI(IOP cpu, ref ICacheEntry op) // xori
        {
            //xori rt, rs, %i
            //3-> rs, rt, %i

            if (op.Rt != 0)
                cpu.GPr[op.Rt].u32 = cpu.GPr[op.Rs].u32 ^ op.uImm;

            return 0;
        }
    }
}
