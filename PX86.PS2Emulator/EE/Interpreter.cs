using System;
using System.IO;
using System.Runtime.CompilerServices;
using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator;
using MacroAsm = global::PX86.MacroAsm;

namespace PX86.PS2Emulator.EE
{
    public unsafe partial class EE
    {
        public bool startRec;
        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            long cyclesRan = 0;

            if (runState->PollingMode && !runState->isInterrupted)
            {
                PollingCounter++;
                runState->PollingMode = ICache[runState->GlobalIndex].isPolling;
                cycles = 1;
            }

            while (cyclesRan < cycles)
            {
                if ((uint)runState->GlobalIndex >= execRAM.Length)
                {
                    var exc = EXC_AddressError_LoadFetch;
                    if (breakOnException) return exc;
                    return ProcessException(exc);
                }

                if (runState->pendingInterrupt && unchecked((int)(CPr[9] - runState->InterruptExecCount)) >= 0)
                    CheckInterrupts();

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
                
                if (icache.breakPointOpType > 0)
                {
                    ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {Position:X8}");
                    int brt = HandleBreakpoint();
                    if (brt < 0) return brt;
                }
                
                int rt;

                byte doJump;
                doJump = runState->isBranching;

                isReadOrWrite = false;

               
                if (icache.u32 != raw32)
                {
                    icache.iIndex = runState->GlobalIndex;
                    icache.u32 = raw32;

                    ClearPollingRange(runState->GlobalIndex);

                    runState->recacheCounter++;
                    if (raw32 > 0)
                    {
                        icache.Index = (short)R5900.Fetch(raw32);
                        if (icache.Index == -1) return UnknownInstruction;
                        if (icache.Index == -2)
                        {
                            icache.MacroIndex = (short)MacroAsm.Fetch(raw32);
                            if (icache.MacroIndex < 0)
                                return UnknownInstruction;
                            if (MacroAsm.FetchRegs(raw32, icache.MacroIndex, ref icache, runState->BaseAddress) < 0)
                                return UnknownInstruction;
                            xcache.MacroExec = VectorUnit0.MacroTable[icache.MacroIndex];
                        }

                        if (icache.Index >= 0)
                        {
                            xcache.Exec = ExecTable[icache.Index];

                            if (R5900.Instructions[icache.Index].RegisterCount > 0)
                                R5900.FetchRegs(raw32, icache.Index, (R5900.ICacheEntry*)Unsafe.AsPointer(ref icache), runState->BaseAddress);
                        }

                    }
                    else
                    {
                        icache.Index = R5900.OpIndexes.ASM_NOP;
                    }
                }

                if (raw32 != 0)
                {
                    if (icache.Index == -2)
                    {
                        uint macroStartCount = CPr[9];
                        rt = VectorUnit0.MacroTable[icache.MacroIndex](this, VectorUnit0, ref icache);
                        cyclesRan += unchecked(CPr[9] - macroStartCount);
                        if (rt == PX86.PS2Emulator.VU.VU0.VU0.MacroInterlockPending)
                            return cyclesRan;
                        int macroIdx = icache.MacroIndex;
                        VectorUnit0.AdvanceFlagCycle(
                            macroIdx == global::PX86.OpIndexes.ASM_MACRO_VDIV ||
                            macroIdx == global::PX86.OpIndexes.ASM_MACRO_VSQRT ? 7 :
                            macroIdx == global::PX86.OpIndexes.ASM_MACRO_VRSQRT ? 13 : 1);
                        macroCounter++;
                    }
                    else
                    {
                        rt = xcache.Exec(this, ref icache);
                        
                    }

                    if (rt < 0)
                        return breakOnException ? rt : (ProcessException(rt));
                }

                switch (doJump)
                {
                    case 0:
                        // Increment COUNT
                        CPr[9]++;

                        // Update RANDOM (cycles 8 → 47)
                        CPr[1]--;
                        if (CPr[1] < 8)
                            CPr[1] = 47;

                        runState->GlobalIndex += 1;
                        break;
                    case 1: //------------------------------------------------- Branch
                            // Increment COUNT
                        CPr[9]++;

                        if (!runState->isInterrupted)
                        {
                            if (!icache.isPolling)
                                DetectPollingLoop();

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

                        break;
                    case 2: //------------------------------------------------- Jump
                            // Increment COUNT
                        CPr[9]++;

                        if (execRAM != newRAM)
                        {
                            if (newRAM == RAM.EE)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to EE RAM.");
                                ICache = EE_RAM_Cache;
                                XCache = EE_RAM_XCache;
                                ICachePtr = ICacheRAMPtr;
                                runState->ICachePtr = (IntPtr)ICacheRAMPtr;
                            }
                            else if (newRAM == RAM.ROM0)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0");
                                ICache = EE_ROM0_Cache;
                                XCache = EE_ROM0_XCache;
                                ICachePtr = ICacheROM0Ptr;
                                runState->ICachePtr = (IntPtr)ICacheROM0Ptr;
                            }
                            else if (newRAM == RAM.EE_EXPANSION_RAM)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM.");
                                ICache = EE_EXPANSION_Cache;
                                XCache = EE_EXPANSION_XCache;
                                ICachePtr = ICacheExpansionPtr;
                                runState->ICachePtr = (IntPtr)ICacheExpansionPtr;
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE went rogue and leaped into unknown memory.");
                                return InvalidExecutionMemory;
                            }

                            execRAM = newRAM;
                            tlb.TranslateAddress((uint)runState->GlobalNewAddress, ref execMem);
                            runState->BaseAddress = runState->NewBaseAddress;
                        }
                        runState->GlobalAddress = runState->GlobalNewAddress;

