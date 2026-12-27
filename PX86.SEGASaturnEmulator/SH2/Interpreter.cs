using PX86.SEGASaturnEmulator.HWController;
using ISA = PX86.SH2;
using ICacheEntry = PX86.SH2.ICacheEntry;

namespace PX86.SEGASaturnEmulator.SH2
{
    public unsafe partial class SH2
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        public const int FastBootReturn = -90; // Host boot handoff, not a guest exception.

        // Serialized branch state: 0 idle, 1 delay slot, 2 immediate transfer,
        // 3 taken BF/BT before commit, 4/5 one/two fetch-refill clocks remaining.
        private const byte ConditionalTransfer = 3;

        internal string FaultContext { get; private set; } = string.Empty;
        internal string AddressErrorSnapshot { get; private set; } = string.Empty;
        internal uint AddressErrors { get; private set; }

        internal string FaultRegisters()
        {
            var text = new System.Text.StringBuilder();
            text.AppendLine($"PR={GPr[PR].u32:X8} SR={GPr[SR].u32:X8} VBR={GPr[VBR].u32:X8} GBR={GPr[GBR].u32:X8}");
            for (int i = 0; i < 16; i++)
            {
                text.Append($"R{i:X}={GPr[i].u32:X8} ");
                if ((i & 3) == 3) text.AppendLine();
            }
            text.Append($"LAST IRQ vector={LastInterruptVector:X2} PC={LastInterruptPC:X8} TARGET={LastInterruptTarget:X8} COUNT={InterruptCount} SCU={SCUInterruptCount} CCR={tlb.onChip.CacheControl:X2} ADDRERR={AddressErrors}");
            return text.ToString();
        }

        public long RunX(long cycles)
        {
            if (runState->Sleeping)
                return 0;

            long cyclesRan = 0;
            long refillClocks = 0;
            ushort raw = 0;
            Debugger.MemoryWatches.Cpu = tlb.cpu;
            // The scheduler's entry interrupt check may have been deferred by a
            // branch delay slot. Retry immediately after that slot retires.
            bool deferredInterrupt = runState->isBranching != 0;
            // A taken non-delayed conditional branch flushes the two younger
            // pipeline stages. Finish any remaining refill clocks in this slice.
            if (runState->isBranching > ConditionalTransfer)
            {
                int pending = runState->isBranching - ConditionalTransfer;
                cyclesRan = refillClocks = Math.Min(cycles, pending);
                if (cyclesRan < pending)
                {
                    runState->isBranching -= (byte)cyclesRan;
                    return cyclesRan;
                }
                runState->isBranching = 0;
                int irq = CheckInterrupts();
                if (irq < 0) return irq;
                deferredInterrupt = false;
            }
            uint interruptMask = GPr[SR].u32 & 0xF0u;
            while (cyclesRan < cycles)
            {
                byte doJump = runState->isBranching;
                if ((uint)runState->GlobalIndex >= (uint)(runState->GlobalMaxIndex + 1))
                {
                    Position = Position;
                    if (runState->GlobalMaxIndex < 0)
                    {
                        tlb.LastAccessAddress = Position;
                        tlb.LastAccessWrite = false;
                        tlb.LastAccessWidth = 16;
                        runState->Opcode = 0;
                        runState->Count += cyclesRan - refillClocks;
                        return HardwareUnavailable;
                    }
                }

                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = Breakpoints + (ICache - SH2_BIOS_Cache) + runState->GlobalIndex;
                    if (breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {Position:X8}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0)
                        {
                            BreakpointClocks = cyclesRan;
                            GPr[PC].u32 = Position;
                            runState->Count += cyclesRan - refillClocks;
                            return brt;
                        }
                    }
                    if (Traced) TraceInstruction();
                }
                raw = execRAM[runState->GlobalIndex];
                raw = (ushort)((raw << 8) | (raw >> 8));
                ref ICacheEntry icache = ref ICache[runState->GlobalIndex];
                ref XCacheEntry xcache = ref XCache[runState->GlobalIndex];
                if ((icache.Width != 2 || icache.Raw32 != raw) && !(FromHeldLine(ref raw) && icache.Width == 2 && icache.Raw32 == raw))
                {
                    int index = ISA.Fetch(raw, out byte form);
                    if (index < 0)
                    {
                        runState->Opcode = raw;
                        GPr[PC].u32 = Position;
                        runState->Count += cyclesRan - refillClocks;
                        return UnknownInstruction;
                    }

                    fixed (ICacheEntry* p = &icache)
                        ISA.FetchRegs(raw, index, form, p);
                    xcache.Exec = ExecTable[index];
                    DecodeCount++;
                }

                int result = xcache.Exec(this, ref icache);
                if (result != 0)
                {
                    if (result < 0)
                    {
                        // A memory watch stops before the access: the instruction runs again on resume.
                        if (result == BreakPointOperation)
                        {
                            BreakpointClocks = cyclesRan;
                            TraceStop = Position;
                        }
                        runState->Opcode = raw;
                        GPr[PC].u32 = Position;
                        runState->Count += cyclesRan - refillClocks;
                        return result;
                    }
                    // SLEEP and CPU-bus requests retire before yielding to the scheduler.
                    cycles = cyclesRan + 1;
                }

