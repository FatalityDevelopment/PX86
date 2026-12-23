using PX86;

namespace PX86.NESEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        public bool startRec;
        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return -2;

            runState->GlobalIndex = runState->Address;
            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;

            if (Jammed)
                return -2;

            bool nmi = bus.ppu.NMI;
            if (nmi)
                bus.ppu.NMI = false;
            int interruptMask = irqMaskAtPoll < 0 ? P & Interrupt : irqMaskAtPoll;
            irqMaskAtPoll = -1;
            if (nmi || (interruptMask == 0 && (bus.apu.IRQ || bus.cartridge.IRQ)))
            {
                // IRQ and NMI share stack behavior but have distinct hardware vectors.
                int vector = nmi ? 0xFFFA : 0xFFFE;
                bus.Advance(4);
                bus.Write_CPU(0x100 | SP, (byte)(runState->Address >> 8));
                SP--;
                bus.Write_CPU(0x100 | SP, (byte)runState->Address);
                SP--;
                bus.Write_CPU(0x100 | SP, (byte)((P | Unused) & ~Break));
                SP--;
                P = (byte)((P | Interrupt | Unused) & ~Break);
                runState->Address = (ushort)(bus.Read(vector) | bus.Read(vector + 1) << 8);
                runState->GlobalIndex = runState->Address;
            }

            if (BreakpointCount != 0) Debugger.Trace.Instruction(0, runState->Address);
            long beginning = bus.Cycles;
            long dmaBeginning = bus.DMAStallCycles;
            uint instructionIndex = runState->GlobalIndex;
            byte opcode = bus.Fetch_CPU(runState->Address++);
            int width = instructionWidths[opcode];
            if (width == 0)
            {
                Jammed = true;
                return -2;
            }

            uint raw = opcode;
            if (width > 1)
                raw |= (uint)bus.Fetch_CPU(runState->Address++) << 8;
            if (width > 2)
                raw |= (uint)bus.Fetch_CPU(runState->Address++) << 16;

            uint ramIndex = instructionIndex < 0x2000 ? instructionIndex & 0x7ffu
                : instructionIndex >= 0x6000 && instructionIndex < 0x8000 ? 0x800u + instructionIndex - 0x6000u
                : uint.MaxValue;
            M6502.ICacheEntry uncached = default;
            M6502.ICacheEntry* instruction = ramIndex < 0x2800 ? decodeCache + ramIndex : &uncached;
            if (instruction->Width != width || instruction->Raw32 != raw)
            {
                instructionBytes[0] = opcode;
                instructionBytes[1] = (byte)(raw >> 8);
                instructionBytes[2] = (byte)(raw >> 16);
                int index = M6502.Fetch(opcode);
                M6502.ICacheEntry decoded = default;
                if (index < 0 || M6502.FetchRegs(instructionBytes, 0, index, &decoded) < 0)
                {
                    Jammed = true;
                    return -2;
                }
                *instruction = decoded;
            }

            currentMode = Modes[opcode];
            immediateMode = currentMode == 1;
            accumulatorMode = currentMode == 12;
            immediateValue = (byte)instruction->Reg0;
            pageCrossed = false;
            extraCycles = 0;

            ushort sequentialPC = runState->Address;
            runState->GlobalIndex = (instructionIndex + (uint)width) & 0xffff;

            if (sRec != null)
            {
                sRec.Tick(1, instructionIndex, raw, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, instructionIndex, raw, null);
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
            int result = ExecTable[instruction->Index](this, ref *instruction);
            if (runState->Address != sequentialPC)
                runState->GlobalIndex = runState->Address;
            if (result < 0)
                return result;

            int expected = BaseCycles[opcode] + extraCycles + (pageCrossed ? 1 : 0);
            int remaining = expected - (int)(bus.Cycles - beginning - (bus.DMAStallCycles - dmaBeginning));
            if (remaining > 0)
                bus.Advance(remaining);

            return 0;
        }

        public int RunX(int maxInstructions, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            runState->GlobalIndex = runState->Address;
            for (int i = 0; i < maxInstructions; i++)
            {
                if (Jammed)
                    return -2;

                bool nmi = bus.ppu.NMI;
                if (nmi)
                    bus.ppu.NMI = false;
                int interruptMask = irqMaskAtPoll < 0 ? P & Interrupt : irqMaskAtPoll;
                irqMaskAtPoll = -1;
                if (nmi || (interruptMask == 0 && (bus.apu.IRQ || bus.cartridge.IRQ)))
                {
                    // IRQ and NMI share stack behavior but have distinct hardware vectors.
                    int vector = nmi ? 0xFFFA : 0xFFFE;
                    bus.Advance(4);
                    bus.Write_CPU(0x100 | SP, (byte)(runState->Address >> 8));
                    SP--;
                    bus.Write_CPU(0x100 | SP, (byte)runState->Address);
                    SP--;
                    bus.Write_CPU(0x100 | SP, (byte)((P | Unused) & ~Break));
                    SP--;
                    P = (byte)((P | Interrupt | Unused) & ~Break);
                    runState->Address = (ushort)(bus.Read(vector) | bus.Read(vector + 1) << 8);
                    runState->GlobalIndex = runState->Address;
                    if (Debugger.MemoryWatches.TakeCpuStop()) return BreakPointOperation;
                }

                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = BreakpointAt(runState->Address);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {runState->Address:X4}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    Debugger.Trace.Instruction(0, runState->Address);
                }

                long beginning = bus.Cycles;
                long dmaBeginning = bus.DMAStallCycles;
                uint instructionIndex = runState->GlobalIndex;
                byte opcode = bus.Fetch_CPU(runState->Address++);
                int width = instructionWidths[opcode];
                if (width == 0)
                {
                    Jammed = true;
                    return -2;
                }

                uint raw = opcode;
                if (width > 1)
                    raw |= (uint)bus.Fetch_CPU(runState->Address++) << 8;
                if (width > 2)
                    raw |= (uint)bus.Fetch_CPU(runState->Address++) << 16;

                uint ramIndex = instructionIndex < 0x2000 ? instructionIndex & 0x7ffu
                    : instructionIndex >= 0x6000 && instructionIndex < 0x8000 ? 0x800u + instructionIndex - 0x6000u
                    : uint.MaxValue;
                M6502.ICacheEntry uncached = default;
                M6502.ICacheEntry* instruction = ramIndex < 0x2800 ? decodeCache + ramIndex : &uncached;
                if (instruction->Width != width || instruction->Raw32 != raw)
                {
                    instructionBytes[0] = opcode;
                    instructionBytes[1] = (byte)(raw >> 8);
                    instructionBytes[2] = (byte)(raw >> 16);
                    int index = M6502.Fetch(opcode);
                    M6502.ICacheEntry decoded = default;
                    if (index < 0 || M6502.FetchRegs(instructionBytes, 0, index, &decoded) < 0)
                    {
                        Jammed = true;
                        return -2;
                    }
                    *instruction = decoded;
                }

                currentMode = Modes[opcode];
                immediateMode = currentMode == 1;
                accumulatorMode = currentMode == 12;
                immediateValue = (byte)instruction->Reg0;
                pageCrossed = false;
                extraCycles = 0;

                ushort sequentialPC = runState->Address;
                runState->GlobalIndex = (instructionIndex + (uint)width) & 0xffff;

                if (sRec != null)
                {
                    sRec.Tick(1, instructionIndex, raw, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, instructionIndex, raw, null);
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
                int result = ExecTable[instruction->Index](this, ref *instruction);
                if (runState->Address != sequentialPC)
                    runState->GlobalIndex = runState->Address;
                if (result < 0)
                    return result;

                int expected = BaseCycles[opcode] + extraCycles + (pageCrossed ? 1 : 0);
                int remaining = expected - (int)(bus.Cycles - beginning - (bus.DMAStallCycles - dmaBeginning));
                if (remaining > 0)
                    bus.Advance(remaining);
                if (Debugger.MemoryWatches.TakeCpuStop()) return BreakPointOperation;
            }
            return 0;
        }
    }
}
