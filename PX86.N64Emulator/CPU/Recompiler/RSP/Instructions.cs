using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    // The RSP interpreter's instructions (CPU/RSP/Instructions.cs, COP2.cs, Vector*.cs) in
    // x64. Scalar registers are 32-bit and never trap; DMEM is addressed & 0xfff with the
    // word-swapped storage of PX86 (byte lane ^3, halfword ^2).
    public static unsafe partial class JITx86_RSP
    {
        private static X86InstructionSet CreateRspInstructionSet()
        {
            X86InstructionSet s = new X86InstructionSet("RSP", 256);

            s.Set(OpIndexes.ASM_ADD, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 0));
            s.Set(OpIndexes.ASM_ADDU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 0));
            s.Set(OpIndexes.ASM_SUB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 1));
            s.Set(OpIndexes.ASM_SUBU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 1));
            s.Set(OpIndexes.ASM_AND, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 2));
            s.Set(OpIndexes.ASM_OR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 3));
            s.Set(OpIndexes.ASM_XOR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 4));
            s.Set(OpIndexes.ASM_NOR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAlu(x, p, op.Rs, op.Rt, op.Rd, 5));
            s.Set(OpIndexes.ASM_SLT, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLess(x, op.Rs, op.Rt, op.Rd, 0x9C));
            s.Set(OpIndexes.ASM_SLTU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLess(x, op.Rs, op.Rt, op.Rd, 0x92));
            s.Set(OpIndexes.ASM_ADDI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAluImm(x, p, op.Rs, op.Rt, op.Imm, 0));
            s.Set(OpIndexes.ASM_ADDIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAluImm(x, p, op.Rs, op.Rt, op.Imm, 0));
            s.Set(OpIndexes.ASM_ANDI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAluImm(x, p, op.Rs, op.Rt, op.uImm, 2));
            s.Set(OpIndexes.ASM_ORI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAluImm(x, p, op.Rs, op.Rt, op.uImm, 3));
            s.Set(OpIndexes.ASM_XORI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitAluImm(x, p, op.Rs, op.Rt, op.uImm, 4));
            s.Set(OpIndexes.ASM_SLTI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLessImm(x, op.Rs, op.Rt, op.Imm, 0x9C));
            s.Set(OpIndexes.ASM_SLTIU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitSetLessImm(x, op.Rs, op.Rt, op.Imm, 0x92));
            s.Set(OpIndexes.ASM_LUI, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                if (op.Rt != 0) x.MovMem32Imm32(X64Reg.RBX, GprOffset(op.Rt), (int)((uint)op.uImm << 16));
            });
            s.Set(OpIndexes.ASM_SLL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift(x, op.Rt, op.Rd, op.Sa, 0));
            s.Set(OpIndexes.ASM_SRL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift(x, op.Rt, op.Rd, op.Sa, 1));
            s.Set(OpIndexes.ASM_SRA, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShift(x, op.Rt, op.Rd, op.Sa, 2));
            s.Set(OpIndexes.ASM_SLLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShiftV(x, op.Rs, op.Rt, op.Rd, 0));
            s.Set(OpIndexes.ASM_SRLV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShiftV(x, op.Rs, op.Rt, op.Rd, 1));
            s.Set(OpIndexes.ASM_SRAV, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitShiftV(x, op.Rs, op.Rt, op.Rd, 2));

            // BREAK halts and breaks the RSP; the dispatcher stops at the next boundary.
            s.Set(OpIndexes.ASM_BREAK, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
                x.OrMem32Imm32(X64Reg.R14, StateStatus, 3));

            s.Set(OpIndexes.ASM_LB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 8, true));
            s.Set(OpIndexes.ASM_LBU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 8, false));
            s.Set(OpIndexes.ASM_LH, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 16, true));
            s.Set(OpIndexes.ASM_LHU, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 16, false));
            s.Set(OpIndexes.ASM_LW, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoad(x, p, ref op, 32, false));
            s.Set(OpIndexes.ASM_SB, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 8));
            s.Set(OpIndexes.ASM_SH, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 16));
            s.Set(OpIndexes.ASM_SW, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStore(x, p, ref op, 32));
            s.Set(OpIndexes.ASM_LWL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoadPartial(x, p, ref op, true));
            s.Set(OpIndexes.ASM_LWR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitLoadPartial(x, p, ref op, false));
            s.Set(OpIndexes.ASM_SWL, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStorePartial(x, p, ref op, true));
            s.Set(OpIndexes.ASM_SWR, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitStorePartial(x, p, ref op, false));

            // COP0 is the SP and DP registers: the hardware's own handlers.
            s.Set(OpIndexes.ASM_MFC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                // Microcode polls SP_STATUS, SP_DMA_FULL/BUSY and the DP registers in
                // wait loops. Those reads have no side effects (SP_SEMAPHORE's does), so
                // they read the word in place of calling ReadCop0.
                if (op.Rd is 4 or 5 or 6 || op.Rd is >= 8 and <= 15)
                {
                    if (op.Rt == 0) return;
                    if (op.Rd == 4)
                        x.Mov32(X64Reg.RAX, X64Reg.R14, StateStatus);
                    else if (op.Rd is 5 or 6)
                        x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                    else
                    {
                        x.MovReg64Imm64(X64Reg.RAX, (long)Unsafe.AsPointer(ref _rsp.Controller.DpcRegisters[op.Rd - 8]));
                        x.Mov32(X64Reg.RAX, X64Reg.RAX, 0);
                    }
                    x.MovMem32(X64Reg.RBX, GprOffset(op.Rt), X64Reg.RAX);
                    return;
                }
                x.MovReg32Imm32(X64Reg.RCX, op.Rd);
                x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<int, uint>)&ReadCop0);
                x.CallReg(X64Reg.RAX);
                if (op.Rt != 0) x.MovMem32(X64Reg.RBX, GprOffset(op.Rt), X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_MTC0, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                x.MovReg32Imm32(X64Reg.RCX, op.Rd);
                LoadG(x, op.Rt, X64Reg.RDX);
                x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<int, uint, void>)&WriteCop0);
                x.CallReg(X64Reg.RAX);
            });

            s.Set(OpIndexes.ASM_MFC2, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMfc2(x, ref op));
            s.Set(OpIndexes.ASM_MTC2, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) => EmitMtc2(x, ref op));
            s.Set(OpIndexes.ASM_CFC2, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                if (op.Rt == 0) return;
                switch (op.Rd & 3)
                {
                    case 0: x.Movsx32FromMem16(X64Reg.RAX, X64Reg.R14, StateVco); break;
                    case 1: x.Movsx32FromMem16(X64Reg.RAX, X64Reg.R14, StateVcc); break;
                    case 2: x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, StateVce); break;
                    default: x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX); break;
                }
                x.MovMem32(X64Reg.RBX, GprOffset(op.Rt), X64Reg.RAX);
            });
            s.Set(OpIndexes.ASM_CTC2, (X64Emitter x, X64RegPlan p, ref ICacheEntry op) =>
            {
                LoadG(x, op.Rt, X64Reg.RAX);
                switch (op.Rd & 3)
                {
                    case 0: x.MovMem16FromReg16(X64Reg.R14, StateVco, X64Reg.RAX); break;
                    case 1: x.MovMem16FromReg16(X64Reg.R14, StateVcc, X64Reg.RAX); break;
                    case 2: x.MovMem8FromReg8(X64Reg.R14, StateVce, X64Reg.RAX); break;
                }
            });

            RegisterVectorMemory(s);
            RegisterVector(s);
            return s;
        }

        // SP/DP register writes end their block (DMA into IMEM, a halt, an RDP
        // submission); BREAK ends it so the dispatcher sees the halt.
        private static bool IsBlockEndingInstruction(ref ICacheEntry op) =>
            op.Index == OpIndexes.ASM_MTC0 || op.Index == OpIndexes.ASM_BREAK;

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static uint ReadCop0(int register) => _rsp.Controller.ReadCOP0(register);

        // MTC0 to DPC_END (COP0 9) yields when it produced an RDP submission.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void WriteCop0(int register, uint value)
        {
            RSP rsp = _rsp;
            rsp.Controller.WriteCOP0(register, value);
            if (register == 9 && rsp.Controller.RDPSubmissionPending)
                rsp.State->Stop = 1;
        }

        // ------------------------------------------------------------------
        private static void LoadG(X64Emitter x, int reg, X64Reg dst)
        {
            if ((reg & 31) == 0) x.Xor32RegReg(dst, dst);
            else x.Mov32(dst, X64Reg.RBX, GprOffset(reg));
        }

        private static void StoreG(X64Emitter x, int reg, X64Reg src)
        {
            if ((reg & 31) != 0) x.MovMem32(X64Reg.RBX, GprOffset(reg), src);
        }

        // 0 add, 1 sub, 2 and, 3 or, 4 xor, 5 nor.
        private static void EmitAlu(X64Emitter x, X64RegPlan p, int rs, int rt, int rd, int kind)
        {
            if ((rd & 31) == 0) return;
            if (p.TryGetConstGpr(rs, out ulong left) && p.TryGetConstGpr(rt, out ulong right))
            {
                uint value = kind switch
                {
                    0 => unchecked((uint)left + (uint)right),
                    1 => unchecked((uint)left - (uint)right),
                    2 => (uint)left & (uint)right,
                    3 => (uint)left | (uint)right,
                    4 => (uint)left ^ (uint)right,
                    _ => ~((uint)left | (uint)right)
                };
                p.HotAluGpr = 0;
                x.MovMem32Imm32(X64Reg.RBX, GprOffset(rd), unchecked((int)value));
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            bool useHotRs = previous != 0 && previous == rs;
            bool useHotRt = kind != 1 && previous != 0 && previous == rt;
            if (!useHotRs && !useHotRt)
                LoadG(x, rs, X64Reg.RAX);
            int other = !useHotRs && useHotRt ? rs : rt;
            if ((other & 31) == 0)
            {
                if (kind == 2) x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                else if (kind == 5) x.Not32(X64Reg.RAX);
            }
            else
            {
                int offset = GprOffset(other);
                switch (kind)
                {
                    case 0: x.Add32(X64Reg.RAX, X64Reg.RBX, offset); break;
                    case 1: x.Sub32(X64Reg.RAX, X64Reg.RBX, offset); break;
                    case 2: x.And32(X64Reg.RAX, X64Reg.RBX, offset); break;
                    case 3: x.Or32(X64Reg.RAX, X64Reg.RBX, offset); break;
                    case 4: x.Xor32(X64Reg.RAX, X64Reg.RBX, offset); break;
                    default: x.Or32(X64Reg.RAX, X64Reg.RBX, offset); x.Not32(X64Reg.RAX); break;
                }
            }
            StoreG(x, rd, X64Reg.RAX);
            if (kind != 5 && p.AllowHotAluReuse)
                p.HotAluGpr = rd;
        }

        private static void EmitAluImm(X64Emitter x, X64RegPlan p, int rs, int rt, int imm, int kind)
        {
            if ((rt & 31) == 0)
            {
                p.HotAluGpr = 0;
                return;
            }
            if (p.TryGetConstGpr(rs, out ulong known))
            {
                uint value = kind switch
                {
                    0 => unchecked((uint)known + (uint)imm),
                    2 => (uint)known & (uint)imm,
                    3 => (uint)known | (uint)imm,
                    _ => (uint)known ^ (uint)imm
                };
                x.MovMem32Imm32(X64Reg.RBX, GprOffset(rt), unchecked((int)value));
                p.HotAluGpr = 0;
                return;
            }
            int previous = p.AllowHotAluReuse ? p.HotAluGpr : 0;
            p.HotAluGpr = 0;
            if (previous == 0 || previous != rs)
                LoadG(x, rs, X64Reg.RAX);
            switch (kind)
            {
                case 0: x.Add32Imm(X64Reg.RAX, imm); break;
                case 2: x.And32Imm(X64Reg.RAX, imm); break;
                case 3: x.Or32Imm(X64Reg.RAX, imm); break;
                default: x.Xor32Imm(X64Reg.RAX, imm); break;
            }
            StoreG(x, rt, X64Reg.RAX);
            if (p.AllowHotAluReuse)
                p.HotAluGpr = rt;
        }

        private static void EmitSetLess(X64Emitter x, int rs, int rt, int rd, byte setcc)
        {
            if ((rd & 31) == 0) return;
            LoadG(x, rs, X64Reg.RAX);
            if ((rt & 31) == 0)
                x.Cmp32Imm(X64Reg.RAX, 0);
            else
                x.Cmp32(X64Reg.RAX, X64Reg.RBX, GprOffset(rt));
            x.SetccReg8(setcc, X64Reg.RAX);
            x.Movzx32FromReg8(X64Reg.RAX, X64Reg.RAX);
            StoreG(x, rd, X64Reg.RAX);
        }

        private static void EmitSetLessImm(X64Emitter x, int rs, int rt, int imm, byte setcc)
        {
            if ((rt & 31) == 0) return;
            LoadG(x, rs, X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, imm);
            x.SetccReg8(setcc, X64Reg.RAX);
            x.Movzx32FromReg8(X64Reg.RAX, X64Reg.RAX);
            StoreG(x, rt, X64Reg.RAX);
        }

        private static void EmitShift(X64Emitter x, int rt, int rd, int sa, int kind)
        {
            if ((rd & 31) == 0) return;
            LoadG(x, rt, X64Reg.RAX);
            if (sa != 0)
            {
                if (kind == 0) x.Shl32Imm(X64Reg.RAX, (byte)sa);
                else if (kind == 1) x.Shr32Imm(X64Reg.RAX, (byte)sa);
                else x.Sar32Imm(X64Reg.RAX, (byte)sa);
            }
            StoreG(x, rd, X64Reg.RAX);
        }

        private static void EmitShiftV(X64Emitter x, int rs, int rt, int rd, int kind)
        {
            if ((rd & 31) == 0) return;
            LoadG(x, rs, X64Reg.RCX);
            LoadG(x, rt, X64Reg.RAX);
            if (kind == 0) x.Shl32Cl(X64Reg.RAX);
            else if (kind == 1) x.Shr32Cl(X64Reg.RAX);
            else x.Sar32Cl(X64Reg.RAX);
            StoreG(x, rd, X64Reg.RAX);
        }

        // ------------------------------------------------------------------
        // DMEM. ECX = the address (gpr[base] + offset), not yet masked.

        private static void EmitAddress(X64Emitter x, X64RegPlan p, int rs, int offset)
        {
            if (p.TryGetConstGpr(rs, out ulong constant))
            {
                x.MovReg32Imm32(X64Reg.RCX, unchecked((int)((uint)constant + (uint)offset)));
                return;
            }
            LoadG(x, rs, X64Reg.RCX);
            if (offset != 0) x.Add32Imm(X64Reg.RCX, offset);
        }

        // AL = DMEM byte (address reg + k) & 0xfff. Clobbers RDX.
        private static void EmitDmemByte(X64Emitter x, X64Reg address, int k, X64Reg dst)
        {
            x.MovReg32Reg32(X64Reg.RDX, address);
            if (k != 0) x.Add32Imm(X64Reg.RDX, k);
            x.And32Imm(X64Reg.RDX, 0xfff);
            x.Xor32Imm(X64Reg.RDX, 3);
            x.Movzx32FromMem8BaseIndex(dst, X64Reg.R12, X64Reg.RDX);
        }

        // DMEM byte (address reg + k) & 0xfff = the low byte of src. Clobbers RDX.
        private static void EmitDmemStoreByte(X64Emitter x, X64Reg address, int k, X64Reg src)
        {
            x.MovReg32Reg32(X64Reg.RDX, address);
            if (k != 0) x.Add32Imm(X64Reg.RDX, k);
            x.And32Imm(X64Reg.RDX, 0xfff);
            x.Xor32Imm(X64Reg.RDX, 3);
            x.MovMem8FromReg8BaseIndex(X64Reg.R12, X64Reg.RDX, src);
        }

        // Bus.Write_RSP: a store over VR4300 code in DMEM invalidates it. One byte test
        // while no such code exists. ECX = the address.
        private static void EmitDmemCodeCheck(X64Emitter x, int bytes)
        {
            x.CmpMem8Imm8(X64Reg.R13, 0, 0);
            int none = x.JeRel32Placeholder();
            x.Push(X64Reg.RCX);
            x.Push(X64Reg.RCX);
            // The callee's shadow space, below anything pushed (it may write it).
            x.SubRspImm8(32);
            x.And32Imm(X64Reg.RCX, 0xfff);
            x.MovReg32Imm32(X64Reg.RDX, bytes);
            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<uint, uint, void>)&InvalidateDmem);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm8(32);
            x.Pop(X64Reg.RCX);
            x.Pop(X64Reg.RCX);
            x.PatchRel32(none, x.Position);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void InvalidateDmem(uint offset, uint bytes)
        {
            // Invalidate contiguous code ranges in one call rather than walking
            // each byte. The only split is the physical 4 KiB DMEM wrap.
            uint start = offset & 0xfff;
            while (bytes != 0)
            {
                uint count = Math.Min(bytes, 0x1000 - start);
                JITx86_VR4300.InvalidatePhysicalWrite(CPU.SPPhysicalBase + start, count);
                bytes -= count;
                start = 0;
            }
        }

        private static void EmitLoad(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits, bool signExtend)
        {
            // DMEM always wraps at 4 KiB and uses the RSP's native word storage.
            // Constant and naturally aligned addresses need no runtime address,
            // alignment or byte-lane computation.
            if (p.TryGetConstGpr(op.Rs, out ulong baseAddress))
            {
                uint address = unchecked((uint)baseAddress + (uint)op.Imm) & 0xfff;
                if ((address & (uint)((bits >> 3) - 1)) == 0)
                {
                    int offset = (int)address;
                    if (bits == 8)
                    {
                        x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R12, offset ^ 3);
                        if (signExtend) { x.Shl32Imm(X64Reg.RAX, 24); x.Sar32Imm(X64Reg.RAX, 24); }
                    }
                    else if (bits == 16)
                    {
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R12, offset ^ 2);
                        if (signExtend) { x.Shl32Imm(X64Reg.RAX, 16); x.Sar32Imm(X64Reg.RAX, 16); }
                    }
                    else
                        x.Mov32(X64Reg.RAX, X64Reg.R12, offset);
                    StoreG(x, op.Rt, X64Reg.RAX);
                    return;
                }
            }
            EmitAddress(x, p, op.Rs, op.Imm);
            if (bits == 8)
            {
                EmitDmemByte(x, X64Reg.RCX, 0, X64Reg.RAX);
                if (signExtend) { x.Shl32Imm(X64Reg.RAX, 24); x.Sar32Imm(X64Reg.RAX, 24); }
                StoreG(x, op.Rt, X64Reg.RAX);
                return;
            }
            x.And32Imm(X64Reg.RCX, 0xfff);
            x.Test32Imm(X64Reg.RCX, bits == 16 ? 1 : 3);
            int unaligned = x.JnzRel32Placeholder();
            if (bits == 16)
            {
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                x.Xor32Imm(X64Reg.RDX, 2);
                x.Movzx32FromMem16BaseIndex(X64Reg.RAX, X64Reg.R12, X64Reg.RDX);
            }
            else
                x.Mov32BaseIndex(X64Reg.RAX, X64Reg.R12, X64Reg.RCX);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(unaligned, x.Position);
            // Unaligned: the bytes in order, each address wrapping in DMEM.
            EmitDmemByte(x, X64Reg.RCX, 0, X64Reg.RAX);
            for (int k = 1; k < bits / 8; k++)
            {
                EmitDmemByte(x, X64Reg.RCX, k, X64Reg.R8);
                x.Shl32Imm(X64Reg.RAX, 8);
                x.Or32RegReg(X64Reg.RAX, X64Reg.R8);
            }
            x.PatchRel32(done, x.Position);
            if (bits == 16 && signExtend) { x.Shl32Imm(X64Reg.RAX, 16); x.Sar32Imm(X64Reg.RAX, 16); }
            StoreG(x, op.Rt, X64Reg.RAX);
        }

        private static void EmitStore(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int bits)
        {
            if (p.TryGetConstGpr(op.Rs, out ulong baseAddress))
            {
                uint address = unchecked((uint)baseAddress + (uint)op.Imm) & 0xfff;
                if ((address & (uint)((bits >> 3) - 1)) == 0)
                {
                    int offset = (int)address;
                    x.MovReg32Imm32(X64Reg.RCX, offset);
                    // Preserve executable DMEM invalidation even for constant stores.
                    EmitDmemCodeCheck(x, bits >> 3);
                    LoadG(x, op.Rt, X64Reg.R8);
                    if (bits == 8) x.MovMem8FromReg8(X64Reg.R12, offset ^ 3, X64Reg.R8);
                    else if (bits == 16) x.MovMem16FromReg16(X64Reg.R12, offset ^ 2, X64Reg.R8);
                    else x.MovMem32(X64Reg.R12, offset, X64Reg.R8);
                    return;
                }
            }
            EmitAddress(x, p, op.Rs, op.Imm);
            EmitDmemCodeCheck(x, bits / 8);
            LoadG(x, op.Rt, X64Reg.R8);
            if (bits == 8)
            {
                EmitDmemStoreByte(x, X64Reg.RCX, 0, X64Reg.R8);
                return;
            }
            x.And32Imm(X64Reg.RCX, 0xfff);
            x.Test32Imm(X64Reg.RCX, bits == 16 ? 1 : 3);
            int unaligned = x.JnzRel32Placeholder();
            if (bits == 16)
            {
                x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                x.Xor32Imm(X64Reg.RDX, 2);
                x.MovMem16FromReg16BaseIndex(X64Reg.R12, X64Reg.RDX, X64Reg.R8);
            }
            else
                x.MovMem32BaseIndex(X64Reg.R12, X64Reg.RCX, X64Reg.R8);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(unaligned, x.Position);
            for (int k = 0; k < bits / 8; k++)
            {
                x.MovReg32Reg32(X64Reg.R9, X64Reg.R8);
                int shift = bits - 8 - k * 8;
                if (shift != 0) x.Shr32Imm(X64Reg.R9, (byte)shift);
                EmitDmemStoreByte(x, X64Reg.RCX, k, X64Reg.R9);
            }
            x.PatchRel32(done, x.Position);
        }

        // Big-endian LWL/LWR shift the selected word into the register's high
        // or low bytes. The untouched bytes retain their previous register value.
        private static void EmitLoadPartial(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool left)
        {
            EmitAddress(x, p, op.Rs, op.Imm);
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);
            x.And32Imm(X64Reg.R10, 3);
            x.And32Imm(X64Reg.RCX, 0xffc);
            x.Mov32BaseIndex(X64Reg.R8, X64Reg.R12, X64Reg.RCX);
            LoadG(x, op.Rt, X64Reg.RAX);

            x.MovReg32Reg32(X64Reg.RCX, X64Reg.R10);
            if (!left) x.Xor32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            if (left)
            {
                x.Shl32Cl(X64Reg.R8);
                x.Shl32Cl(X64Reg.R9);
            }
            else
            {
                x.Shr32Cl(X64Reg.R8);
                x.Shr32Cl(X64Reg.R9);
            }
            x.Xor32RegReg(X64Reg.R8, X64Reg.RAX);
            x.And32RegReg(X64Reg.R8, X64Reg.R9);
            x.Xor32RegReg(X64Reg.R8, X64Reg.RAX);
            StoreG(x, op.Rt, X64Reg.R8);
        }

        // SWL/SWR write the corresponding high/low portion of the source
        // register into one aligned DMEM word, preserving untouched bytes.
        private static void EmitStorePartial(X64Emitter x, X64RegPlan p, ref ICacheEntry op, bool left)
        {
            EmitAddress(x, p, op.Rs, op.Imm);
            x.And32Imm(X64Reg.RCX, ~3);
            EmitDmemCodeCheck(x, 4);
            // Reconstruct the address after the helper: volatile GPRs may be clobbered.
            EmitAddress(x, p, op.Rs, op.Imm);
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);
            x.And32Imm(X64Reg.R10, 3);
            x.And32Imm(X64Reg.RCX, 0xffc);
            x.MovReg32Reg32(X64Reg.R11, X64Reg.RCX);
            x.Mov32BaseIndex(X64Reg.R8, X64Reg.R12, X64Reg.RCX);
            LoadG(x, op.Rt, X64Reg.RAX);

            x.MovReg32Reg32(X64Reg.RCX, X64Reg.R10);
            if (!left) x.Xor32Imm(X64Reg.RCX, 3);
            x.Shl32Imm(X64Reg.RCX, 3);
            x.MovReg64Imm32(X64Reg.R9, -1);
            if (left)
            {
                x.Shr32Cl(X64Reg.RAX);
                x.Shr32Cl(X64Reg.R9);
            }
            else
            {
                x.Shl32Cl(X64Reg.RAX);
                x.Shl32Cl(X64Reg.R9);
            }
            x.Xor32RegReg(X64Reg.RAX, X64Reg.R8);
            x.And32RegReg(X64Reg.RAX, X64Reg.R9);
            x.Xor32RegReg(X64Reg.R8, X64Reg.RAX);
            x.MovMem32BaseIndex(X64Reg.R12, X64Reg.R11, X64Reg.R8);
        }

        // ------------------------------------------------------------------
        // MFC2/MTC2: a byte-element pair of a vector register (COP2.cs). Vector byte e of a
        // register is at offset e ^ 1 of its 16 bytes.
        private static void EmitMfc2(X64Emitter x, ref ICacheEntry op)
        {
            int element = (int)((op.Raw32 >> 7) & 15);
            int reg = VectorLane(op.Rd, 0);
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, reg + (element ^ 1));
            x.Movzx32FromMem8(X64Reg.RCX, X64Reg.R14, reg + (((element + 1) & 15) ^ 1));
            x.Shl32Imm(X64Reg.RAX, 8);
            x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
            x.Shl32Imm(X64Reg.RAX, 16);
            x.Sar32Imm(X64Reg.RAX, 16);
            StoreG(x, op.Rt, X64Reg.RAX);
        }

        private static void EmitMtc2(X64Emitter x, ref ICacheEntry op)
        {
            int element = (int)((op.Raw32 >> 7) & 15);
            int reg = VectorLane(op.Rd, 0);
            LoadG(x, op.Rt, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.Shr32Imm(X64Reg.RCX, 8);
            x.MovMem8FromReg8(X64Reg.R14, reg + (element ^ 1), X64Reg.RCX);
            if (element < 15)
                x.MovMem8FromReg8(X64Reg.R14, reg + ((element + 1) ^ 1), X64Reg.RAX);
        }

        // Out-of-line paths: none in RSP blocks (their slow cases are inline).
        internal static void EmitSpecialMemoryFooter(X64Emitter x)
        {
            x.DeferredMemoryPathCount = 0;
        }
    }
}
