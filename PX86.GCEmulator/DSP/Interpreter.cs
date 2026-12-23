using Assembly = PX86.DSP16;
using PX86.GCEmulator.Memory;
using ICacheEntry = PX86.DSP16.ICacheEntry;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public long RunX(long cycles)
        {
            long cyclesRan = 0;
            int selectedBacking = -1;
            ushort[] selectedWords = [];
            ushort* selectedWordPointer = null;
            ICacheEntry* selectedInstructions = null;
            XCacheEntry* selectedExecutors = null;
            int selectedLength = 0;
            while (cyclesRan < cycles)
            {
                // Hardware control and interrupt masks are sampled once at
                // each DSP instruction boundary; writes during an instruction
                // become visible to the following instruction.
                uint control = RAM.HW_REGS[HWController.DSPInterface.CONTROL];
                ushort status = R[SR];
                if ((control & 4) != 0)
                    return cyclesRan;

                if ((control & 2) != 0 && (status & 0x800) != 0)
                {
                    int interruptResult = ProcessException(EXC_External);
                    if (interruptResult != 0)
                        return interruptResult;
                }
                else if (runState->PendingExceptions != 0 && (status & 0x200) != 0)
                {
                    // The highest pending vector wins. Internal exceptions wait
                    // for an instruction boundary and preserve the external mask.
                    int vector = (31 - System.Numerics.BitOperations.LeadingZeroCount(runState->PendingExceptions)) * 2;
                    int interruptResult = ProcessException(vector);
                    if (interruptResult != 0)
                        return interruptResult;
                }

                ushort address = unchecked((ushort)(runState->BaseAddress + runState->GlobalIndex));
                int backing = runState->BackingIndex;
                if (backing != selectedBacking)
                {
                    if (backing >= 0 && backing < 2)
                    {
                        selectedWords = tlb.dspBackings[backing];
                        selectedWordPointer = (ushort*)tlb.dspHandles[backing].AddrOfPinnedObject();
                        selectedInstructions = backing == 0 ? ramInstructions : romInstructions;
                        selectedExecutors = backing == 0 ? ramExecutors : romExecutors;
                        selectedLength = selectedWords.Length;
                        selectedBacking = backing;
                    }
                    else
                        selectedLength = 0;
                }
                if (runState->GlobalIndex >= selectedLength)
                {
                    SetExecutionAddress(address);
                    backing = runState->BackingIndex;
                    if (backing < 0 || backing > 1)
                    {
                        LastError = $"Unmapped DSP instruction address: 0x{address:X4}.";
                        return HardwareUnavailable;
                    }
                    selectedWords = tlb.dspBackings[backing];
                    selectedWordPointer = (ushort*)tlb.dspHandles[backing].AddrOfPinnedObject();
                    selectedInstructions = backing == 0 ? ramInstructions : romInstructions;
                    selectedExecutors = backing == 0 ? ramExecutors : romExecutors;
                    selectedLength = selectedWords.Length;
                    selectedBacking = backing;
                    if (runState->GlobalIndex >= selectedLength)
                    {
                        LastError = $"Unmapped DSP instruction address: 0x{address:X4}.";
                        return HardwareUnavailable;
                    }
                }
                int offset = runState->GlobalIndex;
                if (BreakpointCount != 0)
                {
                    BreakpointEntry* breakpoint = Breakpoints + (backing << 12) + offset;
                    if (breakpoint->OpType != 0)
                    {
                        if ((breakpoint->Flags & (byte)BPFlags.RemoteCallback) == 0)
                            ConsoleOutput.PrintLine(BPCColor, $"[BREAKPOINT] Marker Hit: {address:X4}");
                        int brt = HandleBreakpoint(breakpoint);
                        if (brt < 0) return brt;
                    }
                    if (Traced) Program.instance!.Grpc.Executed(1, address);
                }
                ref ICacheEntry instruction = ref selectedInstructions[offset];
                ref XCacheEntry execution = ref selectedExecutors[offset];
                ushort raw = selectedWordPointer[offset];
                if (instruction.Width == 0 || instruction.Raw0 != raw ||
                    (instruction.Width == 2 &&
                    (offset + 1 >= selectedLength || instruction.Raw1 != selectedWordPointer[offset + 1])))
                {
                    int index = Assembly.Fetch(raw);
                    if (index < 0)
                    {
                        LastError = $"Unknown DSP instruction 0x{selectedWords[offset]:X4} at 0x{address:X4}.";
                        return UnknownInstruction;
                    }
                    if (Assembly.FetchRegs(selectedWords, offset, index, &selectedInstructions[offset]) < 0)
                    {
                        LastError = $"Incomplete DSP instruction fetch at 0x{address:X4}.";
                        return HardwareUnavailable;
                    }
                    if (ExecTable[index] == null ||
                        (instruction.ExtIndex != 0 && ExtensionExecTable[instruction.ExtIndex] == null))
                    {
                        instruction.Width = 0;
                        LastError = $"DSP instruction 0x{selectedWords[offset]:X4} at 0x{address:X4} has no executable hardware implementation.";
                        return HardwareUnavailable;
                    }
                    execution.Exec = ExecTable[index];
                    execution.ExtensionExec = ExtensionExecTable[instruction.ExtIndex];
                    runState->DecodeMisses++;
                }

                // Instruction DMA can invalidate this cache entry during its
                // execution. Retire the width fetched before the write.
                int width = instruction.Width;
                BranchTaken = false;
                if (execution.ExtensionExec == null)
                {
                    int result = execution.Exec(this, ref instruction);
                    if (result != 0)
                        return result;
                }
                else
                {
                    ExtensionResult extension = default;
                    int extensionResult = execution.ExtensionExec(this, ref instruction, ref extension);
                    if (extensionResult != 0)
                        return extensionResult;
                    int result = execution.Exec(this, ref instruction);
                    if (result != 0)
                        return result;

                    // Both operations read the old registers. A shared destination
                    // receives the bitwise OR of their results on the DSP write bus.
                    for (int i = 0; i < extension.Count; i++)
                    {
                        uint write = extension.Writes[i];
                        int register = (int)(write >> 16);
                        R[register] = (ushort)(write |
                            ((instruction.PrimaryWriteMask & (1u << register)) != 0 ? R[register] : 0u));
                    }
                }

                // The loop comparison uses the final fetched word, including the
                // immediate of a two-word instruction. Stack tops are guest registers.
                while (RAM.DSP_STACK_DEPTH[2] != 0 && RAM.DSP_STACK_DEPTH[3] != 0 &&
                    R[15] != 0 && (ushort)(address + width - 1) == R[14])
                {
                    if (RAM.DSP_STACK_DEPTH[0] == 0)
                    {
                        LastError = "DSP loop return stack underflow.";
                        return StackFault;
                    }
                    R[15]--;
                    if (R[15] != 0)
                    {
                        Branch(R[12]);
                        break;
                    }
                    else
                    {
                        R[12] = RAM.DSP_STACKS[--RAM.DSP_STACK_DEPTH[0]];
                        R[14] = RAM.DSP_STACKS[16 + --RAM.DSP_STACK_DEPTH[2]];
                        R[15] = RAM.DSP_STACKS[24 + --RAM.DSP_STACK_DEPTH[3]];
                    }
                }
                if (!BranchTaken)
                    runState->GlobalIndex = unchecked((ushort)(runState->GlobalIndex + width));
                runState->Cycles++;
                cyclesRan++;
            }
            return cyclesRan;
        }
    }
}
