using System;
using System.Runtime.CompilerServices;
using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.IOP.Recompiler;
using ICacheEntry = global::PX86.R3000A.ICacheEntry;
using OpIndexes = global::PX86.R3000A.OpIndexes;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        public bool startRec;
        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState->isParked)
            {
                if (!CheckInterrupts())
                    return 2;
            }

            long cyclesRan = 0;

            if (runState->PollingMode && !runState->isInterrupted)
            {
                PollingCounter++;
                runState->PollingMode = ICache[runState->GlobalIndex].isPolling;
                cycles = 1;
            }

            while (cyclesRan < cycles)
            {
                int rt;
                byte doJump;

                isReadOrWrite = false;
                runState->isInterrupted = false;

                doJump = runState->isBranching;
                if (runState->GlobalIndex > runState->GlobalMaxIndex)
                {
                    if (breakOnException)
                        return EXC_AddrError_LoadFetch;
                    else
                    {
                        ProcessException(EXC_AddrError_LoadFetch);
                        continue;
                    }
                }

                if (execRAM == null) { return MemoryNotLinked; }

                ref uint raw32 = ref execRAM[runState->GlobalIndex];

                if (sRec != null)
                {
                    sRec.Tick(1, unchecked((uint)Position), raw32, null);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, unchecked((uint)Position), raw32, null);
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
                ref var icache = ref ICache[runState->GlobalIndex];
                ref var xcache = ref XCache[runState->GlobalIndex];

                if (BreakpointCount != 0)
                {
                    if (Breakpoints[runState->GlobalIndex].OpType > 0)
                    {
                        if ((Breakpoints[runState->GlobalIndex].Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {Position:X8}");
                        int brt = HandleBreakpoint();
                        if (brt < 0) return brt;
                    }
                    if (BreakpointCount >= Debugger.ExecutionTrace.On) Debugger.ExecutionTrace.Executed(1, (uint)Position);
                }

                if (icache.u32 != raw32)
                {
                    icache.iIndex = runState->GlobalIndex;
                    icache.u32 = raw32;

                    ClearPollingRange(runState->GlobalIndex);

                    runState->recacheCounter++;
                    if (raw32 > 0)
                    {
                        icache.Index = (short)R3000A.Fetch(raw32);
                        if (icache.Index == -1)
                        {
                            if (breakOnException) return UnknownInstruction;
                            ProcessException(EXC_ReservedInstruction);
                            continue;
                        }

                        if (icache.Index >= 0)
                        {
                            xcache.Exec = ExecTable[icache.Index];

                            if (R3000A.Instructions[icache.Index].RegisterCount > 0)
                                R3000A.FetchRegs(raw32, icache.Index, (R3000A.ICacheEntry*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref icache), runState->BaseAddress);
                        }

                        icache.u32 = raw32;
                    }
                    else
                    {
                        icache.Index = -1;
                    }
                }

                if (icache.u32 != 0)
                {
                    rt = xcache.Exec(this, ref icache);

                    if (!runState->isInterrupted)
                    {
                        if (rt < 0)
                        {
                            if (breakOnException)
                                return rt;
                            else
                            {
                                if ((rt < -1) && (rt > -15))
                                {
                                    ProcessException(rt);
                                    continue;
                                }
                                else
                                    return rt;
                            }
                        }
                    }

                }

                CPr[9] += 1; // Count
                if (CPr[9] == CPr[11])
                {
                    // Set timer interrupt pending bit
                    CPr[13] |= (1 << 15);
                }

                // Count just incremented
                if (CPr[9] == CPr[11])   // Count == Compare
                {
                    // Set timer interrupt pending (IP7)
                    CPr[13] |= (1 << 15);
                }

                if (runState->isInterrupted) { cyclesRan++; continue; }

                if (!runState->isParked)
                    runState->GlobalIndex += 1;

                if (doJump == 1) //Branch
                {
                    if (!runState->isInterrupted)
                    {
                        if (!icache.isPolling)
                            DetectPollingLoop();

                        runState->PollingMode = icache.isPolling;
                    }

                    runState->GlobalIndex = runState->GlobalNewIndex;

                    runState->isBranching = 0;

                    CheckInterrupts();
                }
                else if (doJump == 2) //Jump
                {
                    if (runState->NewRam == 2)
                    {
                        CPr[8] = unchecked((uint)runState->GlobalNewAddress);
                        runState->BaseAddress = CPr[8];
                        runState->GlobalIndex = 0;
                        runState->isBranching = 0;
                        if (breakOnException) return EXC_AddrError_LoadFetch;
                        ProcessException(EXC_AddrError_LoadFetch);
                        cyclesRan++;
                        continue;
                    }
                    
                    if (execRAM != newRAM)
                    {
                        if (newRAM == RAM.IOP)
                        {
                            SelectCaches(RAM.IOP);

                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to IOP RAM, ICache swapped.");

                        }
                        else if (newRAM == RAM.ROM0)
                        {
                            SelectCaches(RAM.ROM0);

                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to ROM0, ICache swapped.");
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP went rogue and leaped into unknown memory.");
                            return InvalidExecutionMemory;
                        }
                    }

                    execRAM = newRAM;
                    if (execRAM == null) return MemoryNotLinked;

                    runState->BaseAddress = runState->NewBaseAddress;
                    runState->GlobalIndex = runState->GlobalNewIndex;
                    runState->GlobalAddress = unchecked((int)((runState->GlobalIndex << 2) | runState->BaseAddress));
                    runState->GlobalMaxIndex = RAM.Words(execRAM) - 1;
                    runState->isBranching = 0;

                    CheckInterrupts();
                }

                cyclesRan++;
            }

            return cyclesRan;
        }

        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null || execRAM == null)
                return MemoryNotLinked;

            int rt;
            byte doJump;

            isReadOrWrite = false;
            runState->isInterrupted = false;

            doJump = runState->isBranching;
            if ((uint)runState->GlobalIndex >= (uint)RAM.Words(execRAM))
            {
                if (breakOnException)
                    return EXC_AddrError_LoadFetch;
                else
                {
                    ProcessException(EXC_AddrError_LoadFetch);
                    return 0;
                }
            }

            if (execRAM == null) { return MemoryNotLinked; }

            // A debugger step consumes the breakpoint's one-time resume at this PC.
            if (BreakpointResume == Breakpoints + runState->GlobalIndex)
                BreakpointResume = null;

            ref uint raw32 = ref execRAM[runState->GlobalIndex];

            if (sRec != null)
            {
                sRec.Tick(1, unchecked((uint)Position), raw32, null);
                if (startRec)
                {
                    sRec.Start(sRecLoopMode, sRecAllowInts, unchecked((uint)Position), raw32, null);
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

            if (raw32 > 0)
            {
                if (!InterpreterCachesLive)
                    rt = JITx86_R3000A.ExecuteFallback(this, runState->GlobalIndex);
                else
                {
                    ref var icache = ref ICache[runState->GlobalIndex];
                    ref var xcache = ref XCache[runState->GlobalIndex];

                    if (icache.u32 != raw32)
                    {
                        icache.iIndex = runState->GlobalIndex;
                        runState->recacheCounter++;

                        icache.Index = (short)R3000A.Fetch(raw32);
                        if (icache.Index == -1)
                            return breakOnException ? UnknownInstruction : ProcessException(EXC_ReservedInstruction);

                        if (icache.Index >= 0)
                        {
                            xcache.Exec = ExecTable[icache.Index];

                            if (R3000A.Instructions[icache.Index].RegisterCount > 0)
                                R3000A.FetchRegs(raw32, icache.Index, (R3000A.ICacheEntry*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref icache), runState->BaseAddress);

                        }

                        icache.u32 = raw32;

                    }

                    rt = xcache.Exec(this, ref icache);
                    //rt = icache.MiniJitExec(this, ref icache);
                }
                if (!runState->isInterrupted)
                {
                    if (rt < 0)
                    {
                        if (breakOnException)
                            return rt;
                        else
                        {
                            if ((rt < -1) && (rt > -15))
                                return ProcessException(rt);
                            else
                                return rt;
                        }
                    }
                }
            }

            if (GPr[0].u32 != 0)
                return -95;

            CPr[9] += 1; // Count
            if (CPr[9] == CPr[11])
            {
                // Set timer interrupt pending bit
                CPr[13] |= (1 << 15);
            }

            // Count just incremented
            if (CPr[9] == CPr[11])   // Count == Compare
            {
                // Set timer interrupt pending (IP7)
                CPr[13] |= (1 << 15);
            }

            if (runState->isInterrupted) return 0;

            if (!runState->isParked)
                runState->GlobalIndex += 1;

            if (doJump == 1) //Branch
            {
                runState->GlobalIndex = runState->GlobalNewIndex;
                runState->isBranching = 0;
                if (runState->GlobalIndex < 0)
                {
                    if (breakOnException)
                        return EXC_AddrError_LoadFetch;
                    else
                        ProcessException(EXC_AddrError_LoadFetch);
                }

                CheckInterrupts();
            }
            else if (doJump == 2) //Jump
            {
                if (runState->NewRam == 2)
                {
                    CPr[8] = unchecked((uint)runState->GlobalNewAddress);
                    runState->BaseAddress = CPr[8];
                    runState->GlobalIndex = 0;
                    runState->isBranching = 0;
                    return breakOnException ? EXC_AddrError_LoadFetch : ProcessException(EXC_AddrError_LoadFetch);
                }
                if (execRAM != newRAM)
                {
                    if (newRAM == RAM.IOP)
                    {
                        SelectCaches(RAM.IOP);

                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to IOP RAM, ICache swapped.");

                    }
                    else if (newRAM == RAM.ROM0)
                    {
                        SelectCaches(RAM.ROM0);

                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to ROM0, ICache swapped.");
                    }
                    else
                    {
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP went rogue and leaped into unknown memory.");
                        return InvalidExecutionMemory;
                    }
                }

                execRAM = newRAM;
                runState->BaseAddress = runState->NewBaseAddress;

                if (execRAM == null) return MemoryNotLinked;

                runState->GlobalIndex = runState->GlobalNewIndex;
                runState->GlobalAddress = unchecked((int)((runState->GlobalIndex << 2) | runState->BaseAddress));
                runState->GlobalMaxIndex = RAM.Words(execRAM) - 1;

                runState->isBranching = 0;

                CheckInterrupts();
            }

            return 0;
        }
    }
}