                        execRAM = newRAM;
                        runState->BaseAddress = runState->NewBaseAddress;

                        runState->GlobalIndex = runState->GlobalNewIndex;

                        runState->isBranching = 0;

                        break;
                    default:
                        return -1;
                }

                cyclesRan++;

            }

            return cyclesRan;
        }

        public int Exec1(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return InvalidExecutionMemory;

            int rt;

            if (runState->pendingInterrupt && unchecked((int)(CPr[9] - runState->InterruptExecCount)) >= 0)
                CheckInterrupts();

            byte doJump;
            doJump = runState->isBranching;

            isReadOrWrite = false;

            if ((uint)runState->GlobalIndex >= execRAM.Length)
            {
                var exc = EXC_AddressError_LoadFetch;
                if (breakOnException) return exc;
                return ProcessException(exc);
            }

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


            if (raw32 > 0)
            {
                if (icache.u32 != raw32)
                {
                    icache.iIndex = runState->GlobalIndex;
                    runState->recacheCounter++;

                    icache.isPolling = false;

                    icache.Index = (short)R5900.Fetch(raw32);
                    if (icache.Index == -1) return UnknownInstruction;
                    if (icache.Index == -2)
                    {
                        icache.MacroIndex = (short)MacroAsm.Fetch(raw32);
                        if (icache.MacroIndex < 0)
                            return UnknownInstruction;
                        if (MacroAsm.FetchRegs(raw32, icache.MacroIndex, ref icache, runState->BaseAddress) < 0)
                            return UnknownInstruction;
                        xcache.MacroExec = VectorUnit0.MacroTable[icache.MacroIndex];
                    }

                    if (icache.Index >= 0)
                    {
                        xcache.Exec = ExecTable[icache.Index];

                        if (R5900.Instructions[icache.Index].RegisterCount > 0)
                            R5900.FetchRegs(raw32, icache.Index, (R5900.ICacheEntry*)Unsafe.AsPointer(ref icache), runState->BaseAddress);
                    }

                    icache.u32 = raw32;

                    //icache.MiniJitExec = MiniJIT.Recompile(ref icache);
                }

                if (icache.Index == -2)
                {
                    rt = VectorUnit0.MacroTable[icache.MacroIndex](this, VectorUnit0, ref icache);
                    if (rt == PX86.PS2Emulator.VU.VU0.VU0.MacroInterlockPending)
                        return 0;
                    // See the other MacroTable dispatch site above for why this is needed,
                    // and for why VDIV/VSQRT/VRSQRT get their real 7/7/13-cycle cost here.
                    int macroIdx2 = icache.MacroIndex;
                    VectorUnit0.AdvanceFlagCycle(
                        macroIdx2 == global::PX86.OpIndexes.ASM_MACRO_VDIV ||
                        macroIdx2 == global::PX86.OpIndexes.ASM_MACRO_VSQRT ? 7 :
                        macroIdx2 == global::PX86.OpIndexes.ASM_MACRO_VRSQRT ? 13 : 1);
                    macroCounter++;
                }
                else
                {
                    rt = xcache.Exec(this, ref icache);
                    //rt = icache.MiniJitExec(this, ref icache);
                }

                if (rt < 0)
                    return breakOnException ? rt : (ProcessException(rt));
            }

            //VectorUnit0.Tick();
            //VectorUnit1.Tick();

            switch (doJump)
            {
                case 0:
                    // Increment COUNT
                    CPr[9]++;

                    // Update RANDOM (cycles 8 → 47)
                    CPr[1]--;
                    if (CPr[1] < 8)
                        CPr[1] = 47;

                    runState->GlobalIndex += 1;
                    return 0;
                case 1: //------------------------------------------------- Branch
                    // Increment COUNT
                    CPr[9]++;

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

                    return 0;
                case 2: //------------------------------------------------- Jump
                    // Increment COUNT
                    CPr[9]++;

                    if (execRAM != newRAM)
                    {
                        if (newRAM == RAM.EE)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to EE RAM.");
                            ICache = EE_RAM_Cache;
                            XCache = EE_RAM_XCache;
                            ICachePtr = ICacheRAMPtr;
                            runState->ICachePtr = (IntPtr)ICacheRAMPtr;
                        }
                        else if (newRAM == RAM.ROM0)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0");
                            ICache = EE_ROM0_Cache;
                            XCache = EE_ROM0_XCache;
                            ICachePtr = ICacheROM0Ptr;
                            runState->ICachePtr = (IntPtr)ICacheROM0Ptr;
                        }
                        else if (newRAM == RAM.EE_EXPANSION_RAM)
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM.");
                            ICache = EE_EXPANSION_Cache;
                            XCache = EE_EXPANSION_XCache;
                            ICachePtr = ICacheExpansionPtr;
                            runState->ICachePtr = (IntPtr)ICacheExpansionPtr;
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE went rogue and leaped into unknown memory.");
                            return InvalidExecutionMemory;
                        }

                        execRAM = newRAM;
                        tlb.TranslateAddress((uint)runState->GlobalNewAddress, ref execMem);
                        runState->BaseAddress = runState->NewBaseAddress;
                    }

                    runState->GlobalAddress = runState->GlobalNewAddress;

                    execRAM = newRAM;
                    runState->BaseAddress = runState->NewBaseAddress;

                    runState->GlobalIndex = runState->GlobalNewIndex;

                    runState->isBranching = 0;

                    if (runState->pendingInterrupt)
                        CheckInterrupts();

                    return 0;
                default:
                    return -1;
            }
        }
    }
}
