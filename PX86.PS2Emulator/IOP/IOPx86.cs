using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP.Recompiler;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Text;

namespace PX86.PS2Emulator.IOP
{
    public unsafe partial class IOP
    {
        //=================================================================================================================================================

        public delegate* unmanaged<long, int> RunX86Chain;

        //=================================================================================================================================================
        public void Setx86Limit(int limit)
        {
            JITx86_R3000A.DefaultLinearScanLimit = limit;
        }

        //=================================================================================================================================================
        public int RunX86_RT;
        public long RunX86_CyclesRan;
        public long RunX86_InstructionsRan;
        public byte RunX86_DoJump;
        public bool x86_ExecLogger = false;
        private long counter;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public long RunX86(long cycles)
        {
            if (runState->systemHault && runState->BreakOnException)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"IOP Critical Error: System Halted. pc={Position:X8} ram={execRAM[runState->GlobalIndex]:X8} cache={ICache[runState->GlobalIndex].u32:X8}");
                return CriticalError;
            }

            if (counter == -1)
            {
                JITx86_R3000A.SetTracePath("dumps/IOP_JITx86_trace_ROM0.txt");
                JITx86_R3000A.SetTrace(true);
                counter++;
            }

            if (runState->isParked)
            {
                if (!CheckInterrupts())
                    return 2;
            }

            RunX86_InstructionsRan = 0;
            uint startingCount = CPr[9];

            if (runState->PollingMode && !runState->isInterrupted)
            {
                runState->PollingMode = ICache[runState->GlobalIndex].isPolling;
                cycles = 1;
            }

            //CheckInterrupts();

