#nullable disable
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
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
        // Entry points of the chain image.
        private static long _chainLinkPtr;              // after a register jump, or an opcode that asks for the link
        private static long _normalChainLinkPtr;        // the block ran off its end
        private static long _staticBranchChainLinkPtr;  // a branch to a known instruction
        private static long _chainInterpretPtr;     // the opcode at GlobalIndex is the interpreter's
        private static long _chainWriteStatusPtr;   // CPSR = EAX, with the register banks; volatile registers only
        private static long _chainLoad32Ptr, _chainLoad8Ptr;    // EAX = bus read of EDX
        private static long _chainStore32Ptr, _chainStore8Ptr;  // bus write of EAX to EDX

        internal const int RunStateGlobalIndexOffset = 0x10;
        internal const int RunStateFIQLineOffset = 0x19;
        internal const int RunStateSpsrOffset = 0x28;
        private const int RunStateCycleOffset = 0x00, RunStateCountOffset = 0x08;
        internal const int StatusOffset = CPSR_SLOT * 4;

        // Frame of RunX86Chain: 0-31 is the home area of the calls it makes.
        private const int ChainStartRsp = 32;       // the budget the published clock stands for
        private const int ChainBudgetRsp = 48;      // the whole slice
        internal const int ChainScratchRsp = 40, ChainAddressRsp = 44;
        private const int ChainFrameBytes = 56;     // 8 mod 16 after eight pushes: aligned at every call

        // Per mode (CPSR bits 4-0): the bank slot of its R13 and of its SPSR (0: none).
        private static readonly byte* _modeBanks = (byte*)NativeMemory.AllocZeroed(64);

        private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, RDX = X64Reg.RDX, RSP = X64Reg.RSP;
        private const X64Reg R8 = X64Reg.R8, R9 = X64Reg.R9, R10 = X64Reg.R10, R11 = X64Reg.R11;

        internal static void InitializeX86Chain(ARM7 cpu)
        {
            for (int mode = 0; mode < 32; mode++)
            {
                (_modeBanks[mode], _modeBanks[32 + mode]) = (uint)mode switch
                {
                    MODE_FIQ => ((byte)(FIQ_BANK + 5), (byte)SPSR_FIQ), MODE_SVC => ((byte)BANK_SVC, (byte)SPSR_SVC),
                    MODE_ABT => ((byte)BANK_ABT, (byte)SPSR_ABT), MODE_IRQ => ((byte)BANK_IRQ, (byte)SPSR_IRQ),
                    MODE_UND => ((byte)BANK_UND, (byte)SPSR_UND), _ => ((byte)BANK_USR, (byte)0)
                };
            }

            X64Emitter x = new X64Emitter();
            var labels = new SortedList<int, string>();
            X64Reg state = X64RegPlan.RunState, bank = X64RegPlan.Bank, budget = X64RegPlan.Budget;

            //=============================================================== Entry
            // Windows x64: RCX = clocks.
            labels[0] = "entry";
            X64Reg[] saved = { X64Reg.RBX, X64Reg.RBP, X64Reg.RSI, X64Reg.RDI, X64Reg.R12, X64Reg.R13, X64Reg.R14, X64Reg.R15 };
            foreach (X64Reg r in saved) { x.Push(r); x.RecordUnwindPush(r); }
            x.SubRspImm32(ChainFrameBytes);
            x.RecordUnwindStackAllocation(ChainFrameBytes);
            x.MovReg32Reg32(budget, RCX);
            x.MovMem32(RSP, ChainStartRsp, RCX);
            x.MovMem32(RSP, ChainBudgetRsp, RCX);
            x.MovReg64Imm64(bank, (long)cpu.GPr);
            x.MovReg64Imm64(state, (long)cpu.runState);
            x.MovReg64Imm64(X64RegPlan.CodeWords, (long)CodeWords);
            x.MovReg64Imm64(X64RegPlan.WaveRam, (long)_waveWords);
            x.MovReg64Imm64(X64RegPlan.Cache, (long)_icache);
            x.Xor32RegReg(X64RegPlan.Retired, X64RegPlan.Retired);
            x.Mov32(RAX, bank, StatusOffset);
            X86BlockEmitter.EmitLoadFlags(x);


            //=============================================================== Links
            // GlobalIndex names the next instruction: the clocks, the FIQ, then its block. Each kind of
            // exit has its own copy, and so its own indirect jump.
            var budgetReached = new List<int>();
            var attention = new List<int>();
            var gatesFailed = new List<int>();
            int dispatch = 0;
            int EmitLink(string name)
            {
                int at = x.Position;
                labels[at] = name;
                x.Test32RegReg(budget, budget);
                budgetReached.Add(x.JleRel32Placeholder());
                x.CmpMem8Imm8(state, RunStateFIQLineOffset, 0);
                attention.Add(x.JnzRel32Placeholder());
                dispatch = x.Position;
                x.Mov32(R9, state, RunStateGlobalIndexOffset);
                x.And32Imm(R9, WordMask);
                x.Shl64Imm(R9, ICacheEntryShift);
                x.Add64RegReg(R9, X64RegPlan.Cache);
                // All four gates set is exactly 0x01010101 in the dword they share.
                x.CmpMem32Imm32(R9, ICacheCacheValidOffset, 0x01010101);
                gatesFailed.Add(x.JnzRel32Placeholder());
                x.JmpMem(R9, ICacheDelegatePtrOffset);
                return at;
            }
            int chainLink = EmitLink("ChainLink");
            int normalChainLink = EmitLink("NormalChainLink");
            int staticBranchChainLink = EmitLink("StaticBranchChainLink");

            labels[x.Position] = "recompile";
            foreach (int jump in gatesFailed) x.PatchRel32(jump, x.Position);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged[Cdecl]<int>)&NativeRecompile);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);
            int cannotJit = x.JmpRel32Placeholder();

            // FIQ: to FIQ mode with IRQ and FIQ masked, the old CPSR in its SPSR, the return address
            // in its LR, vector 0x1C; three clocks, and the handler's first opcode runs whatever is
            // left of the slice.
            labels[x.Position] = "interrupt";
            foreach (int jump in attention) x.PatchRel32(jump, x.Position);
            x.TestMem32Imm32(bank, StatusOffset, (int)F);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);
            X86BlockEmitter.EmitReadStatus(x);
            x.MovMem32(RSP, ChainScratchRsp, RAX);
            x.And32Imm(RAX, ~0x1F);
            x.Or32Imm(RAX, (int)(MODE_FIQ | I | F));
            int callWriteStatus = x.CallRel32Placeholder();
            x.Mov64(RCX, state, RunStateSpsrOffset);
            x.Mov32(RDX, RSP, ChainScratchRsp);
            x.MovMem32(RCX, 0, RDX);
            x.Mov32(RCX, state, RunStateGlobalIndexOffset);
            x.Shl32Imm(RCX, 2);
            x.Add32Imm(RCX, 4);
            x.MovMem32(bank, X64RegPlan.RegOffset(LR), RCX);
            x.MovMem32Imm32(state, RunStateGlobalIndexOffset, 0x1C >> 2);
            x.Sub32Imm(budget, 3);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            //=============================================================== Exit
            void PublishState()
            {
                x.Mov32(R8, RSP, ChainStartRsp);
                x.Sub32RegReg(R8, budget);
                x.Add64(R8, state, RunStateCycleOffset);
                x.MovMem64(state, RunStateCycleOffset, R8);
                x.Add64(X64RegPlan.Retired, state, RunStateCountOffset);
                x.MovMem64(state, RunStateCountOffset, X64RegPlan.Retired);
                X86BlockEmitter.EmitReadStatus(x);
                x.MovMem32(bank, StatusOffset, RAX);
                x.Mov32(RCX, state, RunStateGlobalIndexOffset);
                x.Shl32Imm(RCX, 2);
                x.MovMem32(bank, X64RegPlan.RegOffset(PC), RCX);
            }
            int exit = x.Position;
            labels[exit] = "exit";
            foreach (int jump in budgetReached) x.PatchRel32(jump, exit);
            PublishState();
            int leave = x.JmpRel32Placeholder();

            // The opcode at GlobalIndex is the interpreter's: a breakpoint's, an undefined one, or an
            // access it reports. It runs that one opcode.
            int interpret = x.Position;
            labels[interpret] = "interpreter";
            x.PatchRel32(cannotJit, interpret);
            PublishState();
            x.MovReg32Imm32(RCX, 1);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged[Cdecl]<int, int>)&InterpreterFallback);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            int interpreterError = x.JlRel32Placeholder();
            x.Sub32RegReg(budget, RAX);
            x.MovMem32(RSP, ChainStartRsp, budget);
            x.Xor32RegReg(X64RegPlan.Retired, X64RegPlan.Retired);
            x.Mov32(RAX, bank, StatusOffset);
            X86BlockEmitter.EmitLoadFlags(x);
            x.PatchRel32(x.JmpRel32Placeholder(), chainLink);

            x.PatchRel32(leave, x.Position);
            x.Mov32(RAX, RSP, ChainBudgetRsp);
            x.Sub32RegReg(RAX, budget);
            x.PatchRel32(interpreterError, x.Position);
            x.AddRspImm32(ChainFrameBytes);
            for (int i = saved.Length - 1; i >= 0; i--) x.Pop(saved[i]);
            x.Ret();

            //=============================================================== Status and banks
            int writeStatus = x.Position;
            labels[writeStatus] = "WriteStatus";
            x.PatchRel32(callWriteStatus, writeStatus);
            x.Mov32(RCX, bank, StatusOffset);
            x.And32Imm(RCX, 0x1F);
            x.MovReg32Reg32(RDX, RAX);
            x.And32Imm(RDX, 0x1F);
            x.Cmp32RegReg(RCX, RDX);
            int sameMode = x.JzRel32Placeholder();
            void MoveHigh(int to, int from)
            {
                // R8-R12.
                for (int k = 0; k < 4; k += 2)
                {
                    x.Mov64(R11, bank, (from + k) * 4);
                    x.MovMem64(bank, (to + k) * 4, R11);
                }
                x.Mov32(R11, bank, (from + 4) * 4);
                x.MovMem32(bank, (to + 4) * 4, R11);
            }
            x.Cmp32Imm(RCX, (int)MODE_FIQ);
            int notFromFiq = x.JnzRel32Placeholder();
            MoveHigh(FIQ_BANK, 8);
            MoveHigh(8, USR_HIGH);
            int highDone = x.JmpRel32Placeholder();
            x.PatchRel32(notFromFiq, x.Position);
            x.Cmp32Imm(RDX, (int)MODE_FIQ);
            int notToFiq = x.JnzRel32Placeholder();
            MoveHigh(USR_HIGH, 8);
            MoveHigh(8, FIQ_BANK);
            x.PatchRel32(highDone, x.Position);
            x.PatchRel32(notToFiq, x.Position);
            x.MovReg64Imm64(R10, (long)_modeBanks);
            x.Movzx32FromMem8BaseIndex(R8, R10, RCX);
            x.Movzx32FromMem8BaseIndex(R9, R10, RDX);
            x.Cmp32RegReg(R8, R9);
            int sameBank = x.JzRel32Placeholder();
            x.Lea64BaseIndexScale4(R8, bank, R8);
            x.Lea64BaseIndexScale4(R9, bank, R9);
            x.Mov64(R11, bank, X64RegPlan.RegOffset(SP));
            x.MovMem64(R8, 0, R11);
            x.Mov64(R11, R9, 0);
            x.MovMem64(bank, X64RegPlan.RegOffset(SP), R11);
            x.PatchRel32(sameBank, x.Position);
            x.Movzx32FromMem8BaseIndexDisp(RDX, R10, RDX, 32);
            x.Xor32RegReg(RCX, RCX);
            x.Test32RegReg(RDX, RDX);
            int noSpsr = x.JzRel32Placeholder();
            x.Lea64BaseIndexScale4(RCX, bank, RDX);
            x.PatchRel32(noSpsr, x.Position);
            x.MovMem64(state, RunStateSpsrOffset, RCX);
            x.PatchRel32(sameMode, x.Position);
            x.MovMem32(bank, StatusOffset, RAX);
            X86BlockEmitter.EmitLoadFlags(x);
            x.Ret();

            //=============================================================== Bus accesses
            // Entered by CALL from an opcode's rare path: devices, misaligned words, and stores into
            // words that hold code.
            void CallDevice(long target)
            {
                x.SubRspImm8(40);
                x.MovReg64Imm64(R10, target);
                x.CallReg(R10);
                x.AddRspImm8(40);
                x.Ret();
            }
            int Load(bool word, long device, string name)
            {
                int at = x.Position;
                labels[at] = name;
                if (word) x.And32Imm(RDX, ~3);
                x.Test32Imm(RDX, WaveDeviceBit);
                int toDevice = x.JnzRel32Placeholder();
                x.And32Imm(RDX, RAM.SIZE_AICA_RAM - 1);
                if (word) x.Mov32BaseIndex(RAX, X64RegPlan.WaveRam, RDX); else x.Movzx32FromMem8BaseIndex(RAX, X64RegPlan.WaveRam, RDX);
                x.Ret();
                x.PatchRel32(toDevice, x.Position);
                x.MovReg32Reg32(RCX, RDX);
                CallDevice(device);
                return at;
            }
            int Store(bool word, long device, string name)
            {
                int at = x.Position;
                labels[at] = name;
                if (word) x.And32Imm(RDX, ~3);
                x.Test32Imm(RDX, WaveDeviceBit);
                int toDevice = x.JnzRel32Placeholder();
                x.And32Imm(RDX, RAM.SIZE_AICA_RAM - 1);
                if (word) x.MovMem32BaseIndex(X64RegPlan.WaveRam, RDX, RAX); else x.MovMem8FromReg8BaseIndex(X64RegPlan.WaveRam, RDX, RAX);
                x.MovReg32Reg32(RCX, RDX);
                x.Shr32Imm(RCX, 2);
                x.MovReg32Imm32(RDX, 1);
                x.JmpAbsoluteRel32((long)_invalidateRange);     // returns to the opcode
                x.PatchRel32(toDevice, x.Position);
                x.MovReg32Reg32(RCX, RDX);
                x.MovReg32Reg32(RDX, RAX);
                CallDevice(device);
                return at;
            }
            int load32 = Load(true, (long)(delegate* unmanaged[Cdecl]<uint, uint>)&NativeLoad32, "Load32");
            int load8 = Load(false, (long)(delegate* unmanaged[Cdecl]<uint, uint>)&NativeLoad8, "Load8");
            int store32 = Store(true, (long)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeStore32, "Store32");
            int store8 = Store(false, (long)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeStore8, "Store8");

            IntPtr code = PlaceImage(x);
            SharedJIT.JITx86ExecutableMemory.NameRegionLabels(code, "ARM7 chain", [.. labels.Values], [.. labels.Keys]);
            _chainLinkPtr = (long)code + chainLink;
            _normalChainLinkPtr = (long)code + normalChainLink;
            _staticBranchChainLinkPtr = (long)code + staticBranchChainLink;
            _chainInterpretPtr = (long)code + interpret;
            _chainWriteStatusPtr = (long)code + writeStatus;
            _chainLoad32Ptr = (long)code + load32;
            _chainLoad8Ptr = (long)code + load8;
            _chainStore32Ptr = (long)code + store32;
            _chainStore8Ptr = (long)code + store8;
            cpu.RunX86Chain = (delegate* unmanaged<long, int>)code;
        }

        // The sound bus decodes A23-A0; A23 selects the AICA registers.
        internal const int WaveDeviceBit = 0x00800000;

        //=================================================================== Managed side
        // Only the compiler and the AICA's registers are managed.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int InterpreterFallback(int clocks) => (int)_arm7.RunX(clocks);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeRecompile()
        {
            int index = _arm7.runState->GlobalIndex & WordMask;
            if (!EnsureDecoded(index).canJIT)
                return 0;
            RecompileNativeCore(index);
            return 1;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static uint NativeLoad32(uint address)
        {
            _arm7.tlb.TLB_Read(address, 32, out uint value);
            return value;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static uint NativeLoad8(uint address)
        {
            _arm7.tlb.TLB_Read(address, 8, out uint value);
            return value;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeStore32(uint address, uint value) => _arm7.tlb.TLB_Write(address, 32, value);

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void NativeStore8(uint address, uint value) => _arm7.tlb.TLB_Write(address, 8, value);
    }
}
