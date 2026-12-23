using System.Runtime.InteropServices;
using PX86.XBOXEmulator.Memory;
using Assembly = PX86.x86ia32;

namespace PX86.XBOXEmulator.CPU
{
    internal static unsafe partial class JITx86_x86ia32
    {
        private static nint CompileNative(bool tail, bool split = false, bool step = false)
        {
            int result = Compile(state->PC, tail, out nint entry, split, step);
            state->Status = result;
            return result < 0 ? 0 : entry;
        }

        // Past the link's slice-quota check (-0x100000 remaining clocks).
        private const int DebugStepExit = 0x100001;

        [UnmanagedCallersOnly]
        private static nint Recompile()
        {
            RefreshCompileContext();
            if (state->CompileMode == 1) return CompileNative(true, split: true);
            if (state->CompileMode == 2) return CompileNative(true, step: true);
            uint pc = state->PC;
            // The chain also enters this cold path on a missing instruction
            // translation. Refill that translation before deciding whether
            // code is absent. A TLB miss is not a native compilation miss.
            if (unchecked(pc - cpu.CSBase) <= cpu.CSLimit &&
                cpu.memory.TranslateLinear(pc, false, out _) >= 0)
            {
                uint physical = cpu.memory.PhysicalCodeAddress(pc);
                if (physical < RAM.SIZE_RAM || physical >= RAM.FLASH_BASE && cpu.FirmwareMode && cpu.HasROM)
                {
                    // No block ever holds a breakpoint address: the managed breakpoint
                    // operation, then this one instruction alone (the single-step tail).
                    // An execution trace runs every instruction that way.
                    bool breakpoint = cpu.BreakpointCount != 0 && cpu.HasBreakpoint(physical);
                    if (breakpoint || cpu.Tracing && !(hookArmed && pc == hookPC))
                    {
                        SelectCache(pc, physical);
                        int operation = breakpoint ? cpu.HandleBreakpoint(physical) : 0;
                        if (operation < 0)
                        {
                            state->PageFaultCode = -1;
                            state->Status = operation;
                            return 0;
                        }
                        if (cpu.Tracing)
                        {
                            cpu.TraceInstruction(pc);
                            // Its tail takes a head, and only this path resets the pools now.
                            if (JitPoolsLow())
                            {
                                Invalidate();
                                RefreshCompileContext();
                                SelectCache(pc, physical);
                            }
                        }
                        // A debugger step leaves the chain right after the tail: the link's
                        // budget check sees the remaining clocks far below its limit. The slice
                        // start moves with them, so the clocks the chain reports stay exact.
                        if (cpu.DebugStep)
                        {
                            cpu.DebugStep = false;
                            state->Remaining -= DebugStepExit;
                            state->SliceBudget -= DebugStepExit;
                        }
                        // The single-step tail of this instruction, as the chain's own step path
                        // finds it: the remembered recovery entry, else compile it.
                        state->CompileMode = 2;
                        nint step = ((delegate* unmanaged<CPU.RuntimeState*, nint>)NativeCold.LookupRecovery)(state);
                        if (step != 0) { state->Status = 0; return step; }
                        return CompileNative(true, step: true);
                    }
                    JitHead* head = HeadAt(physical);
                    if (head != null && head->virtualPC == pc && head->x86DelegatePtr != 0)
                    {
                        SelectCache(pc, physical);
                        state->Status = 0;
                        TranslationRelinks++;
                        return head->x86DelegatePtr;
                    }
                    // An armed hook PC always compiles fresh: a remembered
                    // section would be the exit block (or the bypassed code).
                    if (!(hookArmed && pc == hookPC) && ReuseCFGSection(pc, physical, out nint section))
                    {
                        state->Status = 0;
                        return section;
                    }
                }
            }
            return CompileNative(false);
        }

        // First use of a fast instruction's checked copy (CPU.SlowEmit): emit
        // it, point the descriptor at it and enter it. 0 = the arena was full and
        // has been reset; the chain dispatches the instruction's PC again.
        [UnmanagedCallersOnly]
        private static nint EmitSlow()
        {
            var descriptor = *(X64Emitter.SlowDescriptor**)((byte*)state + CPU.SlowDescriptorOffset);
            X64Emitter emitter = new(used, link, labels, cpu);
            emitter.EmitSlowCopy(descriptor, (int)((nint)descriptor - arena));
            int length = Align(emitter.Length);
            if (length > CodeLimit - used)
            {
                emitter.ReturnBuffer();
                ArenaResets++;
                Invalidate();
                return 0;
            }
            if (!Publish(emitter, used)) { state->Status = Error("Xbox native slow path publication failed."); return 0; }
            nint entry = arena + used;
            used += length;
            SlowCopies++;
            NativeBytes += (ulong)emitter.Length;
            descriptor->Slow = entry;
            return entry;
        }
        internal static ulong SlowCopies;

    }
}