            while (RunX86_InstructionsRan < cycles)
            {
                int rt;
                byte doJump;

                isReadOrWrite = false;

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

                ref var icache = ref ICache[runState->GlobalIndex];

                if (doJump == 0 && (!icache.cacheValid || !icache.isBlockJit || !icache.isBlockHead || icache.x86DelegatePtr == IntPtr.Zero))
                {
                    if (JITx86_R3000A.Recompile(this, ICache, XCache, runState->GlobalIndex) != null)
                        runState->recacheCounter++;
                }

                nint pendingSlot = doJump != 0 ? JITx86_R3000A.CompilePendingDelaySlot(this, false) : 0;
                if ((doJump == 0 && icache.x86DelegatePtr == IntPtr.Zero) || (doJump != 0 && pendingSlot == 0))
                    return CriticalError;
                {
                    if (x86_ExecLogger)
                        JITx86_R3000A.TraceAppend($"JITx86 Execute: {Position:X8}"); //\r\n RegsBefore:{regDump()}");

                    //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP Exec {GlobalIndex << 2:X8}");

                    rt = doJump == 0 ? ((delegate* unmanaged<int>)icache.x86DelegatePtr)() : ((delegate* unmanaged<int>)pendingSlot)();
                    RunX86_InstructionsRan = unchecked(CPr[9] - startingCount);

                    /*
                    if (*SystemHaultPtr <= 0) systemHault = false; else systemHault = true;
                    if (*IsParkedPtr <= 0) isParked = false; else isParked = true;
                    if (*IsInterruptedPtr <= 0) isInterrupted = false; else isInterrupted = true;
                    */
                    if (rt < 0)
                    {
                        if (x86_ExecLogger)
                            JITx86_R3000A.TraceAppend($"JITx86 Exception Thrown At:{Position:X8}");
                        // The native block already published the faulting index
                        // directly into the runtime state.
                        runState->GlobalAddress = unchecked((int)((runState->GlobalIndex * 4) | runState->BaseAddress));
                        if (breakOnException || rt < EXC_Overflow || rt > EXC_Interrupt)
                            return rt;
                        ProcessException(rt);
                        continue;
                    }


                    // Compiled instructions already retired into COUNT.
                    if (CPr[9] == CPr[11])
                    {
                        CPr[13] |= (1 << 15);
                    }

                    if (x86_ExecLogger)
                        JITx86_R3000A.TraceAppend($"JITx86 Returned At:{Position:X8}");
                }

                if (doJump != 0 && icache.Index == global::PX86.R3000A.OpIndexes.ASM_SYSCALL)
                    doJump = 0;
                if ((doJump == 2 || runState->isBranching == 5) && runState->NewRam == 2)
                {
                    CPr[8] = unchecked((uint)runState->GlobalNewAddress);
                    runState->BaseAddress = CPr[8];
                    runState->GlobalIndex = 0;
                    runState->isBranching = 0;
                    if (breakOnException) return EXC_AddrError_LoadFetch;
                    ProcessException(EXC_AddrError_LoadFetch);
                    continue;
                }

                switch (doJump)
                {
                    case 0:
                        if (runState->isBranching <= 2) // --------- Regular Execution
                        {
                            if (!runState->isParked)
                                runState->GlobalIndex += 1;

                        }
                        else if (runState->isBranching == 3) // ---- Terminal Block J/JAL/Branch Executed
                        {
                            runState->isBranching = 0;

                            if (!runState->isInterrupted)
                            {
                                runState->PollingMode = icache.isPolling;

                                CheckInterrupts();
                            }

                        }
                        else if (runState->isBranching == 4) // ---- Upward-Branch Block Executed
                        {
                            runState->isBranching = 0;
                            runState->GlobalIndex += 1;

                            if (!runState->isInterrupted)
                            {
                                runState->PollingMode = icache.isPolling;

                                CheckInterrupts();
                            }
                        }
                        else if (runState->isBranching == 5) // ---- JR/JALR Block Executed
                        {
                            runState->isBranching = 0;

                            if (newRAM == null)
                                return InvalidExecutionMemory;

                            if (runState->OldRam != runState->NewRam)
                            {
                                if (runState->NewRam == 1) //RAM.IOP)
                                {
                                    ICache = IOP_RAM_Cache;
                                    XCache = IOP_RAM_XCache;
                                    ICachePtr = ICacheRAMPtr;
                                    if (counter > 0)
                                    {
                                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to IOP RAM, ICache swapped.");
                                        JITx86_R3000A.SetTracePath("dumps/IOP_JITx86_trace_RAM.txt");

                                    }
                                    if (x86_ExecLogger)
                                        JITx86_R3000A.TraceAppend($"IOP moved to IOP RAM, ICache swapped. {Position:X8} {execRAM[runState->GlobalIndex]:X8} {R3000A.Disassemble(execRAM[runState->GlobalIndex])}");

                                    execRAM = RAM.IOP;
                                }
                                else if (runState->NewRam == 0) //RAM.ROM0)
                                {
                                    ICache = IOP_ROM0_Cache;
                                    XCache = IOP_ROM0_XCache;
                                    ICachePtr = ICacheROM0Ptr;
                                    if (counter > 0)
                                    {
                                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to ROM0, ICache swapped.");
                                        JITx86_R3000A.SetTracePath("dumps/IOP_JITx86_trace_ROM0.txt");
                                    }
                                    if (x86_ExecLogger)
                                        JITx86_R3000A.TraceAppend($"IOP moved to ROM0 RAM, ICache swapped. {Position:X8} {execRAM[runState->GlobalIndex]:X8} {R3000A.Disassemble(execRAM[runState->GlobalIndex])}");

                                    execRAM = RAM.ROM0;
                                }
                                else
                                {
                                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP went rogue and leaped into unknown memory.");
                                    return InvalidExecutionMemory;
                                }
                            }

                            runState->BaseAddress = runState->NewBaseAddress;
                            runState->GlobalIndex = runState->GlobalNewIndex;
                            runState->OldRam = runState->NewRam;

                            CheckInterrupts();
                        }
                        break;
                    case 1:
                        if (!runState->isInterrupted)
                        {
                            if (!icache.isPolling)
                                DetectPollingLoop();

                            runState->PollingMode = icache.isPolling;
                        }

                        runState->GlobalIndex = runState->GlobalNewIndex;

                        runState->isBranching = 0;

                        CheckInterrupts();
                        break;
                    case 2:
                        if (execRAM != newRAM)
                        {
                            if (newRAM == RAM.IOP)
                            {
                                ICache = IOP_RAM_Cache;
                                XCache = IOP_RAM_XCache;
                                ICachePtr = ICacheRAMPtr;
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to IOP RAM, ICache swapped.");
                                JITx86_R3000A.SetTracePath("dumps/IOP_JITx86_trace_RAM.txt");
                                if (x86_ExecLogger)
                                    JITx86_R3000A.TraceAppend($"IOP moved to IOP RAM, ICache swapped. {Position:X8} {execRAM[runState->GlobalIndex]:X8} {R3000A.Disassemble(execRAM[runState->GlobalIndex])}");
                            }
                            else if (newRAM == RAM.ROM0)
                            {
                                ICache = IOP_ROM0_Cache;
                                XCache = IOP_ROM0_XCache;
                                ICachePtr = ICacheROM0Ptr;
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP moved to ROM0, ICache swapped.");
                                JITx86_R3000A.SetTracePath("dumps/IOP_JITx86_trace_ROM0.txt");
                                if (x86_ExecLogger)
                                    JITx86_R3000A.TraceAppend($"IOP moved to ROM0 RAM, ICache swapped. {Position:X8} {execRAM[runState->GlobalIndex]:X8} {R3000A.Disassemble(execRAM[runState->GlobalIndex])}");
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP went rogue and leaped into unknown memory.");
                                return InvalidExecutionMemory;
                            }
                        }

                        execRAM = newRAM;

                        runState->BaseAddress = runState->NewBaseAddress;
                        runState->GlobalIndex = runState->GlobalNewIndex;

                        runState->isBranching = 0;
                        if (execRAM == null) return MemoryNotLinked;

                        CheckInterrupts();
                        break;
                }

            }

            return RunX86_InstructionsRan;
        }
    }
}
