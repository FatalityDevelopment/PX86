using System;

namespace PX86.SNESEmulator.GSU
{
    public sealed unsafe partial class GSUProcessor
    {
        public bool startRec;
        internal void Step(int clocks)
        {
            credit -= clocks;
            if (romDelay != 0)
            {
                romDelay -= Math.Min(romDelay, clocks);
                if (romDelay == 0)
                {
                    bus.Read_GSU(this, ((uint)romBank << 16) | GPr[14].u16, TMP, 8);
                    romBuffer = (byte)GPr[TMP].u16;
                    SetFlag(FlagR, false);
                }
            }

            if (ramDelay != 0)
            {
                ramDelay -= Math.Min(ramDelay, clocks);
                if (ramDelay == 0)
                {
                    GPr[PENDING].u16 = pendingRAMData;
                    bus.Write_GSU(this, 0x700000u | ((uint)ramBank << 16) | pendingRAMAddress, PENDING, 8);
                }
            }
        }

        internal void SyncROM()
        {
            if (romDelay != 0)
                Step(romDelay);
        }

        internal void SyncRAM()
        {
            if (ramDelay != 0)
                Step(ramDelay);
        }

        private void QueueRAM(ushort address, byte value)
        {
            SyncRAM();
            pendingRAMAddress = address;
            pendingRAMData = value;
            ramDelay = clockSelect != 0 ? 5 : 6;
        }

        private byte Pipe()
        {
            byte value = pipeline;
            GPr[15].u16++;
            bus.Read_GSU(this, ((uint)programBank << 16) | GPr[15].u16, OPCODE, 8);
            pipeline = (byte)GPr[OPCODE].u16;
            return value;
        }

        public long Synchronize(long masterCount)
        {
            long elapsed = masterCount - synchronizedCount;
            if (elapsed <= 0)
                return 0;

            synchronizedCount = masterCount;
            return RunX(elapsed);
        }

        // Execute one CPU boundary directly; no cycle-budget loop or recompiler dispatch.
        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            // A debugger step runs the opcode a pause stopped at: its resume is spent.
            BreakpointResume = null;
            if (runState == null)
                return HardwareUnavailable;

            if (!Running)
            {
                credit = 0;
                return 1;
            }

            runState->GlobalIndex = programBank == 0x70 || programBank == 0x71
                ? ((uint)(programBank - 0x70) << 16) | GPr[15].u16 : uint.MaxValue;

            ushort opcodeAddress = GPr[15].u16;
            int offset = (ushort)(GPr[15].u16 - cacheBase);
            if (offset >= 512 || !cacheValid[offset >> 4])
            {
                if (programBank <= 0x5F && (screenMode & 0x10) == 0)
                    return 1;
                if ((programBank == 0x70 || programBank == 0x71) && (screenMode & 0x08) == 0)
                    return 1;
            }

            uint followed = Follow();
            if (BreakpointCount != 0 && followed < Started) Debugger.Trace.Instruction(2, followed);
            byte opcode = pipeline;
            int fetchResult = bus.Read_GSU(this, ((uint)programBank << 16) | GPr[15].u16, OPCODE, 8);
            if (fetchResult < 0)
                return fetchResult;

            pipeline = (byte)GPr[OPCODE].u16;
            // Opcode bytes remain Raw32; ALT/B are decode-context fields.
            byte alt = (byte)((status >> 8) & 3);
            byte with = (byte)((status >> 12) & 1);
            PX86.GSU.ICacheEntry uncached = default;
            PX86.GSU.ICacheEntry* cached = runState->GlobalIndex < 0x20000
                ? decodeCache + runState->GlobalIndex : &uncached;
            int index;
            if (cached->Width == 1 && cached->Raw8 == opcode && cached->Alt == alt && cached->With == with)
                index = cached->Index;
            else
            {
                index = PX86.GSU.Fetch(opcode, alt, with);
                if (index >= 0)
                {
                    cached->Width = 1;
                    cached->Raw32 = opcode;
                    cached->Alt = alt;
                    cached->With = with;
                    cached->Index = (byte)index;
                }
            }
            if (index < 0)
                return UnknownInstruction;

