#nullable disable
using System;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.ARMv3;
using ICacheEntry = PX86.ARMv3.ICacheEntry;
using SharedJIT = PX86.SEGADreamcastEmulator.SH4.JITx86;
using static global::PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator.ARM7.Recompiler
{
    public static unsafe partial class JITx86_ARM7
    {
        // Host registers of the chain, and what the builder tracks while it emits a block. Guest
        // registers live in the bank between instructions.
        public sealed class X64RegPlan
        {
            public const X64Reg Bank = X64Reg.RBX;          // RAM.CPU_REGISTERS_ARM7
            public const X64Reg Flags = X64Reg.RBP;         // NZCV as LAHF and SETO leave them
            public const X64Reg RunState = X64Reg.RSI;
            public const X64Reg CodeWords = X64Reg.RDI;     // one byte per word of wave memory
            public const X64Reg WaveRam = X64Reg.R12;
            public const X64Reg Cache = X64Reg.R13;         // ICache[0]
            public const X64Reg Retired = X64Reg.R14;
            public const X64Reg Budget = X64Reg.R15;        // clocks left in this slice

            // Flags: N bit 15, Z bit 14, C bit 8 (ARM sense: set = no borrow), V bit 0.
            public const int FlagN = 0x8000, FlagZ = 0x4000, FlagC = 0x100, FlagV = 1;

            public static int RegOffset(int register) => register * 4;

            // Where blocks leave to (X86ChainInit).
            public long ChainLinkPtr, NormalChainLinkPtr, StaticBranchChainLinkPtr;

            // Clocks and opcodes retired since they were last taken off the budget: settled at every
            // label something jumps to and wherever control leaves the block.
            public int PendingClocks, PendingRetired;

            // What an instruction's rare path, emitted after the block, starts from.
            public struct InstructionState
            {
                internal int Index, Clocks, PendingClocks, PendingRetired;
            }
            public InstructionState Current;

            public void Begin(int index, int clocks)
            {
                CurrentInstructionIndex = index;
                CurrentClocks = clocks;
                Current = new InstructionState { Index = index, Clocks = clocks, PendingClocks = PendingClocks, PendingRetired = PendingRetired };
            }

            public void Resume(in InstructionState state)
            {
                CurrentInstructionIndex = state.Index;
                CurrentClocks = state.Clocks;
                PendingClocks = state.PendingClocks;
                PendingRetired = state.PendingRetired;
            }

            public void ResetChainDefaults()
            {
                ChainLinkPtr = _chainLinkPtr;
                NormalChainLinkPtr = _normalChainLinkPtr;
                StaticBranchChainLinkPtr = _staticBranchChainLinkPtr;
                PendingClocks = PendingRetired = 0;
            }

            public int CurrentInstructionIndex;
            public int CurrentClocks;
            public uint Address => (uint)CurrentInstructionIndex << 2;
            // R15 as an operand: two opcodes ahead.
            public uint ProgramCounter => Address + 8;
            public int Next => CurrentInstructionIndex + 1;
        }
    }
}
