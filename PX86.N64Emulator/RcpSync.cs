using System;
using PX86.N64Emulator.HWController;

namespace PX86.N64Emulator
{
    // CPU/RCP synchronization inside a VR4300 slice.
    //
    // The RSP (and the RDP work it submits) runs behind the CPU: the main loop gives
    // the RCP the CPU's cycles after each slice. A CPU access to RSP-visible state
    // (the SP, DPC and MI register blocks) first brings the RCP up to the accessing
    // instruction, using the retired-instruction count the compiled block publishes
    // in RuntimeState.SliceTicks. Every register-level handoff (SP_STATUS polls,
    // signals, SP_SEMAPHORE, DMA starts, DPC pointers, MI_INTR) therefore sees the
    // RSP at the CPU's own time, so the CPU no longer has to run in 32-cycle (or
    // 1-cycle semaphore) slices whenever the RSP is active.
    //
    // Writes and side-effecting reads (SP_SEMAPHORE) synchronize exactly. Plain reads
    // synchronize once the RCP is at least Granularity CPU cycles behind: a polling
    // loop then runs the RSP once per Granularity cycles instead of once per poll,
    // and the lag a read can observe is under Granularity cycles, which is the
    // bound the previous 32-cycle slices gave.
    internal static class RcpSync
    {
        internal const long Granularity = 32;

        // The machine whose CPU slice is running on this thread; null outside a slice
        // (and while the RCP itself runs), so other threads (gRPC, the debugger) and
        // nested accesses never synchronize.
        [ThreadStatic] internal static Program? Owner;

        internal static void Access(bool exact)
        {
            Program? owner = Owner;
            if (owner != null)
                owner.SyncRcp(exact);
        }
    }

    public sealed unsafe partial class Program
    {
        // CPU cycles of the current slice already given to the RCP.
        private long sliceSynced;
        // RCP time owed for fractional CPU cycles (the RCP runs at 2/3 the CPU clock).
        private long rcpRemainder;
        // Time spent inside synchronizations during the current slice (metrics only).
        private long nestedRcpTicks;
        private long nestedRdpTicks;
        // A failure during a synchronization, reported once the slice returns.
        private int rcpFault;

        internal void SyncRcp(bool exact)
        {
            long ticks = (long)cpu.runState->SliceTicks;
            long due = ticks - sliceSynced;
            if (due <= 0 || (!exact && due < RcpSync.Granularity))
                return;
            RcpSync.Owner = null;
            bool metrics = SystemMetrics.Enabled;
            long start = metrics ? FastClock.Now() : 0;
            int result = RunRsp(due, metrics);
            if (result == 0 && renderer.ExecuteRDP() < 0)
            {
                ErrorMessageString = "N64 RDP execution failed: " + renderer.ErrorContext;
                result = CPU.HardwareUnavailable;
            }
            if (metrics)
                nestedRcpTicks += FastClock.Now() - start;
            sliceSynced = ticks;
            if (result < 0)
            {
                // Leave Owner cleared: the slice ends within its budget and the loop crashes.
                rcpFault = result;
                return;
            }
            RcpSync.Owner = this;
        }

        // Gives the RCP the time of cpuCycles VR4300 cycles: the DPC clock advances and
        // the RSP runs, stopping at each RDP submission for the RDP to take it. Returns 0,
        // or the crash code with ErrorMessageString set.
        private int RunRsp(long cpuCycles, bool metrics)
        {
            SP sp = bus.sp;
            RSP.RspState* rspState = sp.State;
            DPC dpc = bus.dpc;
            long rcpNumerator = cpuCycles * 2 + rcpRemainder;
            long rcpCycles = rcpNumerator / 3;
            rcpRemainder = rcpNumerator % 3;
            dpc.Advance(rcpCycles);
            rspCyclesPending += rcpCycles;
            if ((rspState->Status & 1u) != 0)
            {
                rspCyclesPending = 0;
                return 0;
            }
            RSP rsp = sp.Processor;
            // The RSP stops at each RDP submission (DPC_END). The RDP takes the
            // commands at once, so the RSP resumes on the rest of its budget in
            // the same slice: a microcode that submits per command is not held
            // to one command per slice while the CPU runs ahead of it.
            // An RSP breakpoint holds the RSP until the machine pauses at the end of the CPU's slice.
            while (!dpc.SubmissionPending && rspCyclesPending > 0 && !rspBreakpointHeld)
            {
                int rspBudget = (int)Math.Min(rspCyclesPending, int.MaxValue);
                int rspCycles = rspRecompiler ? (int)rsp.RunX86Chain(rspBudget) : rsp.RunX(rspBudget);
                if (rspCycles == RSP.BreakPointOperation)
                {
                    rspBreakpointHeld = true;
                    break;
                }
                if (rspCycles < 0)
                {
                    ErrorMessageString = $"N64 RSP execution failed ({rspCycles}): index={rsp.FaultIndex}, " +
                        $"word=0x{rsp.FaultInstruction:X8}, SP IMEM=0x{rsp.FaultPC:X3}; " +
                        $"VR4300 PC=0x{cpu.runState->GlobalIndex << 2:X16}.";
                    return rspCycles;
                }
                rspCyclesPending -= rspCycles;
                SystemMetrics.RspCycles += rspCycles;
                if ((rspState->Status & 3u) == 3u && (rspState->Status & 0x40u) != 0)
                    bus.mi.Pending |= MI.SP;
                if ((rspState->Status & 1u) != 0)
                {
                    rspCyclesPending = 0;
                    break;
                }
                if (!dpc.SubmissionPending)
                    break;
                long rdpStart = metrics ? FastClock.Now() : 0;
                int rdpResult = renderer.ExecuteRDP();
                if (metrics)
                {
                    long ticks = FastClock.Now() - rdpStart;
                    nestedRdpTicks += ticks;
                    SystemMetrics.Update(ref SystemMetrics.Rdp, -1, ticks);
                }
                if (rdpResult < 0)
                {
                    ErrorMessageString = "N64 RDP execution failed: " + renderer.ErrorContext;
                    return CPU.HardwareUnavailable;
                }
            }
            return 0;
        }
    }
}
