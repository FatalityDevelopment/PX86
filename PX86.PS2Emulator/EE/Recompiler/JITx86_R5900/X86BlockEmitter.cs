using PX86;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static global::PX86.PS2Emulator.EE.EE;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
    public static class X86BlockEmitter
    {
        internal const int LocalPackedScratch0Rsp = 40;
        internal const int LocalPackedScratch1Rsp = 56;
        internal const byte LocalTlbMapTablePtrRsp = 96;
        private const int LocalCountStartRsp = 104;
        private const byte LocalXmm6Rsp = 224;
        private const int LocalXmm7Rsp = 528;
        private const int LocalXmm8Rsp = 544;
        private const byte LocalXmm9Rsp = 112;
        private const byte LocalXmm10Rsp = 128;
        private const byte LocalXmm11Rsp = 144;
        private const byte LocalXmm12Rsp = 160;
        private const byte LocalXmm13Rsp = 176;
        private const byte LocalXmm14Rsp = 192;
        private const byte LocalXmm15Rsp = 208;
        // One resolved mem32 backing slot per selected GPR, SP included. Whether this
        // runtime CFG path has resolved the base yet is the extent slot below: zero
        // until seeded, so the reuse path's one range check covers it.
        private const int LocalResolvedMem32BaseRsp = 240;
        // Memory-run pointers (MemoryRuns), one per base for loads and one for stores. They use
        // the slots of the base reuse, which ApplyMemoryBaseReusePolicy keeps off.
        internal const int LocalLoadPointerRsp = 240;
        internal const int LocalStorePointerRsp = 568;
        private const int LocalResolvedMem32Stride = 8;
        // vBase and ramType are cached beside the backing so hot reuse performs no
        // MapEntry dereferences at all.
        internal const int LocalResolvedVBaseBaseRsp = 568;
        internal const int LocalResolvedVBaseStride = 4;
        private const int LocalResolvedRamTypeBaseRsp = 696;
        private const int LocalResolvedRamTypeStride = 4;
        // The original MapEntry's byte extent. A pointer walk can change the effective
        // address without replacing its base GPR, so reuse must check this extent.
        internal const int LocalResolvedSizeBaseRsp = 824;
        internal const int LocalResolvedSizeStride = 4;
        // The ICache base of the resolved backing (the code cache a store into it must
        // test), chosen once when the slot is seeded. It sits past the chain frame's own
        // state (1088-1287), so both frames end at 1544.
        internal const int LocalResolvedICacheBaseRsp = 1288;
        internal const int LocalResolvedICacheStride = 8;
        // Block frame base register. Every local below is addressed off this register and
        // never off RSP, so a native CALL into an inlined-JAL footer shifts RSP without
        // disturbing a single local displacement. That is what lets those footers use a
        // plain CALL/RET pair instead of relocating their own return address.
        internal const X64Reg FrameBase = X64Reg.R14;
        // Permanent chain-only architectural registers. These are established once by
        // RunX86Chain and are nonvolatile across every emitted block/helper call.
        internal const X64Reg ChainCountReg = X64Reg.R15;      // authoritative CP0 COUNT
        // TLB MapEntry table base + ChainTlbMapBias, whose low five bits are 12: the register is
        // also the shift count that turns an address into its page (EmitPageIndex).
        internal const X64Reg ChainTlbMapReg = X64Reg.R13;
        internal static int ChainTlbMapBias;

        internal static void EmitPageIndex(X64Emitter x, X64RegPlan p, X64Reg dst, X64Reg src)
        {
            if (p.CompileMode == X86CompileMode.Chain && X64Emitter.UseBmi2)
            {
                x.Shrx32(dst, src, ChainTlbMapReg);
                return;
            }
            if (dst != src)
                x.MovReg32Reg32(dst, src);
            x.Shr32Imm(dst, 12);
        }

        // entry = the MapEntry at its byte offset in the table (chain blocks only).
        internal static void EmitAddTlbMapBase(X64Emitter x, X64Reg entry) =>
            x.Lea64BaseIndexDisp(entry, ChainTlbMapReg, entry, -ChainTlbMapBias);
        internal const X64Reg ChainDeadlineReg = X64Reg.R12;   // absolute COUNT deadline for this invocation
        // Per-block VU debt baselines occupy 560-567. Resolved memory-base vBase/ramType
        // caches occupy 568-823, cached extents 824-951, resolved ICache bases 1288-1543.
        // Keep the frame 8 mod 16
        // for the existing Windows x64 ABI.
        internal const int LocalFrameBytes = 1544;

        private static readonly int RunStateIsInterruptedOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.isInterrupted));
        private static readonly int RunStatePollingModeOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.PollingMode));
        private static readonly int RunStateWasPollingOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.wasPolling));
        private static readonly int RunStateIsBranchingOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.isBranching));
        internal static readonly int RunStateNewRamOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.NewRam));
        private static readonly int RunStateFastBootELFOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.FastBootELF));
        internal static readonly int RunStateGlobalNewIndexOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.GlobalNewIndex));
        private static readonly int RunStateBaseAddressOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.BaseAddress));
        internal static readonly int RunStateNewBaseAddressOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.NewBaseAddress));
        private static readonly int RunStateNextPcIndexOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.nextPCindex));
        private static readonly int RunStateCyclesRanOffset = (int)Marshal.OffsetOf<RuntimeState>(nameof(RuntimeState.cyclesRan));


        // Publish the runtime target through the authoritative EE handoff pointers
        // consumed by RunX86(). Chaining is not involved in this state transition.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitRuntimeTargetPublication(X64Emitter x, X64RegPlan p, X64Reg targetReg, bool activateCache)
        {
            X64Reg baseReg = p.T1;
            X64Reg pointerReg = p.T2;
            X64Reg selectorReg = X64Reg.R8;

            x.MovReg32Reg32(baseReg, targetReg);
            x.And32Imm(baseReg, unchecked((int)0xF0000000u));
            x.Cmp32Imm(baseReg, unchecked((int)0x90000000u));
            int isKseg0Rom = x.JeRel32Placeholder();
            x.Cmp32Imm(baseReg, unchecked((int)0xB0000000u));
            int isKseg1Rom = x.JeRel32Placeholder();
            x.Cmp32Imm(baseReg, unchecked((int)0x80000000u));
            int isKseg0Ram = x.JeRel32Placeholder();
            x.Cmp32Imm(baseReg, unchecked((int)0xA0000000u));
            int isKseg1Ram = x.JeRel32Placeholder();

            // kuseg: the expansion RAM is its own cached region (selector 2) at 0x05400000;
            // anything else here is main RAM addressed from 0, or from its uncached mirrors' start.
            x.MovReg32Reg32(baseReg, targetReg);
            x.Add32Imm(baseReg, unchecked(-0x05400000));
            x.Cmp32Imm(baseReg, unchecked((int)PX86.PS2Emulator.Memory.RAM.SIZE_EE_EXPANSION_RAM));
            int isExpansion = x.JbRel32Placeholder();
            x.MovReg32Reg32(baseReg, targetReg);
            x.And32Imm(baseReg, 0x30000000);
            x.MovReg32Imm32(selectorReg, 1);
            int selectedDefault = x.JmpRel32Placeholder();

            x.PatchRel32(isExpansion, x.Position);
            x.MovReg32Imm32(baseReg, 0x05400000);
            x.MovReg32Imm32(selectorReg, 2);
            int selectedExpansion = x.JmpRel32Placeholder();

            int kseg0Rom = x.Position;
            x.PatchRel32(isKseg0Rom, kseg0Rom);
            x.MovReg32Imm32(baseReg, unchecked((int)0x9FC00000u));
            x.MovReg32Imm32(selectorReg, 0);
            int selectedRom0 = x.JmpRel32Placeholder();

            int kseg1Rom = x.Position;
            x.PatchRel32(isKseg1Rom, kseg1Rom);
            x.MovReg32Imm32(baseReg, unchecked((int)0xBFC00000u));
            x.MovReg32Imm32(selectorReg, 0);
            int selectedRom1 = x.JmpRel32Placeholder();

            int kseg0Ram = x.Position;
            x.PatchRel32(isKseg0Ram, kseg0Ram);
            x.MovReg32Imm32(baseReg, unchecked((int)0x80000000u));
            x.MovReg32Imm32(selectorReg, 1);
            int selectedRam0 = x.JmpRel32Placeholder();

            int kseg1Ram = x.Position;
            x.PatchRel32(isKseg1Ram, kseg1Ram);
            x.MovReg32Imm32(baseReg, unchecked((int)0xA0000000u));
            x.MovReg32Imm32(selectorReg, 1);

            int selected = x.Position;
            x.PatchRel32(selectedDefault, selected);
            x.PatchRel32(selectedExpansion, selected);
            x.PatchRel32(selectedRom0, selected);
            x.PatchRel32(selectedRom1, selected);
            x.PatchRel32(selectedRam0, selected);

            LoadRunStatePtr(x, p, pointerReg);
            x.MovMem32(pointerReg, RunStateNewBaseAddressOffset, baseReg);
            x.MovMem8FromReg8(pointerReg, RunStateNewRamOffset, selectorReg);

            x.MovReg32Reg32(selectorReg, targetReg);
            x.Sub32RegReg(selectorReg, baseReg);
            x.Shr32Imm(selectorReg, 2);
            x.MovMem32(pointerReg, RunStateGlobalNewIndexOffset, selectorReg);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadCurrentCacheEntryPtr(X64Emitter x, X64RegPlan p, X64Reg dst)
        {
            // The executing ICache head is invariant for the block lifetime. Embed the
            // final host pointer directly instead of loading it through the local frame.
            x.MovReg64Imm64(dst, p.CurrentCacheEntryPtr);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadRunStatePtr(X64Emitter x, X64RegPlan p, X64Reg dst)
        {
            // RuntimeState storage is process-lifetime unmanaged state. Each block embeds
            // the stable pointer and avoids a stack load at every terminal/exception exit.
            x.MovReg64Imm64(dst, p.RuntimeStatePtr);
        }




        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0MacStatusCombinedLookupPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0MacStatusCombinedLookup);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0MacUnderOverLookupPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0MacUnderOverLookup);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0ClipBitsLookupPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0ClipBitsLookup);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0QBusyCyclesPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0QBusyCycles);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0DataMemPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0DataMem);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0RunningPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0Running);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu0StalledPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu0Stalled);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadVu1RunningPtr(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Imm64(dst, (long)NativeVu1Running);
        }

        // Cycles a unit owes the EE, into EAX: COUNT minus the unit's own clock. COUNT is
        // ChainCountReg while a chain runs and memory otherwise, and the unit's clock is a
        // field in its runtime state, so this is a subtract -- there is nothing to accumulate
        // and nothing to settle. It replaces EmitAccumulateVu{0,1}SyncCyclesThrough, which
        // between them emitted about thirteen instructions before EVERY gated macro to keep a
        // second copy of a number COUNT already carried, including a per-block baseline in a
        // frame slot and an idle test to decide whether to fold the delta in at all.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitOwedToVu(X64Emitter x, X64RegPlan p, long countAddress)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovReg32Reg32(X64Reg.RAX, ChainCountReg);
            else
                x.Mov32(X64Reg.RAX, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
            x.MovReg64Imm64(X64Reg.R11, countAddress);
            x.Sub32(X64Reg.RAX, X64Reg.R11, 0);
        }

        // Declare a unit level with the EE: its clock takes COUNT's value. Every place that
        // used to zero one of the old counters does this instead.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitLevelVuWithEe(X64Emitter x, X64RegPlan p, long countAddress)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovReg32Reg32(X64Reg.RAX, ChainCountReg);
            else
                x.Mov32(X64Reg.RAX, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
            x.MovReg64Imm64(X64Reg.R11, countAddress);
            x.MovMem32(X64Reg.R11, 0, X64Reg.RAX);
        }

        // Bring VU1 level with the EE for a macro that is about to observe it.
        //
        // Which VU1 is running cannot change while the emulator runs, so the choice is
        // made HERE, once, when the block is recompiled: in recompiler mode the block
        // carries a direct CALL to VU1's own native SyncX86 with no thunk and no
        // managed frame, and in interpreter mode it carries the managed thunk. The
        // emitted code has no test for it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitVu1SyncThrough(X64Emitter x, X64RegPlan p)
        {
            PX86.PS2Emulator.HWController.Vif vif = PX86.PS2Emulator.HWController.Vif.instance;
            PX86.PS2Emulator.VU.VU1.VU1 vu1 = _ee.VectorUnit1;

            long target = 0;
            if (vif != null)
            {
                switch (vif.Vu1Mode)
                {
                    case 0:
                        target = NativeVu1SyncToEePtr.ToInt64();
                        break;
                    case 1:
                        if (vu1 != null)
                            target = vif.vu1ThreadMode ? NativeVu1SyncToEePtr.ToInt64() : (long)vu1.SyncX86;
                        break;
                    case 2:
                        if (vu1 != null)
                            target = (long)vu1.SmartSyncX86;
                        break;
                    case 3:
                        if (vu1 != null)
                            target = vif.vu1ThreadMode ? NativeVu1SyncToEePtr.ToInt64() : (long)vu1.SmartV2SyncX86;
                        break;
                }
            }

            if (target == 0)
                return;

            if (NativeVu1Running == 0 || NativeVu1Count == 0)
                return;

            // A stopped VU has nothing to synchronize. Gate this before even deriving
            // COUNT - VU.Count so the EE never requests a no-op native sync merely to
            // level an idle unit's clock.
            LoadVu1RunningPtr(x, X64Reg.R11);
            x.TestMem8Imm8(X64Reg.R11, 0, 1);
            int vu1Idle = x.JzRel32Placeholder();

            // Running VU1 only: if nothing is owed, there is still no sync call.
            EmitOwedToVu(x, p, (long)NativeVu1Count);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int noDebt = x.JleRel32Placeholder();

            // The target reads COUNT out of CP0, so publish only when a real running-VU
            // sync is actually going to be entered.
            EmitPublishChainCount(x, p);
            x.SubRspImm32(32);
            x.MovReg64Imm64(X64Reg.RAX, target);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm32(32);
            EmitReloadChainCount(x, p);

            x.PatchRel32(noDebt, x.Position);
            x.PatchRel32(vu1Idle, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadTlbMapTablePtr(X64Emitter x, X64RegPlan p, X64Reg dst)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.Lea64(dst, ChainTlbMapReg, -ChainTlbMapBias);
            else if (p.UseTlbMapBase)
                x.MovReg64Reg64(dst, X64Reg.RBP);
            else
                x.Mov64(dst, FrameBase, LocalTlbMapTablePtrRsp);
        }

        // Locals are frame-base relative, so a footer entered through CALL rel32 reads
        // the identical slot as the block body. No RSP-shift compensation is required.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadTlbMapTablePtrFromFooter(X64Emitter x, X64RegPlan p, X64Reg dst)
        {
            LoadTlbMapTablePtr(x, p, dst);
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadResolvedMem32(X64Emitter x, int gpr, X64Reg dst)
        {
            x.Mov64(dst, FrameBase, LocalResolvedMem32BaseRsp + ((gpr & 31) * LocalResolvedMem32Stride));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void StoreResolvedMem32(X64Emitter x, int gpr, X64Reg src)
        {
            x.MovMem64(FrameBase, LocalResolvedMem32BaseRsp + ((gpr & 31) * LocalResolvedMem32Stride), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadResolvedVBase(X64Emitter x, int gpr, X64Reg dst)
        {
            x.Mov32(dst, FrameBase, LocalResolvedVBaseBaseRsp + ((gpr & 31) * LocalResolvedVBaseStride));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void StoreResolvedVBase(X64Emitter x, int gpr, X64Reg src)
        {
            x.MovMem32(FrameBase, LocalResolvedVBaseBaseRsp + ((gpr & 31) * LocalResolvedVBaseStride), src);
        }

        internal static int ResolvedRamTypeSlot(int gpr) =>
            LocalResolvedRamTypeBaseRsp + ((gpr & 31) * LocalResolvedRamTypeStride);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void LoadResolvedRamType(X64Emitter x, int gpr, X64Reg dst)
        {
            x.Mov32(dst, FrameBase, LocalResolvedRamTypeBaseRsp + ((gpr & 31) * LocalResolvedRamTypeStride));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void StoreResolvedRamType(X64Emitter x, int gpr, X64Reg src)
        {
            x.MovMem32(FrameBase, LocalResolvedRamTypeBaseRsp + ((gpr & 31) * LocalResolvedRamTypeStride), src);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void ClearResolvedMemoryBase(X64Emitter x, int gpr)
        {
            // A zero extent is the unseeded sentinel (no offset is below it).
            x.MovMem32Imm32(FrameBase, LocalResolvedSizeBaseRsp + ((gpr & 31) * LocalResolvedSizeStride), 0);
        }

        // Every architectural bank lives in one pinned allocation, so a single base
        // register covers GPr/HIloSA/HIloSA1/CPr/FPr/FCr/FAcc through bank displacements.
        // Only FrameBase, that unified base, and RBP (VU0/TLB) are preserved now.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int PreservedRegisterCount(X64RegPlan p)
        {
            int count = 1;                                        // FrameBase, always
            if (p.UseUnifiedStateBase) count++;                   // unified EE state base
            if (p.UseVu0Base || p.UseTlbMapBase) count++;         // RBP
            return count;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void PushPreservedRegisters(X64Emitter x, X64RegPlan p)
        {
            x.Push(FrameBase); x.RecordUnwindPush(FrameBase);
            if (p.UseUnifiedStateBase) { x.Push(p.GPrBase); x.RecordUnwindPush(p.GPrBase); }
            if (p.UseVu0Base || p.UseTlbMapBase) { x.Push(X64Reg.RBP); x.RecordUnwindPush(X64Reg.RBP); }

            // Entry RSP is 8 mod 16. Keep an even number of pushes so that after the
            // fixed local frame (8 mod 16) RSP is 16-byte aligned at native CALL sites.
            if ((PreservedRegisterCount(p) & 1) != 0)
            {
                x.Push(X64Reg.RAX); // alignment pad only; RAX is volatile
                x.RecordUnwindStackAllocation(8);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void PopPreservedRegisters(X64Emitter x, X64RegPlan p)
        {
            if ((PreservedRegisterCount(p) & 1) != 0)
                x.AddRspImm8(8); // discard alignment pad without clobbering a register

            if (p.UseVu0Base || p.UseTlbMapBase) x.Pop(X64Reg.RBP);
            if (p.UseUnifiedStateBase) x.Pop(p.GPrBase);
            x.Pop(FrameBase);
        }

        // Retire EE instructions into CP0 COUNT. Every EE instruction costs one
        // cycle; the argument can aggregate deferred NOPs into one native update.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitRetireCount(X64Emitter x, X64RegPlan p, int instructionCycles)
        {
            if (instructionCycles == 0)
                return;

            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.LastRetireStart = x.Position;
                x.Add32Imm(ChainCountReg, instructionCycles);
                x.LastRetireEnd = x.Position;
                x.LastRetireCycles = instructionCycles;
            }
            else
                x.AddMem32Imm32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)), instructionCycles);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitPublishChainCount(X64Emitter x, X64RegPlan p)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovMem32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)), ChainCountReg);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitReloadChainCount(X64Emitter x, X64RegPlan p)
        {
            if (p.CompileMode == X86CompileMode.Chain)
                x.Mov32(ChainCountReg, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitInitBlock(X64Emitter x, X64RegPlan p, EEJitContext* ctx, JitICacheEntry* iCachePtr, int globalIndex, PX86.PS2Emulator.Memory.TLB.MapEntry* tlbMapTablePtr)
        {
            p.UseCPrBase = true;
            if (p.CompileMode == X86CompileMode.Standalone)
            {
                // Standalone ABI owns its complete frame and preserves only the
                // nonvolatile registers selected by this block's register plan.
                PushPreservedRegisters(x, p);
                x.SubRspImm32(LocalFrameBytes);
                x.RecordUnwindStackAllocation(LocalFrameBytes);

                // Establish the frame base. Every local from here on is [FrameBase+disp],
                // which stays valid no matter how deep a footer CALL has pushed RSP.
                x.MovReg64Reg64(FrameBase, X64Reg.RSP);

                if (p.UseVu0NonvolatileXmm)
                {
                    x.MovdquStore(FrameBase, LocalXmm6Rsp, 6); x.RecordUnwindSaveXmm128(6, LocalXmm6Rsp);
                    x.MovdquStore(FrameBase, LocalXmm7Rsp, 7); x.RecordUnwindSaveXmm128(7, LocalXmm7Rsp);
                    x.MovdquStore(FrameBase, LocalXmm8Rsp, 8); x.RecordUnwindSaveXmm128(8, LocalXmm8Rsp);
                    x.MovdquStore(FrameBase, LocalXmm9Rsp, 9); x.RecordUnwindSaveXmm128(9, LocalXmm9Rsp);
                    x.MovdquStore(FrameBase, LocalXmm10Rsp, 10); x.RecordUnwindSaveXmm128(10, LocalXmm10Rsp);
                    x.MovdquStore(FrameBase, LocalXmm11Rsp, 11); x.RecordUnwindSaveXmm128(11, LocalXmm11Rsp);
                    x.MovdquStore(FrameBase, LocalXmm12Rsp, 12); x.RecordUnwindSaveXmm128(12, LocalXmm12Rsp);
                    x.MovdquStore(FrameBase, LocalXmm13Rsp, 13); x.RecordUnwindSaveXmm128(13, LocalXmm13Rsp);
                    x.MovdquStore(FrameBase, LocalXmm14Rsp, 14); x.RecordUnwindSaveXmm128(14, LocalXmm14Rsp);
                    x.MovdquStore(FrameBase, LocalXmm15Rsp, 15); x.RecordUnwindSaveXmm128(15, LocalXmm15Rsp);
                }
            }
            // Chain ABI arrives by JMP with RunX86Chain's permanent shared frame
            // already active. It must not push, allocate, save, or synthesize an RA.


            // Only repeated memory-base registers receive a cache slot. Zeroing the
            // selected slots makes reuse path-safe across retained CFG sections: a path
            // that has not resolved the base yet simply falls through to the full resolver.
            // Streaming-linear blocks emit their first selected-base resolution inline,
            // before any cached lookup can execute. Only CFG bodies need empty-slot
            // sentinels to distinguish entries that skipped an earlier resolution.
            uint memoryResolveMask = p.MemoryReuseStraightLine ? 0u : p.MemoryResolveCacheMask;
            int memoryResolveCount = System.Numerics.BitOperations.PopCount(memoryResolveMask);
            if (memoryResolveCount >= 2)
                x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            while (memoryResolveMask != 0)
            {
                int reg = System.Numerics.BitOperations.TrailingZeroCount(memoryResolveMask);
                int slot = LocalResolvedSizeBaseRsp + (reg * LocalResolvedSizeStride);
                if (memoryResolveCount >= 2)
                    x.MovMem32(FrameBase, slot, X64Reg.RAX);
                else
                    x.MovMem32Imm32(FrameBase, slot, 0);
                memoryResolveMask &= memoryResolveMask - 1;
            }

            // Publish compile-time constants to the emitter plan. Exit and exception
            // fragments embed these host pointers directly and perform no frame reloads.
            p.CurrentCacheBasePtr = (long)iCachePtr;
            p.CurrentCacheEntryPtr = (long)(iCachePtr + globalIndex);
            p.RuntimeStatePtr = (long)ctx->RunStatePtr;

            // The chain prologue establishes every permanent architectural base and
            // the shared TLB pointer once. Standalone blocks still materialize their
            // selected bases locally.
            if (p.CompileMode == X86CompileMode.Standalone)
            {
                if (p.UseTlbMapBase)
                    x.MovReg64Imm64(X64Reg.RBP, (long)tlbMapTablePtr);
                else if (p.UseTlbMapPointer)
                {
                    x.MovReg64Imm64(X64Reg.RAX, (long)tlbMapTablePtr);
                    x.MovMem64(FrameBase, LocalTlbMapTablePtrRsp, X64Reg.RAX);
                }

                // One base for every bank. GPrPtr is the start of the unified
                // RAM.CPU_REGISTERS_EE allocation (GprBankOffset == 0), and each bank is
                // reached from it through its Resolve*/…OffsetFromBase displacement.
                if (p.UseUnifiedStateBase)
                    x.MovReg64Imm64(p.GPrBase, (long)ctx->GPrPtr);
            }
            if (p.CompileMode == X86CompileMode.Chain)
                x.MovReg32Reg32(X64Reg.RAX, ChainCountReg);
            else
                x.Mov32(X64Reg.RAX, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
            if (p.CompileMode == X86CompileMode.Standalone)
                x.MovMem32(FrameBase, LocalCountStartRsp, X64Reg.RAX);


            // Macro bodies use RBP as the block-lifetime VU0 register-file base.
            // Preserve and initialize it once in the prologue; EE/COP1 bodies do not
            // invalidate it.
            if (p.CompileMode == X86CompileMode.Standalone && p.UseVu0Base)
            {
                x.MovReg64Imm64(X64Reg.RBP, (long)ctx->Vu0RegistersPtr);

                // Macro/VU prologue state.  These XMM registers are reserved by
                // the x86 JIT for the lifetime of the emitted block and are not
                // touched by EE/COP1 skeletons.  Macro bodies consume them directly
                // instead of reloading clamp constants per instruction.
                //   XMM12 = VU float exponent mask  (0x7F800000)
                //   XMM13 = VU float sign mask      (0x80000000)
                //   XMM14 = VU max finite           (0x7F7FFFFF)
                //   XMM11 = canonical VF0            (0,0,0,1.0f)
                //   XMM15 = zero vector
                //   XMM10 = negative max (0xFF7FFFFF, XMM14 | XMM13): the clamp's PMINUD bound
                //   XMM9  = 1.0f vector              (unwritten-lane MAC neutral)
                if (p.UseVu0NonvolatileXmm && NativeVu0PackedClampConstants != 0)
                {
                    x.MovReg64Imm64(X64Reg.RDX, (long)NativeVu0PackedClampConstants);
                    x.MovdquLoad(12, X64Reg.RDX, 0);
                    x.MovdquLoad(13, X64Reg.RDX, 16);
                    x.MovdquLoad(14, X64Reg.RDX, 32);
                    x.MovdquLoad(11, X64Reg.RDX, 48);
                    x.MovdquLoad(6, X64Reg.RDX, 64);
                    x.PxorXmm(15, 15);
                    // XMM10 = XMM14 | XMM13 = 0xFF7FFFFF, the clamp's PMINUD bound (negative max).
                    x.MovdquReg(10, 14);
                    x.PorXmm(10, 13);
                    x.MovReg32Imm32(X64Reg.RAX, 0x3F800000);
                    x.MovdXmmFromReg32(9, X64Reg.RAX);
                    x.Pshufd(9, 9, 0x00);
                }

            }


        }
        // Linear mixed-block arithmetic-run cache.  These are emitter fragments, not
        // runtime helper calls: the generated native code directly loads/stores the
        // architectural VU0 flag state at run boundaries.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitEnterVu0FlagStateCacheRun(X64Emitter x, X64RegPlan p)
        {
            p.Vu0FlagStateCacheActive = false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitFlushVu0FlagStateCacheRun(X64Emitter x, X64RegPlan p)
        {
            p.Vu0FlagStateCacheActive = false;
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitExitBlock(X64Emitter x, X64RegPlan p, int result)
        {
            int epilogue = x.Position;
            x.PatchEpiloguePatches(epilogue);

            EmitReturnBlock(x, p, result);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitDefaultNextPcIndex(X64Emitter x, X64RegPlan p, int nextIndex)
        {
            p.DefaultNextPcIndex = nextIndex;
            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.MovMem32Imm32(X64Reg.RSI, RunStateNextPcIndexOffset, nextIndex);
                return;
            }

            LoadRunStatePtr(x, p, p.T0);
            x.MovMem32Imm32(p.T0, RunStateNextPcIndexOffset, nextIndex);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitRuntimePathCommit(X64Emitter x, X64RegPlan p, int nextIndex, byte branching)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.MovMem32Imm32(X64Reg.RSI, RunStateGlobalIndexOffset, nextIndex);
                return;
            }

            LoadRunStatePtr(x, p, p.T0);
            x.MovMem8Imm8(p.T0, RunStateIsBranchingOffset, branching);
            if (nextIndex != p.DefaultNextPcIndex)
                x.MovMem32Imm32(p.T0, RunStateNextPcIndexOffset, nextIndex);

            EmitCommitCycles(x, p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitRuntimeCycleCommit(X64Emitter x, X64RegPlan p, byte branching)
        {
            // Chain COUNT remains live in R15D and is published once at outer return.
            // No RuntimeState publication is needed here.
            if (p.CompileMode == X86CompileMode.Chain)
                return;

            LoadRunStatePtr(x, p, p.T0);
            x.MovMem8Imm8(p.T0, RunStateIsBranchingOffset, branching);
            EmitCommitCycles(x, p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitRuntimePathCommitFromNewIndex(X64Emitter x, X64RegPlan p, byte branching)
        {
            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.Mov32(p.T1, X64Reg.RSI, RunStateGlobalNewIndexOffset);
                x.MovMem32(X64Reg.RSI, RunStateGlobalIndexOffset, p.T1);
                return;
            }

            LoadRunStatePtr(x, p, p.T0);
            x.MovMem8Imm8(p.T0, RunStateIsBranchingOffset, branching);
            x.Mov32(p.T1, p.T0, RunStateGlobalNewIndexOffset);
            x.MovMem32(p.T0, RunStateNextPcIndexOffset, p.T1);
            EmitCommitCycles(x, p);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void EmitCommitCycles(X64Emitter x, X64RegPlan p)
        {
            // Chain results are measured once at the outer return. Standalone blocks
            // publish their own COUNT delta for the managed block dispatcher.
            if (p.CompileMode == X86CompileMode.Standalone)
            {
                x.Mov32(X64Reg.R10, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(9)));
                x.Sub32(X64Reg.R10, FrameBase, LocalCountStartRsp);
                LoadRunStatePtr(x, p, X64Reg.R11);
                x.MovMem32(X64Reg.R11, RunStateCyclesRanOffset, X64Reg.R10);
            }
            // Publish COUNT at the block boundary.
            //
            // In chain mode ChainCountReg is the live COUNT and CPr[9] in the register
            // bank is only a snapshot. The VUs read CPr[9] -- their chain entry loads it
            // to work out what they owe -- so between publishes they pace off a stale
            // number and under-run.
            //
            // This is exactly where EmitAccumulateVu0/Vu1SyncCyclesThrough used to run,
            // which is why vuSyncCycles never had the problem: the counter was brought
            // current at every block boundary. Deleting those two calls without putting
            // the publish in their place left CPr[9] current at only a handful of
            // points -- and it is invisible with the EE interpreter, where CPr[9] IS
            // the live counter.
            EmitPublishChainCount(x, p);

        }

        // The EE's polling mode on entering the ICache entry at `entry`: its isPolling, but
        // left as it is when the entry is a polling loop's callee and not a polling loop itself
        // (JitICacheEntry.EnterBits). Clobbers RDX.
        internal static void EmitPollingModeFromEntry(X64Emitter x, X64Reg entry, X64Reg runState)
        {
            x.Movzx32FromMem8(X64Reg.RDX, entry, ChainCantJitOffset);
            x.Shr32Imm(X64Reg.RDX, global::PX86.PS2Emulator.EE.EE.JitICacheEntry.EnterShift);
            x.Cmp32Imm(X64Reg.RDX, 2);
            int keep = x.JccRel8Placeholder(0x84);
            x.MovMem8FromReg8(runState, RunStatePollingModeOffset, X64Reg.RDX);
            x.PatchRel8(keep, x.Position);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitKnownEntryPointer(X64Emitter x, X64RegPlan p, int targetIndex)
        {
            long ptr = p.CurrentCacheBasePtr + ((long)targetIndex * ICacheEntrySize);
            x.MovReg64Imm64(X64Reg.R10, ptr);
        }

        // The four dispatch gates as one dword, when the ICacheEntry layout keeps them as
        // four consecutive bytes (checked once here; otherwise the four tests are emitted).
        internal static readonly int DispatchGatesOffset = Math.Min(Math.Min(ICacheCacheValidOffset, ChainCantJitOffset),
            Math.Min(ChainIsBlockJitOffset, ICacheIsBlockHeadOffset));
        internal static readonly bool DispatchGatesPacked =
            Math.Max(Math.Max(ICacheCacheValidOffset, ChainCantJitOffset), Math.Max(ChainIsBlockJitOffset, ICacheIsBlockHeadOffset)) == DispatchGatesOffset + 3 &&
            ICacheCacheValidOffset != ChainCantJitOffset && ICacheCacheValidOffset != ChainIsBlockJitOffset &&
            ICacheCacheValidOffset != ICacheIsBlockHeadOffset && ChainCantJitOffset != ChainIsBlockJitOffset &&
            ChainCantJitOffset != ICacheIsBlockHeadOffset && ChainIsBlockJitOffset != ICacheIsBlockHeadOffset;
        // A block may be entered and leaves the polling mode off: every gate set but cantJIT's
        // byte, which is clear. A polling loop fails it and goes through the individual tests.
        internal static readonly int DispatchGatesOpen = 0x01010101 & ~(0xFF << (8 * (ChainCantJitOffset - DispatchGatesOffset)));

        // The gates of the target entry in R10, each a short jump out: returns how many.
        private static int EmitDispatchGates(X64Emitter x, System.Span<int> gates)
        {
            if (DispatchGatesPacked)
            {
                // cacheValid/EntryState/isBlockHead/isBlockJit are four adjacent bytes:
                // enterable is exactly DispatchGatesOpen in the dword they share.
                x.CmpMem32Imm32(X64Reg.R10, DispatchGatesOffset, DispatchGatesOpen);
                gates[0] = x.JccRel8Placeholder(0x85);
                return 1;
            }
            x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
            gates[0] = x.JccRel8Placeholder(0x84);
            x.TestMem8Imm8(X64Reg.R10, ChainCantJitOffset, 1);
            gates[1] = x.JccRel8Placeholder(0x85);
            x.TestMem8Imm8(X64Reg.R10, ChainIsBlockJitOffset, 1);
            gates[2] = x.JccRel8Placeholder(0x84);
            x.TestMem8Imm8(X64Reg.R10, ICacheIsBlockHeadOffset, 1);
            gates[3] = x.JccRel8Placeholder(0x84);
            return 4;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitKnownChainExit(X64Emitter x, X64RegPlan p, int result, int chainLink, int targetIndex)
        {
            long target = chainLink switch
            {
                0 => p.ChainKnownLink0Ptr,
                1 => p.ChainKnownLink1Ptr,
                2 => p.ChainKnownLink2Ptr,
                _ => 0
            };
            if (target == 0)
                throw new InvalidOperationException($"Chain block compiled without known-entry ChainLink{chainLink} pointer.");

            EmitKnownEntryPointer(x, p, targetIndex);
            if (result >= 0)
            {
                // The known link's normal path, done here: the same interrupt recognition,
                // budget, polling update and target gates, then this exit's OWN indirect
                // jump into the target. One shared jmp in the link served every transition
                // of the EE and mispredicted; a static exit nearly always goes to the same
                // block, so its own jump predicts. Anything the link would do more than
                // dispatch for -- a mature IRQ, the budget, a target to recompile or
                // interpret -- goes to the link unchanged with R10 already set.
                System.Span<int> gates = stackalloc int[4];
                int gateCount;
                if (chainLink != 0 && PendingAndPollingPacked && DispatchGatesPacked)
                {
                    System.Span<int> jumps = stackalloc int[2];
                    EmitPlainBoundary(x, jumps);
                    gateCount = EmitDispatchGates(x, gates);
                    x.JmpMem(X64Reg.R10, ChainDelegatePtrOffset);
                    for (int i = 0; i < 2; i++)
                        x.PatchRel32(jumps[i], x.Position);
                }
                else
                {
                    int irqMature = EmitMatureInterruptTest(x, near: true);
                    x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
                    int overBudget = x.JccRel8Placeholder(0x89);
                    if (chainLink != 0)
                    {
                        x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                        int skipPolling = x.JccRel8Placeholder(0x85);
                        EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
                        x.PatchRel8(skipPolling, x.Position);
                    }
                    gateCount = EmitDispatchGates(x, gates);
                    x.JmpMem(X64Reg.R10, ChainDelegatePtrOffset);
                    x.PatchRel8(irqMature, x.Position);
                    x.PatchRel8(overBudget, x.Position);
                }

                int toLink = x.Position;
                for (int i = 0; i < gateCount; i++)
                    x.PatchRel8(gates[i], toLink);
            }
            x.MovEaxImm32(result);
            x.JmpAbsoluteRel32(target);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitNormalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
        {
            int epilogue = x.Position;
            x.PatchEpiloguePatches(epilogue);
            EmitRuntimePathCommit(x, p, p.CompileMode == X86CompileMode.Chain ? endIndex + 1 : endIndex, 0);
            if (p.CompileMode == X86CompileMode.Chain)
                EmitKnownChainExit(x, p, result, 0, endIndex + 1);
            else
                EmitReturnBlock(x, p, result, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitVerticalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
        {
            int epilogue = x.Position;
            x.PatchEpiloguePatches(epilogue);
            EmitRuntimePathCommit(x, p, p.CompileMode == X86CompileMode.Chain ? endIndex + 1 : endIndex, 4);
            if (p.CompileMode == X86CompileMode.Chain)
                EmitKnownChainExit(x, p, result, 2, endIndex + 1);
            else
                EmitReturnBlock(x, p, result, 2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitReturnBlock(X64Emitter x, X64RegPlan p, int result, int chainLink = 0)
        {
            x.MovEaxImm32(result);
            EmitReturnEaxBlock(x, p, chainLink);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitReturnEaxBlock(X64Emitter x, X64RegPlan p, int chainLink = 0)
        {
            // Return value is already in EAX.  Every return site jumps to one shared
            // block-local teardown epilogue appended after all other late footers.
            // This prevents CFG exits, exception exits, syscall/eret returns and
            // shared memory faults from duplicating XMM restores, stack teardown,
            // preserved-register restores and RET.
            int patch = x.JmpRel32Placeholder();
            if (p.CompileMode != X86CompileMode.Chain || chainLink == 0)
                x.ReturnEpilogueJumpPatches.Add(patch);
            else if (chainLink == 1)
                x.ChainLink1ReturnPatches.Add(patch);
            else if (chainLink == 2)
                x.ChainLink2ReturnPatches.Add(patch);
            else if (chainLink == 3)
                x.ChainLink3ReturnPatches.Add(patch);
            else
                throw new ArgumentOutOfRangeException(nameof(chainLink));
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitSharedReturnEpilogue(X64Emitter x, X64RegPlan p)
        {
            int totalReturns = x.ReturnEpilogueJumpPatches.Count + x.ChainLink1ReturnPatches.Count + x.ChainLink2ReturnPatches.Count + x.ChainLink3ReturnPatches.Count;
            if (totalReturns == 0)
                return;

            if (p.CompileMode == X86CompileMode.Chain)
            {
                EmitChainReturnEpilogue(x, x.ReturnEpilogueJumpPatches, p.ChainLink0Ptr, 0);
                EmitChainReturnEpilogue(x, x.ChainLink1ReturnPatches, p.ChainLink1Ptr, 1);
                EmitChainReturnEpilogue(x, x.ChainLink2ReturnPatches, p.ChainLink2Ptr, 2);
                EmitChainReturnEpilogue(x, x.ChainLink3ReturnPatches, p.ChainLink3Ptr, 3);
                return;
            }

            int epilogue = x.Position;
            for (int i = 0; i < x.ReturnEpilogueJumpPatches.Count; i++)
                x.PatchRel32(x.ReturnEpilogueJumpPatches[i], epilogue);
            for (int i = 0; i < x.ChainLink1ReturnPatches.Count; i++)
                x.PatchRel32(x.ChainLink1ReturnPatches[i], epilogue);
            for (int i = 0; i < x.ChainLink2ReturnPatches.Count; i++)
                x.PatchRel32(x.ChainLink2ReturnPatches[i], epilogue);
            for (int i = 0; i < x.ChainLink3ReturnPatches.Count; i++)
                x.PatchRel32(x.ChainLink3ReturnPatches[i], epilogue);
            x.ReturnEpilogueJumpPatches.Clear();
            x.ChainLink1ReturnPatches.Clear();
            x.ChainLink2ReturnPatches.Clear();
            x.ChainLink3ReturnPatches.Clear();


            // A terminal exit may be taken from inside an inlined-JAL footer body, where
            // RSP sits below the block frame by one CALL return address plus its alignment
            // adjust per nesting level. Restoring RSP from the frame base discards that
            // nesting in one instruction, whatever its depth.
            x.MovReg64Reg64(X64Reg.RSP, FrameBase);

            if (p.UseVu0NonvolatileXmm)
            {
                x.MovdquLoad(6, FrameBase, LocalXmm6Rsp);
                x.MovdquLoad(7, FrameBase, LocalXmm7Rsp);
                x.MovdquLoad(8, FrameBase, LocalXmm8Rsp);
                x.MovdquLoad(9, FrameBase, LocalXmm9Rsp);
                x.MovdquLoad(10, FrameBase, LocalXmm10Rsp);
                x.MovdquLoad(11, FrameBase, LocalXmm11Rsp);
                x.MovdquLoad(12, FrameBase, LocalXmm12Rsp);
                x.MovdquLoad(13, FrameBase, LocalXmm13Rsp);
                x.MovdquLoad(14, FrameBase, LocalXmm14Rsp);
                x.MovdquLoad(15, FrameBase, LocalXmm15Rsp);
            }
            x.AddRspImm32(LocalFrameBytes);
            PopPreservedRegisters(x, p);
            x.Ret();
        }


        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitChainReturnEpilogue(X64Emitter x, X64Emitter.IntPatchBuffer patches, long target, int link)
        {
            if (patches.Count == 0)
                return;
            if (target == 0)
                throw new InvalidOperationException($"Chain block compiled without ChainLink{link} pointer.");
            // Straight to the link; only a block with a great many exits shares one jump to it.
            if (x.TryPatchAbsolute(patches, target))
            {
                patches.Clear();
                return;
            }
            int epilogue = x.Position;
            for (int i = 0; i < patches.Count; i++)
                x.PatchRel32(patches[i], epilogue);
            patches.Clear();
            x.JmpAbsoluteRel32(target);
        }


        // pendingInterrupt and isInterrupted are adjacent bools: "pending and not already in
        // a handler" is exactly the word 0x0001, one compare instead of two tests.
        internal static readonly bool InterruptFlagsPacked =
            RunStateIsInterruptedOffset == RunStatePendingInterruptOffset + 1;

        // The link's interrupt recognition: a pending IRQ, not inside a handler, whose
        // COUNT has reached InterruptExecCount. Returns the jump taken when it is mature;
        // falls through otherwise.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        // near: the caller's target lies within a short jump (PatchRel8).
        private static int EmitMatureInterruptTest(X64Emitter x, bool near = false)
        {
            int skipA, skipB = -1;
            if (InterruptFlagsPacked)
            {
                x.CmpMem16Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                skipA = x.JccRel8Placeholder(0x85);
            }
            else
            {
                x.TestMem8Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                skipA = x.JccRel8Placeholder(0x84);
                x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                skipB = x.JccRel8Placeholder(0x85);
            }
            // Mature when COUNT - InterruptExecCount is non-negative (modular).
            x.Cmp32(ChainCountReg, X64Reg.RSI, RunStateInterruptExecCountOffset);
            int mature = near ? x.JccRel8Placeholder(0x89) : x.JnsRel32Placeholder();
            x.PatchRel8(skipA, x.Position);
            if (skipB >= 0)
                x.PatchRel8(skipB, x.Position);
            return mature;
        }

        // pendingInterrupt and PollingMode in one test.
        private static readonly bool PendingAndPollingPacked =
            RunStatePendingInterruptOffset + 2 == RunStatePollingModeOffset;

        // The boundary tests of a link with a polling update, for the entry in R10, when nothing
        // is out of the ordinary: no interrupt pending, the budget not reached, the polling mode
        // off, and an entry that leaves it off (an entry that would clear it finds it clear, and
        // inside a handler it is not written). Every other case takes one of the jumps returned
        // and needs the link's own tests, in their order.
        private static void EmitPlainBoundary(X64Emitter x, System.Span<int> jumps)
        {
            x.TestMem32Imm32(X64Reg.RSI, RunStatePendingInterruptOffset, 0x00FF00FF);
            jumps[0] = x.JnzRel32Placeholder();
            x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
            jumps[1] = x.JnsRel32Placeholder();
        }

        // Known link 1 with the target's entry in R10 and GlobalIndex committed.
        private static void EmitToKnownLink1(X64Emitter x, X64RegPlan p)
        {
            x.MovEaxImm32(0);
            x.JmpAbsoluteRel32(p.ChainKnownLink1Ptr);
        }

        // A chain block's register jump inside main RAM can take the short exit below.
        internal static bool ShortRegisterJump(X64RegPlan p) =>
            p.CompileMode == X86CompileMode.Chain && p.ChainLink3Ptr != 0 && p.ChainKnownLink1Ptr != 0 &&
            PendingAndPollingPacked && DispatchGatesPacked && ICacheEntrySize == 16 && TlbMapEntrySize == 32 &&
            PX86.PS2Emulator.HWController.Vif.instance?.vu1ThreadMode != true &&
            p.CurrentCacheBasePtr == (long)_ee.EE_RAM_JitCache;

        // The whole exit of a register jump after its delay slot, which left the target's
        // register alone: the target looked up and committed once. A target backed by main RAM is
        // in this block's own code cache; anywhere else goes the long way (elsewhere).
        internal static void EmitShortRegisterJump(X64Emitter x, X64RegPlan p, int targetGpr, Action<X64Emitter> elsewhere)
        {
            x.Mov32(X64Reg.RAX, p.GPrBase, targetGpr);
            // The page's MapEntry (32 bytes each).
            if (X64Emitter.UseBmi2)
            {
                EmitPageIndex(x, p, X64Reg.R11, X64Reg.RAX);
                x.Shl32Imm(X64Reg.R11, 5);
            }
            else
            {
                x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX);
                x.Shr32Imm(X64Reg.R11, 7);
                x.And32Imm(X64Reg.R11, -TlbMapEntrySize);
            }
            long eeRam = (long)PX86.PS2Emulator.Memory.RAM.EE;
            if (Instructions.Macros.RamPointerCellNear(eeRam, out int ramCell))
                x.Mov64(X64Reg.RDX, X64Reg.RBP, ramCell);
            else
                x.MovReg64Imm64(X64Reg.RDX, eeRam);
            x.Cmp64BaseIndexDisp(X64Reg.RDX, ChainTlbMapReg, X64Reg.R11, TlbMapEntryMem32Offset - ChainTlbMapBias);
            x.AddColdPath(x.JnzRel32Placeholder(), elsewhere);
            x.Mov32BaseIndexDisp(X64Reg.RCX, ChainTlbMapReg, X64Reg.R11, TlbMapEntryVBaseOffset - ChainTlbMapBias);
            x.MovMem32(X64Reg.RSI, RunStateBaseAddressOffset, X64Reg.RCX);
            x.Sub32RegReg(X64Reg.RAX, X64Reg.RCX);                  // word index * 4
            x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr);
            x.Lea64BaseIndexScale4(X64Reg.R10, X64Reg.R10, X64Reg.RAX);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.MovMem32(X64Reg.RSI, RunStateGlobalIndexOffset, X64Reg.RAX);

            System.Span<int> jumps = stackalloc int[2];
            EmitPlainBoundary(x, jumps);
            System.Span<int> gates = stackalloc int[4];
            EmitDispatchGates(x, gates);
            x.JmpMem(X64Reg.R10, ChainDelegatePtrOffset);
            x.PatchRel8(gates[0], x.Position);
            for (int i = 0; i < 2; i++)
                x.PatchRel32(jumps[i], x.Position);
            EmitToKnownLink1(x, p);
        }

        // Taken up-branch to a label inside this block (chain mode). It applies what the
        // known link would apply to the target -- the invocation budget, the target still
        // being valid code, the polling-mode update -- and then jumps straight to the label
        // instead of leaving through the link and re-entering the block head. At the budget,
        // or when the target's code was invalidated, it takes the normal terminal exit, and
        // so does a pending interrupt whose COUNT has matured (tested first, as the link
        // tests it). Returns the jump to patch to the target's label.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static int EmitUpBranchInBlock(X64Emitter x, X64RegPlan p, int targetIndex)
        {
            if (!PendingAndPollingPacked || !DispatchGatesPacked || ChainCantJitOffset != ICacheCacheValidOffset + 1)
                return EmitUpBranchTests(x, p, targetIndex);

            x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr + ((long)targetIndex * ICacheEntrySize));
            int[] jumps = new int[2];
            EmitPlainBoundary(x, jumps);
            x.CmpMem16Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);        // valid, EntryState clear
            int invalidated = x.JnzRel32Placeholder();
            int loop = x.Position;
            int toLoop = x.JmpRel32Placeholder();
            x.AddColdPath(invalidated, c =>
            {
                for (int i = 0; i < 2; i++)
                    c.PatchRel32(jumps[i], c.Position);
                c.PatchRel32(EmitUpBranchTests(c, p, targetIndex), loop);
            });
            return toLoop;
        }

        private static int EmitUpBranchTests(X64Emitter x, X64RegPlan p, int targetIndex)
        {
            // The link's interrupt recognition, same tests in the same order: a mature
            // pending IRQ (not already inside a handler) leaves through the terminal exit,
            // whose link probes it exactly as every pass of the loop used to.
            int interruptMature = EmitMatureInterruptTest(x);

            // COUNT >= budget, as the sign of the modular difference (wrap-safe).
            x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
            int overBudget = x.JnsRel32Placeholder();

            x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr + ((long)targetIndex * ICacheEntrySize));
            x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
            int invalidated = x.JzRel32Placeholder();

            x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
            int skipPolling = x.JccRel8Placeholder(0x85);
            EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
            x.PatchRel8(skipPolling, x.Position);
            int toLabel = x.JmpRel32Placeholder();

            x.PatchRel32(overBudget, x.Position);
            x.PatchRel32(invalidated, x.Position);
            x.PatchRel32(interruptMature, x.Position);
            EmitTerminalBranchExitBlock(x, p, targetIndex);
            return toLabel;
        }

        // The taken back edge of a countdown delay loop: the body is ADDIU rs, rs, -1 and
        // NOPs, the branch BNE rs, $zero back to the body's first instruction, its delay
        // slot a NOP -- every pass costs exactly cyclesPerPass and changes nothing but rs
        // and COUNT. The back edge's tests run as EmitUpBranchInBlock runs them; when they
        // pass, the passes the loop would still make are worked out at once instead of
        // run: it leaves after pass j at the first j where rs reaches zero (through the
        // branch's not-taken path, at notTakenTail) or where a back-edge test fails (the
        // budget, or a pending interrupt maturing -- the same terminal exit). Nothing the
        // tests read can change inside such a loop (no store, no COP0, no exception), so
        // the pass they first fail at is ceil(distance / cyclesPerPass). The polling-mode
        // update every passing back edge repeats is made once.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitCountdownLoopBackEdge(X64Emitter x, X64RegPlan p, int targetIndex, int rs, int cyclesPerPass, int notTakenTail)
        {
            int interruptMature = EmitMatureInterruptTest(x);
            x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
            int overBudget = x.JnsRel32Placeholder();
            x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr + ((long)targetIndex * ICacheEntrySize));
            x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
            int invalidated = x.JzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
            int skipPolling = x.JccRel8Placeholder(0x85);
            EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
            x.PatchRel8(skipPolling, x.Position);

            // R9D = rs (non-zero here). ECX = cycles to the nearest back-edge test that fails:
            // the budget, or a pending interrupt (outside a handler) maturing -- both > 0, the
            // tests having just passed.
            int gpr = X64RegPlan.GprOffset(rs);
            x.Mov32(X64Reg.R9, p.GPrBase, gpr);
            x.Mov32(X64Reg.RCX, FrameBase, ChainCycleLimitRsp);
            x.Sub32RegReg(X64Reg.RCX, ChainCountReg);
            int noIrqA, noIrqB = -1;
            if (InterruptFlagsPacked)
            {
                x.CmpMem16Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                noIrqA = x.JnzRel32Placeholder();
            }
            else
            {
                x.TestMem8Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                noIrqA = x.JzRel32Placeholder();
                x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                noIrqB = x.JnzRel32Placeholder();
            }
            x.Mov32(X64Reg.RDX, X64Reg.RSI, RunStateInterruptExecCountOffset);
            x.Sub32RegReg(X64Reg.RDX, ChainCountReg);
            x.Cmp32RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Cmovl32RegReg(X64Reg.RCX, X64Reg.RDX);
            x.PatchRel32(noIrqA, x.Position);
            if (noIrqB >= 0) x.PatchRel32(noIrqB, x.Position);

            // RAX = the pass whose back edge would fail: ceil(ECX / cyclesPerPass).
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);                    // zero-extends
            x.Add64Imm(X64Reg.RAX, cyclesPerPass - 1);
            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            x.MovReg32Imm32(X64Reg.R8, cyclesPerPass);
            x.Code.Add(0x49); x.Code.Add(0xF7); x.Code.Add(0xF0);       // div r8
            x.MovReg32Reg32(X64Reg.R8, X64Reg.R9);                      // rs as unsigned, zero-extended
            x.Cmp64RegReg(X64Reg.RAX, X64Reg.R8);
            int failsFirst = x.JbRel32Placeholder();

            // rs reaches zero first, on pass rs: rs = 0, then the not-taken path's tail.
            x.Imul32RegRegImm32(X64Reg.RAX, X64Reg.R9, cyclesPerPass);
            x.Add32RegReg(ChainCountReg, X64Reg.RAX);
            x.MovMem64Imm32(p.GPrBase, gpr, 0);
            x.PatchRel32(x.JmpRel32Placeholder(), notTakenTail);

            // A back-edge test fails after pass RAX: rs -= RAX, then the terminal exit.
            x.PatchRel32(failsFirst, x.Position);
            x.Imul32RegRegImm32(X64Reg.RDX, X64Reg.RAX, cyclesPerPass);
            x.Add32RegReg(ChainCountReg, X64Reg.RDX);
            x.Sub32RegReg(X64Reg.R9, X64Reg.RAX);
            x.Movsxd32To64(X64Reg.R9, X64Reg.R9);
            x.MovMem64(p.GPrBase, gpr, X64Reg.R9);
            EmitTerminalBranchExitBlock(x, p, targetIndex);

            x.PatchRel32(overBudget, x.Position);
            x.PatchRel32(invalidated, x.Position);
            x.PatchRel32(interruptMature, x.Position);
            EmitTerminalBranchExitBlock(x, p, targetIndex);
        }

        // The taken back edge of a timed COP0-condition poll (X86BlockBuilder.IsConditionPollLoop):
        // every pass costs exactly cyclesPerPass and changes nothing but rs and COUNT, and
        // the condition cannot change inside the run's slice. The back edge's tests run as
        // EmitUpBranchInBlock runs them; when they pass, the passes that would all run to this
        // back edge and pass its tests again are made at once: with rs = r (> 0) and F the
        // pass whose back-edge test first fails (ceil(distance / cyclesPerPass), as for a
        // countdown loop), min(r - 1, F - 1) passes leave rs above zero and every test
        // passing. The pass after them runs as code: it leaves through BLEZ or its failing
        // test exactly where the loop would. Returns the rel32 that jumps to the loop.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static int EmitConditionPollLoopBackEdge(X64Emitter x, X64RegPlan p, int targetIndex, int rs, int cyclesPerPass)
        {
            int interruptMature = EmitMatureInterruptTest(x);
            x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
            int overBudget = x.JnsRel32Placeholder();
            x.MovReg64Imm64(X64Reg.R10, p.CurrentCacheBasePtr + ((long)targetIndex * ICacheEntrySize));
            x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
            int invalidated = x.JzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
            int skipPolling = x.JccRel8Placeholder(0x85);
            EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
            x.PatchRel8(skipPolling, x.Position);

            // ECX = cycles to the nearest back-edge test that fails: the budget, or a pending
            // interrupt (outside a handler) maturing -- both > 0, the tests having just passed.
            int gpr = X64RegPlan.GprOffset(rs);
            x.Mov32(X64Reg.RCX, FrameBase, ChainCycleLimitRsp);
            x.Sub32RegReg(X64Reg.RCX, ChainCountReg);
            int noIrqA, noIrqB = -1;
            if (InterruptFlagsPacked)
            {
                x.CmpMem16Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                noIrqA = x.JnzRel32Placeholder();
            }
            else
            {
                x.TestMem8Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                noIrqA = x.JzRel32Placeholder();
                x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                noIrqB = x.JnzRel32Placeholder();
            }
            x.Mov32(X64Reg.RDX, X64Reg.RSI, RunStateInterruptExecCountOffset);
            x.Sub32RegReg(X64Reg.RDX, ChainCountReg);
            x.Cmp32RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Cmovl32RegReg(X64Reg.RCX, X64Reg.RDX);
            x.PatchRel32(noIrqA, x.Position);
            if (noIrqB >= 0) x.PatchRel32(noIrqB, x.Position);

            // RAX = F - 1 = (ECX - 1) / cyclesPerPass; R9 = r - 1 (r > 0: BLEZ did not leave).
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);                    // zero-extends
            x.Add64Imm(X64Reg.RAX, -1);
            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            x.MovReg32Imm32(X64Reg.R8, cyclesPerPass);
            x.Code.Add(0x49); x.Code.Add(0xF7); x.Code.Add(0xF0);       // div r8
            x.Mov32(X64Reg.R9, p.GPrBase, gpr);
            x.Add32Imm(X64Reg.R9, -1);                                  // r - 1, 0 .. 2^31 - 2
            x.Cmp64RegReg(X64Reg.R9, X64Reg.RAX);
            x.Cmovl64RegReg(X64Reg.RAX, X64Reg.R9);                     // m = min(r - 1, F - 1)
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            int nothingToSkip = x.JzRel32Placeholder();
            x.Imul32RegRegImm32(X64Reg.RDX, X64Reg.RAX, cyclesPerPass);
            x.Add32RegReg(ChainCountReg, X64Reg.RDX);
            x.Mov32(X64Reg.R9, p.GPrBase, gpr);
            x.Sub32RegReg(X64Reg.R9, X64Reg.RAX);                       // stays > 0
            x.Movsxd32To64(X64Reg.R9, X64Reg.R9);
            x.MovMem64(p.GPrBase, gpr, X64Reg.R9);
            x.PatchRel32(nothingToSkip, x.Position);
            int toLabel = x.JmpRel32Placeholder();

            x.PatchRel32(overBudget, x.Position);
            x.PatchRel32(invalidated, x.Position);
            x.PatchRel32(interruptMature, x.Position);
            EmitTerminalBranchExitBlock(x, p, targetIndex);
            return toLabel;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int targetIndex)
        {
            EmitRuntimePathCommit(x, p, targetIndex, 3);
            if (p.CompileMode == X86CompileMode.Chain)
                EmitKnownChainExit(x, p, 0, 1, targetIndex);
            else
            {
                x.MovEaxImm32(0);
                EmitReturnEaxBlock(x, p, 1);
            }
        }

        // A VU0 finish/wait interlock has not retired the current EE macro yet.
        // End this EE chain invocation and retry the same instruction on the next
        // main-loop tick. This is a scheduler yield, not a guest branch: COUNT and
        // all macro architectural state remain untouched.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitVu0InterlockYield(X64Emitter x, X64RegPlan p, int instructionIndex)
        {
            if (instructionIndex < 0)
                throw new InvalidOperationException("VU0 interlock yield emitted without a current instruction index.");

            if (p.CompileMode == X86CompileMode.Chain)
            {
                x.MovMem32Imm32(X64Reg.RSI, RunStateGlobalIndexOffset, instructionIndex);

                // ChainKnownLink0 performs the normal pending-IRQ check, then the
                // invocation-budget check. Setting this invocation's limit to zero
                // makes that boundary return to the outer scheduler instead of
                // redispatching the same macro inside native code. The next
                // RunX86Chain call receives a fresh limit from its caller.
                x.MovMem32(FrameBase, ChainCycleLimitRsp, ChainCountReg);
                EmitKnownChainExit(x, p, 0, 0, instructionIndex);
                return;
            }

            EmitRuntimePathCommit(x, p, instructionIndex, 0);
            x.MovEaxImm32(0);
            EmitReturnEaxBlock(x, p, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
        {
            // Preserve the original JR/JALR contract exactly: this exit never wrote
            // blockEnd. GlobalNewIndex remains the authoritative runtime target and
            // the branch state machine commits it after return.
            EmitRuntimeCycleCommit(x, p, 5);
            if (p.CompileMode == X86CompileMode.Chain && p.ChainLink3Ptr != 0 &&
                PX86.PS2Emulator.HWController.Vif.instance?.vu1ThreadMode != true)
            {
                // ChainLink3's normal path, done here: commit the target, then the same
                // interrupt, budget, polling and target gates, and this exit's OWN indirect
                // jump. The link's one shared jmp served every JR/JALR of the EE and
                // mispredicted; a given return site goes to few places. A region change,
                // a mature IRQ, the budget or a target to recompile or interpret goes to
                // the link, which commits again (the same values) and handles it.
                x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RSI, RunStateOldRamOffset);
                x.Cmp8RegMem(X64Reg.RDX, X64Reg.RSI, RunStateNewRamOffset);
                int regionChange = x.JnzRel32Placeholder();
                x.Mov32(X64Reg.RDX, X64Reg.RSI, RunStateNewBaseAddressOffset);
                x.MovMem32(X64Reg.RSI, RunStateBaseAddressOffset, X64Reg.RDX);
                x.Mov32(X64Reg.R9, X64Reg.RSI, RunStateGlobalNewIndexOffset);
                x.MovMem32(X64Reg.RSI, RunStateGlobalIndexOffset, X64Reg.R9);
                int irqMature = EmitMatureInterruptTest(x, near: true);
                x.Cmp32(ChainCountReg, FrameBase, ChainCycleLimitRsp);
                int overBudget = x.JccRel8Placeholder(0x89);
                x.Imul64RegRegImm32(X64Reg.R10, X64Reg.R9, ICacheEntrySize);
                x.Add64(X64Reg.R10, X64Reg.RSI, RunStateICachePtrOffset);
                x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                int skipPolling = x.JccRel8Placeholder(0x85);
                EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
                x.PatchRel8(skipPolling, x.Position);
                System.Span<int> gates = stackalloc int[4];
                int gateCount = EmitDispatchGates(x, gates);
                x.JmpMem(X64Reg.R10, ChainDelegatePtrOffset);
                int toLink = x.Position;
                x.PatchRel32(regionChange, toLink);
                x.PatchRel8(irqMature, toLink);
                x.PatchRel8(overBudget, toLink);
                for (int i = 0; i < gateCount; i++)
                    x.PatchRel8(gates[i], toLink);
            }
            x.MovEaxImm32(0);
            EmitReturnEaxBlock(x, p, 3);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitExceptionStateBlock(X64Emitter x, X64RegPlan p, int endIndex)
        {
            EmitRuntimePathCommit(x, p, endIndex, 0);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitBreakTerminalBlock(X64Emitter x, X64RegPlan p, int breakIndex)
        {
            EmitRuntimePathCommit(x, p, breakIndex, 0);

            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(13)));
            x.And32Imm(p.T0, unchecked((int)~0x7Cu));
            x.Or32Imm(p.T0, 9 << 2);
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(13)), p.T0);

            x.MovMem32Imm32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(14)), breakIndex << 2);

            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)));
            x.Or32Imm(p.T0, 2);
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)), p.T0);

            EmitReturnBlock(x, p, global::PX86.PS2Emulator.EE.EE.EXC_Break);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitSyscallTerminalBlock(X64Emitter x, X64RegPlan p, int syscallIndex, int instructionCycles)
        {
            // SYSCALL owns the live exception-state transition.
            LoadRunStatePtr(x, p, p.T0);
            x.MovMem8Imm8(p.T0, RunStateIsInterruptedOffset, 1);

            // ExecPS2 is the only syscall allowed to enter managed code here. Test the
            // live EE.FastBootELF value at execution time; never bake it at recompile time.
            x.Mov32(p.T0, p.GPrBase, X64RegPlan.GprOffset(3));
            x.Cmp32Imm(p.T0, SYSCALL_EXEC_PS2);
            int normalSyscall = x.JnzRel32Placeholder();

            // FastBootELF lives directly in RuntimeState at offset 0x09.
            // Read the live byte without a mirror or managed callback.
            LoadRunStatePtr(x, p, X64Reg.RAX);
            x.TestMem8Imm8(X64Reg.RAX, RunStateFastBootELFOffset, 1);
            int continueNormalFromFastBootTest = x.JzRel32Placeholder();

            // The callback contract is exact: nonzero means FastBootReturn (-2).
            // Metadata helpers use RAX as scratch, so return the contract constant
            // instead of attempting to preserve callback EAX through those writes.
            EmitRuntimePathCommit(x, p, syscallIndex, 0);
            EmitReturnBlock(x, p, FastBootReturn);

            int continueNormal = x.Position;
            x.PatchRel32(continueNormalFromFastBootTest, continueNormal);
            x.PatchRel32(normalSyscall, continueNormal);

            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(13)));
            x.And32Imm(p.T0, unchecked((int)~0x7Cu));
            x.Or32Imm(p.T0, 8 << 2);
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(13)), p.T0);
            LoadRunStatePtr(x, p, p.T0);
            x.Mov32(p.T0, p.T0, RunStateBaseAddressOffset);
            x.Or32Imm(p.T0, syscallIndex << 2);
            x.MovMem32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(14)), p.T0);
            x.OrMem32Imm32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)), 2);

            x.MovReg32Imm32(p.T0, unchecked((int)0x80000180u));
            EmitRuntimeTargetPublication(x, p, p.T0, false);
            // Normal SYSCALL returns success in the interpreter and therefore retires
            // exactly this decoded instruction's cycle cost. FastBootReturn above is
            // negative and deliberately bypasses this retirement, matching RunX.
            EmitRetireCount(x, p, instructionCycles);
            EmitRuntimePathCommit(x, p, 0x60, 5);
            EmitReturnBlock(x, p, 0, 3);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitEretTerminalBlock(X64Emitter x, X64RegPlan p, int instructionCycles)
        {
            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)));
            x.Test32Imm(p.T0, 4);
            int useEpc = x.JzRel32Placeholder();
            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(30)));
            x.AndMem32Imm32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)), unchecked((int)~4u));
            int haveReturn = x.JmpRel32Placeholder();
            int useEpcLabel = x.Position;
            x.PatchRel32(useEpc, useEpcLabel);
            x.Mov32(p.T0, p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(14)));
            x.AndMem32Imm32(p.CPrBase, p.CprOffsetFromBase(X64RegPlan.CprOffset(12)), unchecked((int)~2u));
            x.PatchRel32(haveReturn, x.Position);

            // ERET owns the live runtime-state transition.
            LoadRunStatePtr(x, p, p.T1);
            x.MovMem8Imm8(p.T1, RunStateIsInterruptedOffset, 0);
            x.Movzx32FromMem8(p.T2, p.T1, RunStateWasPollingOffset);
            x.MovMem8FromReg8(p.T1, RunStatePollingModeOffset, p.T2);

            EmitRuntimeTargetPublication(x, p, p.T0, false);

            // ERET returns success in the interpreter; retire exactly its decoded cost
            // after the architectural state transition and before leaving the instruction.
            EmitRetireCount(x, p, instructionCycles);

            // Returning to a misaligned address is an instruction-fetch address error there,
            // as JR's is (ExecSyscall ends its syscall with one).
            x.Test32Imm(p.T0, 3);
            int aligned = x.JzRel32Placeholder();
            LoadRunStatePtr(x, p, p.T1);
            x.Mov32(p.T2, p.T1, RunStateNewBaseAddressOffset);
            x.MovMem32(p.T1, RunStateBaseAddressOffset, p.T2);
            x.Mov32(p.T2, p.T1, RunStateGlobalNewIndexOffset);
            x.MovMem32(p.T1, RunStateGlobalIndexOffset, p.T2);
            x.MovEaxImm32(EXC_AddressError_LoadFetch);
            x.JmpToNegativeReturnRel32Placeholder();
            x.PatchRel32(aligned, x.Position);

            EmitRuntimePathCommitFromNewIndex(x, p, 5);
            EmitReturnBlock(x, p, 0, 3);
        }

        // Each overflow-checked ADD/ADDI/DADD/DADDI/SUB/DSUB gets its own cold stub that
        // hands the shared memory-exception footer its own instruction index, exactly like
        // a memory fault: GlobalIndex is the instruction that overflowed. The single shared
        // overflow exit this replaces committed the block's end + 1, so Position reported
        // whatever instruction followed the block.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitOverflowExitBlock(X64Emitter x, X64RegPlan p, int excArithmeticOverflow)
        {
            for (int i = 0; i < x.OverflowPatches.Count; i++)
            {
                x.PatchRel32(x.OverflowPatches[i], x.Position);
                // The earlier instructions whose COUNT was still batched at this site retire
                // before the exception observes COUNT (the faulting one does not).
                EmitRetireCount(x, p, x.OverflowPending[i]);
                x.MovEaxImm32(excArithmeticOverflow);
                x.MovReg32Imm32(X64Reg.R8, x.OverflowIndices[i]);
                x.MemoryExceptionJumpPatches.Add(x.JmpRel32Placeholder());
            }
            x.OverflowPatches.Clear();
            x.OverflowIndices.Clear();
            x.OverflowPending.Clear();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitNativeInvalidationCall(X64Emitter x)
        {
            int patch = x.CallRel32Placeholder();
            x.NativeInvalidationCallPatches.Add(patch);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        public static void EmitNativeInvalidationFooter(X64Emitter x, int blockHeadIndex)
        {
            if (x.NativeInvalidationCallPatches.Count == 0)
                return;

            int footer = x.Position;
            for (int i = 0; i < x.NativeInvalidationCallPatches.Count; i++)
                x.PatchRel32(x.NativeInvalidationCallPatches[i], footer);
            x.NativeInvalidationCallPatches.Clear();

            // The footer is called at the end of a guest store emitter. RAX/R10/R11 are
            // volatile instruction-local scratch and are dead at this boundary. RCX is the
            // one live value that must survive because 64/128-bit stores increment the word
            // index between repeated invalidation calls.
            x.Push(X64Reg.RCX);

            // RCX is the written word's index and R10 the base of the cache that owns the
            // written memory (main RAM or expansion RAM), both set by the store emitter.
            // The store word belongs to that cache's metadata regardless of which region
            // the storing block lives in. R10 is only read here, never written.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Imul64RegImm32(X64Reg.RAX, ICacheEntrySize);
            x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

            // Target instruction is always invalidated.
            x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
            x.Mov32(X64Reg.R11, X64Reg.RAX, ICacheOwnersAndFlagsOffset);
            x.And32Imm(X64Reg.R11, ~(int)OwnerStore.FlagBits);
            int doneNoList = x.JzRel32Placeholder();
            x.Shr32Imm(X64Reg.R11, OwnerStore.OffsetShift);
            x.MovReg64Imm64(X64Reg.RDX, (long)EeOwners.Base);
            x.Add64RegReg(X64Reg.R11, X64Reg.RDX);
            x.Mov32(X64Reg.RDX, X64Reg.R11, OwnerStore.CountOffset);

            // Consume the owner list immediately: its storage stays the word's, but subsequent
            // invalidations observe zero entries even if they occur recursively.
            x.MovMem32Imm32(X64Reg.R11, OwnerStore.CountOffset, 0);
            x.Cmp32Imm(X64Reg.RDX, 0);
            int doneNoCount = x.JleRel32Placeholder();

            int loop = x.Position;
            x.Mov32(X64Reg.RAX, X64Reg.R11, 0);

            // Owner entries are absolute ICache indices. Do not make them relative
            // to the current block head.
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.Imul64RegImm32(X64Reg.RAX, ICacheEntrySize);
            x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

            // Exact owner invalidation contract: only a recorded owner that is still a
            // current block head has its cacheValid flag cleared. The owner slot is still
            // consumed below so recompilation can prune the -1 entry later.
            x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RAX, ICacheIsBlockHeadOffset);
            x.Cmp32Imm(X64Reg.RCX, 0);
            int nextOwner = x.JzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
            x.PatchRel32(nextOwner, x.Position);
            x.Add64Imm(X64Reg.R11, 4);
            x.Sub32Imm(X64Reg.RDX, 1);
            int back = x.JnzRel32Placeholder();
            x.PatchRel32(back, loop);

            x.PatchRel32(doneNoList, x.Position);
            x.PatchRel32(doneNoCount, x.Position);
            x.Pop(X64Reg.RCX);
            x.Ret();
        }

    }
}
}
