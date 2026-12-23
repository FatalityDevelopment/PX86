using PX86;
using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.SMP
{
    public unsafe partial class SMP
    {
        public bool startRec;
        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;
            if (runState == null)
                return HardwareUnavailable;
            if (runState->Stopped || runState->Waiting)
                return 1;

            runState->GlobalIndex = GPr[PC].u16;

            ushort position = (ushort)runState->GlobalIndex;
            if (BreakpointCount != 0) Debugger.Trace.Instruction(1, position);
            long before = runState->Count;
            int fetch;
            if (position >= IPLReset && bus.AudioIPL)
            {
                fetch = RunIPL();
                if (fetch < 0) return fetch;
                bus.AdvanceAudioTimers(runState->Count - before);
                return 0;
            }
            fetch = bus.Read_SMP(this, position, FETCH, 8);
            if (fetch < 0) return fetch;
            byte opcode = GPr[FETCH].u8;

            SPC700.ICacheEntry* cached = decodeCache + runState->GlobalIndex;
            bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode;
            int index;
            int width = SPC700.DecodeTable[opcode].Width;

            instructionBytes[0] = opcode;
            uint raw = opcode;
            for (int i = 1; i < width; i++)
            {
                ushort address = (ushort)(position + i);
                fetch = bus.Read_SMP(this, address, FETCH, 8);
                if (fetch < 0) return fetch;
                byte operand = GPr[FETCH].u8;
                instructionBytes[i] = operand;
                raw |= (uint)operand << (8 * i);
            }

            if (!sameOpcode || cached->Raw32 != raw)
            {
                index = SPC700.Fetch(opcode);
                SPC700.ICacheEntry decoded = default;
                if (index < 0 || SPC700.FetchRegs(instructionBytes, 0, index, &decoded) < 0)
                    return UnknownInstruction;
                *cached = decoded;
            }
            SPC700.ICacheEntry icache = *cached;

            GPr[PC].u16 += (ushort)icache.Width;
            ushort sequentialPC = GPr[PC].u16;
            runState->GlobalIndex = (runState->GlobalIndex + icache.Width) & 0xffff;
            runState->Opcode = opcode;

            branchTaken = false;

            if (sRec != null)
            {
                sRec.Tick(1, position, raw, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, position, raw, null);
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
            int result = ExecTable[icache.Index](this, ref icache);
            if (GPr[PC].u16 != sequentialPC)
                runState->GlobalIndex = GPr[PC].u16;
            if (result < 0)
            {
                GPr[PC].u16 = position;
                runState->GlobalIndex = position;
                return result;
            }

            int clocks = InstructionCycles[opcode] + (branchTaken && ConditionalBranch(opcode) ? 2 : 0);
            if (runState->Count - before < clocks)
                runState->Count = before + clocks;

            bus.AdvanceAudioTimers(runState->Count - before);

            return 0;
        }

        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            // The DSP and timer clocks keep running while an SPC700 SLEEP
            // instruction suspends instruction fetching.
            if (runState->Stopped || runState->Waiting)
            {
                if (cycles > 0)
                {
                    runState->Count += cycles;
                    bus.AdvanceAudioTimers(cycles);
                }

                return cycles;
            }

            long startingCount = runState->Count;

            runState->GlobalIndex = GPr[PC].u16;
            while (runState->Count - startingCount < cycles)
            {
                ushort position = (ushort)runState->GlobalIndex;
                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = BreakpointAt(position);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {position:X4}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    Debugger.Trace.Instruction(1, position);
                }
                long before = runState->Count;
                int fetch;
                if (position >= IPLReset && bus.AudioIPL)
                {
                    fetch = RunIPL();
                    if (fetch < 0) return fetch;
                    bus.AdvanceAudioTimers(runState->Count - before);
                    if (WatchHold) break;
                    continue;
                }
                fetch = bus.Read_SMP(this, position, FETCH, 8);
                if (fetch < 0) return fetch;
                byte opcode = GPr[FETCH].u8;

                SPC700.ICacheEntry* cached = decodeCache + runState->GlobalIndex;
                bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode;
                int index;
                int width;
                if (sameOpcode)
                {
                    width = cached->Width;
                }
                else
                {
                    index = SPC700.Fetch(opcode);
                    if (index < 0)
                        return UnknownInstruction;
                    instructionBytes[0] = opcode;
                    instructionBytes[1] = instructionBytes[2] = 0;
                    SPC700.ICacheEntry probe = default;
                    if (SPC700.FetchRegs(instructionBytes, 0, index, &probe) < 0)
                        return UnknownInstruction;
                    width = probe.Width;
                }

                instructionBytes[0] = opcode;
                uint raw = opcode;
                for (int i = 1; i < width; i++)
                {
                    ushort address = (ushort)(position + i);
                    fetch = bus.Read_SMP(this, address, FETCH, 8);
                    if (fetch < 0) return fetch;
                    byte operand = GPr[FETCH].u8;
                    instructionBytes[i] = operand;
                    raw |= (uint)operand << (8 * i);
                }

                if (!sameOpcode || cached->Raw32 != raw)
                {
                    index = SPC700.Fetch(opcode);
                    SPC700.ICacheEntry decoded = default;
                    if (index < 0 || SPC700.FetchRegs(instructionBytes, 0, index, &decoded) < 0)
                        return UnknownInstruction;
                    *cached = decoded;
                }
                SPC700.ICacheEntry icache = *cached;

                GPr[PC].u16 += (ushort)icache.Width;
                ushort sequentialPC = GPr[PC].u16;
                runState->GlobalIndex = (runState->GlobalIndex + icache.Width) & 0xffff;
                runState->Opcode = opcode;

                branchTaken = false;

                if (sRec != null)
                {
                    sRec.Tick(1, position, raw, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, position, raw, null);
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
                int result = ExecTable[icache.Index](this, ref icache);
                if (GPr[PC].u16 != sequentialPC)
                    runState->GlobalIndex = GPr[PC].u16;
                if (result < 0)
                {
                    GPr[PC].u16 = position;
                    runState->GlobalIndex = position;
                    return result;
                }

                int clocks = InstructionCycles[opcode] + (branchTaken && ConditionalBranch(opcode) ? 2 : 0);
                if (runState->Count - before < clocks)
                    runState->Count = before + clocks;

                bus.AdvanceAudioTimers(runState->Count - before);

                // A memory watch hit: the machine holds right after the instruction.
                if (runState->Stopped || runState->Waiting || WatchHold)
                    break;
            }

            return runState->Count - startingCount;
        }
    }
}
