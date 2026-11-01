using PX86;
using System;
using System.Collections.Generic;

using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // Conservative SSA fast path for straight-line scalar integer regions.
        // Unsupported, exceptional, memory, helper and control-flow instructions remain
        // on the existing emitter.  This pass performs copy/constant propagation, DCE,
        // liveness and linear-scan allocation over volatile R8-R11.
        internal static class X86SsaOptimizer
        {
            private enum Kind : byte { Input, Constant, Add32, Add64, And, Or, Xor, Nor }

            private sealed class Value
            {
                public Kind Kind;
                public int A = -1, B = -1;
                public long Constant;
                public int Def;
                public int End;
                public int Reg = -1;
                public bool Needed;
                public bool Loaded;
                public bool Produced;
            }

            private struct Write
            {
                public int Guest;
                public int Value;
                public int Position;
            }

            private static readonly X64Reg[] HostRegs = { X64Reg.R8, X64Reg.R9, X64Reg.R10, X64Reg.R11 };

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static bool IsSupported(ref R5900.ICacheEntry op)
            {
                switch (op.Index)
                {
                    case R5900.OpIndexes.ASM_LUI:
                    case R5900.OpIndexes.ASM_ORI:
                    case R5900.OpIndexes.ASM_ANDI:
                    case R5900.OpIndexes.ASM_XORI:
                    case R5900.OpIndexes.ASM_ADDIU:
                    case R5900.OpIndexes.ASM_DADDIU:
                    case R5900.OpIndexes.ASM_ADDU:
                    case R5900.OpIndexes.ASM_DADDU:
                    case R5900.OpIndexes.ASM_AND:
                    case R5900.OpIndexes.ASM_OR:
                    case R5900.OpIndexes.ASM_XOR:
                    case R5900.OpIndexes.ASM_NOR:
                        return true;
                    default:
                        return false;
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static bool TryEmitRun(X64Emitter x, X64RegPlan p, R5900.ICacheEntry[] cache,
                int[] indices, ref int listIndex, HashSet<int> protectedEntries, out int emittedOps)
            {
                emittedOps = 0;
                int begin = listIndex;
                int end = begin;
                int previous = indices[begin] - 1;
                while (end < indices.Length)
                {
                    int index = indices[end];
                    if (index != previous + 1 || (end != begin && protectedEntries.Contains(index)))
                        break;
                    if ((uint)index >= (uint)cache.Length || !IsSupported(ref cache[index]))
                        break;
                    previous = index;
                    end++;
                }
                int count = end - begin;
                if (count < 3)
                    return false;

                var values = new List<Value>(count * 2 + 8);
                var writes = new List<Write>(count);
                int[] current = new int[32];
                for (int r = 0; r < 32; r++) current[r] = -1;
                current[0] = AddConstant(values, 0, 0);

                int ReadGuest(int reg, int pos)
                {
                    reg &= 31;
                    int id = current[reg];
                    if (id >= 0) return id;
                    id = values.Count;
                    values.Add(new Value { Kind = Kind.Input, Constant = reg, Def = 0, End = pos });
                    current[reg] = id;
                    return id;
                }

                void WriteGuest(int reg, int value, int pos)
                {
                    reg &= 31;
                    if (reg == 0) return;
                    current[reg] = value;
                    writes.Add(new Write { Guest = reg, Value = value, Position = pos });
                }

                for (int n = 0; n < count; n++)
                {
                    ref R5900.ICacheEntry op = ref cache[indices[begin + n]];
                    int pos = n + 1;
                    int dst;
                    switch (op.Index)
                    {
                        case R5900.OpIndexes.ASM_LUI:
                            dst = AddConstant(values, unchecked((long)(int)(op.Imm << 16)), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_ORI:
                            dst = AddBinary(values, Kind.Or, ReadGuest(op.Rs, pos), AddConstant(values, (ushort)op.uImm, pos), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_ANDI:
                            dst = AddBinary(values, Kind.And, ReadGuest(op.Rs, pos), AddConstant(values, (ushort)op.uImm, pos), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_XORI:
                            dst = AddBinary(values, Kind.Xor, ReadGuest(op.Rs, pos), AddConstant(values, (ushort)op.uImm, pos), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_ADDIU:
                            dst = AddBinary(values, Kind.Add32, ReadGuest(op.Rs, pos), AddConstant(values, op.Imm, pos), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_DADDIU:
                            dst = AddBinary(values, Kind.Add64, ReadGuest(op.Rs, pos), AddConstant(values, op.Imm, pos), pos);
                            WriteGuest(op.Rt, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_ADDU:
                            dst = AddBinary(values, Kind.Add32, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_DADDU:
                            dst = AddBinary(values, Kind.Add64, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_AND:
                            dst = AddBinary(values, Kind.And, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_OR:
                            dst = AddBinary(values, Kind.Or, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_XOR:
                            dst = AddBinary(values, Kind.Xor, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                        case R5900.OpIndexes.ASM_NOR:
                            dst = AddBinary(values, Kind.Nor, ReadGuest(op.Rs, pos), ReadGuest(op.Rt, pos), pos);
                            WriteGuest(op.Rd, dst, pos);
                            break;
                    }
                }

                // Only the last architectural value of each written GPR is observable.
                uint seen = 0;
                int terminalPos = count + 1;
                for (int w = writes.Count - 1; w >= 0; w--)
                {
                    Write wr = writes[w];
                    uint bit = 1u << wr.Guest;
                    if ((seen & bit) != 0) continue;
                    seen |= bit;
                    Mark(values, wr.Value, terminalPos);
                }

                // Inclusive linear-scan intervals. Values live to architectural writeback
                // extend through terminalPos, preventing their host register from reuse.
                var order = new List<int>();
                for (int v = 0; v < values.Count; v++)
                    if (values[v].Needed && values[v].Kind != Kind.Constant)
                        order.Add(v);
                order.Sort((a, b) => values[a].Def.CompareTo(values[b].Def));

                var active = new List<int>(3);
                foreach (int id in order)
                {
                    Value value = values[id];
                    for (int a = active.Count - 1; a >= 0; a--)
                        if (values[active[a]].End < value.Def)
                            active.RemoveAt(a);
                    bool[] used = new bool[3];
                    for (int a = 0; a < active.Count; a++) used[values[active[a]].Reg] = true;
                    int slot = used[0] ? (used[1] ? (used[2] ? -1 : 2) : 1) : 0;
                    if (slot < 0)
                        return false; // conservative fallback; no spill code on this fast path
                    value.Reg = slot;
                    active.Add(id);
                }

                // Emit only required SSA definitions.
                for (int pos = 1; pos <= count; pos++)
                {
                    for (int id = 0; id < values.Count; id++)
                    {
                        Value v = values[id];
                        if (!v.Needed || v.Kind == Kind.Constant || v.Kind == Kind.Input || v.Def != pos)
                            continue;
                        X64Reg dstReg = HostRegs[v.Reg];
                        EmitOperand(x, p, values, v.A, dstReg);
                        EmitSecond(x, p, values, v, dstReg);
                        v.Produced = true;
                    }
                }

                seen = 0;
                for (int w = writes.Count - 1; w >= 0; w--)
                {
                    Write wr = writes[w];
                    uint bit = 1u << wr.Guest;
                    if ((seen & bit) != 0) continue;
                    seen |= bit;
                    Value v = values[wr.Value];
                    if (v.Kind == Kind.Constant)
                    {
                        if (v.Constant >= int.MinValue && v.Constant <= int.MaxValue)
                            x.MovMem64Imm32(p.GPrBase, X64RegPlan.GprOffset(wr.Guest), unchecked((int)v.Constant));
                        else
                        {
                            x.MovReg64Imm64(p.T0, v.Constant);
                            x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(wr.Guest), p.T0);
                        }
                    }
                    else
                        x.MovMem64(p.GPrBase, X64RegPlan.GprOffset(wr.Guest), HostRegs[v.Reg]);
                }

                emittedOps = count;
                listIndex = end - 1;
                return true;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int AddConstant(List<Value> values, long constant, int pos)
            {
                int id = values.Count;
                values.Add(new Value { Kind = Kind.Constant, Constant = constant, Def = pos, End = pos });
                return id;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static int AddBinary(List<Value> values, Kind kind, int a, int b, int pos)
            {
                Value av = values[a], bv = values[b];
                if (av.Kind == Kind.Constant && bv.Kind == Kind.Constant)
                {
                    long x = av.Constant, y = bv.Constant;
                    long folded = kind switch
                    {
                        Kind.Add32 => unchecked((long)(int)((uint)x + (uint)y)),
                        Kind.Add64 => unchecked(x + y),
                        Kind.And => x & y,
                        Kind.Or => x | y,
                        Kind.Xor => x ^ y,
                        Kind.Nor => ~(x | y),
                        _ => 0
                    };
                    return AddConstant(values, folded, pos);
                }
                int id = values.Count;
                values.Add(new Value { Kind = kind, A = a, B = b, Def = pos, End = pos });
                return id;
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void Mark(List<Value> values, int id, int usePos)
            {
                if (id < 0) return;
                Value v = values[id];
                v.Needed = true;
                if (usePos > v.End) v.End = usePos;
                if (v.Kind == Kind.Constant || v.Kind == Kind.Input) return;
                Mark(values, v.A, v.Def);
                Mark(values, v.B, v.Def);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitOperand(X64Emitter x, X64RegPlan p, List<Value> values, int id, X64Reg dst)
            {
                Value v = values[id];
                if (v.Kind == Kind.Constant) x.MovReg64Imm64(dst, v.Constant);
                else if (v.Kind == Kind.Input)
                {
                    X64Reg src = HostRegs[v.Reg];
                    if (!v.Loaded) { x.Mov64(src, p.GPrBase, X64RegPlan.GprOffset((int)v.Constant)); v.Loaded = true; }
                    if (src != dst) x.MovReg64Reg64(dst, src);
                }
                else
                {
                    X64Reg src = HostRegs[v.Reg];
                    if (src != dst) x.MovReg64Reg64(dst, src);
                }
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitSecond(X64Emitter x, X64RegPlan p, List<Value> values, Value v, X64Reg dst)
            {
                Value b = values[v.B];
                bool imm32 = b.Kind == Kind.Constant && b.Constant >= int.MinValue && b.Constant <= int.MaxValue;
                if (imm32)
                {
                    int imm = (int)b.Constant;
                    switch (v.Kind)
                    {
                        case Kind.Add32: x.Add32Imm(dst, imm); x.Movsxd32To64(dst, dst); return;
                        case Kind.Add64: x.Add64Imm(dst, imm); return;
                        case Kind.And: x.And64Imm(dst, imm); return;
                        case Kind.Or: x.Or64Imm(dst, imm); return;
                        case Kind.Xor: x.Xor64Imm(dst, imm); return;
                        case Kind.Nor: x.Or64Imm(dst, imm); x.Not64(dst); return;
                    }
                }
                X64Reg src = b.Kind == Kind.Constant ? p.T0 : HostRegs[b.Reg];
                if (b.Kind == Kind.Constant) x.MovReg64Imm64(src, b.Constant);
                else if (b.Kind == Kind.Input && !b.Loaded)
                {
                    x.Mov64(src, p.GPrBase, X64RegPlan.GprOffset((int)b.Constant));
                    b.Loaded = true;
                }
                switch (v.Kind)
                {
                    case Kind.Add32: x.Add32RegReg(dst, src); x.Movsxd32To64(dst, dst); break;
                    case Kind.Add64: x.Add64RegReg(dst, src); break;
                    case Kind.And: x.And64RegReg(dst, src); break;
                    case Kind.Or: x.Or64RegReg(dst, src); break;
                    case Kind.Xor: x.Xor64RegReg(dst, src); break;
                    case Kind.Nor: x.Or64RegReg(dst, src); x.Not64(dst); break;
                }
            }
        }
    }
}
