using System.Numerics;

namespace PX86.GBCEmulator.CPU
{
    public sealed unsafe partial class CPU
    {
        public bool startRec;
        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;
            if (runState == null)
                return -2;

            runState->GlobalIndex = runState->Address;

            if (bus.SpeedSwitchCycles > 0)
            {
                bus.Advance((int)Math.Min(4, bus.SpeedSwitchCycles));
                return 1;
            }
            if (bus.dmac.CPUBlocked)
            {
                bus.Advance(4);
                return 1;
            }

            int pending = bus.InterruptEnable & bus.InterruptFlags & 31;
            if (pending != 0)
                Halted = false;
            if (Stopped) bus.controllers.CheckEdge();
            if (Stopped && bus.controllers.WakeRequested)
            {
                Stopped = false;
                bus.controllers.WakeRequested = false;
            }
            if (Stopped) return 1;
            if (Locked || Halted)
            {
                bus.Advance(4);
                return 1;
            }

            if (IME && pending != 0)
            {
                int interrupt = BitOperations.TrailingZeroCount((uint)pending);
                IME = false;
                enableDelay = 0;
                HaltBug = false;
                bus.InterruptFlags &= (byte)~(1 << interrupt);
                bus.Advance(8);
                bus.Write_CPU(--SP, (byte)(runState->Address >> 8));
                bus.Write_CPU(--SP, (byte)runState->Address);
                runState->Address = (ushort)(0x40 + interrupt * 8);
                runState->GlobalIndex = runState->Address;
                bus.Advance(4);
                return 0;
            }

            if (BreakpointCount != 0) Debugger.Trace.Instruction(0, runState->Address);
            uint instructionIndex = runState->GlobalIndex;
            ushort instructionAddress = runState->Address;
            byte opcode = bus.Fetch_CPU(runState->Address);
            if (!HaltBug)
                runState->Address++;
            HaltBug = false;
            byte extension = 0;
            int fetched = 1;
            if (opcode == 0xCB)
            {
                extension = bus.Fetch_CPU(runState->Address++);
                fetched = 2;
            }

            // Map the physical WRAM banks and HRAM; ROM and cartridge devices
            // use a temporary decoded entry, never a dense bus-address cache.
            uint ramIndex = uint.MaxValue;
            if (instructionIndex >= 0xc000 && instructionIndex < 0xfe00)
            {
                uint offset = instructionIndex & 0x1fffu;
                if (offset < 0x1000)
                    ramIndex = offset;
                else
                {
                    uint bank = bus.ColorMode ? (uint)System.Math.Max(1, bus.Registers[0x70] & 7) : 1u;
                    ramIndex = bank * 0x1000u + (offset & 0xfffu);
                }
            }
            else if (instructionIndex >= 0xff80 && instructionIndex < 0xffff)
                ramIndex = 0x8000u + instructionIndex - 0xff80u;

            SM83.ICacheEntry uncached = default;
            SM83.ICacheEntry* cached = ramIndex < 0x807f ? decodeCache + ramIndex : &uncached;
            uint bits = (uint)(opcode | extension << 8);
            bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode &&
                (opcode != 0xCB || (byte)(cached->Raw32 >> 8) == extension);
            int index;
            int width;
            SM83.DecodeEntry layout = default;
            if (sameOpcode)
            {
                index = cached->Index;
                width = cached->Width;
            }
            else
            {
                index = SM83.Fetch(opcode, extension, out layout);
                if (index < 0)
                {
                    Locked = true;
                    return -2;
                }
                width = layout.Width;
            }

            while (fetched < width)
            {
                // STOP's padding byte consumes no additional machine cycle.
                byte operand = index == SM83.OpIndexes.ASM_STOP ? bus.Read(runState->Address++) : bus.Fetch_CPU(runState->Address++);
                bits |= (uint)operand << (fetched++ * 8);
            }

            if (!sameOpcode || cached->Raw32 != bits)
            {
                if (sameOpcode)
                {
                    index = SM83.Fetch(opcode, extension, out layout);
                    if (index < 0)
                    {
                        Locked = true;
                        return -2;
                    }
                }
                SM83.FetchRegs(bits, index, in layout, out *cached);
            }
            ushort sequentialPosition = runState->Address;
            runState->GlobalIndex = (instructionIndex + (ushort)(sequentialPosition - instructionAddress)) & 0xffff;

