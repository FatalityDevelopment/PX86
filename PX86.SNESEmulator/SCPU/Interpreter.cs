using PX86;

namespace PX86.SNESEmulator.SCPU
{
    public unsafe partial class SCPU
    {
        public bool startRec;
        private const uint NoCache = uint.MaxValue;

        private static uint WRAMIndex(byte bank, ushort address)
        {
            if (bank == 0x7e || bank == 0x7f)
                return ((uint)(bank - 0x7e) << 16) | address;
            if ((bank & 0x40) == 0 && address < 0x2000)
                return address;
            return NoCache;
        }

        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;
            if (runState == null)
                return HardwareUnavailable;

            if (runState->Stopped)
                return 1;

            if (runState->Waiting && !runState->IRQ && !runState->NMI)
                return 1;

            runState->Waiting = false;

            uint address;
            int status;
            int index;
            int width;
            int interruptResult;
            int operandIndex;
            byte opcode;
            W65C816.ICacheEntry icache;

            runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);

            if (runState->NMI)
            {
                runState->NMI = false;
                interruptResult = ServiceInterrupt(true);
                if (interruptResult < 0)
                    return interruptResult;
                runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
            }
            else if (runState->IRQ && (*P & FLAG_I) == 0)
            {
                interruptResult = ServiceInterrupt(false);
                if (interruptResult < 0)
                    return interruptResult;
                runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
            }

            address = ((uint)*PBR << 16) | GPr[PC].u16;
            if (BreakpointCount != 0) Debugger.Trace.Instruction(0, address);
            status = bus.Read_SCPU(this, address, FETCH, 8);
            if (status != 0)
                return status;

            opcode = GPr[FETCH].u8;
            W65C816.ICacheEntry uncached = default;
            W65C816.ICacheEntry* cached = runState->GlobalIndex < Memory.RAM.SIZE_WRAM
                ? decodeCache + runState->GlobalIndex : &uncached;
            bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode;
            width = W65C816.DecodeTable[opcode].Width;

            // Immediate operand width depends on current M/X flags, even if
            // the same opcode was decoded previously with different flags.
            switch (opcode)
            {
                case 0x09: case 0x29: case 0x49: case 0x69:
                case 0x89: case 0xA9: case 0xC9: case 0xE9:
                    width = (*P & FLAG_M) != 0 ? 2 : 3;
                    break;
                case 0xA0: case 0xA2: case 0xC0: case 0xE0:
                    width = (*P & FLAG_X) != 0 ? 2 : 3;
                    break;
            }

            uint raw = opcode;
            instructionBytes[0] = opcode;
            instructionBytes[1] = instructionBytes[2] = instructionBytes[3] = 0;
            for (operandIndex = 1; operandIndex < width && opcode != 0x42; operandIndex++)
            {
                address = ((uint)*PBR << 16) | (ushort)(GPr[PC].u16 + operandIndex);
                status = bus.Read_SCPU(this, address, FETCH, 8);
                if (status != 0)
                    return status;
                byte operand = GPr[FETCH].u8;
                instructionBytes[operandIndex] = operand;
                raw |= (uint)operand << (operandIndex * 8);
            }

            if (!sameOpcode || cached->Width != width || cached->Raw32 != raw)
            {
                index = W65C816.Fetch(opcode);
                if (index < 0 || W65C816.FetchRegs(instructionBytes, 0, index, &icache) < 0)
                    return UnknownInstruction;
                if (width != icache.Width)
                {
                    icache.Width = (byte)width;
                    icache.Reg0 = (uint)(instructionBytes[1] | (instructionBytes[2] << 8));
                }
                // WDM's operand is not read by the existing interpreter.
                icache.Raw32 = raw;
                *cached = icache;
            }
            icache = *cached;

            runState->Opcode = opcode;
            ushort oldPC = GPr[PC].u16;
            uint oldIndex = runState->GlobalIndex;
            GPr[PC].u16 += (ushort)width;
            ushort sequentialPC = GPr[PC].u16;
            byte sequentialBank = *PBR;
            if (oldIndex != NoCache)
            {
                runState->GlobalIndex = oldIndex + (uint)width;
                // Bank/low-WRAM mirror boundaries change the physical RAM index.
                if (sequentialPC < oldPC || (oldPC < 0x2000 && sequentialPC >= 0x2000))
                    runState->GlobalIndex = WRAMIndex(*PBR, sequentialPC);
            }
            int internalCycles = InternalCycles(opcode) + (opcode == 0x42 ? 1 : 0);

