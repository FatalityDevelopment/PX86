using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System;
using PX86.PS2Emulator.Memory;
using PX86;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
// EE/EE/Instructions/Bitwise.cs
        //=================================================================================================================================== Bitwise
        public static int _AND(EE cpu, ref R5900.ICacheEntry op){
            //and rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 & cpu.GPr[op.Rt].u64_1;
            //cpu.GPr[op.Rd].s32_2 = (cpu.GPr[op.Rd].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _ANDI(EE cpu, ref R5900.ICacheEntry op){
            //andi rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;
            cpu.GPr[op.Rt].u64_1 = cpu.GPr[op.Rs].u64_1 & (ushort)op.uImm;
            //cpu.GPr[op.Rt].s32_2 = (cpu.GPr[op.Rt].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _NOR(EE cpu, ref R5900.ICacheEntry op){
            //nor rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = ~(cpu.GPr[op.Rs].u64_1 | cpu.GPr[op.Rt].u64_1);
            //cpu.GPr[op.Rd].s32_2 = (cpu.GPr[op.Rd].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _OR(EE cpu, ref R5900.ICacheEntry op){
            //or rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 | cpu.GPr[op.Rt].u64_1;
            //cpu.GPr[op.Rd].s32_2 = (cpu.GPr[op.Rd].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _ORI(EE cpu, ref R5900.ICacheEntry op){
            //ori rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;
            cpu.GPr[op.Rt].u64_1 = cpu.GPr[op.Rs].u64_1 | (ushort)op.uImm;
            //cpu.GPr[op.Rt].s32_2 = (cpu.GPr[op.Rt].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _XOR(EE cpu, ref R5900.ICacheEntry op){
            //xor rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 ^ cpu.GPr[op.Rt].u64_1;
            //cpu.GPr[op.Rd].s32_2 = (cpu.GPr[op.Rd].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        public static int _XORI(EE cpu, ref R5900.ICacheEntry op){
            //xori rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;
            cpu.GPr[op.Rt].u64_1 = cpu.GPr[op.Rs].u64_1 ^ (ushort)op.uImm;
            //cpu.GPr[op.Rt].s32_2 = (cpu.GPr[op.Rt].s32_1 < 0) ? -1 : 0;
            return 0;
        }
        //=================================================================================================================================== Comparisons
        public static int _SLT(EE cpu, ref R5900.ICacheEntry op){
            //slt rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].s64_1 < cpu.GPr[op.Rt].s64_1 ? 1UL : 0UL;
            return 0;
        }
        public static int _SLTI(EE cpu, ref R5900.ICacheEntry op){
            //slti rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;
            cpu.GPr[op.Rt].u64_1 = cpu.GPr[op.Rs].s64_1 < op.Imm ? 1UL : 0UL;
            return 0;
        }
        public static int _SLTIU(EE cpu, ref R5900.ICacheEntry op){
            //sltiu rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;
            cpu.GPr[op.Rt].u64_1 = cpu.GPr[op.Rs].u64_1 < unchecked((ulong)(long)op.Imm) ? 1UL : 0UL;
            return 0;
        }
        public static int _SLTU(EE cpu, ref R5900.ICacheEntry op){
            //sltu rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 < cpu.GPr[op.Rt].u64_1 ? 1UL : 0UL;
            return 0;
        }

        //=================================================================================================================================== Shifts
        public static int _DSLL(EE cpu, ref R5900.ICacheEntry op){
            //dsll rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rt].u64_1 << (op.Sa & 0x1F);
            return 0;
        }
        public static int _DSLL32(EE cpu, ref R5900.ICacheEntry op){
            //dsll32 rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;

            int sh = (op.Sa & 0x1F) + 32;

            cpu.GPr[op.Rd].u64_1 =
                cpu.GPr[op.Rt].u64_1 << sh;

            return 0;
        }
        public static int _DSLLV(EE cpu, ref R5900.ICacheEntry op){
            //dsllv rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            int sh = (int)(cpu.GPr[op.Rs].u64_1 & 0x3F);
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rt].u64_1 << sh;
            return 0;
        }
        public static int _DSRA(EE cpu, ref R5900.ICacheEntry op){
            //dsra rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].s64_1 = cpu.GPr[op.Rt].s64_1 >> (op.Sa & 0x1F);
            return 0;
        }
        public static int _DSRA32(EE cpu, ref R5900.ICacheEntry op){
            //dsra32 rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;

            int sh = (op.Sa & 0x1F) + 32;

            cpu.GPr[op.Rd].s64_1 =
                cpu.GPr[op.Rt].s64_1 >> sh;

            return 0;
        }
        public static int _DSRAV(EE cpu, ref R5900.ICacheEntry op){
            //dsrav rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            int sh = (int)(cpu.GPr[op.Rs].u64_1 & 0x3F);
            cpu.GPr[op.Rd].s64_1 = cpu.GPr[op.Rt].s64_1 >> sh;
            return 0;
        }
        public static int _DSRL(EE cpu, ref R5900.ICacheEntry op){
            //dsrl rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rt].u64_1 >> (op.Sa & 0x1F);
            return 0;
        }
        public static int _DSRL32(EE cpu, ref R5900.ICacheEntry op){
            //dsrl32 rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rt].u64_1 >> ((op.Sa & 0x1F) + 32);
            return 0;
        }
        public static int _DSRLV(EE cpu, ref R5900.ICacheEntry op){
            //dsrlv rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            int sh = (int)(cpu.GPr[op.Rs].u64_1 & 0x3F);
            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rt].u64_1 >> sh;
            return 0;
        }
        public static int _SLL(EE cpu, ref R5900.ICacheEntry op){
            //sll rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].s64_1 = (int)(cpu.GPr[op.Rt].u32_1 << (op.Sa & 0x1F));

            return 0;
        }
        public static int _SLLV(EE cpu, ref R5900.ICacheEntry op){
            //sllv rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;

            int sh = (int)(cpu.GPr[op.Rs].u32_1 & 0x1F);

            cpu.GPr[op.Rd].s64_1 = (int)(cpu.GPr[op.Rt].u32_1 << sh);

            return 0;
        }
        public static int _SRA(EE cpu, ref R5900.ICacheEntry op){
            //sra rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].s64_1 = cpu.GPr[op.Rt].s32_1 >> (op.Sa & 0x1F);

            return 0;
        }
        public static int _SRAV(EE cpu, ref R5900.ICacheEntry op){
            //srav rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;

            int sh = (int)(cpu.GPr[op.Rs].u32_1 & 0x1F);

            cpu.GPr[op.Rd].s64_1 = cpu.GPr[op.Rt].s32_1 >> sh;

            return 0;
        }
        public static int _SRL(EE cpu, ref R5900.ICacheEntry op){
            //srl rd, rt, sa
            //3-> rt, rd, sa
            if (op.Rd == 0) return 0;
            uint v = cpu.GPr[op.Rt].u32_1 >> (op.Sa & 0x1F);
            cpu.GPr[op.Rd].s64_1 = (int)v;
            return 0;
        }
        public static int _SRLV(EE cpu, ref R5900.ICacheEntry op){
            //srlv rd, rt, rs
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            int sh = (int)(cpu.GPr[op.Rs].u32_1 & 0x1F);
            uint v = cpu.GPr[op.Rt].u32_1 >> sh;
            cpu.GPr[op.Rd].s64_1 = (int)v;
            return 0;
        } //----------srlv
    


