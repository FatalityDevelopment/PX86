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
        internal static class X86BlockBuilder
        {
            private static readonly X64Emitter _emitter = new X64Emitter();

            public static X64Emitter Build(X86BlockShape shape, X64RegPlan p)
            {
                X64Emitter x = _emitter;
                x.Reset();
                X86BlockEmitter.Begin(shape);
                int count = shape.OrderedIndices.Length;
                for (int n = 0; n < count; n++)
                {
                    ref ICacheEntry op = ref _icache[shape.OrderedIndices[n]];
                    if (op.Index is ISA.OpIndexes.ASM_B or ISA.OpIndexes.ASM_BL && op.Raw32 >> 28 != ConditionNever)
                        shape.MarkTarget(BranchTarget(shape.OrderedIndices[n], op.Raw32));
                    if (FallsThrough(ref op) && !shape.RunsOn(n))
                        shape.MarkTarget(shape.OrderedIndices[n] + 1);
                }
                for (int n = 0; n < count; n++)
                {
                    int index = shape.OrderedIndices[n];
                    // Whoever jumps here has settled its clocks.
                    if (shape.IsTarget[n]) X86BlockEmitter.EmitPublishCount(x, p);
                    X86BlockEmitter.PlaceLabel(x, n);
                    if (!EmitInstruction(x, p, index)) p.PendingClocks = p.PendingRetired = 0;
                    else if (!shape.RunsOn(n))
                    {
                        X86BlockEmitter.EmitPublishCount(x, p);
                        X86BlockEmitter.EmitEdge(x, p, index + 1, p.NormalChainLinkPtr);
                    }
                }
                x.EmitColdPaths();
                X86BlockEmitter.PatchEdges(x);
                return x;
            }

            // Returns whether control can go on to the next instruction.
            private static bool EmitInstruction(X64Emitter x, X64RegPlan p, int index)
            {
                ref ICacheEntry op = ref _icache[index];
                p.Begin(index, op.Index == UndefinedOpcode ? 0 : _arm7.XCache[index].Clocks);
                if (op.Index == UndefinedOpcode)
                {
                    X86BlockEmitter.EmitExceptionExitBlock(x, p);
                    return false;
                }
                uint condition = op.Raw32 >> 28;
                // Condition not met: one clock, not a retired opcode.
                if (condition == ConditionNever)
                {
                    p.PendingClocks++;
                    return true;
                }
                int failed = condition == ConditionAlways ? 0 : X86BlockEmitter.EmitConditionFails(x, condition);
                bool leaves = WritesProgramCounter(ref op) || CannotRun(ref op);
                if (CannotRun(ref op)) X86BlockEmitter.EmitExceptionExitBlock(x, p);
                else if (!X86InstructionDispatch.ActiveInstructionSet.TryEmit(x, p, ref op))
                    throw new InvalidOperationException($"ARM7 JIT: no emitter for {ISA.Disassemble(op.Raw32)}.");
                if (condition == ConditionAlways) return !leaves;
                if (leaves)
                {
                    x.PatchRel32(failed, x.Position);
                    p.Resume(p.Current);
                    p.PendingClocks++;
                    return true;
                }
                // The paths meet with the same clocks pending.
                int resume = x.Position, clocks = p.CurrentClocks;
                x.AddColdPath(failed, c =>
                {
                    if (clocks != 1) c.Add32Imm(X64RegPlan.Budget, clocks - 1);
                    c.Sub32Imm(X64RegPlan.Retired, 1);
                    c.PatchRel32(c.JmpRel32Placeholder(), resume);
                });
                return true;
            }
        }
    }
}
