#nullable disable
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        internal static class X86BlockEmitter
        {
            private const X64Reg State = X64RegPlan.RunState, Flags = X64RegPlan.Flags, Budget = X64RegPlan.Budget;
            private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX;

            private static X86BlockShape _shape;
            private static int _placed;
            private static readonly int[] _edgeJumps = new int[16384], _edgeTargets = new int[16384];
            private static int _edgeCount;

            internal static void Begin(X86BlockShape shape)
            {
                _shape = shape;
                _placed = 0;
                _edgeCount = 0;
            }

            internal static void PlaceLabel(X64Emitter x, int order)
            {
                _shape.Labels[order] = x.Position;
                _placed = order + 1;
            }

            // To an instruction of this block, emitted already or still to come.
            private static void JumpTo(X64Emitter x, int order)
            {
                int jump = x.JmpRel32Placeholder();
                if (order < _placed) { x.PatchRel32(jump, _shape.Labels[order]); return; }
                if (_edgeCount == _edgeJumps.Length) throw new InvalidOperationException("ARM7 JIT fixed edge workspace exhausted.");
                _edgeJumps[_edgeCount] = jump;
                _edgeTargets[_edgeCount++] = order;
            }

            internal static void PatchEdges(X64Emitter x)
            {
                for (int i = 0; i < _edgeCount; i++) x.PatchRel32(_edgeJumps[i], _shape.Labels[_edgeTargets[i]]);
            }

            // One opcode retires. Nothing is emitted until control leaves or meets another path.
            internal static void EmitRetireCount(X64RegPlan p)
            {
                p.PendingClocks += p.CurrentClocks;
                p.PendingRetired++;
            }

            // Takes what is pending, and 'clocks' more, off the slice's budget.
            private static void EmitSettle(X64Emitter x, X64RegPlan p, int clocks, int retired)
            {
                retired += p.PendingRetired;
                clocks += p.PendingClocks;
                if (retired != 0) x.Add32Imm(X64RegPlan.Retired, retired);
                if (clocks != 0) x.Sub32Imm(Budget, clocks);
            }

            internal static void EmitPublishCount(X64Emitter x, X64RegPlan p)
            {
                EmitSettle(x, p, 0, 0);
                p.PendingClocks = p.PendingRetired = 0;
            }

            // Control goes to a known instruction; the clocks are settled. Up-edges inside the block
            // leave it once the budget is used up, so no loop runs past the slice. 'target' is the
            // unwrapped word index, as R15 holds it.
            internal static void EmitEdge(X64Emitter x, X64RegPlan p, int target, long link)
            {
                if (!_shape.Positions.TryGetValue(target & WordMask, out int order))
                    EmitKnownChainExit(x, target, link);
                else if (order >= _placed)
                    JumpTo(x, order);
                else
                    EmitUpBranchInBlock(x, target, order, link);
            }

            private static void EmitUpBranchInBlock(X64Emitter x, int target, int order, long link)
            {
                x.Test32RegReg(Budget, Budget);
                x.PatchRel32(x.JgRel32Placeholder(), _shape.Labels[order]);
                x.MovMem32Imm32(State, RunStateGlobalIndexOffset, target);
                x.JmpAbsoluteRel32(link);
            }

            // Leave to a known instruction: the link's normal path done here, the budget and the
            // target's gates, then this exit's own indirect jump. Anything more goes to the link.
            private static void EmitKnownChainExit(X64Emitter x, int target, long link)
            {
                int entry = (target & WordMask) << ICacheEntryShift;
                x.Test32RegReg(Budget, Budget);
                int overBudget = x.JleRel32Placeholder();
                x.CmpMem32Imm32(X64RegPlan.Cache, entry + ICacheCacheValidOffset, 0x01010101);
                x.AddColdPath(x.JnzRel32Placeholder(), c =>
                {
                    c.PatchRel32(overBudget, c.Position);
                    c.MovMem32Imm32(State, RunStateGlobalIndexOffset, target);
                    c.JmpAbsoluteRel32(link);
                });
                x.JmpMem(X64RegPlan.Cache, entry + ICacheDelegatePtrOffset);
            }

            // A taken branch to a known instruction.
            internal static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int target)
            {
                EmitSettle(x, p, p.CurrentClocks + 2, 1);
                EmitEdge(x, p, target, p.StaticBranchChainLinkPtr);
            }

            // R15 written: GlobalIndex is already set; the link looks at everything.
            internal static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
            {
                EmitSettle(x, p, p.CurrentClocks + 2, 1);
                x.JmpAbsoluteRel32(p.ChainLinkPtr);
            }

            // Leave after an opcode that may have raised or unmasked the FIQ, or replaced code.
            internal static void EmitContinuation(X64Emitter x, X64RegPlan p)
            {
                EmitSettle(x, p, p.CurrentClocks, 1);
                x.MovMem32Imm32(State, RunStateGlobalIndexOffset, p.Next);
                x.JmpAbsoluteRel32(p.ChainLinkPtr);
            }

            // The opcode cannot run: leave before it, for the interpreter to report it.
            internal static void EmitExceptionExitBlock(X64Emitter x, X64RegPlan p)
            {
                EmitSettle(x, p, 0, 0);
                x.MovMem32Imm32(State, RunStateGlobalIndexOffset, p.CurrentInstructionIndex);
                x.JmpAbsoluteRel32(_chainInterpretPtr);
            }

            // Host flags as after an ARM compare whose result is in RBP: SF, ZF, OF; CF = ARM C.
            private static void EmitRestoreFlags(X64Emitter x)
            {
                x.MovReg32Reg32(RAX, Flags);
                x.U8(0x04); x.U8(0x7F);                     // add al, 7Fh: OF = V
                x.U8(0x9E);                                 // sahf
            }

            // The jump taken when the condition does not hold.
            internal static int EmitConditionFails(X64Emitter x, uint condition)
            {
                switch (condition)
                {
                    case 0: x.Test32Imm(Flags, X64RegPlan.FlagZ); return x.JzRel32Placeholder();
                    case 1: x.Test32Imm(Flags, X64RegPlan.FlagZ); return x.JnzRel32Placeholder();
                    case 2: x.Test32Imm(Flags, X64RegPlan.FlagC); return x.JzRel32Placeholder();
                    case 3: x.Test32Imm(Flags, X64RegPlan.FlagC); return x.JnzRel32Placeholder();
                    case 4: x.Test32Imm(Flags, X64RegPlan.FlagN); return x.JzRel32Placeholder();
                    case 5: x.Test32Imm(Flags, X64RegPlan.FlagN); return x.JnzRel32Placeholder();
                    case 6: x.Test32Imm(Flags, X64RegPlan.FlagV); return x.JzRel32Placeholder();
                    case 7: x.Test32Imm(Flags, X64RegPlan.FlagV); return x.JnzRel32Placeholder();
                    case 8: case 9:
                        // C set and Z clear.
                        x.MovReg32Reg32(RAX, Flags);
                        x.And32Imm(RAX, X64RegPlan.FlagC | X64RegPlan.FlagZ);
                        x.Cmp32Imm(RAX, X64RegPlan.FlagC);
                        return condition == 8 ? x.JnzRel32Placeholder() : x.JzRel32Placeholder();
                }
                EmitRestoreFlags(x);
                return condition switch
                {
                    10 => x.JlRel32Placeholder(), 11 => x.JgeRel32Placeholder(),
                    12 => x.JleRel32Placeholder(), _ => x.JgRel32Placeholder()
                };
            }

            // Flags of the host arithmetic just done. A subtraction's carry is the borrow's inverse.
            internal static void EmitSaveFlags(X64Emitter x, bool subtraction)
            {
                if (subtraction) x.U8(0xF5);                // cmc
                x.U8(0x9F);                                 // lahf
                x.SetccReg8(0x90, RAX);                     // seto al
                x.MovReg32Reg32(Flags, RAX);
            }

            // CPSR in EAX: the bank's copy with the live flags. Uses ECX.
            internal static void EmitReadStatus(X64Emitter x)
            {
                x.MovReg32Reg32(RAX, Flags);
                x.And32Imm(RAX, X64RegPlan.FlagN | X64RegPlan.FlagZ);
                x.Shl32Imm(RAX, 16);
                x.MovReg32Reg32(RCX, Flags);
                x.And32Imm(RCX, X64RegPlan.FlagC);
                x.Shl32Imm(RCX, 21);
                x.Or32RegReg(RAX, RCX);
                x.MovReg32Reg32(RCX, Flags);
                x.And32Imm(RCX, X64RegPlan.FlagV);
                x.Shl32Imm(RCX, 28);
                x.Or32RegReg(RAX, RCX);
                x.Mov32(RCX, X64RegPlan.Bank, StatusOffset);
                x.And32Imm(RCX, 0x0FFFFFFF);
                x.Or32RegReg(RAX, RCX);
            }

            // The live flags from a CPSR in EAX, which is lost. Uses ECX.
            internal static void EmitLoadFlags(X64Emitter x)
            {
                x.MovReg32Reg32(Flags, RAX);
                x.Shr32Imm(Flags, 16);
                x.And32Imm(Flags, X64RegPlan.FlagN | X64RegPlan.FlagZ);
                x.MovReg32Reg32(RCX, RAX);
                x.Shr32Imm(RCX, 21);
                x.And32Imm(RCX, X64RegPlan.FlagC);
                x.Or32RegReg(Flags, RCX);
                x.Shr32Imm(RAX, 28);
                x.And32Imm(RAX, X64RegPlan.FlagV);
                x.Or32RegReg(Flags, RAX);
            }
        }
    }
}