// EE/EE/Instructions/Jumps.cs
        public static int _J(EE cpu, ref R5900.ICacheEntry op){
            // j target
            // 1-> target,

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iTarget;

            return 0;
        }

        public static int _JAL(EE cpu, ref R5900.ICacheEntry op){
            // jal target
            // 1-> target,

            cpu.runState->isBranching = 1;
            cpu.runState->GlobalNewIndex = op.iTarget;
            cpu.GPr[31].s64_1 = op.ReturnAddress;

            return 0;
        }

        public static int _JR(EE cpu, ref R5900.ICacheEntry op)
        {
            // jr rs
            // 1-> rs,
            cpu.runState->isBranching = 2;
            uint targetAddr = cpu.GPr[op.Rs].u32_1;

            if ((targetAddr & 3) != 0) return EXC_AddressError_LoadFetch;

            uint gi = 0;
            cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->NewBaseAddress);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            return 0;
        }

        public static int _JALR(EE cpu, ref R5900.ICacheEntry op){
            // jalr rs | rd, rs
            // 2-> rs, rd,
            cpu.runState->isBranching = 2;

            uint targetAddr = cpu.GPr[op.Rs].u32_1;

            if ((targetAddr & 3) != 0) return EXC_AddressError_LoadFetch;

            uint gi = 0;
            cpu.tlb.TranslateAddress(targetAddr, ref cpu.runState->NewBaseAddress, ref gi, ref cpu.newRAM);
            cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->NewBaseAddress);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);

            if (op.Rd > 0)
                cpu.GPr[op.Rd].s64_1 = op.ReturnAddress; //(int)(((cpu.runState->GlobalIndex + 2) * 4) | cpu.BaseAddress);

            return 0;
        }

        // =========================================================== Branches

        public static int _BEQ(EE cpu, ref R5900.ICacheEntry op){
            // beq rs, rt, %i
            // 3-> rs, rt, %i,
            if (cpu.GPr[op.Rs].u64_1 == cpu.GPr[op.Rt].u64_1)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _BEQL(EE cpu, ref R5900.ICacheEntry op){
            // beql rs, rt, %i
            // 3-> rs, rt, %i,
            if (cpu.GPr[op.Rs].u64_1 == cpu.GPr[op.Rt].u64_1)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

        public static int _BGEZ(EE cpu, ref R5900.ICacheEntry op){
            // bgez rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 >= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _BGEZL(EE cpu, ref R5900.ICacheEntry op){
            // bgezl rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 >= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

        public static int _BGEZAL(EE cpu, ref R5900.ICacheEntry op){
            // bgezal rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 >= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            cpu.GPr[31].s64_1 = op.ReturnAddress;
            return 0;
        }

        public static int _BGEZALL(EE cpu, ref R5900.ICacheEntry op){
            // bgezall rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 >= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            cpu.GPr[31].s64_1 = op.ReturnAddress;
            return 0;
        }

        public static int _BGTZ(EE cpu, ref R5900.ICacheEntry op){
            // bgtz rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 > 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            return 0;
        }

        public static int _BGTZL(EE cpu, ref R5900.ICacheEntry op){
            // bgtzl rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 > 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

        public static int _BLEZ(EE cpu, ref R5900.ICacheEntry op){
            // blez rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 <= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            return 0;
        }

        public static int _BLEZL(EE cpu, ref R5900.ICacheEntry op){
            // blezl rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 <= 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

        public static int _BLTZ(EE cpu, ref R5900.ICacheEntry op){
            // bltz rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 < 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            return 0;
        }

        public static int _BLTZL(EE cpu, ref R5900.ICacheEntry op){
            // bltzl rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 < 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

        public static int _BLTZAL(EE cpu, ref R5900.ICacheEntry op){
            // bltzal rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 < 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            cpu.GPr[31].s64_1 = op.ReturnAddress;
            return 0;
        }

        public static int _BLTZALL(EE cpu, ref R5900.ICacheEntry op){
            // bltzall rs, %i
            // 2-> rs, %i,
            if (cpu.GPr[op.Rs].s64_1 < 0)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            cpu.GPr[31].s64_1 = op.ReturnAddress;
            return 0;
        }

        public static int _BNE(EE cpu, ref R5900.ICacheEntry op){
            // bne rs, rt, %i
            // 3-> rs, rt, %i,
            if (cpu.GPr[op.Rs].u64_1 != cpu.GPr[op.Rt].u64_1)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            return 0;
        }

        public static int _BNEL(EE cpu, ref R5900.ICacheEntry op){
            // bnel rs, rt, %i
            // 3-> rs, rt, %i,
            if (cpu.GPr[op.Rs].u64_1 != cpu.GPr[op.Rt].u64_1)
            {
                cpu.runState->isBranching = 1;
                cpu.runState->GlobalNewIndex = op.bTarget; // cpu.runState->GlobalIndex + op.Imm + 1;
            }
            else
            {
                cpu.runState->GlobalIndex += 1;
            }
            return 0;
        }

    


// EE/EE/Instructions/Loads.cs
        public static int _LUI(EE cpu, ref R5900.ICacheEntry op){
            // lui rt, %i
            // 2-> rt, %i,
            if (op.Rt == 0) return 0;

            cpu.GPr[op.Rt].s32_1 = op.Imm * 0x10000;
            cpu.GPr[op.Rt].s32_2 = (cpu.GPr[op.Rt].s32_1 < 0) ? -1 : 0;

            return 0;
        }

        public static int _LB(EE cpu, ref R5900.ICacheEntry op){
            // lb rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 8);
        }

        public static int _LH(EE cpu, ref R5900.ICacheEntry op){
            // lh rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 16);
        }

        public static int _LW(EE cpu, ref R5900.ICacheEntry op){
            // lw rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            int _r = cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 32);
            return _r;
        }

        public static int _LD(EE cpu, ref R5900.ICacheEntry op){
            // ld rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 64);
        }

        public static int _LQ(EE cpu, ref R5900.ICacheEntry op){
            // lq rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 128);
        }

        public static int _LBU(EE cpu, ref R5900.ICacheEntry op){
            // lbu rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 9);
        }

        public static int _LHU(EE cpu, ref R5900.ICacheEntry op){
            // lhu rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 17);
        }

        public static int _LWU(EE cpu, ref R5900.ICacheEntry op){
            // lwu rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, 33);
        }

        public static int _LWL(EE cpu, ref R5900.ICacheEntry op){
            // lwl rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, -32);
        }

        public static int _LWR(EE cpu, ref R5900.ICacheEntry op){
            // lwr rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, -33);
        }

        public static int _LDL(EE cpu, ref R5900.ICacheEntry op){
            // ldl rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, -64);
        }

        public static int _LDR(EE cpu, ref R5900.ICacheEntry op){
            // ldr rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Read_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt == 0 ? 32 : op.Rt, -65);
        }


    


// EE/EE/Instructions/Math.cs
        //=================================================================================================================================== Basic Math
        public static int _ADD(EE cpu, ref R5900.ICacheEntry op){
            //add rd, rs, rt
            //3-> rs, rt, rd
            int a = cpu.GPr[op.Rs].s32_1;
            int b = cpu.GPr[op.Rt].s32_1;
            int v = unchecked(a + b);
            if (((a ^ v) & (b ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rd != 0) cpu.GPr[op.Rd].s64_1 = v;

            return 0;
        }
        public static int _ADDI(EE cpu, ref R5900.ICacheEntry op){
            //addi rt, rs, %i
            //3-> rs, rt, %i
            int a = cpu.GPr[op.Rs].s32_1;
            int b = op.Imm;
            int v = unchecked(a + b);
            if (((a ^ v) & (b ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rt != 0) cpu.GPr[op.Rt].s64_1 = v;

            return 0;
        }
        public static int _ADDIU(EE cpu, ref R5900.ICacheEntry op){
            //addiu rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0;

            uint v = cpu.GPr[op.Rs].u32_1 + (uint)op.Imm;
            cpu.GPr[op.Rt].s64_1 = (int)v;

            return 0;
        }
        public static int _ADDU(EE cpu, ref R5900.ICacheEntry op){
            //addu rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;

            uint v = cpu.GPr[op.Rs].u32_1 + cpu.GPr[op.Rt].u32_1;
            cpu.GPr[op.Rd].s64_1 = (int)v;

            return 0;
        }
        public static int _DADD(EE cpu, ref R5900.ICacheEntry op){
            //dadd rd, rs, rt
            //3-> rs, rt, rd
            long a = cpu.GPr[op.Rs].s64_1;
            long b = cpu.GPr[op.Rt].s64_1;
            long v = unchecked(a + b);
            if (((a ^ v) & (b ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rd != 0) cpu.GPr[op.Rd].s64_1 = v;
            return 0;
        }
        // 46: daddu rd, rs, rt
        public static int _DADDU(EE cpu, ref R5900.ICacheEntry op){
            //daddu rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0; // rd is $0 → ignore

            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 + cpu.GPr[op.Rt].u64_1;
            return 0;
        } //----------daddu
        public static int _DADDI(EE cpu, ref R5900.ICacheEntry op){
            //daddi rt, rs, %i
            //3-> rs, rt, %i
            long a = cpu.GPr[op.Rs].s64_1;
            long b = op.Imm;
            long v = unchecked(a + b);
            if (((a ^ v) & (b ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rt != 0) cpu.GPr[op.Rt].s64_1 = v;
            return 0;
        }
        public static int _DADDIU(EE cpu, ref R5900.ICacheEntry op){
            //daddiu rt, rs, %i
            //3-> rs, rt, %i
            if (op.Rt == 0) return 0; // rt
            cpu.GPr[op.Rt].s64_1 = cpu.GPr[op.Rs].s64_1 + op.Imm;
            return 0;
        }
        public static int _DSUB(EE cpu, ref R5900.ICacheEntry op){
            //dsub rd, rs, rt
            //3-> rs, rt, rd
            long a = cpu.GPr[op.Rs].s64_1;
            long b = cpu.GPr[op.Rt].s64_1;
            long v = unchecked(a - b);
            if (((a ^ b) & (a ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rd != 0) cpu.GPr[op.Rd].s64_1 = v;
            return 0;
        }
        public static int _DSUBU(EE cpu, ref R5900.ICacheEntry op){
            //dsubu rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0; // rd is $0 → ignore

            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 - cpu.GPr[op.Rt].u64_1;
            return 0;
        } //----------dsubu
        public static int _SUB(EE cpu, ref R5900.ICacheEntry op){
            //sub rd, rs, rt
            //3-> rs, rt, rd
            int a = cpu.GPr[op.Rs].s32_1;
            int b = cpu.GPr[op.Rt].s32_1;
            int v = unchecked(a - b);
            if (((a ^ b) & (a ^ v)) < 0) return EXC_ArithmeticOverflow;
            if (op.Rd != 0) cpu.GPr[op.Rd].s64_1 = v;

            return 0;
        }
        public static int _SUBU(EE cpu, ref R5900.ICacheEntry op){
            //subu rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;

            uint v = cpu.GPr[op.Rs].u32_1 - cpu.GPr[op.Rt].u32_1;
            cpu.GPr[op.Rd].s64_1 = (int)v;

            return 0;
        }
        //=================================================================================================================================== Multiply / Divide
        public static int _MULT(EE cpu, ref R5900.ICacheEntry op){
            //mult rs, rt, rd
            //3-> rs, rt, rd
            long prod = (long)cpu.GPr[op.Rs].s32_1 * cpu.GPr[op.Rt].s32_1;

            cpu.HIloSA[1].s64_1 = (int)(prod & 0xFFFFFFFFL); // LO
            cpu.HIloSA[0].s64_1 = (int)(prod >> 32);          // HI

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;

            return 0;
        } //----------mult
        public static int _MULTU(EE cpu, ref R5900.ICacheEntry op){
            //multu rs, rt, rd
            //3-> rs, rt, rd
            ulong prod = (ulong)cpu.GPr[op.Rs].u32_1 * cpu.GPr[op.Rt].u32_1;

            cpu.HIloSA[1].s64_1 = (int)(uint)prod;         // LO
            cpu.HIloSA[0].s64_1 = (int)(uint)(prod >> 32); // HI

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;

            return 0;
        } //----------multu

        public static int _DIV(EE cpu, ref R5900.ICacheEntry op){
            //divu rs, rt
            //2-> rs, rt
            int rs = cpu.GPr[op.Rs].s32_1;
            int rt = cpu.GPr[op.Rt].s32_1;

            if (rt == 0)
            {
                cpu.HIloSA[0].s64_1 = rs;
                cpu.HIloSA[1].s64_1 = rs >= 0 ? -1 : 1;
                return 0;
            }

            if (rs == int.MinValue && rt == -1)
            {
                cpu.HIloSA[0].s64_1 = 0;
                cpu.HIloSA[1].s64_1 = int.MinValue;
                return 0;
            }

            cpu.HIloSA[1].s64_1 = rs / rt;
            cpu.HIloSA[0].s64_1 = rs % rt;
            return 0;
        }
        public static int _DIVU(EE cpu, ref R5900.ICacheEntry op){
            //divu rs, rt
            //2-> rs, rt
            uint rs = cpu.GPr[op.Rs].u32_1;
            uint rt = cpu.GPr[op.Rt].u32_1;

            if (rt == 0)
            {
                cpu.HIloSA[0].s64_1 = (int)rs;
                cpu.HIloSA[1].s64_1 = -1;
                return 0;
            }

            cpu.HIloSA[1].s64_1 = (int)(rs / rt);
            cpu.HIloSA[0].s64_1 = (int)(rs % rt);
            return 0;
        }
        public static int _MADD(EE cpu, ref R5900.ICacheEntry op){
            long a = cpu.GPr[op.Rs].s32_1;
            long b = cpu.GPr[op.Rt].s32_1;

            long acc = unchecked((long)(((ulong)cpu.HIloSA[0].u32_1 << 32) | cpu.HIloSA[1].u32_1));
            acc += a * b;

            cpu.HIloSA[1].s64_1 = (int)(acc & 0xFFFFFFFFL);
            cpu.HIloSA[0].s64_1 = (int)(acc >> 32);

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;

            return 0;
        }
        public static int _MADDU(EE cpu, ref R5900.ICacheEntry op){
            ulong a = cpu.GPr[op.Rs].u32_1;
            ulong b = cpu.GPr[op.Rt].u32_1;

            ulong acc = ((ulong)cpu.HIloSA[0].u32_1 << 32) | cpu.HIloSA[1].u32_1;
            acc += a * b;

            cpu.HIloSA[1].s64_1 = (int)(uint)acc;
            cpu.HIloSA[0].s64_1 = (int)(uint)(acc >> 32);

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;

            return 0;
        }

        //=================================================================================================================================== MMI1
        public static int _MULT1(EE cpu, ref R5900.ICacheEntry op){
            //mult1 rs, rt, rd
            //3-> rs, rt, rd
            long prod = (long)cpu.GPr[op.Rs].s32_1 * cpu.GPr[op.Rt].s32_1;

            cpu.HIloSA1[1].s64_1 = (int)(prod & 0xFFFFFFFFL); // LO1
            cpu.HIloSA1[0].s64_1 = (int)(prod >> 32);          // HI1

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[1].u64_1;

            return 0;
        }
        public static int _MULTU1(EE cpu, ref R5900.ICacheEntry op){
            ulong prod = (ulong)cpu.GPr[op.Rs].u32_1 * cpu.GPr[op.Rt].u32_1;

            cpu.HIloSA1[1].s64_1 = (int)(uint)prod;         // LO1
            cpu.HIloSA1[0].s64_1 = (int)(uint)(prod >> 32); // HI1

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[1].u64_1;

            return 0;
        }
        public static int _DIV1(EE cpu, ref R5900.ICacheEntry op){
            //div1 rs, rt
            //2-> rs, rt
            int rs = cpu.GPr[op.Rs].s32_1;
            int rt = cpu.GPr[op.Rt].s32_1;

            if (rt == 0)
            {
                cpu.HIloSA1[0].s64_1 = rs;
                cpu.HIloSA1[1].s64_1 = rs >= 0 ? -1 : 1;
                return 0;
            }

            if (rs == int.MinValue && rt == -1)
            {
                cpu.HIloSA1[0].s64_1 = 0;
                cpu.HIloSA1[1].s64_1 = int.MinValue;
                return 0;
            }

            cpu.HIloSA1[1].s64_1 = rs / rt;
            cpu.HIloSA1[0].s64_1 = rs % rt;

            return 0;
        } //----------div1
        public static int _DIVU1(EE cpu, ref R5900.ICacheEntry op){
            //divu1 rs, rt
            //2-> rs, rt
            uint rs = cpu.GPr[op.Rs].u32_1;
            uint rt = cpu.GPr[op.Rt].u32_1;

            if (rt == 0)
            {
                cpu.HIloSA1[0].s64_1 = (int)rs;
                cpu.HIloSA1[1].s64_1 = -1;
                return 0;
            }

            cpu.HIloSA1[1].s64_1 = (int)(rs / rt);
            cpu.HIloSA1[0].s64_1 = (int)(rs % rt);

            return 0;
        } //----------divu1
        public static int _MADD1(EE cpu, ref R5900.ICacheEntry op){
            long a = cpu.GPr[op.Rs].s32_1;
            long b = cpu.GPr[op.Rt].s32_1;

            long acc = unchecked((long)(((ulong)cpu.HIloSA1[0].u32_1 << 32) | cpu.HIloSA1[1].u32_1));
            acc += a * b;

            cpu.HIloSA1[1].s64_1 = (int)(acc & 0xFFFFFFFFL);
            cpu.HIloSA1[0].s64_1 = (int)(acc >> 32);

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[1].u64_1;

            return 0;
        }
        public static int _MADDU1(EE cpu, ref R5900.ICacheEntry op){
            ulong a = cpu.GPr[op.Rs].u32_1;
            ulong b = cpu.GPr[op.Rt].u32_1;

            ulong acc = ((ulong)cpu.HIloSA1[0].u32_1 << 32) | cpu.HIloSA1[1].u32_1;
            acc += a * b;

            cpu.HIloSA1[1].s64_1 = (int)(uint)acc;
            cpu.HIloSA1[0].s64_1 = (int)(uint)(acc >> 32);

            if (op.Rd != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[1].u64_1;

            return 0;
        }
    


// EE/EE/Instructions/Moves.cs
        // =========================================================== Data Move
        public static int _MOVN(EE cpu, ref R5900.ICacheEntry op){
            //movn rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            if (cpu.GPr[op.Rt].u64_1 != 0)
                cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }

        public static int _MOVZ(EE cpu, ref R5900.ICacheEntry op){
            //movz rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            if (cpu.GPr[op.Rt].u64_1 == 0)
                cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }
        public static int _MFHI(EE cpu, ref R5900.ICacheEntry op){
            //mfhi rd
            //1-> rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[0].u64_1;
            return 0;
        }
        public static int _MFLO(EE cpu, ref R5900.ICacheEntry op){
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;
            return 0;
        }

        public static int _MTHI(EE cpu, ref R5900.ICacheEntry op){
            cpu.HIloSA[0].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }
        public static int _MTLO(EE cpu, ref R5900.ICacheEntry op){
            cpu.HIloSA[1].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }
        public static int _MFSA(EE cpu, ref R5900.ICacheEntry op){
            // mfsa rd
            // 1 -> rd

            if (op.Rd == 0)
                return 0;

            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[2].u32_1;

            return 0;
        } //----------mfsa
        public static int _MTSA(EE cpu, ref R5900.ICacheEntry op){
            // mtsa rs
            // 1 -> rs
            // SA holds a byte shift amount 0..15; only the low 4 bits are kept.
            cpu.HIloSA1[2].s32_1 = cpu.GPr[op.Rs].s32_1 & 0xF;

            return 0;
        } //----------mtsa

        public static int _MTHI1(EE cpu, ref R5900.ICacheEntry op){
            cpu.HIloSA1[0].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }
        public static int _MFHI1(EE cpu, ref R5900.ICacheEntry op){
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[0].u64_1;
            return 0;
        }
        public static int _MTLO1(EE cpu, ref R5900.ICacheEntry op){
            cpu.HIloSA1[1].u64_1 = cpu.GPr[op.Rs].u64_1;
            return 0;
        }
        public static int _MFLO1(EE cpu, ref R5900.ICacheEntry op){
            //mflo1 rd
            //1-> rd

            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA1[1].u64_1;

            return 0;
        } //----------mflo1

    


// EE/EE/Instructions/Parallel/BasicMath.cs
        public static int _PADDB(EE cpu, ref R5900.ICacheEntry op){
            //paddb rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].Byte1_1 = (byte)((cpu.GPr[op.Rs].sByte1_1 + cpu.GPr[op.Rt].sByte1_1) & 255);
            cpu.GPr[op.Rd].Byte1_2 = (byte)((cpu.GPr[op.Rs].sByte1_2 + cpu.GPr[op.Rt].sByte1_2) & 255);
            cpu.GPr[op.Rd].Byte1_3 = (byte)((cpu.GPr[op.Rs].sByte1_3 + cpu.GPr[op.Rt].sByte1_3) & 255);
            cpu.GPr[op.Rd].Byte1_4 = (byte)((cpu.GPr[op.Rs].sByte1_4 + cpu.GPr[op.Rt].sByte1_4) & 255);

            cpu.GPr[op.Rd].Byte2_1 = (byte)((cpu.GPr[op.Rs].sByte2_1 + cpu.GPr[op.Rt].sByte2_1) & 255);
            cpu.GPr[op.Rd].Byte2_2 = (byte)((cpu.GPr[op.Rs].sByte2_2 + cpu.GPr[op.Rt].sByte2_2) & 255);
            cpu.GPr[op.Rd].Byte2_3 = (byte)((cpu.GPr[op.Rs].sByte2_3 + cpu.GPr[op.Rt].sByte2_3) & 255);
            cpu.GPr[op.Rd].Byte2_4 = (byte)((cpu.GPr[op.Rs].sByte2_4 + cpu.GPr[op.Rt].sByte2_4) & 255);

            cpu.GPr[op.Rd].Byte3_1 = (byte)((cpu.GPr[op.Rs].sByte3_1 + cpu.GPr[op.Rt].sByte3_1) & 255);
            cpu.GPr[op.Rd].Byte3_2 = (byte)((cpu.GPr[op.Rs].sByte3_2 + cpu.GPr[op.Rt].sByte3_2) & 255);
            cpu.GPr[op.Rd].Byte3_3 = (byte)((cpu.GPr[op.Rs].sByte3_3 + cpu.GPr[op.Rt].sByte3_3) & 255);
            cpu.GPr[op.Rd].Byte3_4 = (byte)((cpu.GPr[op.Rs].sByte3_4 + cpu.GPr[op.Rt].sByte3_4) & 255);

            cpu.GPr[op.Rd].Byte4_1 = (byte)((cpu.GPr[op.Rs].sByte4_1 + cpu.GPr[op.Rt].sByte4_1) & 255);
            cpu.GPr[op.Rd].Byte4_2 = (byte)((cpu.GPr[op.Rs].sByte4_2 + cpu.GPr[op.Rt].sByte4_2) & 255);
            cpu.GPr[op.Rd].Byte4_3 = (byte)((cpu.GPr[op.Rs].sByte4_3 + cpu.GPr[op.Rt].sByte4_3) & 255);
            cpu.GPr[op.Rd].Byte4_4 = (byte)((cpu.GPr[op.Rs].sByte4_4 + cpu.GPr[op.Rt].sByte4_4) & 255);

            return 0;
        } //----------paddb

        public static int _PADDH(EE cpu, ref R5900.ICacheEntry op){
            //paddh rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].Half1_1 = (ushort)((cpu.GPr[op.Rs].sHalf1_1 + cpu.GPr[op.Rt].sHalf1_1) & 65535);
            cpu.GPr[op.Rd].Half1_2 = (ushort)((cpu.GPr[op.Rs].sHalf1_2 + cpu.GPr[op.Rt].sHalf1_2) & 65535);

            cpu.GPr[op.Rd].Half2_1 = (ushort)((cpu.GPr[op.Rs].sHalf2_1 + cpu.GPr[op.Rt].sHalf2_1) & 65535);
            cpu.GPr[op.Rd].Half2_2 = (ushort)((cpu.GPr[op.Rs].sHalf2_2 + cpu.GPr[op.Rt].sHalf2_2) & 65535);

            cpu.GPr[op.Rd].Half3_1 = (ushort)((cpu.GPr[op.Rs].sHalf3_1 + cpu.GPr[op.Rt].sHalf3_1) & 65535);
            cpu.GPr[op.Rd].Half3_2 = (ushort)((cpu.GPr[op.Rs].sHalf3_2 + cpu.GPr[op.Rt].sHalf3_2) & 65535);

            cpu.GPr[op.Rd].Half4_1 = (ushort)((cpu.GPr[op.Rs].sHalf4_1 + cpu.GPr[op.Rt].sHalf4_1) & 65535);
            cpu.GPr[op.Rd].Half4_2 = (ushort)((cpu.GPr[op.Rs].sHalf4_2 + cpu.GPr[op.Rt].sHalf4_2) & 65535);

            return 0;
        } //----------paddh

        public static int _PADDW(EE cpu, ref R5900.ICacheEntry op){
            //paddw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u32_1 = cpu.GPr[op.Rs].u32_1 + cpu.GPr[op.Rt].u32_1;
            cpu.GPr[op.Rd].u32_2 = cpu.GPr[op.Rs].u32_2 + cpu.GPr[op.Rt].u32_2;
            cpu.GPr[op.Rd].u32_3 = cpu.GPr[op.Rs].u32_3 + cpu.GPr[op.Rt].u32_3;
            cpu.GPr[op.Rd].u32_4 = cpu.GPr[op.Rs].u32_4 + cpu.GPr[op.Rt].u32_4;

            return 0;
        } //----------paddw

        public static int _PSUBB(EE cpu, ref R5900.ICacheEntry op){
            //psubb rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].Byte1_1 = (byte)((cpu.GPr[op.Rs].sByte1_1 - cpu.GPr[op.Rt].sByte1_1) & 255);
            cpu.GPr[op.Rd].Byte1_2 = (byte)((cpu.GPr[op.Rs].sByte1_2 - cpu.GPr[op.Rt].sByte1_2) & 255);
            cpu.GPr[op.Rd].Byte1_3 = (byte)((cpu.GPr[op.Rs].sByte1_3 - cpu.GPr[op.Rt].sByte1_3) & 255);
            cpu.GPr[op.Rd].Byte1_4 = (byte)((cpu.GPr[op.Rs].sByte1_4 - cpu.GPr[op.Rt].sByte1_4) & 255);

            cpu.GPr[op.Rd].Byte2_1 = (byte)((cpu.GPr[op.Rs].sByte2_1 - cpu.GPr[op.Rt].sByte2_1) & 255);
            cpu.GPr[op.Rd].Byte2_2 = (byte)((cpu.GPr[op.Rs].sByte2_2 - cpu.GPr[op.Rt].sByte2_2) & 255);
            cpu.GPr[op.Rd].Byte2_3 = (byte)((cpu.GPr[op.Rs].sByte2_3 - cpu.GPr[op.Rt].sByte2_3) & 255);
            cpu.GPr[op.Rd].Byte2_4 = (byte)((cpu.GPr[op.Rs].sByte2_4 - cpu.GPr[op.Rt].sByte2_4) & 255);

            cpu.GPr[op.Rd].Byte3_1 = (byte)((cpu.GPr[op.Rs].sByte3_1 - cpu.GPr[op.Rt].sByte3_1) & 255);
            cpu.GPr[op.Rd].Byte3_2 = (byte)((cpu.GPr[op.Rs].sByte3_2 - cpu.GPr[op.Rt].sByte3_2) & 255);
            cpu.GPr[op.Rd].Byte3_3 = (byte)((cpu.GPr[op.Rs].sByte3_3 - cpu.GPr[op.Rt].sByte3_3) & 255);
            cpu.GPr[op.Rd].Byte3_4 = (byte)((cpu.GPr[op.Rs].sByte3_4 - cpu.GPr[op.Rt].sByte3_4) & 255);

            cpu.GPr[op.Rd].Byte4_1 = (byte)((cpu.GPr[op.Rs].sByte4_1 - cpu.GPr[op.Rt].sByte4_1) & 255);
            cpu.GPr[op.Rd].Byte4_2 = (byte)((cpu.GPr[op.Rs].sByte4_2 - cpu.GPr[op.Rt].sByte4_2) & 255);
            cpu.GPr[op.Rd].Byte4_3 = (byte)((cpu.GPr[op.Rs].sByte4_3 - cpu.GPr[op.Rt].sByte4_3) & 255);
            cpu.GPr[op.Rd].Byte4_4 = (byte)((cpu.GPr[op.Rs].sByte4_4 - cpu.GPr[op.Rt].sByte4_4) & 255);

            return 0;
        } //----------psubb

        public static int _PSUBH(EE cpu, ref R5900.ICacheEntry op){
            //psubh rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].Half1_1 = (ushort)((cpu.GPr[op.Rs].sHalf1_1 - cpu.GPr[op.Rt].sHalf1_1) & 65535);
            cpu.GPr[op.Rd].Half1_2 = (ushort)((cpu.GPr[op.Rs].sHalf1_2 - cpu.GPr[op.Rt].sHalf1_2) & 65535);

            cpu.GPr[op.Rd].Half2_1 = (ushort)((cpu.GPr[op.Rs].sHalf2_1 - cpu.GPr[op.Rt].sHalf2_1) & 65535);
            cpu.GPr[op.Rd].Half2_2 = (ushort)((cpu.GPr[op.Rs].sHalf2_2 - cpu.GPr[op.Rt].sHalf2_2) & 65535);

            cpu.GPr[op.Rd].Half3_1 = (ushort)((cpu.GPr[op.Rs].sHalf3_1 - cpu.GPr[op.Rt].sHalf3_1) & 65535);
            cpu.GPr[op.Rd].Half3_2 = (ushort)((cpu.GPr[op.Rs].sHalf3_2 - cpu.GPr[op.Rt].sHalf3_2) & 65535);

            cpu.GPr[op.Rd].Half4_1 = (ushort)((cpu.GPr[op.Rs].sHalf4_1 - cpu.GPr[op.Rt].sHalf4_1) & 65535);
            cpu.GPr[op.Rd].Half4_2 = (ushort)((cpu.GPr[op.Rs].sHalf4_2 - cpu.GPr[op.Rt].sHalf4_2) & 65535);

            return 0;
        } //----------psubh

        public static int _PSUBW(EE cpu, ref R5900.ICacheEntry op){
            //psubw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u32_1 = cpu.GPr[op.Rs].u32_1 - cpu.GPr[op.Rt].u32_1;
            cpu.GPr[op.Rd].u32_2 = cpu.GPr[op.Rs].u32_2 - cpu.GPr[op.Rt].u32_2;
            cpu.GPr[op.Rd].u32_3 = cpu.GPr[op.Rs].u32_3 - cpu.GPr[op.Rt].u32_3;
            cpu.GPr[op.Rd].u32_4 = cpu.GPr[op.Rs].u32_4 - cpu.GPr[op.Rt].u32_4;

            return 0;
        } //----------psubw

        public static unsafe int _PEXTLB(EE cpu, ref R5900.ICacheEntry op){
            //pextlb rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            byte* a=(byte*)&rs; byte* b=(byte*)&rt; byte* d=(byte*)&dst;
            for(int i=0;i<8;i++){d[i*2]=b[i];d[i*2+1]=a[i];}
            cpu.GPr[op.Rd]=dst;
            return 0;
        } //----------pextlb

        public static unsafe int _PEXTLH(EE cpu, ref R5900.ICacheEntry op){
            //pextlh rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            ushort* a=(ushort*)&rs; ushort* b=(ushort*)&rt; ushort* d=(ushort*)&dst;
            for(int i=0;i<4;i++){d[i*2]=b[i];d[i*2+1]=a[i];}
            cpu.GPr[op.Rd]=dst;
            return 0;
        } //----------pextlh

        public static int _PEXTLW(EE cpu, ref R5900.ICacheEntry op){
            //pextlw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs = cpu.GPr[op.Rs];
            Register128 rt = cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].u32_1 = rt.u32_1;
            cpu.GPr[op.Rd].u32_2 = rs.u32_1;
            cpu.GPr[op.Rd].u32_3 = rt.u32_2;
            cpu.GPr[op.Rd].u32_4 = rs.u32_2;

            return 0;
        } //----------pextlw

        public static unsafe int _PEXTUB(EE cpu, ref R5900.ICacheEntry op){
            //pextub rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            byte* a=(byte*)&rs; byte* b=(byte*)&rt; byte* d=(byte*)&dst;
            for(int i=0;i<8;i++){d[i*2]=b[i+8];d[i*2+1]=a[i+8];}
            cpu.GPr[op.Rd]=dst;
            return 0;
        } //----------pextub

        public static unsafe int _PEXTUH(EE cpu, ref R5900.ICacheEntry op){
            //pextuh rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            ushort* a=(ushort*)&rs; ushort* b=(ushort*)&rt; ushort* d=(ushort*)&dst;
            for(int i=0;i<4;i++){d[i*2]=b[i+4];d[i*2+1]=a[i+4];}
            cpu.GPr[op.Rd]=dst;
            return 0;
        } //----------pextuh

        public static int _PEXTUW(EE cpu, ref R5900.ICacheEntry op){
            //pextuw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt]; cpu.GPr[op.Rd].u32_1=rt.u32_3;cpu.GPr[op.Rd].u32_2=rs.u32_3;cpu.GPr[op.Rd].u32_3=rt.u32_4;cpu.GPr[op.Rd].u32_4=rs.u32_4;

            return 0;
        } //----------pextuw

        public static int _PEXT5(EE cpu, ref R5900.ICacheEntry op){
            //pext5 rd, rt
            //2-> rt, rd,

            if(op.Rd==0)return 0; Register128 rt=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].u32_1 =
                ((rt.u32_1 & 0x8000u) << 16) |
                ((rt.u32_1 & 0x7C00u) << 9) |
                ((rt.u32_1 & 0x03E0u) << 6) |
                ((rt.u32_1 & 0x001Fu) << 3);

            cpu.GPr[op.Rd].u32_2 =
                ((cpu.GPr[op.Rt].u32_2 & 0x8000u) << 16) |
                ((cpu.GPr[op.Rt].u32_2 & 0x7C00u) << 9) |
                ((cpu.GPr[op.Rt].u32_2 & 0x03E0u) << 6) |
                ((cpu.GPr[op.Rt].u32_2 & 0x001Fu) << 3);

            cpu.GPr[op.Rd].u32_3 =
                ((cpu.GPr[op.Rt].u32_3 & 0x8000u) << 16) |
                ((cpu.GPr[op.Rt].u32_3 & 0x7C00u) << 9) |
                ((cpu.GPr[op.Rt].u32_3 & 0x03E0u) << 6) |
                ((cpu.GPr[op.Rt].u32_3 & 0x001Fu) << 3);

            cpu.GPr[op.Rd].u32_4 =
                ((cpu.GPr[op.Rt].u32_4 & 0x8000u) << 16) |
                ((cpu.GPr[op.Rt].u32_4 & 0x7C00u) << 9) |
                ((cpu.GPr[op.Rt].u32_4 & 0x03E0u) << 6) |
                ((cpu.GPr[op.Rt].u32_4 & 0x001Fu) << 3);

            return 0;
        } //----------pext5

        public static int _QFSRV(EE cpu, ref R5900.ICacheEntry op){
            //qfsrv rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;

            uint shift = (cpu.HIloSA1[2].u32_1 & 0xFu) << 3;
            ulong rtLo = cpu.GPr[op.Rt].u64_1;
            ulong rtHi = cpu.GPr[op.Rt].u64_3;
            ulong rsLo = cpu.GPr[op.Rs].u64_1;
            ulong rsHi = cpu.GPr[op.Rs].u64_3;

            if (shift == 0)
            {
                cpu.GPr[op.Rd].u64_1 = rtLo;
                cpu.GPr[op.Rd].u64_3 = rtHi;
            }
            else if (shift < 64)
            {
                cpu.GPr[op.Rd].u64_1 = (rtLo >> (int)shift) | (rtHi << (int)(64 - shift));
                cpu.GPr[op.Rd].u64_3 = (rtHi >> (int)shift) | (rsLo << (int)(64 - shift));
            }
            else
            {
                int lowerShift = (int)(shift - 64);
                cpu.GPr[op.Rd].u64_1 = rtHi >> lowerShift;
                cpu.GPr[op.Rd].u64_3 = rsLo >> lowerShift;
                if (shift != 64)
                {
                    int upperShift = (int)(128 - shift);
                    cpu.GPr[op.Rd].u64_1 |= rsLo << upperShift;
                    cpu.GPr[op.Rd].u64_3 |= rsHi << upperShift;
                }
            }
            return 0;
        } //----------qfsrv
    


// EE/EE/Instructions/Parallel/HardMath.cs
        public static unsafe int _PMADDH(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmaddh rd, rs, rt
            //3-> rs, rt, rd
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt];
            short* a = (short*)&rs; short* b = (short*)&rt;
            cpu.HIloSA[1].s32_1 += a[0] * b[0]; cpu.HIloSA[1].s32_2 += a[1] * b[1];
            cpu.HIloSA[0].s32_1 += a[2] * b[2]; cpu.HIloSA[0].s32_2 += a[3] * b[3];
            cpu.HIloSA1[1].s32_1 += a[4] * b[4]; cpu.HIloSA1[1].s32_2 += a[5] * b[5];
            cpu.HIloSA1[0].s32_1 += a[6] * b[6]; cpu.HIloSA1[0].s32_2 += a[7] * b[7];
            if (op.Rd != 0)
            {
                cpu.GPr[op.Rd].u32_1 = cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].u32_2 = cpu.HIloSA[0].u32_1;
                cpu.GPr[op.Rd].u32_3 = cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].u32_4 = cpu.HIloSA1[0].u32_1;
            }
            return 0;
        }

        public static int _PMADDUW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmadduw rd, rs, rt
            //3-> rs, rt, rd
            ulong v = ((ulong)cpu.HIloSA[0].u32_1 << 32) | cpu.HIloSA[1].u32_1;
            v += (ulong)cpu.GPr[op.Rs].u32_1 * cpu.GPr[op.Rt].u32_1;
            cpu.HIloSA[1].s64_1 = (int)v; cpu.HIloSA[0].s64_1 = (int)(v >> 32);
            if (op.Rd != 0) cpu.GPr[op.Rd].u64_1 = v;
            v = ((ulong)cpu.HIloSA1[0].u32_1 << 32) | cpu.HIloSA1[1].u32_1;
            v += (ulong)cpu.GPr[op.Rs].u32_3 * cpu.GPr[op.Rt].u32_3;
            cpu.HIloSA1[1].s64_1 = (int)v; cpu.HIloSA1[0].s64_1 = (int)(v >> 32);
            if (op.Rd != 0) cpu.GPr[op.Rd].u64_3 = v;
            return 0;
        }

        public static int _PMADDW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmaddw rd, rs, rt
            //3-> rs, rt, rd
            // {HI,LO} is one 64-bit accumulator per lane: acc += rs * rt, then each half
            // is sign-extended back into its register.
            long acc = (((long)cpu.HIloSA[0].s32_1 << 32) | cpu.HIloSA[1].u32_1) + (long)cpu.GPr[op.Rs].s32_1 * cpu.GPr[op.Rt].s32_1;
            cpu.HIloSA[1].s64_1 = (int)acc; cpu.HIloSA[0].s64_1 = (int)(acc >> 32);
            acc = (((long)cpu.HIloSA1[0].s32_1 << 32) | cpu.HIloSA1[1].u32_1) + (long)cpu.GPr[op.Rs].s32_3 * cpu.GPr[op.Rt].s32_3;
            cpu.HIloSA1[1].s64_1 = (int)acc; cpu.HIloSA1[0].s64_1 = (int)(acc >> 32);
            if (op.Rd != 0)
            {
                cpu.GPr[op.Rd].u32_1 = cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].u32_2 = cpu.HIloSA[0].u32_1;
                cpu.GPr[op.Rd].u32_3 = cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].u32_4 = cpu.HIloSA1[0].u32_1;
            }
            return 0;
        }

        public static unsafe int _PMSUBH(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmsubh rd, rs, rt
            //3-> rs, rt, rd
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt]; short* a = (short*)&rs; short* b = (short*)&rt;
            cpu.HIloSA[1].s32_1 -= a[0] * b[0]; cpu.HIloSA[1].s32_2 -= a[1] * b[1];
            cpu.HIloSA[0].s32_1 -= a[2] * b[2]; cpu.HIloSA[0].s32_2 -= a[3] * b[3];
            cpu.HIloSA1[1].s32_1 -= a[4] * b[4]; cpu.HIloSA1[1].s32_2 -= a[5] * b[5];
            cpu.HIloSA1[0].s32_1 -= a[6] * b[6]; cpu.HIloSA1[0].s32_2 -= a[7] * b[7];
            if (op.Rd != 0)
            {
                cpu.GPr[op.Rd].u32_1 = cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].u32_2 = cpu.HIloSA[0].u32_1;
                cpu.GPr[op.Rd].u32_3 = cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].u32_4 = cpu.HIloSA1[0].u32_1;
            }
            return 0;
        }

        public static unsafe int _PMULTH(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmulth rd, rs, rt
            //3-> rs, rt, rd
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt]; short* a = (short*)&rs; short* b = (short*)&rt;
            cpu.HIloSA[1].s32_1 = a[0] * b[0]; cpu.HIloSA[1].s32_2 = a[1] * b[1];
            cpu.HIloSA[0].s32_1 = a[2] * b[2]; cpu.HIloSA[0].s32_2 = a[3] * b[3];
            cpu.HIloSA1[1].s32_1 = a[4] * b[4]; cpu.HIloSA1[1].s32_2 = a[5] * b[5];
            cpu.HIloSA1[0].s32_1 = a[6] * b[6]; cpu.HIloSA1[0].s32_2 = a[7] * b[7];
            if (op.Rd != 0)
            {
                cpu.GPr[op.Rd].u32_1 = cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].u32_2 = cpu.HIloSA[0].u32_1;
                cpu.GPr[op.Rd].u32_3 = cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].u32_4 = cpu.HIloSA1[0].u32_1;
            }
            return 0;
        }

        public static int _PMULTUW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmultuw rd, rs, rt
            //3-> rs, rt, rd
            ulong v = (ulong)cpu.GPr[op.Rs].u32_1 * cpu.GPr[op.Rt].u32_1;
            cpu.HIloSA[1].s64_1 = (int)v; cpu.HIloSA[0].s64_1 = (int)(v >> 32); if (op.Rd != 0) cpu.GPr[op.Rd].u64_1 = v;
            v = (ulong)cpu.GPr[op.Rs].u32_3 * cpu.GPr[op.Rt].u32_3;
            cpu.HIloSA1[1].s64_1 = (int)v; cpu.HIloSA1[0].s64_1 = (int)(v >> 32); if (op.Rd != 0) cpu.GPr[op.Rd].u64_3 = v;
            return 0;
        }

        public static int _PMULTW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pmultw rd, rs, rt
            //3-> rs, rt, rd
            long v = (long)cpu.GPr[op.Rs].s32_1 * cpu.GPr[op.Rt].s32_1;
            cpu.HIloSA[1].s64_1 = (int)v; cpu.HIloSA[0].s64_1 = (int)(v >> 32); if (op.Rd != 0) cpu.GPr[op.Rd].s64_1 = v;
            v = (long)cpu.GPr[op.Rs].s32_3 * cpu.GPr[op.Rt].s32_3;
            cpu.HIloSA1[1].s64_1 = (int)v; cpu.HIloSA1[0].s64_1 = (int)(v >> 32); if (op.Rd != 0) cpu.GPr[op.Rd].s64_3 = v;
            return 0;
        }

        public static unsafe int _PDIVBW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pdivbw rs, rt
            //2-> rs, rt
            Register128 rs = cpu.GPr[op.Rs]; int* a = (int*)&rs; int divisor = cpu.GPr[op.Rt].s16_1;
            for (int i = 0; i < 4; i++)
            {
                int q, r;
                if (a[i] == int.MinValue && divisor == -1) { q = int.MinValue; r = 0; }
                else if (divisor != 0) { q = a[i] / divisor; r = a[i] % divisor; }
                else { q = a[i] < 0 ? 1 : -1; r = a[i]; }
                if (i == 0) { cpu.HIloSA[1].s32_1 = q; cpu.HIloSA[0].s32_1 = r; }
                else if (i == 1) { cpu.HIloSA[1].s32_2 = q; cpu.HIloSA[0].s32_2 = r; }
                else if (i == 2) { cpu.HIloSA1[1].s32_1 = q; cpu.HIloSA1[0].s32_1 = r; }
                else { cpu.HIloSA1[1].s32_2 = q; cpu.HIloSA1[0].s32_2 = r; }
            }
            return 0;
        }

        public static int _PDIVUW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pdivuw rs, rt
            //2-> rs, rt
            uint a = cpu.GPr[op.Rs].u32_1, b = cpu.GPr[op.Rt].u32_1;
            cpu.HIloSA[1].s64_1 = b != 0 ? (int)(a / b) : -1; cpu.HIloSA[0].s64_1 = b != 0 ? (int)(a % b) : (int)a;
            a = cpu.GPr[op.Rs].u32_3; b = cpu.GPr[op.Rt].u32_3;
            cpu.HIloSA1[1].s64_1 = b != 0 ? (int)(a / b) : -1; cpu.HIloSA1[0].s64_1 = b != 0 ? (int)(a % b) : (int)a;
            return 0;
        }

        public static int _PDIVW(EE cpu, ref R5900.ICacheEntry op)
        {
            //pdivw rs, rt
            //2-> rs, rt
            int a = cpu.GPr[op.Rs].s32_1, b = cpu.GPr[op.Rt].s32_1;
            if (a == int.MinValue && b == -1) { cpu.HIloSA[1].s64_1 = int.MinValue; cpu.HIloSA[0].s64_1 = 0; }
            else if (b != 0) { cpu.HIloSA[1].s64_1 = a / b; cpu.HIloSA[0].s64_1 = a % b; }
            else { cpu.HIloSA[1].s64_1 = a < 0 ? 1 : -1; cpu.HIloSA[0].s64_1 = a; }
            a = cpu.GPr[op.Rs].s32_3; b = cpu.GPr[op.Rt].s32_3;
            if (a == int.MinValue && b == -1) { cpu.HIloSA1[1].s64_1 = int.MinValue; cpu.HIloSA1[0].s64_1 = 0; }
            else if (b != 0) { cpu.HIloSA1[1].s64_1 = a / b; cpu.HIloSA1[0].s64_1 = a % b; }
            else { cpu.HIloSA1[1].s64_1 = a < 0 ? 1 : -1; cpu.HIloSA1[0].s64_1 = a; }
            return 0;
        }

        public static int _PCPYH(EE cpu, ref R5900.ICacheEntry op)
        {
            //pcpyh rd, rt
            //2-> rt, rd, 
            if (op.Rd == 0) return 0; ushort lo = cpu.GPr[op.Rt].Half1_1, hi = cpu.GPr[op.Rt].Half3_1;
            cpu.GPr[op.Rd].u64_1 = (ulong)lo * 0x0001000100010001UL;
            cpu.GPr[op.Rd].u64_3 = (ulong)hi * 0x0001000100010001UL; return 0;
        } //----------pcpyh

        public static int _PCPYLD(EE cpu, ref R5900.ICacheEntry op)
        {
            //pcpyld rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0; ulong rs = cpu.GPr[op.Rs].u64_1, rt = cpu.GPr[op.Rt].u64_1;
            cpu.GPr[op.Rd].u64_3 = rs; cpu.GPr[op.Rd].u64_1 = rt; return 0;
        } //----------pcpyld

        public static int _PCPYUD(EE cpu, ref R5900.ICacheEntry op)
        {
            //pcpyud rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0; ulong rs = cpu.GPr[op.Rs].u64_3, rt = cpu.GPr[op.Rt].u64_3;
            cpu.GPr[op.Rd].u64_1 = rs; cpu.GPr[op.Rd].u64_3 = rt; return 0;
        } //----------pcpyud
    


