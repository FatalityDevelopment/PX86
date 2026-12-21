using PX86;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.IOP;
using PX86.PS2Emulator.Memory;

using PX86.PS2Emulator.VU.VU0;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        //=================================================================================================================================================
        public delegate* unmanaged<long, int> RunX86Chain;

        //=================================================================================================================================================
        public uint StoredPosition0;
        public int StoredPosition1;
        public string StoredRegDump;
        public int ExecFunctionX86(long cycleLimit, uint funcAddr)
        {
            int rt = 0;

            SaveRegisters();
            StoredPosition0 = (uint)Position;
            Position = (int)funcAddr;


            GPr[(int)GprRegs.ra].u32_1 = 0xEEEEEEEE;
            while (rt >= 0) rt = RunX86Chain(cycleLimit);
            StoredPosition1 = Position;
            if (Position != -1) StoredRegDump = regDump();

            Position = (int)StoredPosition0;
            RestoreRegisters();

            return rt;
        }
        public int ExecSyscallX86(long cycleLimit, uint syscallNum)
        {
            int rt = 0;

            SaveRegisters();
            StoredPosition0 = (uint)Position;

            StartManualSyscall(syscallNum);
            CPr[14] = 0xEEEEEEEE;
            while (rt >= 0) rt = RunX86Chain(cycleLimit);
            StoredPosition1 = Position;
            if (Position != -1) StoredRegDump = regDump();

            Position = (int)StoredPosition0;
            RestoreRegisters();

            return rt;
        }

        public void Setx86Limit(int limit)
        {
            JITx86.DefaultLinearScanLimit = limit;
        }
        //=================================================================================================================================================
        public int RunX86_RT;
        public long RunX86_CyclesRan;
        public byte RunX86_DoJump;
        public int blocksran = 0;

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        public long RunX86(long cycles)
        {
            
            RunX86_CyclesRan = 0;

            if (runState->PollingMode && !runState->isInterrupted)
                cycles = 1;

            while (RunX86_CyclesRan < cycles)
            {
                if (runState->pendingInterrupt)
                    CheckInterrupts();
                RunX86_DoJump = runState->isBranching;

                if ((uint)runState->GlobalIndex >= RAM.Words(execRAM))
                {
                    var exc = EXC_AddressError_LoadFetch;
                    if (breakOnException) return exc;
                    return ProcessException(exc);
                }

                ref JitICacheEntry icache = ref JitICache[runState->GlobalIndex];

                if (!icache.cacheValid || (!icache.cantJIT && (!icache.isBlockJit || !icache.isBlockHead)))
                {
                    if (JITx86.Recompile(this, JitICache, JitXCache, runState->GlobalIndex) != null)
                        runState->recacheCounter++;
                }

                if (icache.isBlockHead && RunX86_DoJump == 0)
                {
                    blocksran++;

                    if (icache.x86DelegatePtr != IntPtr.Zero)
                    {
                        RunX86_RT = ((delegate* unmanaged<int>)icache.x86DelegatePtr)();
                    }
                    else
                        RunX86_RT = -50;

                    if (RunX86_RT < 0)
                    {
                        runState->GlobalIndex = runState->nextPCindex;
                        runState->GlobalAddress = unchecked((int)((runState->GlobalIndex * 4) | runState->BaseAddress));
                        if (RunX86_RT == -2)
                            return -2;

                        ConsoleOutput.PrintLine(ConsoleColor.Red, $"x86Block Exec failed at PC={Position:X8} rt={RunX86_RT}");
                        ConsoleOutput.PrintLine(ConsoleColor.Red, $" -> FAILED\n{blocksran} x86Blocks executed before failure\n{regDump()}");
                        return breakOnException ? RunX86_RT : (ProcessException(RunX86_RT));
                    }
                    // Increment COUNT

                    RunX86_CyclesRan += runState->cyclesRan; //x86BlockCycles;
                    runState->GlobalIndex = runState->nextPCindex;

                }
                else
                {
                    // One instruction the recompiler left to the interpreter's handler.
                    R5900.ICacheEntry op;
                    XCacheEntry handler;
                    if (!JITx86.DecodeOp(this, runState->GlobalIndex, execRAM[runState->GlobalIndex], runState->BaseAddress, &op, &handler))
                        return breakOnException ? UnknownInstruction : ProcessException(UnknownInstruction);
                    if (op.Index == -2)
                    {
                        RunX86_RT = handler.MacroExec(this, VectorUnit0, ref op);
                        // See EE.cs's MacroTable dispatch sites for why this is needed,
                        // and for why VDIV/VSQRT/VRSQRT get their real 7/7/13-cycle cost here.
                        int macroIdx3 = op.MacroIndex;
                        VectorUnit0.AdvanceFlagCycle(
                            macroIdx3 == global::PX86.OpIndexes.ASM_MACRO_VDIV ||
                            macroIdx3 == global::PX86.OpIndexes.ASM_MACRO_VSQRT ? 7 :
                            macroIdx3 == global::PX86.OpIndexes.ASM_MACRO_VRSQRT ? 13 : 1);
                        macroCounter++;
                    }
                    else
                    {
                        RunX86_RT = handler.Exec(this, ref op);
                        if (RunX86_RT < 0)
                            return breakOnException ? RunX86_RT : (ProcessException(RunX86_RT));
                    }

                    RunX86_CyclesRan++;

                    // Increment COUNT
                    CPr[9] += 2;
                }

                switch (RunX86_DoJump)
                {
                    case 0: //------------------------------------------------- Regular Execution

                        if (runState->isBranching <= 2) // --------- Regular Execution
                        {
                            runState->GlobalIndex += 1;
                        }
                        else if (runState->isBranching == 3) // ---- J/JAL/Branch Executed as Terminal Block
                        {
                            runState->isBranching = 0;


                            if (!runState->isInterrupted)
                            {
                                runState->PollingMode = icache.isPolling;

                                if (runState->pendingInterrupt)
                                    CheckInterrupts();
                            }
                        }
                        else if (runState->isBranching == 4) // ---- Upward-Branch Block Executed (non-terminal branch block)
                        {
                            runState->isBranching = 0;
                            runState->GlobalIndex += 1;


                            if (!runState->isInterrupted)
                            {
                                runState->PollingMode = icache.isPolling;

                                if (runState->pendingInterrupt)
                                    CheckInterrupts();
                            }

                        }
                        else if (runState->isBranching == 5) // ---- JR/JALR Block Executed
                        {
                            runState->isBranching = 0;

                            if (runState->OldRam != runState->NewRam)
                            {
                                if (runState->NewRam == 1) //RAM.EE)
                                {
                                    //logTrace = true;
                                    SelectCaches(RAM.EE);
                                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to EE RAM, ICache swapped.");

                                    execRAM = RAM.EE;
                                }
                                else if (runState->NewRam == 0) //RAM.ROM0)
                                {
                                    SelectCaches(RAM.ROM0);
                                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0, ICache swapped.");

                                    execRAM = RAM.ROM0;
                                }
                                else if (runState->NewRam == 2) //RAM.EE_EXPANSION_RAM)
                                {
                                    SelectCaches(RAM.EE_EXPANSION_RAM);
                                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM, ICache swapped.");

                                    execRAM = RAM.EE_EXPANSION_RAM;
                                }
                                else
                                {
                                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE went rogue and leaped into unknown memory.");
                                    return InvalidExecutionMemory;
                                }
                            }

                            runState->BaseAddress = runState->NewBaseAddress;
                            runState->GlobalIndex = runState->GlobalNewIndex;
                            runState->OldRam = runState->NewRam;


                            if (!runState->isInterrupted)
                            {
                                runState->PollingMode = icache.isPolling;

                                if (runState->pendingInterrupt)
                                    CheckInterrupts();
                            }
                        }

                        break;
                    case 1: //------------------------------------------------- Branch Delay Slot Executed
                            // Increment COUNT
                        CPr[9] += 4;

                        if (!runState->isInterrupted)
                        {
                            runState->PollingMode = icache.isPolling;
                        }

                        runState->GlobalIndex = runState->GlobalNewIndex;
                        if (runState->GlobalIndex < 0)
                        {
                            if (breakOnException)
                                return EXC_AddressError_LoadFetch;
                            else
                                ProcessException(EXC_AddressError_LoadFetch);
                        }

                        runState->isBranching = 0;
                        
                        if (runState->pendingInterrupt)
                            CheckInterrupts();
                        
                        break;
                    case 2: //------------------------------------------------- JR/JALR Delay Slot Executed
                            // Increment COUNT (flat rate -- see the note above this loop)
                        CPr[9] += 1;

                        if (execRAM != newRAM)
                        {
                            if (newRAM == RAM.EE)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to EE RAM.");
                                SelectCaches(RAM.EE);
                            }
                            else if (newRAM == RAM.ROM0)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0");
                                SelectCaches(RAM.ROM0);
                            }
                            else if (newRAM == RAM.EE_EXPANSION_RAM)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM");
                                SelectCaches(RAM.EE_EXPANSION_RAM);
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE went rogue and leaped into unknown memory.");
                                return InvalidExecutionMemory;
                            }

                            // A region swap only selects that region's cache. Its compiled
                            // blocks and polling tags stay; writes into the region invalidate
                            // what they touch.

                            execRAM = newRAM;
                            tlb.TranslateAddress((uint)runState->GlobalNewAddress, ref execMem);
                            runState->BaseAddress = runState->NewBaseAddress;
                        }

                        runState->GlobalIndex = runState->GlobalNewIndex;
                        runState->GlobalAddress = unchecked((int)((runState->GlobalIndex * 4) | runState->BaseAddress));
                        runState->isBranching = 0;

                        if (runState->pendingInterrupt)
                            CheckInterrupts();

                        break;
                    default:
                        return -1;
                }
            }

            return RunX86_CyclesRan;
        }

    }
}
