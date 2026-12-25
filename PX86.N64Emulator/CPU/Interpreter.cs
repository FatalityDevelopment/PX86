namespace PX86.N64Emulator
{
    public sealed unsafe partial class CPU
    {
        public bool startRec = false;

        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1()
        {
            if (runState == null)
                return HardwareUnavailable;

            // A debugger step runs the word a pause stopped at: its resume is spent.
            BreakpointResume = null;
            ulong index = runState->GlobalIndex;
            ulong address = index << 2;
            byte delaySlot = runState->BranchPending;
            ulong branchTarget = runState->BranchIndex;
            runState->ExceptionCoprocessor = 0;

            if ((CPr[Status] & 7) == 1 && (CPr[Status] & CPr[Cause] & 0xff00) != 0)
            {
                ProcessException(0, index, delaySlot);
                return 0;
            }

            // Translate only when entering a different executable page. The TLB
            // invalidates runState->ExecRAM when its guest mapping changes.
            if (runState->ExecRAM == null)
            {
                int translated = tlb.Translate(address, false, out uint physical, out byte* memory, out _);
                if (translated < 0)
                {
                    return translated;
                }
                if (translated > 0)
                {
                    ProcessException(translated, index, delaySlot);
                    return 0;
                }
                if (memory == null)
                {
                    LastError = $"N64 executable memory unavailable at 0x{address:X16}.";
                    return HardwareUnavailable;
                }

                runState->ExecRAM = (uint*)(memory - (physical & 0xfff));
                runState->ExecCache = ICachePage(physical);
                runState->ExecPage = index >> 10;
            }

            uint offset = (uint)index & 1023;
            uint raw32 = runState->ExecRAM[offset];
            ref VR4300.ICacheEntry instruction = ref runState->ExecCache[offset];

            if (instruction.Width != 4 || instruction.Raw32 != raw32)
            {
                // Changed with no one told (the framebuffer shares RDRAM): the blocks compiled from
                // the old word go, which the new decode would hide from the recompiler.
                if (instruction.cacheValid && instruction.Raw32 != raw32)
                {
                    long region = runState->ExecCache + offset - CodeICache;
                    if ((ulong)region < (ulong)CodeICacheEntries)
                        JITx86_VR4300.InvalidateOverlappingBlocksForWrite(CodeICache, CodeICacheEntries, (int)region, 1);
                    instruction.cacheValid = false;
                }
                int opcode = VR4300.Fetch(raw32);
                if (opcode < 0)
                {
                    ProcessException(InstructionModeViolation, index, delaySlot);
                    return 0;
                }

                // FetchRegs writes every decode field; decoding in place keeps the
                // recompiler's half of the entry (its block and owner state).
                fixed (VR4300.ICacheEntry* entry = &instruction)
                    VR4300.FetchRegs(raw32, opcode, entry, (uint)address);
            }

            runState->BranchPending = 0;
            runState->BranchIndex = unchecked(index + 2);
            runState->SkipDelay = 0;
            runState->Redirect = 0;

            int executed = ExecTable[instruction.Index](this, ref instruction);
            GPr[0].u64 = 0;
            if (executed < 0)
            {
                // A memory watch stopped the access: hold before the instruction (a slot at its branch).
                if (executed == BreakPointOperation) Debugger.MemoryWatches.HoldAt(this, index, delaySlot, branchTarget);
                return executed;
            }
            if (executed > 0)
            {
                ProcessException(executed, index, delaySlot);
                return 0;
            }

            // The ordinary path is just the instruction index update. Only
            // redirects and page crossings require selecting another mapping.
            byte flow = runState->Redirect != 0 ? (byte)2 : delaySlot != 0 ? (byte)1 : (byte)0;
            switch (flow)
            {
                case 0:
                    runState->GlobalIndex = unchecked(index + (runState->SkipDelay != 0 ? 2UL : 1UL));
                    if ((runState->GlobalIndex >> 10) != runState->ExecPage)
                        runState->ExecRAM = null;
                    break;

                case 1:
                    runState->GlobalIndex = branchTarget;
                    if ((branchTarget >> 10) != runState->ExecPage)
                        runState->ExecRAM = null;
                    break;

                case 2:
                    runState->ExecRAM = null;
                    break;
            }

            if (++runState->CountPhase == 2)
            {
                runState->CountPhase = 0;
                CPr[Count] = unchecked((uint)(CPr[Count] + 1));
                if (CPr[Count] == CPr[Compare])
                    CPr[Cause] |= 0x8000;
            }
            CPr[Random] = CPr[Random] <= (CPr[Wired] & 31) ? 31 : CPr[Random] - 1;

            return 0;
        }

        public long RunX(long cycles, SessionRecorder sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return HardwareUnavailable;

            long cyclesRan = 0;

            while (cyclesRan < cycles)
            {
                ulong index = runState->GlobalIndex;
                ulong address = index << 2;
                byte delaySlot = runState->BranchPending;
                ulong branchTarget = runState->BranchIndex;
                runState->ExceptionCoprocessor = 0;

                if (sRec != null)
                {
                    sRec.Tick(1);

                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts);

                        if (sRec.LimitReached())
                        {
                            sRec.Reset();
                            startRec = false;
                        }
                    }
                    else
                    {
                        if (sRec.IsRecording)
                        {
                            sRec.Stop(1);
                            sRec.Reset();
                        }
                    }
                }

                if ((CPr[Status] & 7) == 1 && (CPr[Status] & CPr[Cause] & 0xff00) != 0)
                {
                    ProcessException(0, index, delaySlot);
                    cyclesRan++;
                    break;
                }

                // An interrupt comes before the word's breakpoint, as in the recompiler's dispatcher.
                if (BreakpointCount != 0 && BreakpointIndex(address) is var marked and >= 0 && Breakpoints[marked].OpType != 0)
                {
                    int handled = HandleBreakpoint(Breakpoints + marked);
                    if (handled < 0)
                    {
                        if (handled != BreakPointOperation)
                            LastError = $"VR4300 breakpoint operation {Breakpoints[marked].OpType} is unknown.";
                        return handled;
                    }
                }

                // What the bus brings the RCP up to on a hardware access.
                runState->SliceTicks = (ulong)cyclesRan;

                // Translate only when entering a different executable page. The TLB
                // invalidates runState->ExecRAM when its guest mapping changes.
                if (runState->ExecRAM == null)
                {
                    int translated = tlb.Translate(address, false, out uint physical, out byte* memory, out _);
                    if (translated < 0)
                    {
                        return translated;
                    }
                    if (translated > 0)
                    {
                        ProcessException(translated, index, delaySlot);
                        cyclesRan++;
                        break;
                    }
                    if (memory == null)
                    {
                        LastError = $"N64 executable memory unavailable at 0x{address:X16}.";
                        return HardwareUnavailable;
                    }

                    runState->ExecRAM = (uint*)(memory - (physical & 0xfff));
                    runState->ExecCache = ICachePage(physical);
                    runState->ExecPage = index >> 10;
                }

                if (Tracing) Program.instance!.Grpc.Executed(0, address);

                uint offset = (uint)index & 1023;
                uint raw32 = runState->ExecRAM[offset];
                ref VR4300.ICacheEntry instruction = ref runState->ExecCache[offset];

                if (instruction.Width != 4 || instruction.Raw32 != raw32)
                {
                    // Changed with no one told (the framebuffer shares RDRAM): the blocks compiled from
                    // the old word go, which the new decode would hide from the recompiler.
                    if (instruction.cacheValid && instruction.Raw32 != raw32)
                    {
                        long region = runState->ExecCache + offset - CodeICache;
                        if ((ulong)region < (ulong)CodeICacheEntries)
                            JITx86_VR4300.InvalidateOverlappingBlocksForWrite(CodeICache, CodeICacheEntries, (int)region, 1);
                        instruction.cacheValid = false;
                    }
                    int opcode = VR4300.Fetch(raw32);
                    if (opcode < 0)
                    {
                        ProcessException(InstructionModeViolation, index, delaySlot);
                        cyclesRan++;
                        break;
                    }

                    // FetchRegs writes every decode field; decoding in place keeps the
                    // recompiler's half of the entry (its block and owner state).
                    fixed (VR4300.ICacheEntry* entry = &instruction)
                        VR4300.FetchRegs(raw32, opcode, entry, (uint)address);
                }

                runState->BranchPending = 0;
                runState->BranchIndex = unchecked(index + 2);
                runState->SkipDelay = 0;
                runState->Redirect = 0;

                int executed = ExecTable[instruction.Index](this, ref instruction);
                GPr[0].u64 = 0;
                if (executed < 0)
                {
                    if (executed == BreakPointOperation) Debugger.MemoryWatches.HoldAt(this, index, delaySlot, branchTarget);
                    return executed;
                }
                if (executed > 0)
                {
                    ProcessException(executed, index, delaySlot);
                    cyclesRan++;
                    break;
                }

                // The ordinary path is just the instruction index update. Only
                // redirects and page crossings require selecting another mapping.
                byte flow = runState->Redirect != 0 ? (byte)2 : delaySlot != 0 ? (byte)1 : (byte)0;
                switch (flow)
                {
                    case 0:
                        runState->GlobalIndex = unchecked(index + (runState->SkipDelay != 0 ? 2UL : 1UL));
                        if ((runState->GlobalIndex >> 10) != runState->ExecPage)
                            runState->ExecRAM = null;
                        break;

                    case 1:
                        runState->GlobalIndex = branchTarget;
                        if ((branchTarget >> 10) != runState->ExecPage)
                            runState->ExecRAM = null;
                        break;

                    case 2:
                        runState->ExecRAM = null;
                        break;
                }

                cyclesRan++;
                if (++runState->CountPhase == 2)
                {
                    runState->CountPhase = 0;
                    CPr[Count] = unchecked((uint)(CPr[Count] + 1));
                    if (CPr[Count] == CPr[Compare])
                        CPr[Cause] |= 0x8000;
                }
                CPr[Random] = CPr[Random] <= (CPr[Wired] & 31) ? 31 : CPr[Random] - 1;
            }

            return cyclesRan;
        }
    }
}