// EE/EE/Instructions/Parallel/Logical.cs
        public static int _PAND(EE cpu, ref R5900.ICacheEntry op){
            //pand rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 & cpu.GPr[op.Rt].u64_1;
            cpu.GPr[op.Rd].u64_3 = cpu.GPr[op.Rs].u64_3 & cpu.GPr[op.Rt].u64_3;

            return 0;
        } //----------pand

        public static int _POR(EE cpu, ref R5900.ICacheEntry op){
            //por rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 | cpu.GPr[op.Rt].u64_1;
            cpu.GPr[op.Rd].u64_3 = cpu.GPr[op.Rs].u64_3 | cpu.GPr[op.Rt].u64_3;

            return 0;
        } //----------por

        public static int _PNOR(EE cpu, ref R5900.ICacheEntry op){
            //pnor rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u64_1 = ~(cpu.GPr[op.Rs].u64_1 | cpu.GPr[op.Rt].u64_1);
            cpu.GPr[op.Rd].u64_3 = ~(cpu.GPr[op.Rs].u64_3 | cpu.GPr[op.Rt].u64_3);

            return 0;
        } //----------pnor

        public static int _PXOR(EE cpu, ref R5900.ICacheEntry op){
            //pxor rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].u64_1 = cpu.GPr[op.Rs].u64_1 ^ cpu.GPr[op.Rt].u64_1;
            cpu.GPr[op.Rd].u64_3 = cpu.GPr[op.Rs].u64_3 ^ cpu.GPr[op.Rt].u64_3;

            return 0;
        } //----------pxor

        public static int _PCGTB(EE cpu, ref R5900.ICacheEntry op){
            //pcgtb rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].sByte1_1 = (sbyte)(cpu.GPr[op.Rs].sByte1_1 > cpu.GPr[op.Rt].sByte1_1 ? -1 : 0);
            cpu.GPr[op.Rd].sByte1_2 = (sbyte)(cpu.GPr[op.Rs].sByte1_2 > cpu.GPr[op.Rt].sByte1_2 ? -1 : 0);
            cpu.GPr[op.Rd].sByte1_3 = (sbyte)(cpu.GPr[op.Rs].sByte1_3 > cpu.GPr[op.Rt].sByte1_3 ? -1 : 0);
            cpu.GPr[op.Rd].sByte1_4 = (sbyte)(cpu.GPr[op.Rs].sByte1_4 > cpu.GPr[op.Rt].sByte1_4 ? -1 : 0);

            cpu.GPr[op.Rd].sByte2_1 = (sbyte)(cpu.GPr[op.Rs].sByte2_1 > cpu.GPr[op.Rt].sByte2_1 ? -1 : 0);
            cpu.GPr[op.Rd].sByte2_2 = (sbyte)(cpu.GPr[op.Rs].sByte2_2 > cpu.GPr[op.Rt].sByte2_2 ? -1 : 0);
            cpu.GPr[op.Rd].sByte2_3 = (sbyte)(cpu.GPr[op.Rs].sByte2_3 > cpu.GPr[op.Rt].sByte2_3 ? -1 : 0);
            cpu.GPr[op.Rd].sByte2_4 = (sbyte)(cpu.GPr[op.Rs].sByte2_4 > cpu.GPr[op.Rt].sByte2_4 ? -1 : 0);

            cpu.GPr[op.Rd].sByte3_1 = (sbyte)(cpu.GPr[op.Rs].sByte3_1 > cpu.GPr[op.Rt].sByte3_1 ? -1 : 0);
            cpu.GPr[op.Rd].sByte3_2 = (sbyte)(cpu.GPr[op.Rs].sByte3_2 > cpu.GPr[op.Rt].sByte3_2 ? -1 : 0);
            cpu.GPr[op.Rd].sByte3_3 = (sbyte)(cpu.GPr[op.Rs].sByte3_3 > cpu.GPr[op.Rt].sByte3_3 ? -1 : 0);
            cpu.GPr[op.Rd].sByte3_4 = (sbyte)(cpu.GPr[op.Rs].sByte3_4 > cpu.GPr[op.Rt].sByte3_4 ? -1 : 0);

            cpu.GPr[op.Rd].sByte4_1 = (sbyte)(cpu.GPr[op.Rs].sByte4_1 > cpu.GPr[op.Rt].sByte4_1 ? -1 : 0);
            cpu.GPr[op.Rd].sByte4_2 = (sbyte)(cpu.GPr[op.Rs].sByte4_2 > cpu.GPr[op.Rt].sByte4_2 ? -1 : 0);
            cpu.GPr[op.Rd].sByte4_3 = (sbyte)(cpu.GPr[op.Rs].sByte4_3 > cpu.GPr[op.Rt].sByte4_3 ? -1 : 0);
            cpu.GPr[op.Rd].sByte4_4 = (sbyte)(cpu.GPr[op.Rs].sByte4_4 > cpu.GPr[op.Rt].sByte4_4 ? -1 : 0);

            return 0;
        } //----------pcgtb

        public static int _PCGTH(EE cpu, ref R5900.ICacheEntry op){
            //pcgth rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].sHalf1_1 = (short)(cpu.GPr[op.Rs].sHalf1_1 > cpu.GPr[op.Rt].sHalf1_1 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf1_2 = (short)(cpu.GPr[op.Rs].sHalf1_2 > cpu.GPr[op.Rt].sHalf1_2 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf2_1 = (short)(cpu.GPr[op.Rs].sHalf2_1 > cpu.GPr[op.Rt].sHalf2_1 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf2_2 = (short)(cpu.GPr[op.Rs].sHalf2_2 > cpu.GPr[op.Rt].sHalf2_2 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf3_1 = (short)(cpu.GPr[op.Rs].sHalf3_1 > cpu.GPr[op.Rt].sHalf3_1 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf3_2 = (short)(cpu.GPr[op.Rs].sHalf3_2 > cpu.GPr[op.Rt].sHalf3_2 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf4_1 = (short)(cpu.GPr[op.Rs].sHalf4_1 > cpu.GPr[op.Rt].sHalf4_1 ? -1 : 0);
            cpu.GPr[op.Rd].sHalf4_2 = (short)(cpu.GPr[op.Rs].sHalf4_2 > cpu.GPr[op.Rt].sHalf4_2 ? -1 : 0);

            return 0;
        } //----------pcgth

        public static int _PCGTW(EE cpu, ref R5900.ICacheEntry op){
            //pcgtw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].s32_1 = cpu.GPr[op.Rs].s32_1 > cpu.GPr[op.Rt].s32_1 ? -1 : 0;
            cpu.GPr[op.Rd].s32_2 = cpu.GPr[op.Rs].s32_2 > cpu.GPr[op.Rt].s32_2 ? -1 : 0;
            cpu.GPr[op.Rd].s32_3 = cpu.GPr[op.Rs].s32_3 > cpu.GPr[op.Rt].s32_3 ? -1 : 0;
            cpu.GPr[op.Rd].s32_4 = cpu.GPr[op.Rs].s32_4 > cpu.GPr[op.Rt].s32_4 ? -1 : 0;

            return 0;
        } //----------pcgtw
    


