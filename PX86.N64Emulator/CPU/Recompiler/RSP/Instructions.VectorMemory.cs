using System;
using System.Runtime.CompilerServices;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using X64RegPlan = global::PX86.N64Emulator.JITx86_VR4300.X64RegPlan;
    using OpIndexes = global::PX86.RSP.OpIndexes;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    // Vector loads and stores (CPU/RSP/VectorMemory.cs). Each byte the interpreter moves
    // through Bus.Read_RSP/Write_RSP is moved here: DMEM byte a at (a & 0xfff) ^ 3, vector
    // byte e of register r at state offset VectorLane(r, 0) + (e ^ 1). The element and the
    // register are compile-time; the address, and the counts that depend on it, are not.
    // RCX holds the effective address throughout (the store byte helpers keep it).
    public static unsafe partial class JITx86_RSP
    {
        private static int VectorByte(int reg, int e) => VectorLane(reg, 0) + ((e & 15) ^ 1);

        // ECX = gpr[base] + (offset << scale).
        private static void EmitVectorAddress(X64Emitter x, X64RegPlan p, ref ICacheEntry op, int scale)
        {
            int offset = op.VectorOffset << scale;
            if (p.TryGetConstGpr(op.Rs, out ulong constant))
            {
                x.MovReg32Imm32(X64Reg.RCX, unchecked((int)((uint)constant + (uint)offset)));
                return;
            }
            LoadG(x, op.Rs, X64Reg.RCX);
            if (offset != 0) x.Add32Imm(X64Reg.RCX, offset);
        }

        // DMEM byte at ECX + k -> vector byte e.
        private static void LoadByteToVector(X64Emitter x, int k, int reg, int e)
        {
            EmitDmemByte(x, X64Reg.RCX, k, X64Reg.RAX);
            x.MovMem8FromReg8(X64Reg.R14, VectorByte(reg, e), X64Reg.RAX);
        }

        // Store a vector byte after its containing DMEM range has been invalidated.
        private static void StoreVectorByteUnchecked(X64Emitter x, int k, int reg, int e)
        {
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, VectorByte(reg, e));
            EmitDmemStoreByte(x, X64Reg.RCX, k, X64Reg.RAX);
        }

        // Other vector formats have scattered destinations and retain their per-byte check.
        private static void StoreVectorByte(X64Emitter x, int k, int reg, int e)
        {
            x.Push(X64Reg.RCX);
            x.Push(X64Reg.RCX);
            if (k != 0) x.Add32Imm(X64Reg.RCX, k);
            EmitDmemCodeCheck(x, 1);
            x.Pop(X64Reg.RCX);
            x.Pop(X64Reg.RCX);
            StoreVectorByteUnchecked(x, k, reg, e);
        }

        // SQV writes exactly 16 - (address & 15) consecutive bytes, ending at the
        // current aligned 16-byte boundary. Check their code ownership once, not for
        // every byte; native DMEM invalidation still receives the exact written range.
        private static void EmitQuadStoreCodeCheck(X64Emitter x)
        {
            x.CmpMem8Imm8(X64Reg.R13, 0, 0);
            int noCode = x.JeRel32Placeholder();
            x.Push(X64Reg.RCX);
            x.Push(X64Reg.RCX);
            x.SubRspImm8(32);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.And32Imm(X64Reg.RDX, 15);
            x.MovReg32Imm32(X64Reg.R8, 16);
            x.Sub32RegReg(X64Reg.R8, X64Reg.RDX);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R8);
            x.And32Imm(X64Reg.RCX, 0xfff);
            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<uint, uint, void>)&InvalidateDmem);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm8(32);
            x.Pop(X64Reg.RCX);
            x.Pop(X64Reg.RCX);
            x.PatchRel32(noCode, x.Position);
        }

        // DMEM byte at R8D (an absolute address) -> AL.
        private static void EmitDmemByteAt(X64Emitter x, X64Reg address, X64Reg dst) =>
            EmitDmemByte(x, address, 0, dst);

        private static void RegisterVectorMemory(X86InstructionSet s)
        {
            // LBV/LSV/LLV/LDV: n bytes from the address into bytes e.. (stopping at 16).
            (int index, int n, int scale)[] loads =
            {
                (OpIndexes.ASM_LBV, 1, 0), (OpIndexes.ASM_LSV, 2, 1), (OpIndexes.ASM_LLV, 4, 2), (OpIndexes.ASM_LDV, 8, 3)
            };
            foreach (var (index, n, scale) in loads)
            {
                int count = n, shift = scale;
                Set(s, index, (x, p, op) =>
                {
                    int e = (int)((op.Raw32 >> 7) & 15);
                    EmitVectorAddress(x, p, ref op, shift);
                    for (int i = 0; i < count && e + i < 16; i++)
                        LoadByteToVector(x, i, op.Rt, e + i);
                });
            }

            // SBV/SSV/SLV/SDV: n bytes from bytes (e + i) & 15.
            (int index, int n, int scale)[] stores =
            {
                (OpIndexes.ASM_SBV, 1, 0), (OpIndexes.ASM_SSV, 2, 1), (OpIndexes.ASM_SLV, 4, 2), (OpIndexes.ASM_SDV, 8, 3)
            };
            foreach (var (index, n, scale) in stores)
            {
                int count = n, shift = scale;
                Set(s, index, (x, p, op) =>
                {
                    int e = (int)((op.Raw32 >> 7) & 15);
                    EmitVectorAddress(x, p, ref op, shift);
                    EmitDmemCodeCheck(x, count);
                    for (int i = 0; i < count; i++)
                        StoreVectorByteUnchecked(x, i, op.Rt, e + i);
                });
            }

            // LQV: aligned element-zero vectors transfer all 16 bytes in one SIMD load.
            // The RSP's vector file swaps bytes within halfwords, while DMEM swaps whole
            // words; exchanging adjacent halfword lanes converts between the layouts.
            Set(s, OpIndexes.ASM_LQV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                int unaligned = 0;
                int fastDone = 0;
                if (e == 0)
                {
                    x.Test32Imm(X64Reg.RCX, 15);
                    unaligned = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RDX, 0xfff);
                    x.MovdquLoadBaseIndex(0, X64Reg.R12, X64Reg.RDX);
                    x.Pshuflw(0, 0, 0xb1);
                    x.Pshufhw(0, 0, 0xb1);
                    StoreVector(x, op.Rt, 0);
                    fastDone = x.JmpRel32Placeholder();
                    x.PatchRel32(unaligned, x.Position);
                }
                x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                x.And32Imm(X64Reg.R9, 15);
                for (int i = 0; e + i < 16; i++)
                {
                    x.Cmp32Imm(X64Reg.R9, 16 - i);
                    int done = x.JaeRel32Placeholder();
                    LoadByteToVector(x, i, op.Rt, e + i);
                    _vectorDone.Add(done);
                }
                foreach (int d in _vectorDone) x.PatchRel32(d, x.Position);
                _vectorDone.Clear();
                if (e == 0) x.PatchRel32(fastDone, x.Position);
            });

            // SQV: aligned element-zero vectors use one SIMD store. The unaligned path
            // still transfers the exact byte count, with one code-invalidation check
            // for the entire contiguous DMEM range instead of up to sixteen checks.
            Set(s, OpIndexes.ASM_SQV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                int fastDone = 0;
                if (e == 0)
                {
                    x.Test32Imm(X64Reg.RCX, 15);
                    int unaligned = x.JnzRel32Placeholder();
                    EmitDmemCodeCheck(x, 16);
                    x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
                    x.And32Imm(X64Reg.RDX, 0xfff);
                    LoadVector(x, 0, op.Rt);
                    x.Pshuflw(0, 0, 0xb1);
                    x.Pshufhw(0, 0, 0xb1);
                    x.MovdquStoreBaseIndex(X64Reg.R12, X64Reg.RDX, 0);
                    fastDone = x.JmpRel32Placeholder();
                    x.PatchRel32(unaligned, x.Position);
                }
                EmitQuadStoreCodeCheck(x);
                x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                x.And32Imm(X64Reg.R9, 15);
                for (int i = 0; i < 16; i++)
                {
                    x.Cmp32Imm(X64Reg.R9, 16 - i);
                    int done = x.JaeRel32Placeholder();
                    StoreVectorByteUnchecked(x, i, op.Rt, e + i);
                    _vectorDone.Add(done);
                }
                foreach (int d in _vectorDone) x.PatchRel32(d, x.Position);
                _vectorDone.Clear();
                if (e == 0) x.PatchRel32(fastDone, x.Position);
            });

            // LRV/SRV: count = a & 15 bytes at (a & ~15) + i.
            // Stores wrap the vector element; loads stop at element 15.
            // The byte index depends on the count, so each count is its own unrolled case.
            foreach (bool store in new[] { false, true })
            {
                bool st = store;
                Set(s, st ? OpIndexes.ASM_SRV : OpIndexes.ASM_LRV, (x, p, op) =>
                {
                    int e = (int)((op.Raw32 >> 7) & 15);
                    EmitVectorAddress(x, p, ref op, 4);
                    x.MovReg32Reg32(X64Reg.R9, X64Reg.RCX);
                    x.And32Imm(X64Reg.R9, 15);
                    x.And32Imm(X64Reg.RCX, ~15);
                    for (int count = 1; count < 16; count++)
                    {
                        x.Cmp32Imm(X64Reg.R9, count);
                        int next = x.JnzRel32Placeholder();
                        for (int i = 0; i < count; i++)
                        {
                            int be = e + 16 - count + i;
                            if (!st && be >= 16) break;
                            if (st) StoreVectorByte(x, i, op.Rt, be & 15);
                            else LoadByteToVector(x, i, op.Rt, be);
                        }
                        _vectorDone.Add(x.JmpRel32Placeholder());
                        x.PatchRel32(next, x.Position);
                    }
                    foreach (int d in _vectorDone) x.PatchRel32(d, x.Position);
                    _vectorDone.Clear();
                });
            }

            // LPV/LUV: lane i = byte at aligned + ((a & 7) + 16 - e + i) & 15, << 8 / << 7.
            foreach (bool unsigned in new[] { false, true })
            {
                bool u = unsigned;
                Set(s, u ? OpIndexes.ASM_LUV : OpIndexes.ASM_LPV, (x, p, op) =>
                {
                    int e = (int)((op.Raw32 >> 7) & 15);
                    EmitVectorAddress(x, p, ref op, 3);
                    for (int i = 0; i < 8; i++)
                    {
                        EmitPackedSource(x, 16 - e + i);
                        EmitDmemByteAt(x, X64Reg.R8, X64Reg.RAX);
                        x.Shl32Imm(X64Reg.RAX, u ? (byte)7 : (byte)8);
                        x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Rt, i), X64Reg.RAX);
                    }
                });
            }

            // LHV: lane i = byte at aligned + ((a & 7) + 16 - e + 2i) & 15, << 7.
            Set(s, OpIndexes.ASM_LHV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                for (int i = 0; i < 8; i++)
                {
                    EmitPackedSource(x, 16 - e + (i << 1));
                    EmitDmemByteAt(x, X64Reg.R8, X64Reg.RAX);
                    x.Shl32Imm(X64Reg.RAX, 7);
                    x.MovMem16FromReg16(X64Reg.R14, VectorLane(op.Rt, i), X64Reg.RAX);
                }
            });

            // SPV/SUV: byte i = lane (e + i) & 7 of register >> 8 or >> 7 (by half).
            foreach (bool unsigned in new[] { false, true })
            {
                bool u = unsigned;
                Set(s, u ? OpIndexes.ASM_SUV : OpIndexes.ASM_SPV, (x, p, op) =>
                {
                    int e = (int)((op.Raw32 >> 7) & 15);
                    EmitVectorAddress(x, p, ref op, 3);
                    for (int i = 0; i < 8; i++)
                    {
                        int index = (e + i) & 15;
                        bool high = u ? index >= 8 : index < 8;
                        EmitStoreValueByte(x, i, VectorLane(op.Rt, index & 7), high ? 8 : 7, absolute: false);
                    }
                });
            }

            // SHV: byte at aligned + ((a & 7) + 2i) & 15 = ((first << 8) | second) >> 7.
            Set(s, OpIndexes.ASM_SHV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                for (int i = 0; i < 8; i++)
                {
                    int first = (e + (i << 1)) & 15;
                    int second = (first + 1) & 15;
                    x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, VectorByte(op.Rt, first));
                    x.Shl32Imm(X64Reg.RAX, 8);
                    x.Movzx32FromMem8(X64Reg.R10, X64Reg.R14, VectorByte(op.Rt, second));
                    x.Or32RegReg(X64Reg.RAX, X64Reg.R10);
                    x.Shr32Imm(X64Reg.RAX, 7);
                    EmitPackedSource(x, i << 1);
                    EmitStoreAt(x, X64Reg.R8, X64Reg.RAX);
                }
            });

            // LFV: eight packed bytes (<< 7) by the fixed pattern, then bytes e..e+7 (< 16).
            Set(s, OpIndexes.ASM_LFV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                int[] pattern = { e, 4 - e, 8 - e, 12 - e, 8 - e, 12 - e, -e, 4 - e };
                for (int k = 0; k < 8; k++)
                {
                    EmitPackedSource(x, pattern[k]);
                    EmitDmemByteAt(x, X64Reg.R8, X64Reg.RAX);
                    x.Shl32Imm(X64Reg.RAX, 7);
                    x.MovMem16FromReg16(X64Reg.RSP, ChainSnapshotRsp + k * 2, X64Reg.RAX);
                }
                for (int b = e; b < 16 && b < e + 8; b++)
                {
                    // loaded byte b of the packed lanes (high byte of lane b >> 1 if even)
                    x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RSP, ChainSnapshotRsp + (b ^ 1));
                    x.MovMem8FromReg8(X64Reg.R14, VectorByte(op.Rt, b), X64Reg.RAX);
                }
            });

            // SFV: four bytes at aligned + ((a & 7) + 4i) & 15 from fixed lanes >> 7.
            Set(s, OpIndexes.ASM_SFV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                int start = e switch { 0 or 15 => 0, 1 => 6, 4 => 1, 5 => 7, 8 => 4, 11 => 3, 12 => 5, _ => -1 };
                for (int i = 0; i < 4; i++)
                {
                    if (start < 0) x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
                    else
                    {
                        int lane = (start & 4) | ((start + i) & 3);
                        x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R14, VectorLane(op.Rt, lane));
                        x.Shr32Imm(X64Reg.RAX, 7);
                    }
                    EmitPackedSource(x, i << 2);
                    EmitStoreAt(x, X64Reg.R8, X64Reg.RAX);
                }
            });

            // LWV is a no-op on the production RSP.
            Set(s, OpIndexes.ASM_LWV, (x, p, op) => { });

            // SWV: sixteen bytes at (a & ~7) + (((a & 7) + i) & 15) from bytes (e + i) & 15.
            Set(s, OpIndexes.ASM_SWV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                EmitVectorAddress(x, p, ref op, 4);
                for (int i = 0; i < 16; i++)
                {
                    x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, VectorByte(op.Rt, e + i));
                    EmitPackedSource(x, i);
                    EmitStoreAt(x, X64Reg.R8, X64Reg.RAX);
                }
            });

            // LTV: register (rt & ~7) + ((e >> 1) + i) & 7, lane i = the halfword at
            // window + ((a & 8) + e + 2i) & 15.
            Set(s, OpIndexes.ASM_LTV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                int registerBase = op.Rt & ~7;
                EmitVectorAddress(x, p, ref op, 4);
                for (int i = 0; i < 8; i++)
                {
                    int register = registerBase + (((e >> 1) + i) & 7);
                    EmitTransposeSource(x, e + (i << 1));
                    EmitDmemByteAt(x, X64Reg.R8, X64Reg.RAX);
                    x.Shl32Imm(X64Reg.RAX, 8);
                    x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX);
                    EmitTransposeSource(x, e + (i << 1) + 1);
                    EmitDmemByteAt(x, X64Reg.R8, X64Reg.RAX);
                    x.Or32RegReg(X64Reg.RAX, X64Reg.R11);
                    x.MovMem16FromReg16(X64Reg.R14, VectorLane(register, i), X64Reg.RAX);
                }
            });

            // STV: byte i at window + ((a & 8) + i) & 15 from register base + ((i >> 1) -
            // ((a & 8) >> 1) + (e >> 1)) & 7, byte (i + (a & 8)) & 15: one case per a & 8.
            Set(s, OpIndexes.ASM_STV, (x, p, op) =>
            {
                int e = (int)((op.Raw32 >> 7) & 15);
                int registerBase = op.Rt & ~7;
                EmitVectorAddress(x, p, ref op, 4);
                x.Test32Imm(X64Reg.RCX, 8);
                int eight = x.JnzRel32Placeholder();
                int done = 0;
                foreach (int offset in new[] { 0, 8 })
                {
                    if (offset == 8) x.PatchRel32(eight, x.Position);
                    for (int i = 0; i < 16; i++)
                    {
                        int register = registerBase + (((i >> 1) - (offset >> 1) + (e >> 1)) & 7);
                        int byteElement = (i + offset) & 15;
                        x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, VectorByte(register, byteElement));
                        EmitTransposeSource(x, i);
                        EmitStoreAt(x, X64Reg.R8, X64Reg.RAX);
                    }
                    if (offset == 0) done = x.JmpRel32Placeholder();
                }
                x.PatchRel32(done, x.Position);
            });
        }

        [ThreadStatic] private static System.Collections.Generic.List<int> _vectorDoneList;
        private static System.Collections.Generic.List<int> _vectorDone => _vectorDoneList ??= new System.Collections.Generic.List<int>(32);

        // R8D = (a & ~7) + (((a & 7) + k) & 15), ECX = a.
        private static void EmitPackedSource(X64Emitter x, int k)
        {
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RCX);
            x.And32Imm(X64Reg.R8, 7);
            if (k != 0) x.Add32Imm(X64Reg.R8, k);
            x.And32Imm(X64Reg.R8, 15);
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);
            x.And32Imm(X64Reg.R10, ~7);
            x.Add32RegReg(X64Reg.R8, X64Reg.R10);
        }

        // R8D = (a & ~15) + (((a & 8) + k) & 15), ECX = a.
        private static void EmitTransposeSource(X64Emitter x, int k)
        {
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RCX);
            x.And32Imm(X64Reg.R8, 8);
            if (k != 0) x.Add32Imm(X64Reg.R8, k);
            x.And32Imm(X64Reg.R8, 15);
            x.MovReg32Reg32(X64Reg.R10, X64Reg.RCX);
            x.And32Imm(X64Reg.R10, ~15);
            x.Add32RegReg(X64Reg.R8, X64Reg.R10);
        }

        // DMEM byte at address reg = AL, with Write_RSP's code check. Keeps RCX.
        private static void EmitStoreAt(X64Emitter x, X64Reg address, X64Reg value)
        {
            x.Push(X64Reg.RCX);
            x.Push(value);
            x.Push(address);
            x.Push(address);
            x.MovReg32Reg32(X64Reg.RCX, address);
            EmitDmemCodeCheck(x, 1);
            x.Pop(address);
            x.Pop(address);
            x.Pop(value);
            x.Pop(X64Reg.RCX);
            EmitDmemStoreByte(x, address, 0, value);
        }

        // DMEM byte at ECX + k = the halfword at `disp` >> shift.
        private static void EmitStoreValueByte(X64Emitter x, int k, int disp, int shift, bool absolute)
        {
            x.Movzx32FromMem16(X64Reg.RAX, X64Reg.R14, disp);
            x.Shr32Imm(X64Reg.RAX, (byte)shift);
            x.Push(X64Reg.RCX);
            x.Push(X64Reg.RAX);
            if (k != 0) x.Add32Imm(X64Reg.RCX, k);
            EmitDmemCodeCheck(x, 1);
            x.Pop(X64Reg.RAX);
            x.Pop(X64Reg.RCX);
            EmitDmemStoreByte(x, X64Reg.RCX, k, X64Reg.RAX);
        }
    }
}
