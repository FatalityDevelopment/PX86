namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        public bool startRec;
        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return HardwareUnavailable;

            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;
            uint initialAddress = runState->Address;
            uint previousStopAddress = activeRunStopAddress;
            activeRunStopAddress = uint.MaxValue;
            runState->GlobalIndex = RAMIndex(initialAddress);
            // Entry from a nested BIOS callback, or a resumed save state inside its IRQ trampoline.
            // Ordinary branches into BIOS are dispatched by the instructions that write PC.
            if (!UseBIOS && initialAddress < 0x4000)
            {
                if (!noBios.TryExecuteRedirect(initialAddress, out int redirectResult))
                {
                    LastError = $"GBA BIOS HLE: unmapped firmware entry 0x{initialAddress:X8}.";
                    activeRunStopAddress = previousStopAddress;
                    return HardwareUnavailable;
                }
                if (redirectResult < 0)
                {
                    activeRunStopAddress = previousStopAddress;
                    return redirectResult;
                }
                runState->GlobalIndex = RAMIndex(runState->Address);
                bus.Advance(this);
                activeRunStopAddress = previousStopAddress;
                return 0;
            }
            ARM7TDMI.ICacheEntry uncached = default;

            if (runState->Stopped) bus.controllers.CheckIRQ();
            if (bus.cpuio.Pending != 0)
            {
                runState->Halted = false;
                if ((bus.cpuio.Pending & 0x3080) != 0)
                    runState->Stopped = false;
            }

            if (runState->Stopped)
            {
                activeRunStopAddress = previousStopAddress;
                return 1;
            }

            if (!UseBIOS && runState->Address == noBios.WaitAddress && !noBios.WaitCompleted())
            {
                if (bus.cpuio.IRQ && (*CPSR & I) == 0)
                {
                    int irq = noBios.EnterIRQ();
                    if (irq < 0)
                    {
                        activeRunStopAddress = previousStopAddress;
                        return irq;
                    }
                }
                else
                {
                    runState->Count++;
                    bus.Advance(this);
                }
                uint resumed = runState->Address;
                runState->GlobalIndex = RAMIndex(resumed);
                activeRunStopAddress = previousStopAddress;
                return 0;
            }

            if (runState->Halted)
            {
                runState->Count++;
                bus.Advance(this);
                activeRunStopAddress = previousStopAddress;
                return 1;
            }

            if (bus.cpuio.IRQ && (*CPSR & I) == 0)
            {
                if (UseBIOS)
                {
                    uint oldStatus = *CPSR;
                    SetStatus((oldStatus & ~(31u | T)) | 0x12u | I);
                    *SPSR = oldStatus;
                    GPr[LR].u32 = runState->Address + 4;
                    runState->Address = 0x18;
                    runState->Sequential = false;
                    runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
                    runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
                }
                else
                {
                    int irq = noBios.EnterIRQ();
                    if (irq < 0)
                    {
                        activeRunStopAddress = previousStopAddress;
                        return irq;
                    }
                }

                uint exceptionAddress = runState->Address;
                runState->GlobalIndex = RAMIndex(exceptionAddress);
            }

            if (BreakpointCount != 0) Debugger.Trace.Instruction(0, runState->Address);
            bool thumb = (*CPSR & T) != 0;
            uint address = runState->Address;
            uint currentIndex = runState->GlobalIndex;
            bus.Read_CPU(this, address, TMP, thumb ? 16 : 32, runState->Sequential, true);
            uint word = GPr[TMP].u32;

            runState->Opcode = word;
            GPr[PC].u32 = address + (thumb ? 4u : 8u);
            uint nextAddress = address + (thumb ? 2u : 4u);
            runState->Address = nextAddress;
            // Sequential execution advances the physical index without a page-table lookup.
            // Work-RAM mirrors wrap at 256/32 KiB; resynchronize on their boundaries.
            if (currentIndex != NoCache)
            {
                runState->GlobalIndex = currentIndex + (thumb ? 2u : 4u);
                if ((nextAddress & 0x7fff) < (address & 0x7fff) || (nextAddress >> 24) != (address >> 24))
                    runState->GlobalIndex = RAMIndex(nextAddress);
            }
            else if ((nextAddress >> 24) != (address >> 24))
                runState->GlobalIndex = RAMIndex(nextAddress);
            runState->Sequential = true;
            if (sRec != null)
            {
                sRec.Tick(1, address, word, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, address, word, null);
                    if (sRec.LimitReached())
                    {
                        sRec.Reset();
                        startRec = false;
                    }
                }
                else if (sRec.IsRecording)
                {
                    sRec.Stop(1);
                    sRec.Reset();
                }
            }


            if (!thumb)
            {
                uint status = *CPSR;
                bool execute = (int)(word >> 28) switch
                {
                    0 => (status & Z) != 0,
                    1 => (status & Z) == 0,
                    2 => (status & C) != 0,
                    3 => (status & C) == 0,
                    4 => (status & N) != 0,
                    5 => (status & N) == 0,
                    6 => (status & V) != 0,
                    7 => (status & V) == 0,
                    8 => (status & C) != 0 && (status & Z) == 0,
                    9 => (status & C) == 0 || (status & Z) != 0,
                    10 => ((status & N) != 0) == ((status & V) != 0),
                    11 => ((status & N) != 0) != ((status & V) != 0),
                    12 => (status & Z) == 0 && (((status & N) != 0) == ((status & V) != 0)),
                    13 => (status & Z) != 0 || (((status & N) != 0) != ((status & V) != 0)),
                    14 => true,
                    _ => false
                };
                if (!execute)
                {
                    bus.Advance(this);
                    activeRunStopAddress = previousStopAddress;
                    return 0;
                }
            }

            ARM7TDMI.ICacheEntry* cached;
            if (currentIndex < CacheEntries)
                cached = decodeCache + currentIndex;
            else
            {
                uncached.Width = 0;
                cached = &uncached;
            }
            if (cached->Width != (thumb ? 2 : 4) || cached->Raw32 != (thumb ? (word & 0xffffu) : word) || cached->Mode != (thumb ? 1 : 0))
            {
                int index = thumb ? ARM7TDMI.FetchThumb((ushort)word) : ARM7TDMI.FetchARM(word);
                if (index < 0)
                {
                    uint oldStatus = *CPSR;
                    SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
                    *SPSR = oldStatus;
                    GPr[LR].u32 = runState->Address;
                    runState->Address = 0x04;
                    runState->GlobalIndex = NoCache;
                    runState->Sequential = false;
                    runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
                    runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
                    bus.Advance(this);
                    activeRunStopAddress = previousStopAddress;
                    return 0;
                }

                if (thumb)
                    ARM7TDMI.FetchRegsThumb((ushort)word, index, cached);
                else
                    ARM7TDMI.FetchRegsARM(word, index, cached);
                DecodeMisses++;
            }


            int result = ExecTable[cached->Index](this, ref *cached);
            if (result < 0)
            {
                activeRunStopAddress = previousStopAddress;
                return result;
            }

            bus.Advance(this);

            activeRunStopAddress = previousStopAddress;
            return 0;
        }

        public long RunX(long cycles, uint stopAddress = uint.MaxValue, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return HardwareUnavailable;

            long start = runState->Count;
            uint initialAddress = runState->Address;
            if (initialAddress == stopAddress)
                return 0;

            uint previousStopAddress = activeRunStopAddress;
            activeRunStopAddress = stopAddress;
            runState->GlobalIndex = RAMIndex(initialAddress);
            // Entry from a nested BIOS callback, or a resumed save state inside its IRQ trampoline.
            // Ordinary branches into BIOS are dispatched by the instructions that write PC.
            if (!UseBIOS && initialAddress < 0x4000)
            {
                if (initialAddress != stopAddress)
                {
                    if (!noBios.TryExecuteRedirect(initialAddress, out int redirectResult))
                    {
                        LastError = $"GBA BIOS HLE: unmapped firmware entry 0x{initialAddress:X8}.";
                        activeRunStopAddress = previousStopAddress;
                        return HardwareUnavailable;
                    }
                    if (redirectResult < 0)
                    {
                        activeRunStopAddress = previousStopAddress;
                        return redirectResult;
                    }
                }
                runState->GlobalIndex = RAMIndex(runState->Address);
                bus.Advance(this);
            }
            ARM7TDMI.ICacheEntry uncached = default;
            while (runState->Count - start < cycles)
            {
                if (runState->Stopped) bus.controllers.CheckIRQ();
                if (bus.cpuio.Pending != 0)
                {
                    runState->Halted = false;
                    if ((bus.cpuio.Pending & 0x3080) != 0)
                        runState->Stopped = false;
                }

                if (runState->Stopped)
                {
                    activeRunStopAddress = previousStopAddress;
                    return runState->Count - start;
                }

                if (!UseBIOS && runState->Address == noBios.WaitAddress && !noBios.WaitCompleted())
                {
                    if (bus.cpuio.IRQ && (*CPSR & I) == 0)
                    {
                        int irq = noBios.EnterIRQ();
                        if (irq < 0)
                        {
                            activeRunStopAddress = previousStopAddress;
                            return irq;
                        }
                        if (WatchHold && stopAddress == uint.MaxValue)
                        {
                            activeRunStopAddress = previousStopAddress;
                            return BreakPointOperation;
                        }
                    }
                    else
                    {
                        runState->Count++;
                        bus.Advance(this);
                    }
                    uint resumed = runState->Address;
                    runState->GlobalIndex = RAMIndex(resumed);
                    continue;
                }

                if (runState->Halted)
                {
                    runState->Count++;
                    bus.Advance(this);
                    continue;
                }

                if (bus.cpuio.IRQ && (*CPSR & I) == 0)
                {
                    if (UseBIOS)
                    {
                        uint oldStatus = *CPSR;
                        SetStatus((oldStatus & ~(31u | T)) | 0x12u | I);
                        *SPSR = oldStatus;
                        GPr[LR].u32 = runState->Address + 4;
                        runState->Address = 0x18;
                        runState->Sequential = false;
                        runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
                        runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
                    }
                    else
                    {
                        int irq = noBios.EnterIRQ();
                        if (irq < 0)
                        {
                            activeRunStopAddress = previousStopAddress;
                            return irq;
                        }
                        if (WatchHold && stopAddress == uint.MaxValue)
                        {
                            activeRunStopAddress = previousStopAddress;
                            return BreakPointOperation;
                        }
                    }

                    uint exceptionAddress = runState->Address;
                    runState->GlobalIndex = RAMIndex(exceptionAddress);
                }

                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = BreakpointAt(runState->Address);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {runState->Address:X8}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0)
                        {
                            activeRunStopAddress = previousStopAddress;
                            return brt;
                        }
                    }
                    Debugger.Trace.Instruction(0, runState->Address);
                }

                bool thumb = (*CPSR & T) != 0;
                uint address = runState->Address;
                uint currentIndex = runState->GlobalIndex;
                bus.Read_CPU(this, address, TMP, thumb ? 16 : 32, runState->Sequential, true);
                uint word = GPr[TMP].u32;

                runState->Opcode = word;
                GPr[PC].u32 = address + (thumb ? 4u : 8u);
                uint nextAddress = address + (thumb ? 2u : 4u);
                runState->Address = nextAddress;
                // Sequential execution advances the physical index without a page-table lookup.
                // Work-RAM mirrors wrap at 256/32 KiB; resynchronize on their boundaries.
                if (currentIndex != NoCache)
                {
                    runState->GlobalIndex = currentIndex + (thumb ? 2u : 4u);
                    if ((nextAddress & 0x7fff) < (address & 0x7fff) || (nextAddress >> 24) != (address >> 24))
                        runState->GlobalIndex = RAMIndex(nextAddress);
                }
                else if ((nextAddress >> 24) != (address >> 24))
                    runState->GlobalIndex = RAMIndex(nextAddress);
                runState->Sequential = true;
                if (sRec != null)
                {
                    sRec.Tick(1, address, word, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, address, word, null);
                        if (sRec.LimitReached())
                        {
                            sRec.Reset();
                            startRec = false;
                        }
                    }
                    else if (sRec.IsRecording)
                    {
                        sRec.Stop(1);
                        sRec.Reset();
                    }
                }


                if (!thumb)
                {
                    uint status = *CPSR;
                    bool execute = (int)(word >> 28) switch
                    {
                        0 => (status & Z) != 0,
                        1 => (status & Z) == 0,
                        2 => (status & C) != 0,
                        3 => (status & C) == 0,
                        4 => (status & N) != 0,
                        5 => (status & N) == 0,
                        6 => (status & V) != 0,
                        7 => (status & V) == 0,
                        8 => (status & C) != 0 && (status & Z) == 0,
                        9 => (status & C) == 0 || (status & Z) != 0,
                        10 => ((status & N) != 0) == ((status & V) != 0),
                        11 => ((status & N) != 0) != ((status & V) != 0),
                        12 => (status & Z) == 0 && (((status & N) != 0) == ((status & V) != 0)),
                        13 => (status & Z) != 0 || (((status & N) != 0) != ((status & V) != 0)),
                        14 => true,
                        _ => false
                    };
                    if (!execute)
                    {
                        bus.Advance(this);
                        continue;
                    }
                }

                ARM7TDMI.ICacheEntry* cached;
                if (currentIndex < CacheEntries)
                    cached = decodeCache + currentIndex;
                else
                {
                    uncached.Width = 0;
                    cached = &uncached;
                }
                if (cached->Width != (thumb ? 2 : 4) || cached->Raw32 != (thumb ? (word & 0xffffu) : word) || cached->Mode != (thumb ? 1 : 0))
                {
                    int index = thumb ? ARM7TDMI.FetchThumb((ushort)word) : ARM7TDMI.FetchARM(word);
                    if (index < 0)
                    {
                        uint oldStatus = *CPSR;
                        SetStatus((oldStatus & ~(31u | T)) | 0x1Bu | I);
                        *SPSR = oldStatus;
                        GPr[LR].u32 = runState->Address;
                        runState->Address = 0x04;
                        runState->GlobalIndex = NoCache;
                        runState->Sequential = false;
                        runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
                        runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
                        bus.Advance(this);
                        continue;
                    }

                    if (thumb)
                        ARM7TDMI.FetchRegsThumb((ushort)word, index, cached);
                    else
                        ARM7TDMI.FetchRegsARM(word, index, cached);
                    DecodeMisses++;
                }


                int result = ExecTable[cached->Index](this, ref *cached);
                if (result < 0)
                {
                    activeRunStopAddress = previousStopAddress;
                    return result;
                }
                // A memory watch hit: the machine holds right after the instruction (outer run only:
                // a firmware callback's run finishes inside its SWI first).
                if (WatchHold && stopAddress == uint.MaxValue)
                {
                    bus.Advance(this);
                    activeRunStopAddress = previousStopAddress;
                    return BreakPointOperation;
                }

                if (stopAddress != uint.MaxValue && runState->Address == stopAddress)
                {
                    bus.Advance(this);
                    activeRunStopAddress = previousStopAddress;
                    return runState->Count - start;
                }

                bus.Advance(this);
            }

            activeRunStopAddress = previousStopAddress;
            return runState->Count - start;
        }
    }
}