            if (sRec != null)
            {
                sRec.Tick(1, instructionAddress, bits, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, instructionAddress, bits, null);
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
            ExecTable[cached->Index](this, ref *cached);
            if (runState->Address != sequentialPosition)
                runState->GlobalIndex = runState->Address;
            if (enableDelay > 0 && --enableDelay == 0)
                IME = true;

            return 0;
        }

        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            long start = bus.Cycles;
            runState->GlobalIndex = runState->Address;
            while (bus.Cycles - start < cycles)
            {
                if (bus.SpeedSwitchCycles > 0)
                {
                    bus.Advance((int)Math.Min(4, bus.SpeedSwitchCycles));
                    continue;
                }
                if (bus.dmac.CPUBlocked)
                {
                    bus.Advance(4);
                    continue;
                }

                int pending = bus.InterruptEnable & bus.InterruptFlags & 31;
                if (pending != 0)
                    Halted = false;
                if (Stopped) bus.controllers.CheckEdge();
                if (Stopped && bus.controllers.WakeRequested)
                {
                    Stopped = false;
                    bus.controllers.WakeRequested = false;
                }
                if (Stopped) return bus.Cycles - start;
                if (Locked || Halted)
                {
                    bus.Advance(4);
                    continue;
                }

                if (IME && pending != 0)
                {
                    int interrupt = BitOperations.TrailingZeroCount((uint)pending);
                    IME = false;
                    enableDelay = 0;
                    HaltBug = false;
                    bus.InterruptFlags &= (byte)~(1 << interrupt);
                    bus.Advance(8);
                    bus.Write_CPU(--SP, (byte)(runState->Address >> 8));
                    bus.Write_CPU(--SP, (byte)runState->Address);
                    runState->Address = (ushort)(0x40 + interrupt * 8);
                    runState->GlobalIndex = runState->Address;
                    bus.Advance(4);
                    if (Debugger.MemoryWatches.TakeCpuStop()) return BreakPointOperation;
                    continue;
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

                uint instructionIndex = runState->GlobalIndex;
                ushort instructionAddress = runState->Address;
                byte opcode = bus.Fetch_CPU(runState->Address);
                if (!HaltBug)
                    runState->Address++;
                HaltBug = false;
                byte extension = 0;
                int fetched = 1;
                if (opcode == 0xCB)
                {
                    extension = bus.Fetch_CPU(runState->Address++);
                    fetched = 2;
                }

                // Map the physical WRAM banks and HRAM; ROM and cartridge devices
                // use a temporary decoded entry, never a dense bus-address cache.
                uint ramIndex = uint.MaxValue;
                if (instructionIndex >= 0xc000 && instructionIndex < 0xfe00)
                {
                    uint offset = instructionIndex & 0x1fffu;
                    if (offset < 0x1000)
                        ramIndex = offset;
                    else
                    {
                        uint bank = bus.ColorMode ? (uint)System.Math.Max(1, bus.Registers[0x70] & 7) : 1u;
                        ramIndex = bank * 0x1000u + (offset & 0xfffu);
                    }
                }
                else if (instructionIndex >= 0xff80 && instructionIndex < 0xffff)
                    ramIndex = 0x8000u + instructionIndex - 0xff80u;

                SM83.ICacheEntry uncached = default;
                SM83.ICacheEntry* cached = ramIndex < 0x807f ? decodeCache + ramIndex : &uncached;
                uint bits = (uint)(opcode | extension << 8);
                bool sameOpcode = cached->Width != 0 && cached->Raw8 == opcode &&
                    (opcode != 0xCB || (byte)(cached->Raw32 >> 8) == extension);
                int index;
                int width;
                SM83.DecodeEntry layout = default;
                if (sameOpcode)
                {
                    index = cached->Index;
                    width = cached->Width;
                }
                else
                {
                    index = SM83.Fetch(opcode, extension, out layout);
                    if (index < 0)
                    {
                        Locked = true;
                        continue;
                    }
                    width = layout.Width;
                }

                while (fetched < width)
                {
                    // STOP's padding byte consumes no additional machine cycle.
                    byte operand = index == SM83.OpIndexes.ASM_STOP ? bus.Read(runState->Address++) : bus.Fetch_CPU(runState->Address++);
                    bits |= (uint)operand << (fetched++ * 8);
                }

                if (!sameOpcode || cached->Raw32 != bits)
                {
                    if (sameOpcode)
                    {
                        index = SM83.Fetch(opcode, extension, out layout);
                        if (index < 0)
                        {
                            Locked = true;
                            continue;
                        }
                    }
                    SM83.FetchRegs(bits, index, in layout, out *cached);
                }
                ushort sequentialPosition = runState->Address;
                runState->GlobalIndex = (instructionIndex + (ushort)(sequentialPosition - instructionAddress)) & 0xffff;

                if (sRec != null)
                {
                    sRec.Tick(1, instructionAddress, bits, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, instructionAddress, bits, null);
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
                ExecTable[cached->Index](this, ref *cached);
                if (runState->Address != sequentialPosition)
                    runState->GlobalIndex = runState->Address;
                if (enableDelay > 0 && --enableDelay == 0)
                    IME = true;
                if (Debugger.MemoryWatches.TakeCpuStop()) return BreakPointOperation;
            }
            return bus.Cycles - start;
        }
    }
}