            // ExecTable is fully initialized. No delegate construction or null test
            // belongs in the execution loop.

            if (sRec != null)
            {
                sRec.Tick(1, ((uint)*PBR << 16) | oldPC, raw, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, ((uint)*PBR << 16) | oldPC, raw, null);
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
            status = ExecTable[icache.Index](this, ref icache);
            if (GPr[PC].u16 != sequentialPC || *PBR != sequentialBank)
                runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
            // Native 65816 stack operations can cross page one during
            // execution, but restore S.high on completion in emulation mode.
            if (runState->Emulation && opcode is 0x0B or 0x2B or 0x22 or 0x6B or 0xAB or 0xD4 or 0x62 or 0xF4 or 0xFC)
                GPr[S].u8H = 1;
            if (status != 0)
            {
                GPr[PC].u16 = (ushort)(GPr[PC].u16 - width);
                runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
                return status;
            }

            runState->Count += internalCycles * 6;

            if (runState->Stopped || runState->Waiting)
                return 0;

            return 0;
        }

        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState->Stopped)
                return 0;

            if (runState->Waiting && !runState->IRQ && !runState->NMI)
                return 0;

            runState->Waiting = false;

            long startingCount = runState->Count;
            uint address;
            int status;
            int index;
            int width;
            int interruptResult;
            int operandIndex;
            byte opcode;
            W65C816.ICacheEntry icache;

            runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
            while (runState->Count - startingCount < cycles)
            {
                if (runState->NMI)
                {
                    runState->NMI = false;
                    interruptResult = ServiceInterrupt(true);
                    if (interruptResult < 0)
                        return interruptResult;
                    runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
                    if (WatchHold)
                        return runState->Count - startingCount;
                }
                else if (runState->IRQ && (*P & FLAG_I) == 0)
                {
                    interruptResult = ServiceInterrupt(false);
                    if (interruptResult < 0)
                        return interruptResult;
                    runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
                    if (WatchHold)
                        return runState->Count - startingCount;
                }

                address = ((uint)*PBR << 16) | GPr[PC].u16;
                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = BreakpointAt(address);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X6}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    Debugger.Trace.Instruction(0, address);
                }
                status = bus.Read_SCPU(this, address, FETCH, 8);
                if (status != 0)
                    return status;

                opcode = GPr[FETCH].u8;
                W65C816.ICacheEntry uncached = default;
                W65C816.ICacheEntry* cached = runState->GlobalIndex < Memory.RAM.SIZE_WRAM
                    ? decodeCache + runState->GlobalIndex : &uncached;
                bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode;
                if (sameOpcode)
                {
                    width = cached->Width;
                }
                else
                {
                    index = W65C816.Fetch(opcode);
                    if (index < 0)
                        return UnknownInstruction;
                    instructionBytes[0] = opcode;
                    instructionBytes[1] = instructionBytes[2] = instructionBytes[3] = 0;
                    icache = default;
                    if (W65C816.FetchRegs(instructionBytes, 0, index, &icache) < 0)
                        return UnknownInstruction;
                    width = icache.Width;
                }

                // Immediate operand width depends on current M/X flags, even if
                // the same opcode was decoded previously with different flags.
                switch (opcode)
                {
                    case 0x09: case 0x29: case 0x49: case 0x69:
                    case 0x89: case 0xA9: case 0xC9: case 0xE9:
                        width = (*P & FLAG_M) != 0 ? 2 : 3;
                        break;
                    case 0xA0: case 0xA2: case 0xC0: case 0xE0:
                        width = (*P & FLAG_X) != 0 ? 2 : 3;
                        break;
                }

                uint raw = opcode;
                instructionBytes[0] = opcode;
                instructionBytes[1] = instructionBytes[2] = instructionBytes[3] = 0;
                for (operandIndex = 1; operandIndex < width && opcode != 0x42; operandIndex++)
                {
                    address = ((uint)*PBR << 16) | (ushort)(GPr[PC].u16 + operandIndex);
                    status = bus.Read_SCPU(this, address, FETCH, 8);
                    if (status != 0)
                        return status;
                    byte operand = GPr[FETCH].u8;
                    instructionBytes[operandIndex] = operand;
                    raw |= (uint)operand << (operandIndex * 8);
                }

                if (!sameOpcode || cached->Width != width || cached->Raw32 != raw)
                {
                    index = W65C816.Fetch(opcode);
                    if (index < 0 || W65C816.FetchRegs(instructionBytes, 0, index, &icache) < 0)
                        return UnknownInstruction;
                    if (width != icache.Width)
                    {
                        icache.Width = (byte)width;
                        icache.Reg0 = (uint)(instructionBytes[1] | (instructionBytes[2] << 8));
                    }
                    // WDM's operand is not read by the existing interpreter.
                    icache.Raw32 = raw;
                    *cached = icache;
                }
                icache = *cached;

                runState->Opcode = opcode;
                ushort oldPC = GPr[PC].u16;
                uint oldIndex = runState->GlobalIndex;
                GPr[PC].u16 += (ushort)width;
                ushort sequentialPC = GPr[PC].u16;
                byte sequentialBank = *PBR;
                if (oldIndex != NoCache)
                {
                    runState->GlobalIndex = oldIndex + (uint)width;
                    // Bank/low-WRAM mirror boundaries change the physical RAM index.
                    if (sequentialPC < oldPC || (oldPC < 0x2000 && sequentialPC >= 0x2000))
                        runState->GlobalIndex = WRAMIndex(*PBR, sequentialPC);
                }
                int internalCycles = InternalCycles(opcode) + (opcode == 0x42 ? 1 : 0);

                // ExecTable is fully initialized. No delegate construction or null test
                // belongs in the execution loop.

                if (sRec != null)
                {
                    sRec.Tick(1, ((uint)*PBR << 16) | oldPC, raw, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, ((uint)*PBR << 16) | oldPC, raw, null);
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
                status = ExecTable[icache.Index](this, ref icache);
                if (GPr[PC].u16 != sequentialPC || *PBR != sequentialBank)
                    runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
                // Native 65816 stack operations can cross page one during
                // execution, but restore S.high on completion in emulation mode.
                if (runState->Emulation && opcode is 0x0B or 0x2B or 0x22 or 0x6B or 0xAB or 0xD4 or 0x62 or 0xF4 or 0xFC)
                    GPr[S].u8H = 1;
                if (status != 0)
                {
                    GPr[PC].u16 = (ushort)(GPr[PC].u16 - width);
                    runState->GlobalIndex = WRAMIndex(*PBR, GPr[PC].u16);
                    return status;
                }

                runState->Count += internalCycles * 6;

                // A memory watch hit: the machine holds right after the instruction.
                if (runState->Stopped || runState->Waiting || WatchHold)
                    return runState->Count - startingCount;
            }

            return runState->Count - startingCount;
        }

        private int InternalCycles(byte opcode)
        {
            bool branch = opcode switch
            {
                0x10 => (*P & FLAG_N) == 0, 0x30 => (*P & FLAG_N) != 0,
                0x50 => (*P & FLAG_V) == 0, 0x70 => (*P & FLAG_V) != 0,
                0x90 => (*P & FLAG_C) == 0, 0xB0 => (*P & FLAG_C) != 0,
                0xD0 => (*P & FLAG_Z) == 0, 0xF0 => (*P & FLAG_Z) != 0,
                0x80 => true, _ => false
            };
            if (OpcodeAddressModes[opcode] == MODE_REL)
                return branch ? 1 + (runState->Emulation &&
                    (GPr[PC].u16 & 0xFF00) != ((ushort)(GPr[PC].u16 + (sbyte)instructionBytes[1]) & 0xFF00) ? 1 : 0) : 0;
            return opcode switch
            {
                0x00 or 0x02 or 0x42 => 0,
                0x20 or 0x22 or 0x7C or 0xFC or 0x62 or 0x82 or 0xC2 or 0xE2 => 1,
                0x28 or 0x2B or 0x40 or 0x68 or 0x6B or 0x7A or 0xAB or 0xFA => 2,
                0x60 => 3,
                0x44 or 0x54 or 0xCB or 0xDB or 0xEB => 2,
                0xD4 => GPr[D].u8 != 0 ? 1 : 0,
                0x04 or 0x06 or 0x0C or 0x0E or 0x14 or 0x16 or 0x1C or 0x1E
                    or 0x26 or 0x2E or 0x36 or 0x3E or 0x46 or 0x4E or 0x56 or 0x5E
                    or 0x66 or 0x6E or 0x76 or 0x7E or 0xC6 or 0xCE or 0xD6 or 0xDE
                    or 0xE6 or 0xEE or 0xF6 or 0xFE => 1,
                _ => OpcodeAddressModes[opcode] is MODE_IMP or MODE_ACC ? 1 : 0
            };
        }
    }
}