            pcWritten = false;

            if (sRec != null)
            {
                sRec.Tick(1, ((uint)programBank << 16) | opcodeAddress, opcode, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, ((uint)programBank << 16) | opcodeAddress, opcode, null);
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
            int result = ExecTable[index](this, opcode);
            if (result < 0)
                return result;

            if (!pcWritten)
                GPr[15].u16++;

            // Re-map only after an executed opcode (PC or program bank can change).
            runState->GlobalIndex = programBank == 0x70 || programBank == 0x71
                ? ((uint)(programBank - 0x70) << 16) | GPr[15].u16 : uint.MaxValue;

            if (!Running)
                credit = 0;
            else if (credit > 1364)
                credit = 1364;

            return 0;
        }

        public long RunX(long masterCycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (!Running)
            {
                credit = 0;
                return 0;
            }

            credit += masterCycles;
            runState->GlobalIndex = programBank == 0x70 || programBank == 0x71
                ? ((uint)(programBank - 0x70) << 16) | GPr[15].u16 : uint.MaxValue;
            while (credit > 0 && Running)
            {
                ushort opcodeAddress = GPr[15].u16;
                int offset = (ushort)(GPr[15].u16 - cacheBase);
                if (offset >= 512 || !cacheValid[offset >> 4])
                {
                    if (programBank <= 0x5F && (screenMode & 0x10) == 0)
                        break;
                    if ((programBank == 0x70 || programBank == 0x71) && (screenMode & 0x08) == 0)
                        break;
                }

                if (BreakpointCount != 0)
                {
                    uint address = Position;
                    BreakpointEntry* breakpoint = PipelineAddress == Started ? null : BreakpointAt(address);
                    if (breakpoint != null && breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X6}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    address = Follow();
                    if (address < Started) Debugger.Trace.Instruction(2, address);
                }

                byte opcode = pipeline;
                int fetchResult = bus.Read_GSU(this, ((uint)programBank << 16) | GPr[15].u16, OPCODE, 8);
                if (fetchResult < 0)
                    return fetchResult;

                pipeline = (byte)GPr[OPCODE].u16;
                // Opcode bytes remain Raw32; ALT/B are decode-context fields.
                byte alt = (byte)((status >> 8) & 3);
                byte with = (byte)((status >> 12) & 1);
                PX86.GSU.ICacheEntry uncached = default;
                PX86.GSU.ICacheEntry* cached = runState->GlobalIndex < 0x20000
                    ? decodeCache + runState->GlobalIndex : &uncached;
                int index;
                if (cached->Width == 1 && cached->Raw8 == opcode && cached->Alt == alt && cached->With == with)
                    index = cached->Index;
                else
                {
                    index = PX86.GSU.Fetch(opcode, alt, with);
                    if (index >= 0)
                    {
                        cached->Width = 1;
                        cached->Raw32 = opcode;
                        cached->Alt = alt;
                        cached->With = with;
                        cached->Index = (byte)index;
                    }
                }
                if (index < 0)
                    return UnknownInstruction;

                pcWritten = false;

                if (sRec != null)
                {
                    sRec.Tick(1, ((uint)programBank << 16) | opcodeAddress, opcode, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, ((uint)programBank << 16) | opcodeAddress, opcode, null);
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
                int result = ExecTable[index](this, opcode);
                if (result < 0)
                    return result;

                if (!pcWritten)
                    GPr[15].u16++;

                // Re-map only after an executed opcode (PC or program bank can change).
                runState->GlobalIndex = programBank == 0x70 || programBank == 0x71
                    ? ((uint)(programBank - 0x70) << 16) | GPr[15].u16 : uint.MaxValue;
            }

            if (!Running)
                credit = 0;
            else if (credit > 1364)
                credit = 1364;

            return masterCycles;
        }
    }
}