                if (doJump == 1 || runState->isBranching >= 2)
                {
                    uint target = runState->DelayTarget;
                    uint offset = unchecked(target - runState->BaseAddress);
                    if ((offset & 1u) == 0 && (offset >> 1) <= (uint)runState->GlobalMaxIndex)
                    {
                        int line = (int)(offset >> 4), from = runState->GlobalIndex >> 3;
                        if (line < heldLine || line > heldEnd || from < heldLine || from > heldEnd) HoldLoop(from, line);
                        runState->GlobalIndex = (int)(offset >> 1);
                    }
                    else
                    {
                        uint origin = Position;
                        Position = target;
                        if (runState->GlobalMaxIndex < 0)
                        {
                            uint branchPC = doJump == 1 ? unchecked(origin - 2u) : origin;
                            uint branchOpcode = raw;
                            bool branchKnown = doJump != 1 || tlb.TLB_Read(branchPC, 16, out branchOpcode) >= 0;
                            FaultContext = $"Invalid SH2 control transfer: source={branchPC:X8} opcode={(branchKnown ? branchOpcode.ToString("X4") : "unavailable")} delay={(doJump == 1 ? $"{origin:X8}/{raw:X4}" : "none")} target={target:X8}.";
                            tlb.LastAccessAddress = target;
                            tlb.LastAccessWidth = 16;
                            tlb.LastAccessWrite = false;
                            runState->Opcode = branchKnown ? branchOpcode : raw;
                            runState->isBranching = 0;
                            if ((target & 1u) != 0)
                            {
                                AddressErrorSnapshot = FaultContext + "\n" + FaultRegisters();
                                int exception = EnterInstructionAddressError(target);
                                if (exception == 0)
                                {
                                    cyclesRan++;
                                    continue;
                                }
                                runState->Count += cyclesRan - refillClocks + 1;
                                return exception;
                            }
                            runState->Count += cyclesRan - refillClocks + 1;
                            return HardwareUnavailable;
                        }
                    }
                    if (runState->isBranching == ConditionalTransfer)
                    {
                        // SH7604 BF/BT: 3 clocks taken, 1 not taken. The
                        // instruction itself retires once; the other two clocks
                        // refill the pipeline without executing another opcode.
                        int refill = (int)Math.Min(2L, cycles - cyclesRan - 1);
                        cyclesRan += refill;
                        refillClocks += refill;
                        runState->isBranching = refill == 2 ? (byte)0 : (byte)(ConditionalTransfer + 2 - refill);
                    }
                    else
                        runState->isBranching = 0;
                }
                else
                    runState->GlobalIndex++;
                cyclesRan++;
                uint newMask = GPr[SR].u32 & 0xF0u;
                // LDC SR/RTE can unmask a pending interrupt inside a slice.
                // SCU mask writes can also assert an interrupt synchronously.
                if (newMask < interruptMask) deferredInterrupt = true;
                interruptMask = newMask;
                if (result != SCU.CPUBusRequest && runState->isBranching == 0 && (deferredInterrupt ||
                    (!slave && tlb.hw.scu.PendingInterruptLevel > (int)(interruptMask >> 4))))
                {
                    deferredInterrupt = false;
                    int irq = CheckInterrupts();
                    if (irq < 0)
                    {
                        runState->Count += cyclesRan - refillClocks;
                        return irq;
                    }
                    interruptMask = GPr[SR].u32 & 0xF0u;
                }
            }
            if (cyclesRan != refillClocks)
                runState->Opcode = raw;
            GPr[PC].u32 = Position;
            runState->Count += cyclesRan - refillClocks;
            return cyclesRan;
        }

        // BIOS IP execution: a plain jump with the kernel's entry registers.
        // VBR and on-chip modules stay as the kernel set them.
        public void ExecuteIP(uint pc, uint sp)
        {
            new Span<Register>(GPr, 16).Clear();
            GPr[R15].u32 = sp;
            GPr[PR].u32 = GPr[GBR].u32 = GPr[MACH].u32 = GPr[MACL].u32 = 0;
            GPr[SR].u32 = 0;
            runState->isBranching = 0;
            runState->DelayTarget = 0;
            runState->Sleeping = false;
            Position = pc;
        }

        public void Reset(uint pc, uint sp)
        {
            FaultContext = string.Empty;
            AddressErrors = 0;
            AddressErrorSnapshot = string.Empty;
            LastInterruptVector = LastInterruptPC = LastInterruptTarget = InterruptCount = SCUInterruptCount = 0;
            new Span<Register>(GPr, 23).Clear();
            *runState = default;
            // A reset by the guest leaves the breakpoint cache set.
            BreakpointResume = null;
            TraceStop = 1;
            GPr[R15].u32 = sp;
            GPr[SR].u32 = 0xF0u;
            tlb.onChip.Reset();
            ClearICache();
            Position = pc;
        }
    }
}
