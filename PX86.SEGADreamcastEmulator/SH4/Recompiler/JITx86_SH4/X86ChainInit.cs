#nullable disable
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;
using ISA = PX86.SH4;
using static global::PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.SH4
{
    public static unsafe partial class JITx86
    {
        // Entry points of the chain image compiled blocks jump to and call.
        private static long _chainLink0Ptr;             // dispatch RuntimeState.GlobalIndex: the block ran off its end
        private static long _chainLink1Ptr;             // the same, after a branch
        private static long _chainLink2Ptr;             // the same, after a vertical (loop) block
        private static long _chainKnownLink0Ptr, _chainKnownLink1Ptr, _chainKnownLink2Ptr;  // dispatch the ICacheEntry* in R10
        private static long _chainLink3Ptr;             // dispatch RuntimeState.GlobalNewAddress
        private static long _chainFastBootLink3Ptr;     // the same, for blocks compiled during a fast boot
        private static long _chainRecompileEntryPtr;    // compile GlobalIndex, then dispatch
        private static long _chainExceptionPtr;         // EAX = result, R8D = index, R9D = branch or -1
        private static readonly long[] _chainHwLoad = new long[4];      // EDX = address
        private static readonly long[] _chainHwStore = new long[4];     // EDX = address, RAX = data
        private static long _chainFlushStoreQueue;                      // EDX = address
        private static long _chainLoadTLB;
        // Per region: its ICacheEntry* and last index, for emitted region changes.
        private static readonly long* _regionTable = (long*)NativeMemory.AllocZeroed(5 * 16);

        // Fixed offsets in the single RunX86Chain-owned stack frame. 0-31 is the home area of
        // calls made from the chain itself.
        internal const int ChainCycleLimitRsp = 40;
        private const int ChainCycleStartRsp = 48;
        private const int ChainSavedMxcsrRsp = 56;
        internal const int ChainNearestMxcsrRsp = 60;
        internal const int ChainPollLoopRsp = 64;
        internal const int ChainPollDirtyRsp = 68;
        private const int ChainEntrySspRsp = 72;
        internal const int ChainDoubleOneRsp = 80;
        internal const int ChainVectorScratchRsp = 96;  // FTRV
        internal const int ChainOperandScratchRsp = 32; // a device value across a second access
        // Per GPR: the host address its value resolved to for a run of accesses (0 = unresolved).
        internal const int LocalResolvedMemRsp = 112;
        private const int ChainFrameBytes = 248;        // 8 mod 16: RSP is aligned at every call

        // RuntimeState has an explicit fixed ABI. Use its declared offsets directly.
        private const int RunStateCycleOffset = 0x00;
        private const int RunStateCountOffset = 0x08;
        private const int RunStateBaseAddressOffset = 0x10;
        internal const int RunStateGlobalIndexOffset = 0x14;
        private const int RunStateGlobalMaxIndexOffset = 0x18;
        internal const int RunStateGlobalNewAddressOffset = 0x20;
        internal const int RunStatePendingInterruptOffset = 0x40;       // ChainStop is the next byte
        internal const int RunStateChainStopOffset = 0x41;
        private const int RunStateFastBootOffset = 0x42;
        internal const int RunStateModeOffset = 0x44;
        internal const int RunStateICachePtrOffset = 0x48;
        internal const int RunStateIoValueOffset = 0x50;
        private const int RunStateCyclesRanOffset = 0x58;
        internal const int RunStateMxcsrOffset = 0x60;
        internal const int RunStateJumpLimitOffset = 0x64;
        internal const int RunStateTablePtrOffset = 0x68;
        internal const int RunStatePrivilegedTablePtrOffset = 0x90;
        internal const int RunStateUserTablePtrOffset = 0x98;
        private const int RunStateTeaOffset = 0xA0;
        private const int RunStateRegionOffset = 0x70;
        private const int RunStateExceptionCountOffset = 0x74;
        private const int RunStateInterruptCountOffset = 0x78;
        private const int RunStateLastExceptionCodeOffset = 0x7C;
        private const int RunStateLastExceptionPCOffset = 0x80;
        internal const int RunStateTraOffset = 0x84;
        private const int RunStateExpevtOffset = 0x88;
        private const int RunStateIntevtOffset = 0x8C;
        internal const int RunStateIsParkedOffset = 0x29;
        internal const int RunStatePendingLevelOffset = 0x2C;
        private const int RunStatePendingCodeOffset = 0x30;
        private const int RunStateGlobalMinIndexOffset = 0x38;

        private const X64Reg RAX = X64Reg.RAX, RCX = X64Reg.RCX, RDX = X64Reg.RDX, RSP = X64Reg.RSP;
        private const X64Reg R8 = X64Reg.R8, R9 = X64Reg.R9, R10 = X64Reg.R10, R11 = X64Reg.R11;

        internal static void InitializeX86Chain(SH4 cpu)
        {
            X64Emitter x = new X64Emitter();
            var labels = new SortedList<int, string>();
            X64Reg state = X64RegPlan.RunState, frame = X86BlockEmitter.FrameBase, count = X86BlockEmitter.ChainCountReg;
            X64Reg bank = X64RegPlan.Bank, flagT = X64RegPlan.TFlag;
            int[] regionEntries = SH4.RegionEntries;
            for (int region = 1; region < regionEntries.Length; region++)
            {
                _regionTable[region * 2] = (long)cpu.ICachePtrs[region];
                _regionTable[region * 2 + 1] = regionEntries[region] - 1;
            }

            void ResetPollLoop()
            {
                x.MovMem32Imm32(frame, ChainPollLoopRsp, -1);
                x.MovMem8Imm8(frame, ChainPollDirtyRsp, 0);
            }

            //=============================================================== Entry
            // Windows x64: RCX = cycles. Returns the cycles run, or a negative emulator error.
            labels[0] = "entry";
            X64Reg[] saved = { X64Reg.RBX, X64Reg.RBP, X64Reg.RSI, X64Reg.RDI, X64Reg.R12, X64Reg.R13, X64Reg.R14, X64Reg.R15 };
            foreach (X64Reg r in saved) { x.Push(r); x.RecordUnwindPush(r); }
            x.SubRspImm32(ChainFrameBytes);
            x.RecordUnwindStackAllocation(ChainFrameBytes);
            x.MovReg64Reg64(frame, RSP);
            // Emitted code uses XMM0-5 only, so no XMM register needs saving.
            x.EmitSaveShadowStack(frame, ChainEntrySspRsp);
            x.Stmxcsr(frame, ChainSavedMxcsrRsp);
            x.MovMem32Imm32(frame, ChainNearestMxcsrRsp, 0x1F80);
            ResetPollLoop();
            x.MovReg64Imm64(RAX, BitConverter.DoubleToInt64Bits(1.0));
            x.MovMem64(frame, ChainDoubleOneRsp, RAX);

            x.MovReg64Imm64(bank, (long)cpu.GPr);
            x.MovReg64Imm64(state, (long)cpu.runState);
            x.Mov64(X86BlockEmitter.ChainTlbMapReg, state, RunStateTablePtrOffset);
            x.Mov64(count, state, RunStateCycleOffset);
            x.MovMem64(frame, ChainCycleStartRsp, count);
            x.Add64RegReg(RCX, count);
            x.MovMem64(frame, ChainCycleLimitRsp, RCX);
            x.Ldmxcsr(state, RunStateMxcsrOffset);
            x.Mov32(flagT, bank, X64RegPlan.RegOffset(SR));
            x.And32Imm(flagT, 1);
            // The interpreter or a state change ran since the last chain, or only the interpreter
            // may run.
            x.Mov64(RAX, state, RunStateICachePtrOffset);
            x.Test64RegReg(RAX, RAX);
            int stale = x.JzRel32Placeholder();
            x.CmpMem8Imm8(state, RunStateChainStopOffset, 0);
            int staleState = x.JnzRel32Placeholder();
            int resume = x.Position;
            x.CmpMem8Imm8(state, RunStateIsParkedOffset, 0);
            int enterStandby = x.JnzRel32Placeholder();
            int enter = x.JmpRel32Placeholder();

            // Everything managed code may look at, and its own rounding mode.
            void Publish()
            {
                x.MovMem64(state, RunStateCycleOffset, count);
                x.AndMem32Imm32(bank, X64RegPlan.RegOffset(SR), ~1);
                x.Or32MemReg(bank, X64RegPlan.RegOffset(SR), flagT);
                x.Ldmxcsr(frame, ChainSavedMxcsrRsp);
            }
            void Reload()
            {
                x.Ldmxcsr(state, RunStateMxcsrOffset);
                x.Mov64(X86BlockEmitter.ChainTlbMapReg, state, RunStateTablePtrOffset);
                x.Mov64(count, state, RunStateCycleOffset);
                x.Mov32(flagT, bank, X64RegPlan.RegOffset(SR));
                x.And32Imm(flagT, 1);
            }
            // RSP is FrameBase here, so the frame's home area serves the call.
            void CallManaged(delegate* unmanaged[Cdecl]<int, int, int, int> target)
            {
                Publish();
                x.MovReg64Imm64(RAX, (long)target);
                x.CallReg(RAX);
                Reload();
            }

            //=============================================================== Links
            // Link 3: a register jump. Inside the region it only sets the index; another region
            // is selected exactly as the interpreter's Position does it.
            int link3 = x.Position;
            labels[link3] = "ChainLink3";
            x.MovReg64Reg64(RSP, frame);
            x.Mov32(R9, state, RunStateGlobalNewAddressOffset);
            x.Sub32(R9, state, RunStateBaseAddressOffset);
            x.Rotate32Imm(1, R9, 1);
            x.Cmp32(R9, state, RunStateJumpLimitOffset);
            int otherRegion = x.JaeRel32Placeholder();
            x.MovMem32(state, RunStateGlobalIndexOffset, R9);
            int link3InRegion = x.JmpRel32Placeholder();
            // Another region: its page entry names the base and the region. With translation on
            // that holds for P1/P2, in privileged mode; anywhere else the mode's page table has
            // the mapped page. An odd target or a page that is not there is the MMU's or the
            // fetch exception's business.
            x.PatchRel32(otherRegion, x.Position);
            x.Mov32(RAX, state, RunStateGlobalNewAddressOffset);
            x.Test32Imm(RAX, 1);
            int oddTarget = x.JnzRel32Placeholder();
            x.MovReg64Imm64(R11, (long)FastLoadTable);
            x.Cmp64RegReg(X86BlockEmitter.ChainTlbMapReg, R11);
            int untranslated = x.JzRel32Placeholder();
            x.Lea32(RCX, RAX, int.MinValue);
            x.Cmp32Imm(RCX, 0x40000000);
            int mappedTarget = x.JaeRel32Placeholder();
            x.TestMem8Imm8(state, RunStateModeOffset, (byte)ModeUser);
            int userTarget = x.JnzRel32Placeholder();
            x.PatchRel32(untranslated, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 12);
            x.Shl64Imm(RCX, 5);                             // sizeof(TLB.MapEntry)
            x.MovReg64Imm64(R11, (long)Marshal.UnsafeAddrOfPinnedArrayElement(cpu.tlb.physical, 0));
            x.Add64RegReg(RCX, R11);
            x.Mov32(RDX, RCX, 28);                          // region
            x.Test32RegReg(RDX, RDX);
            int notFetchable = x.JzRel32Placeholder();
            x.Mov32(R8, RCX, 0);                            // vBase
            x.MovMem32(state, RunStateRegionOffset, RDX);
            x.MovMem32(state, RunStateBaseAddressOffset, R8);
            x.Sub32RegReg(RAX, R8);
            x.Shr32Imm(RAX, 1);
            x.MovMem32(state, RunStateGlobalIndexOffset, RAX);
            x.MovMem32Imm32(state, RunStateGlobalMinIndexOffset, 0);
            x.Mov32(RCX, state, RunStateModeOffset);
            x.And32Imm(RCX, (int)(ModeFlags & ~ModePaged));
            x.Or32RegReg(RCX, R8);
            x.MovMem32(state, RunStateModeOffset, RCX);
            x.Shl32Imm(RDX, 4);
            x.MovReg64Imm64(R11, (long)_regionTable);
            x.Add64RegReg(R11, RDX);
            x.Mov64(RAX, R11, 0);
            x.MovMem64(state, RunStateICachePtrOffset, RAX);
            x.Mov32(RAX, R11, 8);
            x.MovMem32(state, RunStateGlobalMaxIndexOffset, RAX);
            x.Add32Imm(RAX, 1);
            x.MovMem32(state, RunStateJumpLimitOffset, RAX);
            int link3NewRegion = x.JmpRel32Placeholder();
            // A mapped page of system RAM: execution stays inside it.
            x.PatchRel32(mappedTarget, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.Shr32Imm(RCX, 12);
            x.Mov64BaseIndexScale8Disp32(R11, X86BlockEmitter.ChainTlbMapReg, RCX, PagedLoadIndex * 8);
            x.Test64RegReg(R11, R11);
            int notMapped = x.JzRel32Placeholder();
            x.Add64RegReg(R11, RAX);                        // the host address
            x.MovReg64Imm64(RCX, (long)cpu.tlb.physical[0x0C000].mem8);
            x.Sub64RegReg(R11, RCX);                        // the offset in system RAM
            x.Sub32RegReg(RAX, R11);
            x.MovMem32(state, RunStateBaseAddressOffset, RAX);
            x.MovMem32Imm32(state, RunStateRegionOffset, TLB.REGION_MAIN_RAM);
            x.Mov32(RCX, state, RunStateModeOffset);
            x.And32Imm(RCX, (int)ModeFlags);
            x.Or32Imm(RCX, (int)ModePaged);
            x.Or32RegReg(RCX, RAX);
            x.MovMem32(state, RunStateModeOffset, RCX);
            x.Shr32Imm(R11, 1);
            x.MovMem32(state, RunStateGlobalIndexOffset, R11);
            x.And32Imm(R11, ~0x7FF);
            x.MovMem32(state, RunStateGlobalMinIndexOffset, R11);
            x.Add32Imm(R11, 0x7FF);
            x.MovMem32(state, RunStateGlobalMaxIndexOffset, R11);
            x.MovMem32Imm32(state, RunStateJumpLimitOffset, 0);
            x.MovReg64Imm64(RAX, (long)cpu.ICachePtrs[TLB.REGION_MAIN_RAM]);
            x.MovMem64(state, RunStateICachePtrOffset, RAX);
            int link3Mapped = x.JmpRel32Placeholder();
            int fetchTarget = x.Position;
            labels[fetchTarget] = "fetch target";
            x.PatchRel32(userTarget, x.Position);
            x.PatchRel32(notMapped, x.Position);
            x.PatchRel32(notFetchable, x.Position);
            CallManaged(&NativeFetchTarget);
            int link3ToDispatch = x.JmpRel32Placeholder();

            // A register jump during a fast boot. One to a system call the boot ROM has installed
            // returns FastBootReturn, at its target.
            int fastBootLink3 = x.Position;
            labels[fastBootLink3] = "FastBootLink3";
            x.MovReg64Reg64(RSP, frame);
            x.CmpMem8Imm8(state, RunStateFastBootOffset, 0);
            x.PatchRel32(x.JzRel32Placeholder(), link3);
            x.Mov32(RAX, state, RunStateGlobalNewAddressOffset);
            x.Test32RegReg(RAX, RAX);
            x.PatchRel32(x.JzRel32Placeholder(), link3);
            x.MovReg64Imm64(R11, (long)cpu.tlb.physical[0x0C000].mem8);
            var systemCall = new List<int>();
            for (int at = SystemCallVectors; at < SystemCallVectors + 20; at += 4)
            {
                x.Cmp32(RAX, R11, at);
                systemCall.Add(x.JzRel32Placeholder());
            }
            x.Cmp32(RAX, R11, SystemCallVectorMenu);
            x.PatchRel32(x.JnzRel32Placeholder(), link3);
            foreach (int jump in systemCall) x.PatchRel32(jump, x.Position);
            x.MovMem8Imm8(state, RunStateFastBootOffset, 0);
            CallManaged(&NativeFetchTarget);
            x.MovReg32Imm32(RAX, FastBootReturn);
            int fastBootReturn = x.JmpRel32Placeholder();

            // Links 0-2: GlobalIndex names the next instruction. Each kind of exit has its own copy, and
            // so its own indirect jump; its known entry takes the target's ICacheEntry* in R10.
            var budgetReached = new List<int>();
            var attention = new List<int>();
            var outsideRegion = new List<int>();
            var gatesFailed = new List<int>();
            void EmitLink(int number, out int known, out int link)
            {
                known = x.Position;
                labels[known] = "ChainKnownLink" + number;
                x.Sub64(R10, state, RunStateICachePtrOffset);
                x.Shr64Imm(R10, ICacheEntryShift);
                x.MovMem32(state, RunStateGlobalIndexOffset, R10);

                link = x.Position;
                labels[link] = "ChainLink" + number;
                x.MovReg64Reg64(RSP, frame);
                x.Cmp64(count, frame, ChainCycleLimitRsp);
                budgetReached.Add(x.JaeRel32Placeholder());
                x.CmpMem16Imm8(state, RunStatePendingInterruptOffset, 0);
                attention.Add(x.JnzRel32Placeholder());
                x.Mov32(R9, state, RunStateGlobalIndexOffset);
                x.Cmp32(R9, state, RunStateGlobalMaxIndexOffset);
                outsideRegion.Add(x.JgRel32Placeholder());
                x.Mov64(R10, state, RunStateICachePtrOffset);
                x.Shl64Imm(R9, ICacheEntryShift);
                x.Add64RegReg(R10, R9);
                // All four gates set is exactly 0x01010101 in the dword they share.
                x.CmpMem32Imm32(R10, ICacheCacheValidOffset, 0x01010101);
                gatesFailed.Add(x.JnzRel32Placeholder());
                x.JmpMem(R10, ICacheDelegatePtrOffset);
            }
            EmitLink(2, out int knownLink2, out int link2);
            EmitLink(1, out int knownLink1, out int link1);
            EmitLink(0, out int knownLink0, out int link0);
            x.PatchRel32(link3ToDispatch, link0);
            x.PatchRel32(link3InRegion, link0);
            x.PatchRel32(link3NewRegion, link0);
            x.PatchRel32(link3Mapped, link0);
            x.PatchRel32(enter, link0);

            foreach (int jump in gatesFailed) x.PatchRel32(jump, x.Position);
            x.CmpMem8Imm8(R10, ICacheCacheValidOffset, 0);
            int recompileInvalid = x.JzRel32Placeholder();
            x.CmpMem8Imm8(R10, ICacheCanJitOffset, 0);
            int cannotJit = x.JzRel32Placeholder();

            // Compile, and run what was compiled. No block: one interpreted instruction.
            int recompile = x.Position;
            labels[recompile] = "recompile";
            x.PatchRel32(recompileInvalid, recompile);
            x.MovReg64Reg64(RSP, frame);
            CallManaged(&NativeRecompile);
            x.Test32RegReg(RAX, RAX);
            x.PatchRel32(x.JnzRel32Placeholder(), link0);

            int interpreter = x.Position;
            labels[interpreter] = "interpreter";
            x.PatchRel32(cannotJit, interpreter);
            foreach (int jump in outsideRegion) x.PatchRel32(jump, interpreter);
            CallManaged(&InterpreterFallback);
            x.Test32RegReg(RAX, RAX);
            int interpreterError = x.JlRel32Placeholder();
            x.PatchRel32(x.JmpRel32Placeholder(), link0);

            // Standby: the clock runs to the end of the slice unless an interrupt the core
            // accepts is pending.
            int standby = x.Position;
            labels[standby] = "standby";
            x.PatchRel32(enterStandby, standby);
            x.CmpMem8Imm8(state, RunStatePendingInterruptOffset, 0);
            int wake = x.JnzRel32Placeholder();
            x.Mov64(count, frame, ChainCycleLimitRsp);
            int standbyExit = x.JmpRel32Placeholder();

            // Something asks for attention before the next instruction: standby, state to take up
            // again, or an interrupt to accept.
            labels[x.Position] = "interrupt";
            foreach (int jump in attention) x.PatchRel32(jump, x.Position);
            x.CmpMem8Imm8(state, RunStateIsParkedOffset, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), standby);
            x.CmpMem8Imm8(state, RunStateChainStopOffset, 0);
            int chainStop = x.JnzRel32Placeholder();
            x.PatchRel32(wake, x.Position);
            x.Mov32(RAX, state, RunStatePendingCodeOffset);
            x.Cmp32Imm(RAX, unchecked((int)HWController.Ubc.UserBreakCode));
            int userBreak = x.JzRel32Placeholder();         // UBC: the interpreter's
            x.MovMem8Imm8(state, RunStateIsParkedOffset, 0);
            x.MovMem8Imm8(state, RunStateChainStopOffset, 0);
            x.MovMem32(state, RunStateIntevtOffset, RAX);
            x.AddMem32Imm32(state, RunStateInterruptCountOffset, 1);
            x.Mov32(RCX, state, RunStateGlobalIndexOffset);
            x.Mov32(RAX, state, RunStateBaseAddressOffset);
            x.Lea32BaseIndexScale(RAX, RAX, RCX, 1);
            x.MovMem32(bank, X64RegPlan.RegOffset(SPC), RAX);
            x.MovReg32Imm32(R11, 0x600);

            // SSR, SGR, the handler's SR (privileged, bank 1, blocked) and its vector:
            // VBR + R11D.
            int enterHandler = x.Position;
            labels[enterHandler] = "enter handler";
            ResetPollLoop();
            Instructions.Control.EmitReadSR(x, RAX);
            x.MovMem32(bank, X64RegPlan.RegOffset(SSR), RAX);
            x.Mov32(RCX, bank, X64RegPlan.RegOffset(R15));
            x.MovMem32(bank, X64RegPlan.RegOffset(SGR), RCX);
            x.Or32Imm(RAX, (int)(SR_MD | SR_RB | SR_BL));
            Instructions.Control.EmitWriteSR(x);
            x.Mov32(RAX, bank, X64RegPlan.RegOffset(VBR));
            x.Add32RegReg(RAX, R11);
            x.MovMem32(state, RunStateGlobalNewAddressOffset, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), link3);

            // An instruction failed: EAX = its result, R8D = its index, R9D = the index of the
            // branch whose slot it fills (or -1). Guest exceptions enter their handler; an
            // emulator error stops the run there.
            int exception = x.Position;
            labels[exception] = "exception";
            x.MovReg64Reg64(RSP, frame);
            // A memory watch's stop in a delay slot holds at the branch, which runs again: its
            // clock goes back.
            x.Cmp32Imm(RAX, BreakPointOperation);
            int notWatchStop = x.JnzRel32Placeholder();
            x.Test32RegReg(R9, R9);
            int notSlotStop = x.JlRel32Placeholder();
            x.MovReg32Reg32(R8, R9);
            x.Lea64(count, count, -1);
            x.PatchRel32(notWatchStop, x.Position);
            x.PatchRel32(notSlotStop, x.Position);
            x.MovMem32(state, RunStateGlobalIndexOffset, R8);
            x.Cmp32Imm(RAX, ExceptionCode);
            int exceptionError = x.JgRel32Placeholder();
            x.MovReg32Imm32(R10, ExceptionCode);
            x.Sub32RegReg(R10, RAX);                        // EXPEVT
            x.Mov32(RDX, state, RunStateBaseAddressOffset);
            // In a delay slot the return address is the branch, which re-executes, and the two
            // codes that have a slot form take it.
            x.Test32RegReg(R9, R9);
            int notInSlot = x.JlRel32Placeholder();
            x.MovReg32Reg32(R8, R9);
            x.Cmp32Imm(R10, (int)EXPEVT_ILLEGAL);
            int slotIllegal = x.JzRel32Placeholder();
            x.Cmp32Imm(R10, (int)EXPEVT_FPU_DISABLE);
            int slotCodeKept = x.JnzRel32Placeholder();
            x.PatchRel32(slotIllegal, x.Position);
            x.Add32Imm(R10, 0x20);
            int slotDone = x.JmpRel32Placeholder();
            // TRAPA returns past itself.
            x.PatchRel32(notInSlot, x.Position);
            x.Cmp32Imm(R10, (int)EXPEVT_TRAPA);
            int notTrap = x.JnzRel32Placeholder();
            x.Add32Imm(R8, 1);
            x.PatchRel32(notTrap, x.Position);
            x.PatchRel32(slotCodeKept, x.Position);
            x.PatchRel32(slotDone, x.Position);
            x.Lea32BaseIndexScale(RDX, RDX, R8, 1);
            int raise = x.Position;
            labels[raise] = "raise";
            x.MovMem32(bank, X64RegPlan.RegOffset(SPC), RDX);
            x.MovMem32(state, RunStateLastExceptionPCOffset, RDX);
            x.MovMem32(state, RunStateLastExceptionCodeOffset, R10);
            x.MovMem32(state, RunStateExpevtOffset, R10);
            x.AddMem32Imm32(state, RunStateExceptionCountOffset, 1);
            x.Lea64(count, count, 1);
            // TLB misses (0x040, 0x060) have a vector of their own.
            x.MovReg32Imm32(R11, 0x100);
            x.Lea32(R10, R10, -(int)EXPEVT_TLB_MISS_READ);
            x.Cmp32Imm(R10, (int)(EXPEVT_TLB_MISS_WRITE - EXPEVT_TLB_MISS_READ));
            x.PatchRel32(x.JaRel32Placeholder(), enterHandler);
            x.MovReg32Imm32(R11, 0x400);
            x.PatchRel32(x.JmpRel32Placeholder(), enterHandler);

            // A fetch from an odd address (Windows CE's system calls): the address error is the
            // fetch's own, at the address jumped to.
            x.PatchRel32(oddTarget, x.Position);
            x.CmpMem16Imm8(state, RunStatePendingInterruptOffset, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), fetchTarget);
            // The handler may be at an odd address too.
            x.Cmp64(count, frame, ChainCycleLimitRsp);
            x.PatchRel32(x.JaeRel32Placeholder(), fetchTarget);
            x.MovReg32Reg32(RDX, RAX);
            x.MovMem32(state, RunStateTeaOffset, RDX);
            x.MovReg32Imm32(R10, (int)EXPEVT_ADDRESS_READ);
            x.PatchRel32(x.JmpRel32Placeholder(), raise);

            // The state compiled code keys on changed under the chain: take it up again. Code only
            // the interpreter runs (translated pages, armed breaks) runs here, for the clocks left.
            int sync = x.Position;
            labels[sync] = "sync";
            x.PatchRel32(stale, sync);
            x.PatchRel32(staleState, sync);
            x.PatchRel32(chainStop, sync);
            x.PatchRel32(userBreak, sync);
            x.MovReg64Reg64(RSP, frame);
            ResetPollLoop();
            x.Mov64(RCX, frame, ChainCycleLimitRsp);
            x.Sub64RegReg(RCX, count);
            CallManaged(&NativeSyncState);
            x.Test32RegReg(RAX, RAX);
            int syncError = x.JlRel32Placeholder();
            x.PatchRel32(x.JzRel32Placeholder(), resume);
            int syncLeaves = x.JmpRel32Placeholder();

            //=============================================================== Exit
            labels[x.Position] = "exit";
            foreach (int jump in budgetReached) x.PatchRel32(jump, x.Position);
            x.PatchRel32(syncLeaves, x.Position);
            x.PatchRel32(standbyExit, x.Position);
            x.MovReg64Reg64(RAX, count);
            x.Sub64(RAX, frame, ChainCycleStartRsp);
            x.PatchRel32(interpreterError, x.Position);
            x.PatchRel32(syncError, x.Position);
            x.PatchRel32(fastBootReturn, x.Position);
            x.PatchRel32(exceptionError, x.Position);
            x.MovReg32Reg32(R10, RAX);
            Publish();
            x.MovReg64Reg64(RCX, count);
            x.Sub64(RCX, frame, ChainCycleStartRsp);
            x.MovMem32(state, RunStateCyclesRanOffset, RCX);
            x.Add64(RCX, state, RunStateCountOffset);
            x.MovMem64(state, RunStateCountOffset, RCX);
            x.Mov32(RCX, state, RunStateGlobalIndexOffset);
            x.Mov32(RDX, state, RunStateBaseAddressOffset);
            x.Lea32BaseIndexScale(RDX, RDX, RCX, 1);
            x.MovMem32(bank, X64RegPlan.RegOffset(PC), RDX);
            x.MovReg32Reg32(RAX, R10);
            x.MovReg64Reg64(RSP, frame);
            // An exit from inside an inlined routine dropped its CALL's frame with RSP, not its
            // shadow-stack entry. Uses RCX/RDX-class scratch only; EAX is the result.
            x.MovReg32Reg32(X64Reg.RBX, RAX);
            x.EmitRestoreShadowStack(RSP, ChainEntrySspRsp);
            x.MovReg32Reg32(RAX, X64Reg.RBX);
            x.AddRspImm32(ChainFrameBytes);
            for (int i = saved.Length - 1; i >= 0; i--) x.Pop(saved[i]);
            x.Ret();

            //=============================================================== Hardware accesses
            // Entered by CALL from a block's rare path, at any inline depth: RSP is 8 mod 16.
            // Only the clock is published -- a device reads nothing else of the CPU.
            void CallDevice(long target)
            {
                x.SubRspImm8(40);
                x.MovMem64(state, RunStateCycleOffset, count);
                x.Ldmxcsr(frame, ChainSavedMxcsrRsp);
                x.MovReg64Imm64(RAX, target);
                x.CallReg(RAX);
                x.Ldmxcsr(state, RunStateMxcsrOffset);
                x.AddRspImm8(40);
                x.Ret();
            }

            int[] hwLoad = new int[4], hwStore = new int[4];
            long[] loadTargets =
            {
                (long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeHwLoad8, (long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeHwLoad16,
                (long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeHwLoad32, (long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeHwLoad64
            };
            long[] storeTargets =
            {
                (long)(delegate* unmanaged[Cdecl]<uint, uint, int>)&NativeHwStore8, (long)(delegate* unmanaged[Cdecl]<uint, uint, int>)&NativeHwStore16,
                (long)(delegate* unmanaged[Cdecl]<uint, uint, int>)&NativeHwStore32, (long)(delegate* unmanaged[Cdecl]<uint, ulong, int>)&NativeHwStore64
            };
            long ramICache = (long)cpu.ICachePtrs[TLB.REGION_MAIN_RAM];
            long ram = (long)cpu.tlb.physical[0x0C000].mem8;
            long storeQueues = (long)Marshal.UnsafeAddrOfPinnedArrayElement(cpu.StoreQueues, 0);
            for (int width = 0; width < 4; width++)
            {
                int bytes = 1 << width;
                hwLoad[width] = x.Position;
                labels[x.Position] = "HwLoad" + bytes * 8;
                // Plain memory reached here because its page holds code or a run of accesses did
                // not resolve.
                x.Test32Imm(RDX, Math.Max(bytes - 1, 0));
                int misalignedLoad = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RDX);
                x.Shr32Imm(RCX, 16);
                x.Mov64BaseIndexScale8Disp32(R11, X86BlockEmitter.ChainTlbMapReg, RCX, 0);
                x.Test64RegReg(R11, R11);
                int plainLoad = x.JnzRel32Placeholder();
                // A mapped page.
                x.MovReg32Reg32(RCX, RDX);
                x.Shr32Imm(RCX, 12);
                x.Mov64BaseIndexScale8Disp32(R11, X86BlockEmitter.ChainTlbMapReg, RCX, PagedLoadIndex * 8);
                x.Test64RegReg(R11, R11);
                int deviceLoad = x.JzRel32Placeholder();
                x.PatchRel32(plainLoad, x.Position);
                if (width == 0) x.Movzx32FromMem8BaseIndex(RAX, R11, RDX);
                else if (width == 1) x.Movzx32FromMem16BaseIndex(RAX, R11, RDX);
                else if (width == 2) x.Mov32BaseIndex(RAX, R11, RDX);
                else x.Mov64BaseIndex(RAX, R11, RDX);
                x.MovMem64(state, RunStateIoValueOffset, RAX);
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
                x.PatchRel32(misalignedLoad, x.Position);
                x.PatchRel32(deviceLoad, x.Position);
                x.MovMem8Imm8(frame, ChainPollDirtyRsp, 1);
                x.MovReg32Reg32(RCX, RDX);
                CallDevice(loadTargets[width]);

                hwStore[width] = x.Position;
                labels[x.Position] = "HwStore" + bytes * 8;
                var toDevice = new List<int>();
                void StoreTo(X64Reg address, X64Reg index)
                {
                    if (width == 0) x.MovMem8FromReg8BaseIndex(address, index, RAX);
                    else if (width == 1) x.MovMem16FromReg16BaseIndex(address, index, RAX);
                    else if (width == 2) x.MovMem32BaseIndex(address, index, RAX);
                    else x.MovMem64BaseIndex(address, index, RAX);
                    x.Xor32RegReg(RAX, RAX);
                    x.Ret();
                }
                if (width != 0)
                {
                    x.Test32Imm(RDX, bytes - 1);
                    toDevice.Add(x.JnzRel32Placeholder());
                }
                if (width >= 2)
                {
                    // Store queues (0xE0000000-0xE3FFFFFF): sixteen words, address bits 5-2.
                    x.MovReg32Reg32(RCX, RDX);
                    x.Shr32Imm(RCX, 26);
                    x.Cmp32Imm(RCX, 0x38);
                    int notQueue = x.JnzRel32Placeholder();
                    x.TestMem8Imm8(state, RunStateModeOffset, (byte)ModeUser);
                    toDevice.Add(x.JnzRel32Placeholder());      // MMUCR.SQMD decides
                    x.And32Imm(RDX, 0x3C);
                    x.MovReg64Imm64(R11, storeQueues);
                    StoreTo(R11, RDX);
                    x.PatchRel32(notQueue, x.Position);
                }
                // System RAM: a page that holds code, but maybe not here. The 64-byte line's mark
                // first, then the written halfwords' own entries.
                x.MovReg32Reg32(RCX, RDX);
                x.And32Imm(RCX, 0x1C000000);
                x.Cmp32Imm(RCX, 0x0C000000);
                toDevice.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(RCX, RDX);
                x.Shr32Imm(RCX, 16);
                x.Mov64BaseIndexScale8Disp32(R11, X86BlockEmitter.ChainTlbMapReg, RCX, 0);
                x.Test64RegReg(R11, R11);                   // translated, or P4
                toDevice.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RCX, RDX);
                x.And32Imm(RCX, RAM.SIZE_MAIN_RAM - 1);
                // A page a write watch covers: the managed store tests it.
                x.MovReg32Reg32(R8, RCX);
                x.Shr32Imm(R8, 12);
                x.MovReg64Imm64(R11, (long)MainWatched);
                x.TestMem8Imm8BaseIndex(R11, R8, 0, 2);
                toDevice.Add(x.JnzRel32Placeholder());
                x.MovReg32Reg32(R8, RCX);
                x.Shr32Imm(R8, 6);
                x.MovReg64Imm64(R11, (long)CodeLineTable);
                x.TestMem8Imm8BaseIndex(R11, R8, 0, 1);
                int noCodeInLine = x.JzRel32Placeholder();
                x.MovReg32Reg32(R8, RCX);
                x.And32Imm(R8, ~1);
                x.Shl64Imm(R8, ICacheEntryShift - 1);
                x.MovReg64Imm64(R11, ramICache);
                x.Add64RegReg(R11, R8);
                for (int k = 0; k < Math.Max(1, bytes / 2); k++)
                {
                    x.CmpMem8Imm8(R11, k * ICacheEntrySize + ICacheCacheValidOffset, 0);
                    toDevice.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R11, k * ICacheEntrySize + ICacheOwnerCountOffset, 0);
                    toDevice.Add(x.JnzRel32Placeholder());
                }
                x.PatchRel32(noCodeInLine, x.Position);
                x.MovReg64Imm64(R11, ram);
                StoreTo(R11, RCX);

                foreach (int jump in toDevice) x.PatchRel32(jump, x.Position);
                x.MovReg32Reg32(RCX, RDX);
                x.MovReg64Reg64(RDX, RAX);
                CallDevice(storeTargets[width]);
            }
            int flushStoreQueue = x.Position;
            labels[flushStoreQueue] = "FlushStoreQueue";
            x.MovReg32Reg32(RCX, RDX);
            CallDevice((long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeFlushStoreQueue);
            int loadTLB = x.Position;
            labels[loadTLB] = "LoadTLB";
            CallDevice((long)(delegate* unmanaged[Cdecl]<uint, int>)&NativeLoadTLB);

            byte[] unwind = x.BuildWindowsUnwindInfo();
            byte[] image = x.Code.ToArray();
            IntPtr code = JITx86ExecutableMemory.Allocate(image, unwind);
            JITx86ExecutableMemory.NameRegionLabels(code, "SH4 chain", [.. labels.Values], [.. labels.Keys]);
            _chainLink0Ptr = (long)code + link0;
            _chainLink1Ptr = (long)code + link1;
            _chainLink2Ptr = (long)code + link2;
            _chainKnownLink0Ptr = (long)code + knownLink0;
            _chainKnownLink1Ptr = (long)code + knownLink1;
            _chainKnownLink2Ptr = (long)code + knownLink2;
            _chainLink3Ptr = (long)code + link3;
            _chainFastBootLink3Ptr = (long)code + fastBootLink3;
            _chainRecompileEntryPtr = (long)code + recompile;
            _chainExceptionPtr = (long)code + exception;
            _chainFlushStoreQueue = (long)code + flushStoreQueue;
            _chainLoadTLB = (long)code + loadTLB;
            for (int width = 0; width < 4; width++)
            {
                _chainHwLoad[width] = (long)code + hwLoad[width];
                _chainHwStore[width] = (long)code + hwStore[width];
            }
            cpu.RunX86Chain = (delegate* unmanaged<long, int>)code;
        }

        //=================================================================== Managed side
        // Only the compiler, the devices, and code no block is made of (a translated or unmapped
        // fetch, sound RAM, flash) are managed.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeRecompile(int a, int b, int c)
        {
            _sh4.SelectRegion();
            _sh4.runState->recacheCounter++;
            return RecompileChain(_sh4) != IntPtr.Zero ? 1 : 0;
        }

        // One instruction outside the compiled regions, with its delay slot when it is a branch.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int InterpreterFallback(int a, int b, int c) => Interpret(_sh4, 1);

        // ICachePtr is zero, ChainStop is set, or a user break is pending: 'remaining' clocks are
        // left of the slice. Zero continues the chain, 1 leaves it.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeSyncState(int remaining, int b, int c)
        {
            SH4 cpu = _sh4;
            RuntimeState* rs = cpu.runState;
            // Also when ICachePtr is current: a register jump after the change may have set it.
            cpu.SyncX86State();
            if (cpu.InterpreterOnly)
            {
                int result = Interpret(cpu, remaining);
                return result < 0 ? result : 1;
            }
            if (rs->InDelay != 0 || rs->isBranching != BranchNone)
                return Interpret(cpu, 1);
            rs->ChainStop = false;
            return 0;
        }

        // Returns a negative emulator error, BreakPointOperation at a debugger breakpoint, or 0. The
        // chain counts the clocks as retired at its end.
        private static int Interpret(SH4 cpu, int clocks)
        {
            RuntimeState* rs = cpu.runState;
            long retired = rs->Count;
            do
            {
                long ran = cpu.RunX(clocks);
                if (ran < 0)
                    return (int)ran;
            }
            while (rs->InDelay != 0 && clocks == 1);
            rs->Count = retired;
            cpu.SyncX86State();
            // Standby, or a slice that ended between a branch and its slot.
            if (rs->isParked || rs->InDelay != 0 || rs->isBranching != BranchNone)
                rs->ChainStop = true;
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeFetchTarget(int a, int b, int c)
        {
            _sh4.Position = _sh4.runState->GlobalNewAddress;
            _sh4.SyncX86State();
            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwLoad8(uint address) => _sh4.tlb.TLB_Read(address, 8, out _sh4.runState->IoValue);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwLoad16(uint address) => _sh4.tlb.TLB_Read(address, 16, out _sh4.runState->IoValue);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwLoad32(uint address) => _sh4.tlb.TLB_Read(address, 32, out _sh4.runState->IoValue);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwLoad64(uint address)
        {
            if ((address & 7u) != 0)
            {
                _sh4.tlb.hw.ccn.Tea = address;
                return EXC_ADDRESS_READ;
            }
            int result = _sh4.tlb.TLB_Read(address, 32, out _sh4.runState->IoValue);
            return result < 0 ? result : _sh4.tlb.TLB_Read(address + 4, 32, out _sh4.runState->IoValue1);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwStore8(uint address, uint value) => _sh4.tlb.TLB_Write(address, 8, value);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwStore16(uint address, uint value) => _sh4.tlb.TLB_Write(address, 16, value);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwStore32(uint address, uint value) => _sh4.tlb.TLB_Write(address, 32, value);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeHwStore64(uint address, ulong value)
        {
            if ((address & 7u) != 0)
            {
                _sh4.tlb.hw.ccn.Tea = address;
                return EXC_ADDRESS_WRITE;
            }
            int result = _sh4.tlb.TLB_Write(address, 32, (uint)value);
            return result < 0 ? result : _sh4.tlb.TLB_Write(address + 4, 32, (uint)(value >> 32));
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeFlushStoreQueue(uint address) => _sh4.tlb.hw.ccn.FlushStoreQueue(address);
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeLoadTLB(uint unused)
        {
            _sh4.tlb.hw.ccn.LoadTLB();
            return 0;
        }
    }
}
