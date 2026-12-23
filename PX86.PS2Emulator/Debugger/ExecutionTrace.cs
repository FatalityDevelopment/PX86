using System.Threading;

namespace PX86.PS2Emulator.Debugger
{
    // The execution trace of the EE and the IOP. A traced CPU is interpreted, whatever its setting
    // says, and its interpreter's one test of BreakpointCount is what finds the trace: a CPU that
    // is not traced runs exactly as before.
    internal static class ExecutionTrace
    {
        // In BreakpointCount while the CPU is traced: more than there can be breakpoints.
        internal const int On = 1 << 24;
        private static readonly bool[] wanted = new bool[2], applied = new bool[2];
        private static readonly uint[] last = new uint[2];

        // Any thread: the emulator applies it with its settings, between two slices.
        internal static void Request(int cpu, bool on)
        {
            Volatile.Write(ref wanted[cpu], on);
            Program.instance!.settingsPending = true;
        }

        // Where the settings are applied: whether the CPU is to be interpreted. A trace that ends
        // in front of a delay slot, the branch taken or not, goes on until the branch is done:
        // compiled code is only entered between instructions that stand alone.
        internal static bool Apply(int cpu, ref int breakpointCount, bool inDelaySlot)
        {
            bool on = Volatile.Read(ref wanted[cpu]);
            if (on == applied[cpu]) return on;
            uint pc = (uint)(cpu == 0 ? EE.EE.instance.Position : IOP.IOP.instance.Position);
            if (!on && (inDelaySlot || pc == last[cpu] + 4 && Grpc.Instruction(cpu, last[cpu], out uint code) && Grpc.Branches(code)))
            {
                Program.instance!.settingsPending = true;
                return true;
            }
            lock (Debugger.BreakPointLock)
            {
                applied[cpu] = on;
                last[cpu] = uint.MaxValue;
                breakpointCount += on ? On : -On;
            }
            return on;
        }

        // Before each instruction. One that did not complete (a VU0 interlock, a memory watch's
        // stop) is at the same address when it runs again; no other instruction can follow itself.
        internal static void Executed(int cpu, uint pc)
        {
            if (last[cpu] == pc) return;
            last[cpu] = pc;
            Program.instance!.Grpc.Executed(cpu, pc);
        }

        // The interpreter's VU0 macros run a microprogram with the VU0 interpreter, which does not
        // have the state of one that is recompiled. So a macro that waits for VU0 is made to find
        // it done: its own chain runs it, as compiled EE code has it. False while the program goes
        // on: the EE is held at the macro and asks again.
        internal static unsafe bool LevelVu0(EE.EE ee, uint code)
        {
            var vu0 = ee.VectorUnit0;
            var vif = HWController.Vif.instance;
            uint op = code >> 26, form = (code >> 21) & 31;
            if (!vu0.Running || !vif.vu0RecompilerMode || op is not (0x12 or 0x36 or 0x3E) || op == 0x12 && form == 8) return true;
            HWController.Vif.SyncVu0ToEe();
            bool transfer = op != 0x12 || form < 16, smart = vif.vu0SmartV2Mode;
            // QMTC2.I and CTC2.I go on at an M bit too; LQC2 and SQC2 never wait.
            if (!vu0.Running || op != 0x12 || transfer && (code & 1) == 0) { }
            else if (transfer && form is 5 or 6)
            {
                if ((smart ? vu0.SmartV2WaitX86() : vu0.WaitX86()) != 0) return false;
            }
            else if ((smart ? vu0.SmartV2FinishX86() : vu0.FinishX86()) != 0) return false;
            // Stopped at an M bit or going round a wait loop, it owes no time.
            if (vu0.Running && unchecked((int)(ee.CPr[9] - vu0.runState->Count)) > 0) vu0.runState->Count = ee.CPr[9];
            return true;
        }

        // A debugger step is outside the interpreters' loops. The EE takes a due interrupt first,
        // as Exec1 would, so that the address is the one Exec1 runs.
        internal static unsafe bool Step(int cpu)
        {
            if (!applied[cpu] && !Volatile.Read(ref wanted[cpu])) return true;
            if (cpu == 0)
            {
                EE.EE ee = EE.EE.instance;
                if (ee.runState->pendingInterrupt && unchecked((int)(ee.CPr[9] - ee.runState->InterruptExecCount)) >= 0)
                    ee.CheckInterrupts();
                Executed(0, (uint)ee.Position);
                uint code = ee.runState->GlobalIndex < Memory.RAM.Words(ee.execRAM) ? ee.execRAM[ee.runState->GlobalIndex] : 0;
                for (int i = 0; i < 256; i++)
                    if (LevelVu0(ee, code)) return true;
                return false;
            }
            Executed(1, (uint)IOP.IOP.instance.Position);
            return true;
        }
    }

    public sealed unsafe partial class Grpc
    {
        public override bool SupportsTrace(int processor) => processor is 0 or 1;
        public override void TraceExecution(int processor, bool on) => ExecutionTrace.Request(processor, on);
    }
}
