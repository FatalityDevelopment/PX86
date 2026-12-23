using PX86.GCEmulator.Memory;
using Assembly = PX86.Gekko;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        public bool startRec;
        private uint workloadSample;

        public long RunX(long cycles, SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (runState == null)
                return HardwareUnavailable;

            // One epoch per execution slice. Each RAM store updates one page stamp.
            ++RAM.GX_RAM_WRITE_EPOCH;
            long cyclesRan = 0;
            while (cyclesRan < cycles)
            {
                uint traceMode = *MSR & 0x600;
                runState->ExceptionCause = 0;
                runState->BranchInstruction = false;
                runState->SuppressTrace = false;

                if ((*MSR & 0x8000) != 0 && (InterruptPending || runState->DecrementerPending))
                {
                    if (InterruptPending)
                        ProcessException(EXC_External, runState->BaseAddress + (runState->GlobalIndex << 2));
                    else
                    {
                        runState->DecrementerPending = false;
                        ProcessException(EXC_Decrementer, runState->BaseAddress + (runState->GlobalIndex << 2));
                    }
                    cyclesRan++;
                    continue;
                }

                if (!runState->MappingValid || runState->ExecPage != runState->GlobalIndex >> 10)
                {
                    uint address = runState->BaseAddress + (runState->GlobalIndex << 2);
                    int translated = tlb.Translate(address, false, true, out TLB.MapEntry mapping, out uint offset);
                    if (translated != 0)
                    {
                        ProcessException(translated, address);
                        cyclesRan++;
                        continue;
                    }
                    if (mapping.ramType > TLB.RAM_TYPE_CACHED)
                    {
                        LastError = $"Gekko cannot execute hardware registers at 0x{address:X8}.";
                        return HardwareUnavailable;
                    }

                    execRAM = tlb.tableHandles[mapping.backingIndex].backing32;
                    ICache = RegionCaches[mapping.backingIndex];
                    XCache = RegionXCaches[mapping.backingIndex];
                    selectedCodePointer = execRAM;
                    selectedCodeLength = tlb.tableHandles[mapping.backingIndex].words;
                    selectedInstructionPointer = mapping.backingIndex switch
                    {
                        0 => GEKKO_RAM_Cache,
                        1 => GEKKO_ROM_Cache,
                        _ => GEKKO_LOCKED_Cache
                    };
                    selectedExecutionPointer = mapping.backingIndex switch
                    {
                        0 => GEKKO_RAM_XCache,
                        1 => GEKKO_ROM_XCache,
                        _ => GEKKO_LOCKED_XCache
                    };
                    runState->BaseAddress = mapping.vBase;
                    runState->GlobalIndex = (address - mapping.vBase) >> 2;
                    runState->ExecPage = runState->GlobalIndex >> 10;
                    runState->PhysicalPage = (mapping.pBase + offset) >> 12;
                    runState->MappingValid = true;
                }

                if (runState->GlobalIndex >= selectedCodeLength)
                {
                    LastError = $"Gekko instruction index out of mapped backing: 0x{runState->GlobalIndex:X8}.";
                    return HardwareUnavailable;
                }
                uint raw32 = selectedCodePointer[runState->GlobalIndex];
                if (sRec != null)
                {
                    uint address = runState->BaseAddress + (runState->GlobalIndex << 2);
                    sRec.Tick(1, address, raw32);
                    if (startRec)
                    {
                        sRec.Start(sRecLoopMode, sRecAllowInts, address, raw32);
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

                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = Breakpoints + (selectedInstructionPointer + runState->GlobalIndex - GEKKO_RAM_Cache);
                    if (breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {runState->BaseAddress + (runState->GlobalIndex << 2):X8}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    if (Traced)
                    {
                        uint address = runState->BaseAddress + (runState->GlobalIndex << 2);
                        if (address != traceRepeat) Program.instance!.Grpc.Executed(0, address);
                        traceRepeat = 1;
                    }
                }
                ref Assembly.ICacheEntry instruction = ref selectedInstructionPointer[runState->GlobalIndex];
                ref XCacheEntry execution = ref selectedExecutionPointer[runState->GlobalIndex];

                if (instruction.Width != 4 || instruction.Raw32 != raw32)
                {
                    int index = Assembly.Fetch(raw32);
                    if (index < 0)
                    {
                        runState->ExceptionCause = 0x00080000;
                        ProcessException(EXC_Program, runState->BaseAddress + (runState->GlobalIndex << 2));
                        cyclesRan++;
                        continue;
                    }
                    if (Assembly.FetchRegs(raw32, index, &selectedInstructionPointer[runState->GlobalIndex]) != 4)
                    {
                        LastError = $"Gekko failed to decode instruction 0x{raw32:X8} at 0x{runState->BaseAddress + (runState->GlobalIndex << 2):X8}.";
                        return HardwareUnavailable;
                    }
                    if (ExecTable[index] == null)
                    {
                        LastError = $"Gekko instruction 0x{raw32:X8} has no executable hardware implementation.";
                        return HardwareUnavailable;
                    }
                    execution.Exec = ExecTable[index];
                    runState->DecodeMisses++;
                    if (SystemMetrics.Enabled) SystemMetrics.GekkoDecoded++;
                }

                if (SystemMetrics.Enabled && ++workloadSample == 127)
                {
                    workloadSample = 0;
                    // One opcode in 127: instrumentation stays inexpensive even
                    // in the interpreter's hottest path. Counts are estimates.
                    int index = instruction.Index;
                    if (index is >= Assembly.OpIndexes.ASM_PSQ_L and <= Assembly.OpIndexes.ASM_PS_SUM1)
                        SystemMetrics.GekkoPaired++;
                    else if (index is >= Assembly.OpIndexes.ASM_FABS and <= Assembly.OpIndexes.ASM_FSUBS)
                        SystemMetrics.GekkoFloating++;
                    else if (index is >= Assembly.OpIndexes.ASM_LBZ and <= Assembly.OpIndexes.ASM_LWZX)
                        SystemMetrics.GekkoLoads++;
                    else if (index is >= Assembly.OpIndexes.ASM_STB and <= Assembly.OpIndexes.ASM_STWX)
                        SystemMetrics.GekkoStores++;
                }
                runState->BranchTaken = false;
                int result = execution.Exec(this, ref instruction);
                if (result != 0)
                {
                    if (result < 0 && Traced) traceRepeat = runState->BaseAddress + (runState->GlobalIndex << 2);
                    // Leave the load and its destination uncommitted. Hardware
                    // advances after RunX returns; the cached handler resumes it.
                    if (result == HardwarePending)
                    {
                        if (SystemMetrics.Enabled) SystemMetrics.GekkoHardwarePending++;
                        return cyclesRan;
                    }
                    if (result < 0)
                        return result;
                    ProcessException(result, runState->BaseAddress + (runState->GlobalIndex << 2));
                    cyclesRan++;
                    continue;
                }

                if (!runState->BranchTaken)
                    runState->GlobalIndex++;

                if (!runState->SuppressTrace && ((traceMode & 0x400) != 0 || ((traceMode & 0x200) != 0 && runState->BranchInstruction)))
                {
                    uint next = runState->BaseAddress + (runState->GlobalIndex << 2);
                    ProcessException(EXC_Trace, next);
                    cyclesRan++;
                    continue;
                }

                cyclesRan++;
                runState->Cycles++;
                if (++runState->TimeBasePhase == 12)
                {
                    runState->TimeBasePhase = 0;
                    runState->TimeBase++;
                    if (SPr[DEC]-- == 0)
                        runState->DecrementerPending = true;
                }
            }
            return cyclesRan;
        }
    }
}