// EE/EE/Instructions/Parallel/Misc.cs
        //------------------------------------------------------------------------- Helpers
        public static uint LeadingZeroCount(uint x)
        {
            if (x == 0) return 32;
            int n = 0;
            while ((x & 0x80000000) == 0)
            {
                n++;
                x <<= 1;
            }
            return (uint)n;
        }

        //------------------------------------------------------------------------- MIPS
        public static int _PABSH(EE cpu, ref R5900.ICacheEntry op){
            //pabsh rd, rt
            //2-> rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 s=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].Half1_1=(ushort)(s.Half1_1==0x8000?0x7fff:s.sHalf1_1<0?-s.sHalf1_1:s.sHalf1_1);
            cpu.GPr[op.Rd].Half1_2=(ushort)(s.Half1_2==0x8000?0x7fff:s.sHalf1_2<0?-s.sHalf1_2:s.sHalf1_2);
            cpu.GPr[op.Rd].Half2_1=(ushort)(s.Half2_1==0x8000?0x7fff:s.sHalf2_1<0?-s.sHalf2_1:s.sHalf2_1);
            cpu.GPr[op.Rd].Half2_2=(ushort)(s.Half2_2==0x8000?0x7fff:s.sHalf2_2<0?-s.sHalf2_2:s.sHalf2_2);
            cpu.GPr[op.Rd].Half3_1=(ushort)(s.Half3_1==0x8000?0x7fff:s.sHalf3_1<0?-s.sHalf3_1:s.sHalf3_1);
            cpu.GPr[op.Rd].Half3_2=(ushort)(s.Half3_2==0x8000?0x7fff:s.sHalf3_2<0?-s.sHalf3_2:s.sHalf3_2);
            cpu.GPr[op.Rd].Half4_1=(ushort)(s.Half4_1==0x8000?0x7fff:s.sHalf4_1<0?-s.sHalf4_1:s.sHalf4_1);
            cpu.GPr[op.Rd].Half4_2=(ushort)(s.Half4_2==0x8000?0x7fff:s.sHalf4_2<0?-s.sHalf4_2:s.sHalf4_2);

            return 0;
        } //----------pabsh

        public static int _PABSW(EE cpu, ref R5900.ICacheEntry op){
            //pabsw rd, rt
            //2-> rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 s=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].u32_1=s.u32_1==0x80000000?0x7fffffff:(uint)(s.s32_1<0?-s.s32_1:s.s32_1);
            cpu.GPr[op.Rd].u32_2=s.u32_2==0x80000000?0x7fffffff:(uint)(s.s32_2<0?-s.s32_2:s.s32_2);
            cpu.GPr[op.Rd].u32_3=s.u32_3==0x80000000?0x7fffffff:(uint)(s.s32_3<0?-s.s32_3:s.s32_3);
            cpu.GPr[op.Rd].u32_4=s.u32_4==0x80000000?0x7fffffff:(uint)(s.s32_4<0?-s.s32_4:s.s32_4);

            return 0;
        } //----------pabsw

        public static int _PROT3W(EE cpu, ref R5900.ICacheEntry op){
            //prot3w rd, rt
            //2-> rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 s=cpu.GPr[op.Rt]; cpu.GPr[op.Rd].u32_1=s.u32_2;cpu.GPr[op.Rd].u32_2=s.u32_3;cpu.GPr[op.Rd].u32_3=s.u32_1;cpu.GPr[op.Rd].u32_4=s.u32_4;

            return 0;
        } //----------prot3w

        public static int _PREVH(EE cpu, ref R5900.ICacheEntry op){
            //prevh rd, rt
            //2-> rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 s=cpu.GPr[op.Rt]; cpu.GPr[op.Rd].Half1_1=s.Half2_2;cpu.GPr[op.Rd].Half1_2=s.Half2_1;cpu.GPr[op.Rd].Half2_1=s.Half1_2;cpu.GPr[op.Rd].Half2_2=s.Half1_1;
            cpu.GPr[op.Rd].Half3_1=s.Half4_2;cpu.GPr[op.Rd].Half3_2=s.Half4_1;cpu.GPr[op.Rd].Half4_1=s.Half3_2;cpu.GPr[op.Rd].Half4_2=s.Half3_1;

            return 0;
        } //----------prevh

        public static int _PMFHI(EE cpu, ref R5900.ICacheEntry op){
            //pmfhi rd
            //1-> rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[0].u64_1;
            cpu.GPr[op.Rd].u64_3 = cpu.HIloSA1[0].u64_1;
            return 0;
        }
        public static int _PMFLO(EE cpu, ref R5900.ICacheEntry op){
            //pmflo rd
            //1-> rd
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u64_1 = cpu.HIloSA[1].u64_1;
            cpu.GPr[op.Rd].u64_3 = cpu.HIloSA1[1].u64_1;
            return 0;
        }
        public static int _PMTHI(EE cpu, ref R5900.ICacheEntry op){
            //pmthi rs
            //1-> rs
            cpu.HIloSA[0].u64_1 = cpu.GPr[op.Rs].u64_1;
            cpu.HIloSA1[0].u64_1 = cpu.GPr[op.Rs].u64_3;
            return 0;
        }
        public static int _PMTLO(EE cpu, ref R5900.ICacheEntry op){
            //pmtlo rs
            //1-> rs
            cpu.HIloSA[1].u64_1 = cpu.GPr[op.Rs].u64_1;
            cpu.HIloSA1[1].u64_1 = cpu.GPr[op.Rs].u64_3;
            return 0;
        }
        public static int _PMFHL_LH(EE cpu, ref R5900.ICacheEntry op){
            //pmfhl.lh rd
            //1-> rd
            if (op.Rd == 0) return 0;

            cpu.GPr[op.Rd].Half1_1=cpu.HIloSA[1].Half1_1; cpu.GPr[op.Rd].Half1_2=cpu.HIloSA[1].Half2_1;
            cpu.GPr[op.Rd].Half2_1=cpu.HIloSA[0].Half1_1; cpu.GPr[op.Rd].Half2_2=cpu.HIloSA[0].Half2_1;
            cpu.GPr[op.Rd].Half3_1=cpu.HIloSA1[1].Half1_1; cpu.GPr[op.Rd].Half3_2=cpu.HIloSA1[1].Half2_1;
            cpu.GPr[op.Rd].Half4_1=cpu.HIloSA1[0].Half1_1; cpu.GPr[op.Rd].Half4_2=cpu.HIloSA1[0].Half2_1;

            return 0;
        }
        public static int _PMFHL_LW(EE cpu, ref R5900.ICacheEntry op){
            //pmfhl.lw rd
            //1-> rd
            if (op.Rd == 0) return 0; // rd = $0 → ignore

            cpu.GPr[op.Rd].u32_1=cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].u32_2=cpu.HIloSA[0].u32_1;
            cpu.GPr[op.Rd].u32_3=cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].u32_4=cpu.HIloSA1[0].u32_1;
            return 0;
        }
        public static int _PMFHL_SH(EE cpu, ref R5900.ICacheEntry op){
            if (op.Rd == 0) return 0;
            int v=cpu.HIloSA[1].s32_1; cpu.GPr[op.Rd].Half1_1=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA[1].s32_2; cpu.GPr[op.Rd].Half1_2=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA[0].s32_1; cpu.GPr[op.Rd].Half2_1=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA[0].s32_2; cpu.GPr[op.Rd].Half2_2=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA1[1].s32_1; cpu.GPr[op.Rd].Half3_1=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA1[1].s32_2; cpu.GPr[op.Rd].Half3_2=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA1[0].s32_1; cpu.GPr[op.Rd].Half4_1=(ushort)(v>32767?32767:v< -32768?-32768:v);
            v=cpu.HIloSA1[0].s32_2; cpu.GPr[op.Rd].Half4_2=(ushort)(v>32767?32767:v< -32768?-32768:v);
            return 0;
        }
        public static int _PMFHL_SLW(EE cpu, ref R5900.ICacheEntry op){
            if (op.Rd == 0) return 0;
            long v=((long)cpu.HIloSA[0].s32_1<<32)|cpu.HIloSA[1].u32_1; cpu.GPr[op.Rd].s64_1=v>=int.MaxValue?int.MaxValue:v<=int.MinValue?int.MinValue:cpu.HIloSA[1].s32_1;
            v=((long)cpu.HIloSA1[0].s32_1<<32)|cpu.HIloSA1[1].u32_1; cpu.GPr[op.Rd].s64_3=v>=int.MaxValue?int.MaxValue:v<=int.MinValue?int.MinValue:cpu.HIloSA1[1].s32_1;
            return 0;
        }
        public static int _PMFHL_UW(EE cpu, ref R5900.ICacheEntry op){
            if (op.Rd == 0) return 0;
            cpu.GPr[op.Rd].u32_1=cpu.HIloSA[1].u32_2; cpu.GPr[op.Rd].u32_2=cpu.HIloSA[0].u32_2;
            cpu.GPr[op.Rd].u32_3=cpu.HIloSA1[1].u32_2; cpu.GPr[op.Rd].u32_4=cpu.HIloSA1[0].u32_2;
            return 0;
        }

        //------------------------------------------------------------- Data Packing



        public static int _MTSAB(EE cpu, ref R5900.ICacheEntry op){
            //mtsab rs, %i
            //2-> rs, %i
            cpu.HIloSA1[2].u32_1 = (cpu.GPr[op.Rs].u32_1 & 0xFu) ^ ((uint)op.Imm & 0xFu);
            return 0;
        } //----------mtsab
        public static int _MTSAH(EE cpu, ref R5900.ICacheEntry op){
            //mtsah rs, %i
            //2-> rs, %i
            cpu.HIloSA1[2].u32_1 = ((cpu.GPr[op.Rs].u32_1 & 0x7u) ^ ((uint)op.Imm & 0x7u)) << 1;
            return 0;
        } //----------mtsah
        public static unsafe int _PADDSB(EE cpu, ref R5900.ICacheEntry op){
            //paddsb rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            sbyte* a = (sbyte*)&rs; sbyte* b = (sbyte*)&rt; sbyte* d = (sbyte*)&dst;
            for (int i = 0; i < 16; i++) { int v = a[i] + b[i]; d[i] = (sbyte)(v > 127 ? 127 : v < -128 ? -128 : v); }
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------paddsb
        public static unsafe int _PADDSH(EE cpu, ref R5900.ICacheEntry op){
            //paddsh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            short* a = (short*)&rs; short* b = (short*)&rt; short* d = (short*)&dst;
            for (int i = 0; i < 8; i++) { int v = a[i] + b[i]; d[i] = (short)(v > 32767 ? 32767 : v < -32768 ? -32768 : v); }
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------paddsh
        public static unsafe int _PADDSW(EE cpu, ref R5900.ICacheEntry op){
            //paddsw rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            int* a = (int*)&rs; int* b = (int*)&rt; int* d = (int*)&dst;
            for (int i = 0; i < 4; i++) { long v = (long)a[i] + b[i]; d[i] = v > int.MaxValue ? int.MaxValue : v < int.MinValue ? int.MinValue : (int)v; }
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------paddsw
        public static unsafe int _PADDUB(EE cpu, ref R5900.ICacheEntry op){
            //paddub rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            byte* a = (byte*)&rs; byte* b = (byte*)&rt; byte* d = (byte*)&dst;
            for (int i = 0; i < 16; i++) { int v = a[i] + b[i]; d[i] = (byte)(v > 255 ? 255 : v); }
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------paddub
        public static unsafe int _PADDUH(EE cpu, ref R5900.ICacheEntry op){
            //padduh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            ushort* a = (ushort*)&rs; ushort* b = (ushort*)&rt; ushort* d = (ushort*)&dst;
            for (int i = 0; i < 8; i++) { uint v = (uint)a[i] + b[i]; d[i] = (ushort)(v > 65535 ? 65535 : v); }
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------padduh
        public static int _PADDUW(EE cpu, ref R5900.ICacheEntry op){
            //padduw rd, rs, rt
            //3-> rs, rt, rd

            if (op.Rd == 0) return 0;

            ulong v = (ulong)cpu.GPr[op.Rs].u32_1 + cpu.GPr[op.Rt].u32_1;
            cpu.GPr[op.Rd].u32_1 = v > uint.MaxValue ? uint.MaxValue : (uint)v;
            v = (ulong)cpu.GPr[op.Rs].u32_2 + cpu.GPr[op.Rt].u32_2;
            cpu.GPr[op.Rd].u32_2 = v > uint.MaxValue ? uint.MaxValue : (uint)v;
            v = (ulong)cpu.GPr[op.Rs].u32_3 + cpu.GPr[op.Rt].u32_3;
            cpu.GPr[op.Rd].u32_3 = v > uint.MaxValue ? uint.MaxValue : (uint)v;
            v = (ulong)cpu.GPr[op.Rs].u32_4 + cpu.GPr[op.Rt].u32_4;
            cpu.GPr[op.Rd].u32_4 = v > uint.MaxValue ? uint.MaxValue : (uint)v;

            return 0;
        } //----------padduw
        public static unsafe int _PADSBH(EE cpu, ref R5900.ICacheEntry op){
            //padsbh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            ushort* a = (ushort*)&rs; ushort* b = (ushort*)&rt; ushort* d = (ushort*)&dst;
            for (int i = 0; i < 4; i++) d[i] = (ushort)(a[i] - b[i]);
            for (int i = 4; i < 8; i++) d[i] = (ushort)(a[i] + b[i]);
            cpu.GPr[op.Rd] = dst;
            return 0;
        } //----------padsbh
        public static unsafe int _PCEQB(EE cpu, ref R5900.ICacheEntry op){
            //pceqb rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            byte* a = (byte*)&rs; byte* b = (byte*)&rt; byte* d = (byte*)&dst;
            for (int i = 0; i < 16; i++) d[i] = a[i] == b[i] ? (byte)0xFF : (byte)0;
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pceqb
        public static unsafe int _PCEQH(EE cpu, ref R5900.ICacheEntry op){
            //pceqh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            ushort* a = (ushort*)&rs; ushort* b = (ushort*)&rt; ushort* d = (ushort*)&dst;
            for (int i = 0; i < 8; i++) d[i] = a[i] == b[i] ? (ushort)0xFFFF : (ushort)0;
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pceqh
        public static unsafe int _PCEQW(EE cpu, ref R5900.ICacheEntry op){
            //pceqw rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            uint* a = (uint*)&rs; uint* b = (uint*)&rt; uint* d = (uint*)&dst;
            for (int i = 0; i < 4; i++) d[i] = a[i] == b[i] ? uint.MaxValue : 0;
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pceqw
        public static unsafe int _PEXCH(EE cpu, ref R5900.ICacheEntry op){
            //pexch rd, rt
            //2-> rt, rd
            if (op.Rd == 0) return 0; Register128 s = cpu.GPr[op.Rt], d = default;
            ushort* a = (ushort*)&s; ushort* o = (ushort*)&d;
            o[0]=a[0]; o[1]=a[2]; o[2]=a[1]; o[3]=a[3]; o[4]=a[4]; o[5]=a[6]; o[6]=a[5]; o[7]=a[7];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pexch
        public static unsafe int _PEXCW(EE cpu, ref R5900.ICacheEntry op){
            //pexcw rd, rt
            //2-> rt, rd
            if (op.Rd == 0) return 0; Register128 s = cpu.GPr[op.Rt], d = default;
            uint* a = (uint*)&s; uint* o = (uint*)&d; o[0]=a[0]; o[1]=a[2]; o[2]=a[1]; o[3]=a[3];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pexcw
        public static unsafe int _PEXEH(EE cpu, ref R5900.ICacheEntry op){
            //pexeh rd, rt
            //2-> rt, rd
            if (op.Rd == 0) return 0; Register128 s = cpu.GPr[op.Rt], d = default;
            ushort* a = (ushort*)&s; ushort* o = (ushort*)&d;
            o[0]=a[2]; o[1]=a[1]; o[2]=a[0]; o[3]=a[3]; o[4]=a[6]; o[5]=a[5]; o[6]=a[4]; o[7]=a[7];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pexeh
        public static unsafe int _PEXEW(EE cpu, ref R5900.ICacheEntry op){
            //pexew rd, rt
            //2-> rt, rd
            if (op.Rd == 0) return 0; Register128 s = cpu.GPr[op.Rt], d = default;
            uint* a = (uint*)&s; uint* o = (uint*)&d; o[0]=a[2]; o[1]=a[1]; o[2]=a[0]; o[3]=a[3];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pexew
        public static unsafe int _PHMADH(EE cpu, ref R5900.ICacheEntry op){
            //phmadh rd, rs, rt
            //3-> rs, rt, rd
            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt]; short* a=(short*)&rs; short* b=(short*)&rt;
            int p=a[1]*b[1]; cpu.HIloSA[1].s32_1=p+a[0]*b[0]; cpu.HIloSA[1].s32_2=p;
            p=a[3]*b[3]; cpu.HIloSA[0].s32_1=p+a[2]*b[2]; cpu.HIloSA[0].s32_2=p;
            p=a[5]*b[5]; cpu.HIloSA1[1].s32_1=p+a[4]*b[4]; cpu.HIloSA1[1].s32_2=p;
            p=a[7]*b[7]; cpu.HIloSA1[0].s32_1=p+a[6]*b[6]; cpu.HIloSA1[0].s32_2=p;
            if(op.Rd!=0){cpu.GPr[op.Rd].u32_1=cpu.HIloSA[1].u32_1;cpu.GPr[op.Rd].u32_2=cpu.HIloSA[0].u32_1;cpu.GPr[op.Rd].u32_3=cpu.HIloSA1[1].u32_1;cpu.GPr[op.Rd].u32_4=cpu.HIloSA1[0].u32_1;} return 0;
        } //----------phmadh
        public static unsafe int _PHMSBH(EE cpu, ref R5900.ICacheEntry op){
            //phmsbh rd, rs, rt
            //3-> rs, rt, rd
            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt]; short* a=(short*)&rs; short* b=(short*)&rt;
            int p=a[1]*b[1]; cpu.HIloSA[1].s32_1=p-a[0]*b[0]; cpu.HIloSA[1].s32_2=~p;
            p=a[3]*b[3]; cpu.HIloSA[0].s32_1=p-a[2]*b[2]; cpu.HIloSA[0].s32_2=~p;
            p=a[5]*b[5]; cpu.HIloSA1[1].s32_1=p-a[4]*b[4]; cpu.HIloSA1[1].s32_2=~p;
            p=a[7]*b[7]; cpu.HIloSA1[0].s32_1=p-a[6]*b[6]; cpu.HIloSA1[0].s32_2=~p;
            if(op.Rd!=0){cpu.GPr[op.Rd].u32_1=cpu.HIloSA[1].u32_1;cpu.GPr[op.Rd].u32_2=cpu.HIloSA[0].u32_1;cpu.GPr[op.Rd].u32_3=cpu.HIloSA1[1].u32_1;cpu.GPr[op.Rd].u32_4=cpu.HIloSA1[0].u32_1;} return 0;
        } //----------phmsbh
        public static unsafe int _PINTEH(EE cpu, ref R5900.ICacheEntry op){
            //pinteh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0; Register128 rs=cpu.GPr[op.Rs], rt=cpu.GPr[op.Rt], d=default;
            ushort* a=(ushort*)&rs; ushort* b=(ushort*)&rt; ushort* o=(ushort*)&d;
            o[0]=b[0]; o[1]=a[0]; o[2]=b[2]; o[3]=a[2]; o[4]=b[4]; o[5]=a[4]; o[6]=b[6]; o[7]=a[6];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pinteh
        public static unsafe int _PINTH(EE cpu, ref R5900.ICacheEntry op){
            //pinth rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0; Register128 rs=cpu.GPr[op.Rs], rt=cpu.GPr[op.Rt], d=default;
            ushort* a=(ushort*)&rs; ushort* b=(ushort*)&rt; ushort* o=(ushort*)&d;
            o[0]=b[0]; o[1]=a[4]; o[2]=b[1]; o[3]=a[5]; o[4]=b[2]; o[5]=a[6]; o[6]=b[3]; o[7]=a[7];
            cpu.GPr[op.Rd]=d; return 0;
        } //----------pinth
        public static int _PLZCW(EE cpu, ref R5900.ICacheEntry op){
            //plzcw rd, rs
            //2-> rs, rd

            if (op.Rd == 0) return 0;

            uint lo = cpu.GPr[op.Rs].u32_1;
            uint hi = cpu.GPr[op.Rs].u32_2;
            uint loRes = LeadingZeroCount((lo & 0x80000000u) != 0 ? ~lo : lo) - 1;
            uint hiRes = LeadingZeroCount((hi & 0x80000000u) != 0 ? ~hi : hi) - 1;

            cpu.GPr[op.Rd].u32_1 = loRes;
            cpu.GPr[op.Rd].u32_2 = hiRes;

            return 0;
        } //----------plzcw

        public static unsafe int _PMAXH(EE cpu, ref R5900.ICacheEntry op){
            //pmaxh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            short* a = (short*)&rs; short* b = (short*)&rt; short* d = (short*)&dst;
            for (int i = 0; i < 8; i++) d[i] = a[i] > b[i] ? a[i] : b[i];
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pmaxh
        public static unsafe int _PMAXW(EE cpu, ref R5900.ICacheEntry op){
            //pmaxw rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            int* a = (int*)&rs; int* b = (int*)&rt; int* d = (int*)&dst;
            for (int i = 0; i < 4; i++) d[i] = a[i] > b[i] ? a[i] : b[i];
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pmaxw
        public static unsafe int _PMINH(EE cpu, ref R5900.ICacheEntry op){
            //pminh rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            short* a = (short*)&rs; short* b = (short*)&rt; short* d = (short*)&dst;
            for (int i = 0; i < 8; i++) d[i] = a[i] < b[i] ? a[i] : b[i];
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pminh
        public static unsafe int _PMINW(EE cpu, ref R5900.ICacheEntry op){
            //pminw rd, rs, rt
            //3-> rs, rt, rd
            if (op.Rd == 0) return 0;
            Register128 rs = cpu.GPr[op.Rs], rt = cpu.GPr[op.Rt], dst = default;
            int* a = (int*)&rs; int* b = (int*)&rt; int* d = (int*)&dst;
            for (int i = 0; i < 4; i++) d[i] = a[i] < b[i] ? a[i] : b[i];
            cpu.GPr[op.Rd] = dst; return 0;
        } //----------pminw
        public static int _PMSUBW(EE cpu, ref R5900.ICacheEntry op){
            //pmsubw rd, rs, rt
            //3-> rs, rt, rd
            // {HI,LO} is one 64-bit accumulator per lane: acc -= rs * rt, then each half
            // is sign-extended back into its register.
            long acc=(((long)cpu.HIloSA[0].s32_1<<32)|cpu.HIloSA[1].u32_1)-(long)cpu.GPr[op.Rs].s32_1*cpu.GPr[op.Rt].s32_1;
            cpu.HIloSA[1].s64_1=(int)acc; cpu.HIloSA[0].s64_1=(int)(acc>>32);
            acc=(((long)cpu.HIloSA1[0].s32_1<<32)|cpu.HIloSA1[1].u32_1)-(long)cpu.GPr[op.Rs].s32_3*cpu.GPr[op.Rt].s32_3;
            cpu.HIloSA1[1].s64_1=(int)acc; cpu.HIloSA1[0].s64_1=(int)(acc>>32);
            if(op.Rd!=0){cpu.GPr[op.Rd].u32_1=cpu.HIloSA[1].u32_1;cpu.GPr[op.Rd].u32_2=cpu.HIloSA[0].u32_1;cpu.GPr[op.Rd].u32_3=cpu.HIloSA1[1].u32_1;cpu.GPr[op.Rd].u32_4=cpu.HIloSA1[0].u32_1;} return 0;
        } //----------pmsubw
        public static int _PMTHL_LW(EE cpu, ref R5900.ICacheEntry op){
            //pmthl.lw rs
            //1-> rs
            cpu.HIloSA[1].u32_1=cpu.GPr[op.Rs].u32_1;
            cpu.HIloSA[0].u32_1=cpu.GPr[op.Rs].u32_2;
            cpu.HIloSA1[1].u32_1=cpu.GPr[op.Rs].u32_3;
            cpu.HIloSA1[0].u32_1=cpu.GPr[op.Rs].u32_4;
            return 0;
        } //----------pmthl.lw
        public static unsafe int _PPAC5(EE cpu, ref R5900.ICacheEntry op){
            //ppac5 rd, rt
            //2-> rt, rd
            if (op.Rd == 0) return 0; Register128 s=cpu.GPr[op.Rt], d=default;
            uint* a=(uint*)&s; uint* o=(uint*)&d;
            for(int i=0;i<4;i++) o[i]=((a[i]>>3)&0x1F)|((a[i]>>6)&0x3E0)|((a[i]>>9)&0x7C00)|((a[i]>>16)&0x8000);
            cpu.GPr[op.Rd]=d; return 0;
        } //----------ppac5
        public static int _PSLLVW(EE cpu, ref R5900.ICacheEntry op){
            //psllvw rd, rt, rs
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; uint a0=cpu.GPr[op.Rt].u32_1, a2=cpu.GPr[op.Rt].u32_3;
            cpu.GPr[op.Rd].s64_1=(int)(a0<<(int)(cpu.GPr[op.Rs].u32_1&31));
            cpu.GPr[op.Rd].s64_3=(int)(a2<<(int)(cpu.GPr[op.Rs].u32_3&31)); return 0;
        } //----------psllvw
        public static unsafe int _PSRAH(EE cpu, ref R5900.ICacheEntry op){
            //psrah rd, rt, sa
            //3-> rt, rd, sa
            if(op.Rd==0)return 0; Register128 s=cpu.GPr[op.Rt], d=default; short* a=(short*)&s; short* o=(short*)&d; int sh=op.Sa&15;
            for(int i=0;i<8;i++)o[i]=(short)(a[i]>>sh); cpu.GPr[op.Rd]=d; return 0;
        } //----------psrah
        public static int _PSRAVW(EE cpu, ref R5900.ICacheEntry op){
            //psravw rd, rt, rs
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; int a0=cpu.GPr[op.Rt].s32_1, a2=cpu.GPr[op.Rt].s32_3;
            cpu.GPr[op.Rd].s64_1=a0>>(int)(cpu.GPr[op.Rs].u32_1&31);
            cpu.GPr[op.Rd].s64_3=a2>>(int)(cpu.GPr[op.Rs].u32_3&31); return 0;
        } //----------psravw
        public static unsafe int _PSRAW(EE cpu, ref R5900.ICacheEntry op){
            //psraw rd, rt, sa
            //3-> rt, rd, sa
            if(op.Rd==0)return 0; Register128 s=cpu.GPr[op.Rt], d=default; int* a=(int*)&s; int* o=(int*)&d; int sh=op.Sa&31;
            for(int i=0;i<4;i++)o[i]=a[i]>>sh; cpu.GPr[op.Rd]=d; return 0;
        } //----------psraw
        public static int _PSRLVW(EE cpu, ref R5900.ICacheEntry op){
            //psrlvw rd, rt, rs
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; uint a0=cpu.GPr[op.Rt].u32_1, a2=cpu.GPr[op.Rt].u32_3;
            cpu.GPr[op.Rd].s64_1=(int)(a0>>(int)(cpu.GPr[op.Rs].u32_1&31));
            cpu.GPr[op.Rd].s64_3=(int)(a2>>(int)(cpu.GPr[op.Rs].u32_3&31)); return 0;
        } //----------psrlvw
        public static unsafe int _PSUBSB(EE cpu, ref R5900.ICacheEntry op){
            //psubsb rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; sbyte* a=(sbyte*)&rs; sbyte* b=(sbyte*)&rt; sbyte* o=(sbyte*)&d;
            for(int i=0;i<16;i++){int v=a[i]-b[i];o[i]=(sbyte)(v>127?127:v< -128?-128:v);} cpu.GPr[op.Rd]=d; return 0;
        } //----------psubsb
        public static unsafe int _PSUBSH(EE cpu, ref R5900.ICacheEntry op){
            //psubsh rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; short* a=(short*)&rs; short* b=(short*)&rt; short* o=(short*)&d;
            for(int i=0;i<8;i++){int v=a[i]-b[i];o[i]=(short)(v>32767?32767:v< -32768?-32768:v);} cpu.GPr[op.Rd]=d; return 0;
        } //----------psubsh
        public static unsafe int _PSUBSW(EE cpu, ref R5900.ICacheEntry op){
            //psubsw rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; int* a=(int*)&rs; int* b=(int*)&rt; int* o=(int*)&d;
            for(int i=0;i<4;i++){long v=(long)a[i]-b[i];o[i]=v>int.MaxValue?int.MaxValue:v<int.MinValue?int.MinValue:(int)v;} cpu.GPr[op.Rd]=d; return 0;
        } //----------psubsw
        public static unsafe int _PSUBUB(EE cpu, ref R5900.ICacheEntry op){
            //psubub rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; byte* a=(byte*)&rs; byte* b=(byte*)&rt; byte* o=(byte*)&d;
            for(int i=0;i<16;i++)o[i]=a[i]>b[i]?(byte)(a[i]-b[i]):(byte)0; cpu.GPr[op.Rd]=d; return 0;
        } //----------psubub
        public static unsafe int _PSUBUH(EE cpu, ref R5900.ICacheEntry op){
            //psubuh rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; ushort* a=(ushort*)&rs; ushort* b=(ushort*)&rt; ushort* o=(ushort*)&d;
            for(int i=0;i<8;i++)o[i]=a[i]>b[i]?(ushort)(a[i]-b[i]):(ushort)0; cpu.GPr[op.Rd]=d; return 0;
        } //----------psubuh
        public static unsafe int _PSUBUW(EE cpu, ref R5900.ICacheEntry op){
            //psubuw rd, rs, rt
            //3-> rs, rt, rd
            if(op.Rd==0)return 0; Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt],d=default; uint* a=(uint*)&rs; uint* b=(uint*)&rt; uint* o=(uint*)&d;
            for(int i=0;i<4;i++)o[i]=a[i]>b[i]?a[i]-b[i]:0; cpu.GPr[op.Rd]=d; return 0;
        } //----------psubuw

    


// EE/EE/Instructions/Parallel/Shifts.cs
        public static int _PSLLH(EE cpu, ref R5900.ICacheEntry op){
            //psllh rd, rt, sa
            //3-> rt, rd, sa, 
            if (op.Rd == 0) return 0;

            int sa = op.Sa & 0xF;

            cpu.GPr[op.Rd].Half1_1 = (ushort)(cpu.GPr[op.Rt].Half1_1 << sa);
            cpu.GPr[op.Rd].Half1_2 = (ushort)(cpu.GPr[op.Rt].Half1_2 << sa);

            cpu.GPr[op.Rd].Half2_1 = (ushort)(cpu.GPr[op.Rt].Half2_1 << sa);
            cpu.GPr[op.Rd].Half2_2 = (ushort)(cpu.GPr[op.Rt].Half2_2 << sa);

            cpu.GPr[op.Rd].Half3_1 = (ushort)(cpu.GPr[op.Rt].Half3_1 << sa);
            cpu.GPr[op.Rd].Half3_2 = (ushort)(cpu.GPr[op.Rt].Half3_2 << sa);

            cpu.GPr[op.Rd].Half4_1 = (ushort)(cpu.GPr[op.Rt].Half4_1 << sa);
            cpu.GPr[op.Rd].Half4_2 = (ushort)(cpu.GPr[op.Rt].Half4_2 << sa);

            return 0;
        } //----------psllh

        public static int _PSLLW(EE cpu, ref R5900.ICacheEntry op){
            //psllw rd, rt, sa
            //3-> rt, rd, sa, 
            if (op.Rd == 0) return 0;

            int sa = op.Sa & 0x1F;

            cpu.GPr[op.Rd].u32_1 = cpu.GPr[op.Rt].u32_1 << sa;
            cpu.GPr[op.Rd].u32_2 = cpu.GPr[op.Rt].u32_2 << sa;
            cpu.GPr[op.Rd].u32_3 = cpu.GPr[op.Rt].u32_3 << sa;
            cpu.GPr[op.Rd].u32_4 = cpu.GPr[op.Rt].u32_4 << sa;

            return 0;
        } //----------psllw

        public static int _PSRLH(EE cpu, ref R5900.ICacheEntry op){
            //psrlh rd, rt, sa
            //3-> rt, rd, sa, 
            if (op.Rd == 0) return 0;

            int sa = op.Sa & 0xF;

            cpu.GPr[op.Rd].Half1_1 = (ushort)(cpu.GPr[op.Rt].Half1_1 >> sa);
            cpu.GPr[op.Rd].Half1_2 = (ushort)(cpu.GPr[op.Rt].Half1_2 >> sa);

            cpu.GPr[op.Rd].Half2_1 = (ushort)(cpu.GPr[op.Rt].Half2_1 >> sa);
            cpu.GPr[op.Rd].Half2_2 = (ushort)(cpu.GPr[op.Rt].Half2_2 >> sa);

            cpu.GPr[op.Rd].Half3_1 = (ushort)(cpu.GPr[op.Rt].Half3_1 >> sa);
            cpu.GPr[op.Rd].Half3_2 = (ushort)(cpu.GPr[op.Rt].Half3_2 >> sa);

            cpu.GPr[op.Rd].Half4_1 = (ushort)(cpu.GPr[op.Rt].Half4_1 >> sa);
            cpu.GPr[op.Rd].Half4_2 = (ushort)(cpu.GPr[op.Rt].Half4_2 >> sa);

            return 0;
        } //----------psrlh

        public static int _PSRLW(EE cpu, ref R5900.ICacheEntry op){
            //psrlw rd, rt, sa
            //3-> rt, rd, sa, 
            if (op.Rd == 0) return 0;

            int sa = op.Sa & 0x1F;

            cpu.GPr[op.Rd].u32_1 = cpu.GPr[op.Rt].u32_1 >> sa;
            cpu.GPr[op.Rd].u32_2 = cpu.GPr[op.Rt].u32_2 >> sa;
            cpu.GPr[op.Rd].u32_3 = cpu.GPr[op.Rt].u32_3 >> sa;
            cpu.GPr[op.Rd].u32_4 = cpu.GPr[op.Rt].u32_4 >> sa;

            return 0;
        } //----------psrlw
        public static int _PPACB(EE cpu, ref R5900.ICacheEntry op){
            //ppacb rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].Byte1_1 = rt.Byte1_1;
            cpu.GPr[op.Rd].Byte1_2 = rt.Byte1_3; cpu.GPr[op.Rd].Byte1_3 = rt.Byte2_1; cpu.GPr[op.Rd].Byte1_4 = rt.Byte2_3;
            cpu.GPr[op.Rd].Byte2_1 = rt.Byte3_1; cpu.GPr[op.Rd].Byte2_2 = rt.Byte3_3; cpu.GPr[op.Rd].Byte2_3 = rt.Byte4_1; cpu.GPr[op.Rd].Byte2_4 = rt.Byte4_3;

            cpu.GPr[op.Rd].Byte3_1 = rs.Byte1_1;
            cpu.GPr[op.Rd].Byte3_2=rs.Byte1_3; cpu.GPr[op.Rd].Byte3_3=rs.Byte2_1; cpu.GPr[op.Rd].Byte3_4=rs.Byte2_3;
            cpu.GPr[op.Rd].Byte4_1=rs.Byte3_1; cpu.GPr[op.Rd].Byte4_2=rs.Byte3_3; cpu.GPr[op.Rd].Byte4_3=rs.Byte4_1; cpu.GPr[op.Rd].Byte4_4=rs.Byte4_3;

            return 0;
        } //----------ppacb

        public static int _PPACH(EE cpu, ref R5900.ICacheEntry op){
            //ppach rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].Half1_1 = rt.Half1_1;
            cpu.GPr[op.Rd].Half1_2=rt.Half2_1; cpu.GPr[op.Rd].Half2_1=rt.Half3_1; cpu.GPr[op.Rd].Half2_2=rt.Half4_1;
            cpu.GPr[op.Rd].Half3_1=rs.Half1_1; cpu.GPr[op.Rd].Half3_2=rs.Half2_1; cpu.GPr[op.Rd].Half4_1=rs.Half3_1; cpu.GPr[op.Rd].Half4_2=rs.Half4_1;

            return 0;
        } //----------ppach

        public static int _PPACW(EE cpu, ref R5900.ICacheEntry op){
            //ppacw rd, rs, rt
            //3-> rs, rt, rd, 
            if (op.Rd == 0) return 0;

            Register128 rs=cpu.GPr[op.Rs],rt=cpu.GPr[op.Rt];
            cpu.GPr[op.Rd].u32_1=rt.u32_1; cpu.GPr[op.Rd].u32_2=rt.u32_3;
            cpu.GPr[op.Rd].u32_3=rs.u32_1; cpu.GPr[op.Rd].u32_4=rs.u32_3;

            return 0;
        } //----------ppacw

    


// EE/EE/Instructions/Stores.cs
        public static uint DiagInitSemaStoreAddress;
        public static uint DiagInitSemaStoreValue;
        public static uint DiagInitSemaStoreBase;

        public static int _SB(EE cpu, ref R5900.ICacheEntry op){
            // sb rt, %i(base)
            // 3-> base, rt, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 8);
        }

        public static int _SH(EE cpu, ref R5900.ICacheEntry op){
            // sh rt, %i(base)
            // 3-> base, rt, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 16);
        }

        public static int _SW(EE cpu, ref R5900.ICacheEntry op){
            // sw rt, %i(base)
            // 3-> base, rt, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            uint pc = (uint)(cpu.runState->BaseAddress | (cpu.runState->GlobalIndex * 4));
            if (pc == 0x0018FEBCu)
            {
                DiagInitSemaStoreAddress = (uint)cpu.runState->LoadStoreAddress;
                DiagInitSemaStoreValue = cpu.GPr[op.Rt].u32_1;
                DiagInitSemaStoreBase = cpu.GPr[op.Rs].u32_1;
            }

            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 32);
        }

        public static int _SD(EE cpu, ref R5900.ICacheEntry op){
            // sd rt, %i(base)
            // 3-> base, rt, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 64);
        }

        public static int _SQ(EE cpu, ref R5900.ICacheEntry op){
            // sq rt, %i(base)
            // 3-> base, rt, %i,

            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;

            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, 128);
        }

        public static int _SDL(EE cpu, ref R5900.ICacheEntry op){
            // sdl rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -64);
        }


        public static int _SDR(EE cpu, ref R5900.ICacheEntry op){
            // sdr rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -65);
        }

        public static int _SWL(EE cpu, ref R5900.ICacheEntry op){
            // swl rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -32);
        }

        public static int _SWR(EE cpu, ref R5900.ICacheEntry op){
            // swr rt, %i(base)
            // 3-> base, rt, %i,
            cpu.runState->LoadStoreAddress = cpu.GPr[op.Rs].s32_1 + op.Imm;
            return cpu.tlb.TLB_Write_EE(cpu, (uint)cpu.runState->LoadStoreAddress, op.Rt, -33);
        }

    


// EE/EE/Instructions/System.cs
        // ----------------------------------------------------------- nop
        public static int _NOP(EE cpu, ref R5900.ICacheEntry op){
            // nop
            // 0->
            return 0;
        }

        //==================================================================== System
        public static int _SYSCALL(EE cpu, ref R5900.ICacheEntry op){
            //syscall (%d)
            //1-> %d,

            //if (cpu.GPr[3].s32_1 == 100) // Ignore FlushCache
            //    return 0;

            if (cpu.runState->FastBootELF && (cpu.GPr[3].u32_1 == SYSCALL_EXEC_PS2))
            {
                cpu.runState->FastBootELF = false;
                return FastBootReturn;
            }



            uint newAddr = 0x80000180;

            // Cause.ExcCode = 8 (Syscall)
            cpu.CPr[13] = (cpu.CPr[13] & ~0x7Cu) | (8u << 2);

            // EPC = PC of this instruction
            cpu.CPr[14] = (uint)(cpu.runState->BaseAddress | (cpu.runState->GlobalIndex * 4));

            // Set EXL (bit 1)
            cpu.CPr[12] |= 2u;

            uint gi = 0;
            cpu.tlb.TranslateAddress(newAddr, ref cpu.runState->BaseAddress, ref gi, ref cpu.newRAM);
            gi -= 4;
            cpu.newRAM = cpu.execRAM;
            cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->BaseAddress);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);
            cpu.runState->GlobalAddress = cpu.runState->GlobalNewAddress;
            cpu.runState->GlobalIndex = cpu.runState->GlobalNewIndex;

            return 0;
        } //----------syscall

        public static int _BREAK(EE cpu, ref R5900.ICacheEntry op){
            //break (%d)
            //1-> %d, 
            uint PC = (uint)(cpu.runState->GlobalIndex * 4) | (uint)cpu.runState->BaseAddress;

            // Cause.ExcCode = 9 (Breakpoint)
            cpu.CPr[13] = (cpu.CPr[13] & ~0x7Cu) | (9u << 2);

            // EPC = PC of this instruction
            cpu.CPr[14] = PC;

            // Set EXL (bit 1 of Status)
            cpu.CPr[12] |= 2u;

            // Jump to exception vector (0x80000080 on EE)
            PC = 0x80; //0x80000080;

            return EXC_Break;
        } //----------break

        public static int _CACHE(EE cpu, ref R5900.ICacheEntry op){
            //cache cvar, %i(base)
            //3-> base, cvar, %i, 

            // ignore

            return 0;
        } //----------cache

        public static int _DI(EE cpu, ref R5900.ICacheEntry op){
            //di 
            //0-> 
            // Correct:
            uint status = cpu.CPr[12];
            bool edI = (status & (1u << 17)) != 0; // EDI = bit 17
            bool exl = (status & (1u << 1)) != 0;
            bool erl = (status & (1u << 2)) != 0;
            bool ksu = ((status >> 3) & 3) == 0;   // KSU bits [4:3] == 0 = kernel

            if (edI || exl || erl || ksu)
                cpu.CPr[12] &= ~(1u << 16); // clear EIE
            return 0;
        } //----------di

        public static int _EI(EE cpu, ref R5900.ICacheEntry op){
            //ei 
            //0-> 
            // Correct:
            uint status = cpu.CPr[12];
            bool edI = (status & (1u << 17)) != 0;
            bool exl = (status & (1u << 1)) != 0;
            bool erl = (status & (1u << 2)) != 0;
            bool ksu = ((status >> 3) & 3) == 0;

            if (edI || exl || erl || ksu)
                cpu.CPr[12] |= (1u << 16); // set EIE

            return 0;
        } //----------ei

        public static unsafe int _ERET(EE cpu, ref R5900.ICacheEntry op){
            //eret 
            //0-> 
            // ERET clears ERL if ERL is set, otherwise clears EXL.
            // It must NOT clear IE bit 0.

            uint returnAddr;
            if ((cpu.CPr[12] & 0x4u) != 0)
            {
                // ERL set → use ErrorEPC (reg 30), then clear ERL
                returnAddr = cpu.CPr[30];
                cpu.CPr[12] &= ~0x4u;
            }
            else
            {
                // EXL set → use EPC (reg 14), then clear EXL
                returnAddr = cpu.CPr[14];
                cpu.CPr[12] &= ~0x2u;
            }

            uint gi = 0;
            cpu.tlb.TranslateAddress(returnAddr, ref cpu.runState->BaseAddress, ref gi, ref cpu.newRAM);
            gi -= 4;

            cpu.newRAM = cpu.execRAM;
            cpu.runState->GlobalNewAddress = (int)(gi | cpu.runState->BaseAddress);
            cpu.runState->GlobalNewIndex = (int)(gi / 4);
            cpu.runState->GlobalAddress = cpu.runState->GlobalNewAddress;
            cpu.runState->GlobalIndex = cpu.runState->GlobalNewIndex;

            cpu.runState->isInterrupted = false;

            cpu.runState->PollingMode = cpu.runState->wasPolling;
            //ConsoleOutput.PrintLine(ConsoleColor.Red, $"ERET -> {cpu.runState->GlobalAddress:X8}");

            return 0;
        } //----------eret

        public static int _SYNC(EE cpu, ref R5900.ICacheEntry op){
            //sync 
            //0-> 

            // treat like a nop

            return 0;
        } //----------sync

        public static int _SYNC_P(EE cpu, ref R5900.ICacheEntry op){
            //sync.p 
            //0-> 

            // treat like a nop

            return 0;
        } //----------sync.p

        public static int _PREF(EE cpu, ref R5900.ICacheEntry op){
            //pref hint, %i(base)
            //3-> base, hint, %i, 

            // ignored

            return 0;
        } //----------pref



        public static string ReadEeString(EE cpu, uint addr, int maxLen)
        {
            if (addr == 0 || maxLen <= 0)
                return string.Empty;

            StringBuilder sb = new StringBuilder(maxLen);

            for (int i = 0; i < maxLen; i++)
            {
                uint a = addr + (uint)i;
                uint translatedBase = 0;
                uint gi = 0;
                uint[] ram = null;

                cpu.tlb.TranslateAddress(a, ref translatedBase, ref gi, ref ram);

                byte b = (byte)((ram[gi >> 2] >> (int)((gi & 3) * 8)) & 0xFF);

                if (b == 0)
                    break;

                sb.Append((char)b);
            }

            return sb.ToString();
        }
    


// EE/EE/Instructions/Traps.cs
        //==================================================================== Traps
        public static int _TEQ(EE cpu, ref R5900.ICacheEntry op) // teq
        {
            if (cpu.GPr[op.Rs].s64_1 == cpu.GPr[op.Rt].s64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TEQI(EE cpu, ref R5900.ICacheEntry op) // teqi
        {
            if (cpu.GPr[op.Rs].s64_1 == op.Imm)
                return EXC_Trap;
            return 0;
        }

        public static int _TGE(EE cpu, ref R5900.ICacheEntry op) // tge
        {
            if (cpu.GPr[op.Rs].s64_1 >= cpu.GPr[op.Rt].s64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TGEI(EE cpu, ref R5900.ICacheEntry op) // tgei
        {
            if (cpu.GPr[op.Rs].s64_1 >= op.Imm)
                return EXC_Trap;
            return 0;
        }

        public static int _TGEIU(EE cpu, ref R5900.ICacheEntry op) // tgeiu
        {
            if (cpu.GPr[op.Rs].u64_1 >= unchecked((ulong)(long)op.Imm))
                return EXC_Trap;
            return 0;
        }

        public static int _TGEU(EE cpu, ref R5900.ICacheEntry op) // tgeu
        {
            if (cpu.GPr[op.Rs].u64_1 >= cpu.GPr[op.Rt].u64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TLT(EE cpu, ref R5900.ICacheEntry op) // tlt
        {
            if (cpu.GPr[op.Rs].s64_1 < cpu.GPr[op.Rt].s64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TLTI(EE cpu, ref R5900.ICacheEntry op) // tlti
        {
            if (cpu.GPr[op.Rs].s64_1 < op.Imm)
                return EXC_Trap;
            return 0;
        }

        public static int _TLTIU(EE cpu, ref R5900.ICacheEntry op) // tltiu
        {
            if (cpu.GPr[op.Rs].u64_1 < unchecked((ulong)(long)op.Imm))
                return EXC_Trap;
            return 0;
        }

        public static int _TLTU(EE cpu, ref R5900.ICacheEntry op) // tltu
        {
            if (cpu.GPr[op.Rs].u64_1 < cpu.GPr[op.Rt].u64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TNE(EE cpu, ref R5900.ICacheEntry op) // tne
        {
            if (cpu.GPr[op.Rs].s64_1 != cpu.GPr[op.Rt].s64_1)
                return EXC_Trap;
            return 0;
        }

        public static int _TNEI(EE cpu, ref R5900.ICacheEntry op) // tnei
        {
            if (cpu.GPr[op.Rs].s64_1 != op.Imm)
                return EXC_Trap;
            return 0;
        }
    
    }
}
