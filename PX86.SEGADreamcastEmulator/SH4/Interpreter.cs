using PX86.SEGADreamcastEmulator.HWController;
using ISA = PX86.SH4;
using ICacheEntry = PX86.SH4.ICacheEntry;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public unsafe partial class SH4
    {
        public string FaultContext { get; private set; } = string.Empty;

        // Execute 'cycles' SH4 clocks. Returns the clocks run, or a negative emulator error.
        public long RunX(long cycles)
        {
            RuntimeState* rs = runState;
            Register* r = GPr;
            SelectRegion();
            rs->ICachePtr = IntPtr.Zero;
            long cyclesRan = 0;
            while (cyclesRan < cycles)
            {
                // Interrupt acceptance: priority above IMASK, BL clear, never between a branch and its slot.
                uint sr = r[SR].u32;
                if (rs->InDelay == 0 && (sr & SR_BL) == 0 && rs->PendingLevel > (int)((sr >> 4) & 15u))
                {
                    if (rs->PendingCode == Ubc.UserBreakCode)
                    {
                        // UBC break after the previous instruction (or an operand access).
                        tlb.hw.ubc.userBreakPending = false;
                        tlb.hw.intc.CheckInterrupt();
                        ProcessException(EXPEVT_USER_BREAK);
                        rs->Cycle++;
                        cyclesRan++;
                        continue;
                    }
                    rs->InterruptCount++;
                    tlb.hw.ccn.Intevt = rs->PendingCode;
                    rs->isParked = false;
                    r[SPC].u32 = Position;
                    r[SSR].u32 = sr;
                    r[SGR].u32 = r[R15].u32;
                    SetSR(sr | SR_MD | SR_RB | SR_BL);
                    rs->isBranching = BranchNone;
                    Position = r[VBR].u32 + 0x600;
                }
                else if (rs->isParked)
                {
                    // Time passes in standby until an accepted interrupt wakes the core.
                    rs->Cycle += (ulong)(cycles - cyclesRan);
                    return cycles;
                }

                // No region (GlobalMaxIndex -1): the fetch faults.
                if (rs->GlobalMaxIndex < 0 || (uint)rs->GlobalIndex > (uint)rs->GlobalMaxIndex)
                {
                    Position = Position;
                    if (rs->GlobalMaxIndex < 0)
                    {
                        uint pc = rs->BaseAddress;
                        if (rs->FetchFault != 0)
                        {
                            // Instruction TLB miss / protection / address error at the fetch.
                            int fault = rs->FetchFault;
                            rs->FetchFault = 0;
                            ProcessException((uint)(ExceptionCode - fault));
                            rs->Cycle++;
                            cyclesRan++;
                            continue;
                        }
                        if ((pc & 1u) != 0)
                        {
                            tlb.hw.ccn.Tea = pc;
                            ProcessException(EXPEVT_ADDRESS_READ);
                            rs->Cycle++;
                            cyclesRan++;
                            continue;
                        }
                        tlb.LastAccessAddress = pc;
                        tlb.LastAccessWrite = false;
                        tlb.LastAccessWidth = 16;
                        FaultContext = $"Instruction fetch from unmapped address {pc:X8}" +
                            (rs->InDelay != 0 ? $" (delay slot of branch at {rs->BranchPC:X8})" : string.Empty) + ".";
                        rs->Opcode = 0;
                        return HardwareUnavailable;
                    }
                }

                ushort raw = execRAM[rs->GlobalIndex];
                ref ICacheEntry icache = ref ICache[rs->GlobalIndex];
                ref XCacheEntry xcache = ref XCache[rs->GlobalIndex];
                if (icache.Width != 2 || icache.Raw32 != raw)
                {
                    // 0x0000 executes as a no-op (compilers place it in delay slots).
                    int index = ISA.Fetch(raw == 0 ? (ushort)0x0009 : raw, out byte form);
                    if (index < 0)
                    {
                        rs->Opcode = raw;
                        r[PC].u32 = Position;
                        if (StopAtUndefined)
                        {
                            FaultContext = $"Undefined SH4 opcode {raw:X4} at {Position:X8}.";
                            return UnknownInstruction;
                        }
                        ProcessException(EXPEVT_ILLEGAL);
                        rs->Cycle++;
                        cyclesRan++;
                        continue;
                    }

                    fixed (ICacheEntry* p = &icache)
                        ISA.FetchRegs(raw, index, form, p);
                    xcache.Exec = ExecTable[index];
                    ICache[rs->GlobalIndex & ~(CachePageEntries - 1)].pageMayHoldCode = 1;
                    DecodeCount++;
                }

                if (BreakpointCount != 0)
                {
                    if (Breakpoints[rs->GlobalIndex].OpType != 0)
                    {
                        int brt = HandleBreakpoint();
                        if (brt < 0)
                        {
                            r[PC].u32 = Position;
                            return brt;
                        }
                    }
                    if (Traced && xcache.UserBreak == 0) TraceInstruction();
                }
                if (xcache.UserBreak != 0)
                {
                    if ((sr & SR_BL) == 0 && tlb.hw.ubc.InstructionBreak(Position) == 1)
                    {
                        // UBC break before execution.
                        ProcessException(EXPEVT_USER_BREAK);
                        rs->Cycle++;
                        cyclesRan++;
                        continue;
                    }
                    if (Traced) TraceInstruction();
                }

                int result = xcache.Exec(this, ref icache);
                rs->Cycle++;
                cyclesRan++;
                if (result != 0)
                {
                    if (result <= ExceptionCode)
                    {
                        ProcessException((uint)(ExceptionCode - result));
                        continue;
                    }
                    if (result == FastBootReturn)
                        return result;
                    if (result == BreakPointOperation)
                    {
                        // A memory watch stopped the opcode before its access: it has not run.
                        rs->Cycle--;
                        cyclesRan--;
                        r[PC].u32 = Position;
                        TraceStop = Position;
                        return result;
                    }
                    if (result < 0)
                    {
                        rs->Opcode = raw;
                        r[PC].u32 = Position;
                        if (FaultContext.Length == 0)
                            FaultContext = $"SH4 opcode {raw:X4} ({ISA.Disassemble(raw)}) at {Position:X8} failed ({result}).";
                        return result;
                    }
                }
                rs->Count++;

                if (rs->InDelay != 0 || rs->isBranching == BranchImmediate)
                {
                    // The slot retired (or an immediate branch): commit the transfer.
                    rs->InDelay = 0;
                    rs->isBranching = BranchNone;
                    uint target = rs->GlobalNewAddress;
                    uint offset = unchecked(target - rs->BaseAddress);
                    if ((offset & 1u) == 0 && rs->GlobalMaxIndex >= 0 && (offset >> 1) <= (uint)rs->GlobalMaxIndex && (int)(offset >> 1) >= rs->GlobalMinIndex)
                        rs->GlobalIndex = (int)(offset >> 1);
                    else
                        Position = target;
                }
                else if (rs->isBranching == BranchDelayed)
                {
                    // Branch and slot are indivisible: no interrupt between them.
                    rs->InDelay = 1;
                    rs->BranchPC = Position;
                    rs->GlobalIndex++;
                }
                else
                    rs->GlobalIndex++;
            }
            r[PC].u32 = Position;
            return cyclesRan;
        }

        // One opcode, whatever breakpoint it carries (debugger stepping): a marked opcode runs
        // instead of stopping.
        public int Exec1()
        {
            SelectRegion();
            BreakpointResume = Breakpoints + runState->GlobalIndex;
            long result = RunX(1);
            BreakpointResume = null;
            return result < 0 ? (int)result : 0;
        }
    }
}
