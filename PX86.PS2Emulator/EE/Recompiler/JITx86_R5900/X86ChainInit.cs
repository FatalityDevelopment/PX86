using PX86.PS2Emulator.Memory;
using PX86;

using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using static global::PX86.PS2Emulator.EE.EE;
using MacroAsm = global::PX86.MacroAsm;

namespace PX86.PS2Emulator.EE
{
    public static unsafe partial class JITx86
    {
        // The EE thread's MXCSR as it is right now: 0xFFC0 inside an EE chain run, the
        // host's word outside one (.NET's 0x1F80 until the first run saves it). Every
        // chain that changes the EE thread's MXCSR updates it, so a VU chain synced from
        // the EE thread reads its caller's word here instead of with STMXCSR.
        internal static readonly uint* EeThreadMxcsr = AllocateEeThreadMxcsr();
        internal static readonly long EeThreadMxcsrAddress = (long)EeThreadMxcsr;
        private static uint* AllocateEeThreadMxcsr()
        {
            uint* word = (uint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(64);
            *word = 0x1F80u;
            return word;
        }
        private static GCHandle _chainEeRoot;
        private static delegate* unmanaged<long, int> _chainNativeEntry;
        private static IntPtr _chainCode;
        private static int _chainCodeSize;
        private static IntPtr _chainLink0Ptr;
        private static IntPtr _chainLink1Ptr;
        private static IntPtr _chainLink2Ptr;
        private static IntPtr _chainLink3Ptr;
        private static IntPtr _chainKnownLink0Ptr;
        private static IntPtr _chainKnownLink1Ptr;
        private static IntPtr _chainKnownLink2Ptr;
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        private delegate IntPtr RecompileChainEntry(int index);
        private static RecompileChainEntry _chainRecompileEntry;
        private static IntPtr _chainRecompilePtr;

        // Fixed offsets in the single RunX86Chain-owned stack frame.
        private const int ChainCycleLimitRsp = 1088;
        private const int ChainCountStartRsp = 1092;

        // Immutable addresses embedded into RunX86Chain at generation time.
        // These are bindings only; no execution state is mirrored here.
        private static nint _chainRunState;
        private static nint _chainJitContext;
        private static nint _chainEeRegisters;
        private static nint _chainVu0Registers;
        private static nint _chainTlbMap;
        private static nint _chainRamICache;
        private static nint _chainRomICache;

        // RuntimeState has an explicit fixed ABI. Use its declared offsets directly.
        private const int RunStatePendingInterruptOffset = 0x00;
        private const int RunStateInterruptExecCountOffset = 0x48;
        private const int RunStateIsInterruptedOffset = 0x01;
        private const int RunStatePollingModeOffset = 0x02;
        private const int RunStateWasPollingOffset = 0x03;
        private const int RunStateBreakOnExceptionOffset = 0x04;
        private const int RunStateIsReadOrWriteOffset = 0x05;
        private const int RunStateOldRamOffset = 0x07;
        private const int RunStateNewRamOffset = 0x08;
        private const int RunStateGlobalIndexOffset = 0x0C;
        private const int RunStateGlobalNewIndexOffset = 0x10;
        private const int RunStateGlobalAddressOffset = 0x18;
        private const int RunStateBaseAddressOffset = 0x20;
        private const int RunStateNewBaseAddressOffset = 0x24;
        private const int RunStateNextPcIndexOffset = 0x28;
        private const int RunStateCyclesRanOffset = 0x2C;
        private const int RunStateLoadStoreAddressOffset = 0x30;
        private const int RunStateCacheCounterOffset = 0x34;
        private const int RunStateRecacheCounterOffset = 0x38;
        private const int RunStateICachePtrOffset = 0x3C;
        private static readonly int ChainCantJitOffset = OffsetOfCantJit();
        private static readonly int ChainIsBlockJitOffset = OffsetOfIsBlockJit();
        private static readonly int ChainDelegatePtrOffset = OffsetOfDelegatePtr();

        private static int OffsetOfCantJit() { JitICacheEntry v = default; return (int)((byte*)&v.EntryState - (byte*)&v); }
        private static int OffsetOfIsBlockJit() { JitICacheEntry v = default; return (int)((byte*)&v.isBlockJit - (byte*)&v); }
        private static int OffsetOfDelegatePtr() { JitICacheEntry v = default; return (int)((byte*)&v.x86DelegatePtr - (byte*)&v); }

        // Which hardware steps the chain tail carries. Set by RebuildChain and baked
        // into the image, so flipping one is a rebuild, not a runtime test.
        private static bool _chainVifNative = true;

        // Which VUs the chain tail drives. Set by RebuildChain and baked into the
        // image, so an ordinary exit carries no test for a VU that is interpreted.
        private static bool _chainVu0Recomp;
        private static bool _chainVu1Recomp;

        // Frame slot the return value parks in across the VU calls. It held the COUNT
        // start, which has already been consumed by the time the tail runs.
        private const int ChainVuTailSavedResultRsp = ChainCountStartRsp;

        /// <summary>
        /// True when the chain's tail carries VIF's parser resumption, so the managed
        /// hardware pass leaves it alone. RebuildChain settles this: the tail only exists
        /// when it drives a VU, which only happens on the chain, so an interpreter EE
        /// leaves it false and SystemAdvance stays responsible.
        /// </summary>
        public static bool ChainVifEmitted;
        public static bool ChainVu0Emitted { get; private set; }
        public static bool ChainVu1Emitted { get; private set; }


        /// <summary>
        /// The one managed step left in the VIF hand-off, reached only when the emitted
        /// gate says a unit genuinely needs its parser resumed.
        /// </summary>
        [System.Runtime.InteropServices.UnmanagedCallersOnly(
            CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void NativeVifCheckQueue(int eeCycles) =>
            PX86.PS2Emulator.HWController.Vif.instance?.CheckQueue((uint)eeCycles);


        private static void EmitVuTail(X64Emitter x)
        {
            PX86.PS2Emulator.VU.VU0.VU0 vu0 = _ee.VectorUnit0;
            PX86.PS2Emulator.VU.VU1.VU1 vu1 = _ee.VectorUnit1;
            PX86.PS2Emulator.HWController.Vif vif = PX86.PS2Emulator.HWController.Vif.instance;

            long vu0RunTarget = vif == null || vu0 == null ? 0
                : vif.vu0SmartV2Mode ? (long)vu0.SmartV2RunX86Chain
                : vif.vu0CdChainMode ? (long)vu0.RunX86Chain : 0;
            bool driveVu0 = _chainVu0Recomp && vu0 != null && vu0.runState != null && vu0RunTarget != 0;
            int vu1Mode = vif?.Vu1Mode ?? 0;
            long vu1RunTarget = vu1Mode switch
            {
                1 when vu1 != null => (long)vu1.RunX86Chain,
                2 when vu1 != null => (long)vu1.SmartRunX86Chain,
                3 when vu1 != null => (long)vu1.SmartV2RunX86Chain,
                _ => 0
            };
            bool driveVu1 = _chainVu1Recomp && vu1 != null && vu1.runState != null &&
                            vu1RunTarget != 0 && !vif.vu1Threaded;

            ChainVu0Emitted = driveVu0;
            ChainVu1Emitted = driveVu1;
            ChainVifEmitted = false;
            if (!driveVu0 && !driveVu1)
                return;

            // VIF's parser resumption rides the same tail: it is coupled to the EE, so
            // it belongs here rather than in a managed pass over the whole machine.
            bool serviceVif = _chainVifNative && vif != null && vif.CheckQueueNeededX86 != null;
            ChainVifEmitted = serviceVif;

            x.Cmp32Imm(X64Reg.RAX, 0);
            int exceptionPath = x.JlRel32Placeholder();

            x.MovMem32(X86BlockEmitter.FrameBase, ChainVuTailSavedResultRsp, X64Reg.RAX);
            x.SubRspImm32(32);

            // Polling-mode catch-up used to be settled here, before the VUs ran: the host
            // credits a polling loop's skipped cycles to COUNT, and each VU had to be
            // credited the same delta separately or it would run a slice short and only see
            // it a pass later -- the LAN-contortion failure.
            //
            // Nothing is left to settle. A VU's debt is COUNT minus its own clock, so
            // advancing COUNT credits every VU at once, whether or not this tail drives it,
            // and the "was this delta already paid" question cannot arise.

            if (driveVu0)
            {
                // VU0 owes COUNT minus its own clock, and is levelled with the EE after it
                // runs -- the same thing the main loop does.
                x.MovReg64Imm64(X64Reg.R10, (long)&vu0.runState->Running);
                x.CmpMem32Imm8(X64Reg.R10, 0, 0);
                int vu0Idle = x.JzRel32Placeholder();
                // A VU0 parked in a spin (SmartGateRow) goes round the same iteration until
                // something it reads changes, and whatever changes it syncs VU0 first (the
                // EE gate, VIF0, DMA). Running it here would only enter, go round once and
                // park again: it is left behind instead and its catch-up charges the whole
                // iterations at once. Below 2^30 cycles of debt, so COUNT minus its clock
                // never wraps.
                x.MovReg64Imm64(X64Reg.R10, (long)&vu0.runState->SmartGateRow);
                x.Mov64(X64Reg.R11, X64Reg.R10, 0);
                x.Test64RegReg(X64Reg.R11, X64Reg.R11);
                int vu0NotParked = x.JzRel32Placeholder();
                x.MovReg64Imm64(X64Reg.R10, (long)&vu0.runState->Count);
                x.Mov32(X64Reg.RAX, X64Reg.R10, 0);
                x.MovReg32Reg32(X64Reg.R11, X86BlockEmitter.ChainCountReg);
                x.Sub32RegReg(X64Reg.R11, X64Reg.RAX);
                x.Cmp32Imm(X64Reg.R11, 0x40000000);
                int vu0ParkedBehind = x.JbRel32Placeholder();
                x.PatchRel32(vu0NotParked, x.Position);
                // RunX86Chain derives its debt from the COUNT already published by EE.
                x.MovReg64Imm64(X64Reg.RAX, vu0RunTarget);
                x.CallReg(X64Reg.RAX);

                // The VU chain publishes its actual clock on an early return while it
                // remains Running.  Do not erase that unpaid EE->VU debt here.  Only a
                // program which architecturally stopped is level with the EE target.
                x.MovReg64Imm64(X64Reg.R10, (long)&vu0.runState->Running);
                x.CmpMem32Imm8(X64Reg.R10, 0, 0);
                int vu0StillRunning = x.JnzRel32Placeholder();
                x.MovReg64Imm64(X64Reg.R11, (long)&vu0.runState->Count);
                x.MovMem32(X64Reg.R11, 0, X86BlockEmitter.ChainCountReg);
                x.PatchRel32(vu0StillRunning, x.Position);
                x.PatchRel32(vu0Idle, x.Position);
                x.PatchRel32(vu0ParkedBehind, x.Position);
            }

            if (driveVu1)
            {
                // VIF1 never forces completion of a running microprogram. The
                // selected CDI/SmartVU backend retires its own cycles below; held
                // MSCAL/FLUSH/MPG commands resume only after the real VU stop.

                // VU1 also runs for a CMSAR1 start VU0 has raised but not yet acted on,
                // which is what the main loop's Vu1ControlPending covers.
                x.MovReg64Imm64(X64Reg.R10, (long)&vu1.runState->Running);
                x.CmpMem32Imm8(X64Reg.R10, 0, 0);
                int vu1Busy = x.JnzRel32Placeholder();
                int vu1Idle = -1;
                if (vu0 != null && vu0.v0registers != null)
                {
                    x.MovReg64Imm64(X64Reg.R10, (long)&vu0.v0registers->vu1Control);
                    x.CmpMem32Imm8(X64Reg.R10, 0, 0);
                    vu1Idle = x.JzRel32Placeholder();
                }
                else
                {
                    vu1Idle = x.JmpRel32Placeholder();
                }
                x.PatchRel32(vu1Busy, x.Position);
                x.MovReg64Imm64(X64Reg.RAX, vu1RunTarget);
                x.CallReg(X64Reg.RAX);

                // SmartVU/CD VU1 already publish the exact clock reached on every early
                // return.  Preserve it while Running so XGKICK/event/budget exits retain
                // their unpaid debt.  A stopped program is the only case that levels to
                // the EE chain target.
                x.MovReg64Imm64(X64Reg.R10, (long)&vu1.runState->Running);
                x.CmpMem32Imm8(X64Reg.R10, 0, 0);
                int vu1StillRunning = x.JnzRel32Placeholder();
                x.MovReg64Imm64(X64Reg.R11, (long)&vu1.runState->Count);
                x.MovMem32(X64Reg.R11, 0, X86BlockEmitter.ChainCountReg);
                x.PatchRel32(vu1StillRunning, x.Position);
                x.PatchRel32(vu1Idle, x.Position);

            }

            if (serviceVif)
            {
                // Ask natively whether either unit has anything to do -- a dozen ORs
                // over one blittable block per unit -- and cross into managed VIF only
                // when one of them does. Both idle is the overwhelmingly common case and
                // now costs a call and a test instead of two managed parser passes.
                x.MovReg64Imm64(X64Reg.RAX, (long)vif.CheckQueueNeededX86);
                x.CallReg(X64Reg.RAX);
                x.Cmp32Imm(X64Reg.RAX, 0);
                int vifIdle = x.JzRel32Placeholder();

                // COUNT has to be current across this call. VIF's parser is what STARTS a
                // VU microprogram (MSCAL/MSCALF/MSCNT and a CMSAR1 launch), and a launch
                // sets that unit's clock to CP0 COUNT -- so if the snapshot in the register
                // bank is stale, the program begins life already owing every instruction
                // retired since the last publish, and the next sync runs an enormous burst.
                //
                // The old counter did not care: a launch zeroed it and needed no COUNT
                // value at all. Deriving the clock from COUNT is what made this call site
                // load-bearing.
                x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);

                // The slice BUDGET, which is what the managed pass was always handed.
                x.Mov32(X64Reg.RCX, X64Reg.RSI, RunStateSliceCycleBudgetOffset);
                x.MovReg64Imm64(X64Reg.RAX,
                    (long)(delegate* unmanaged[Cdecl]<int, void>)&NativeVifCheckQueue);
                x.CallReg(X64Reg.RAX);
                x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
                x.PatchRel32(vifIdle, x.Position);
            }

            x.AddRspImm32(32);
            x.Mov32(X64Reg.RAX, X86BlockEmitter.FrameBase, ChainVuTailSavedResultRsp);

            x.PatchRel32(exceptionPath, x.Position);
        }

        /// <summary>
        /// Rebuilds RunX86Chain so its exit drives the VUs that are in recompiler
        /// mode, instead of returning to the main loop for each of them. Compiled
        /// blocks carry the old image's link addresses, so they are dropped and
        /// re-linked against the image this builds.
        /// </summary>
        /// <param name="vifNative">
        /// Emit VIF's parser resumption into the tail. False hands it back to the
        /// managed pass in SystemAdvance, which is the A/B for it.
        /// </param>
        // Changing a backend must not change which execution owner was selected.
        public static void RebuildChain(bool vifNative) =>
            RebuildChain(_chainVu0Recomp, _chainVu1Recomp, vifNative);

        public static void RebuildChain(bool vu0Recomp, bool vu1Recomp, bool vifNative)
        {
            _chainVu0Recomp = vu0Recomp;
            _chainVu1Recomp = vu1Recomp;
            _chainVifNative = vifNative;

            global::PX86.PS2Emulator.EE.EE cpuEE = _ee;
            if (cpuEE == null)
                return;

            BuildNativeVu0Pointers(cpuEE);
            InitializeX86Chain(cpuEE);

            // Between sessions there is nothing to drop: the next launch starts with clear caches.
            if (!cpuEE.CachesLive)
                return;
            cpuEE.ResetCache(cpuEE.EE_RAM_JitCache);
            cpuEE.ResetCache(cpuEE.EE_ROM0_JitCache);
            cpuEE.ResetCache(cpuEE.EE_EXPANSION_JitCache);
        }

        internal static void InitializeX86Chain(global::PX86.PS2Emulator.EE.EE cpuEE)
        {
            if (cpuEE == null)
                throw new ArgumentNullException(nameof(cpuEE));

            _chainCode = IntPtr.Zero;
            _chainCodeSize = 0;

            if (_chainEeRoot.IsAllocated)
                _chainEeRoot.Free();
            _chainEeRoot = GCHandle.Alloc(cpuEE, GCHandleType.Normal);
            _chainRunState = (nint)cpuEE.runState;
            _chainJitContext = (nint)cpuEE.x86CtxPtr;
            _chainEeRegisters = (nint)cpuEE.x86CtxPtr->GPrPtr;
            _chainVu0Registers = (nint)cpuEE.x86CtxPtr->Vu0RegistersPtr;
            _chainTlbMap = (nint)cpuEE.tlbMapTablePtr;
            X86BlockEmitter.ChainTlbMapBias = (12 - (int)_chainTlbMap) & 31;
            _chainRamICache = (nint)cpuEE.EE_RAM_JitCache;
            _chainRomICache = (nint)cpuEE.EE_ROM0_JitCache;
            _chainRecompileEntry ??= RecompileChain;
            _chainRecompilePtr = Marshal.GetFunctionPointerForDelegate(_chainRecompileEntry);

            byte[] code = EmitRunX86Chain(out byte[] windowsUnwindInfo,
                out int chainLink0Offset, out int chainLink1Offset, out int chainLink2Offset, out int chainLink3Offset,
                out int chainKnownLink0Offset, out int chainKnownLink1Offset, out int chainKnownLink2Offset);
            _chainCode = JITx86ExecutableMemory.Allocate(code, windowsUnwindInfo);
            {
                // Profile names: entry/dispatch code up to the first link, then each link body.
                var chainLabels = new System.Collections.Generic.SortedList<int, string>
                {
                    [0] = "entry/dispatch",
                };
                chainLabels[chainLink0Offset] = "ChainLink0";
                chainLabels[chainLink1Offset] = "ChainLink1";
                chainLabels[chainLink2Offset] = "ChainLink2";
                chainLabels[chainLink3Offset] = "ChainLink3";
                chainLabels[chainKnownLink0Offset] = "ChainKnownLink0";
                chainLabels[chainKnownLink1Offset] = "ChainKnownLink1";
                chainLabels[chainKnownLink2Offset] = "ChainKnownLink2";
                JITx86ExecutableMemory.NameRegionLabels(_chainCode, "EE chain",
                    [.. chainLabels.Values], [.. chainLabels.Keys]);
            }
            _chainLink0Ptr = _chainCode + chainLink0Offset;
            _chainLink1Ptr = _chainCode + chainLink1Offset;
            _chainLink2Ptr = _chainCode + chainLink2Offset;
            _chainLink3Ptr = _chainCode + chainLink3Offset;
            _chainKnownLink0Ptr = _chainCode + chainKnownLink0Offset;
            _chainKnownLink1Ptr = _chainCode + chainKnownLink1Offset;
            _chainKnownLink2Ptr = _chainCode + chainKnownLink2Offset;
            if (_chainLink0Ptr == IntPtr.Zero || _chainLink1Ptr == IntPtr.Zero || _chainLink2Ptr == IntPtr.Zero || _chainLink3Ptr == IntPtr.Zero ||
                _chainKnownLink0Ptr == IntPtr.Zero || _chainKnownLink1Ptr == IntPtr.Zero || _chainKnownLink2Ptr == IntPtr.Zero)
                throw new InvalidOperationException("RunX86Chain did not publish all ChainLink pointers.");
            _chainCodeSize = code.Length;
            _chainNativeEntry = (delegate* unmanaged<long, int>)_chainCode;
            cpuEE.RunX86Chain = _chainNativeEntry;
        }

        private static byte[] EmitRunX86Chain(out byte[] windowsUnwindInfo,
            out int chainLink0Offset, out int chainLink1Offset, out int chainLink2Offset, out int chainLink3Offset,
            out int chainKnownLink0Offset, out int chainKnownLink1Offset, out int chainKnownLink2Offset)
        {
            X64Emitter x = new X64Emitter();
            int errorReturnFromInterpreter = -1;
            int errorReturnFromInvalidBranch = -1;
            int ramSwapError = -1;
            X64Emitter.IntPatchBuffer chainInterruptCalls = new X64Emitter.IntPatchBuffer(3);
            X64Emitter.IntPatchBuffer chainCycleReturns = new X64Emitter.IntPatchBuffer(3);
            X64Emitter.IntPatchBuffer chainErrorReturns = new X64Emitter.IntPatchBuffer(16);
            X64Emitter.IntPatchBuffer chainInterpreterJumps = new X64Emitter.IntPatchBuffer(4);
            int interpreterToLink0 = -1;
            int interpreterToLink1 = -1;
            int interpreterToLink2 = -1;
            int interpreterToLink3 = -1;
            X64Emitter.IntPatchBuffer chainInterruptToLink1 = new X64Emitter.IntPatchBuffer(8);

            // One permanent native-chain frame. Offsets below X86BlockEmitter.LocalFrameBytes
            // are the chain block scratch ABI. The outer-only area stores dispatcher state
            // and the caller's nonvolatile XMM registers; chain blocks never own a frame.
            const int ChainSavedXmm6Rsp = 1120;
            const int ChainSavedXmm7Rsp = 1136;
            const int ChainSavedXmm8Rsp = 1152;
            const int ChainSavedXmm9Rsp = 1168;
            const int ChainSavedXmm10Rsp = 1184;
            const int ChainSavedXmm11Rsp = 1200;
            const int ChainSavedXmm12Rsp = 1216;
            const int ChainSavedXmm13Rsp = 1232;
            const int ChainSavedXmm14Rsp = 1248;
            const int ChainSavedXmm15Rsp = 1264;
            // [1280] = the host MXCSR as found, [1284] = the EE's.
            const int ChainSavedMxcsrRsp = 1280;
            const int ChainEeMxcsrRsp = 1284;
            // The shadow-stack pointer at entry (X64Emitter.EmitSaveShadowStack): a terminal
            // exit from inside an inlined-JAL footer discards that CALL's frame with RSP, not
            // its shadow-stack entry.
            const int ChainEntrySspRsp = 1096;
            const int ChainFrameBytes = 1544; // 8 mod 16. 1288-1543: resolved ICache bases (X86BlockEmitter).
            // Inlined-JAL returns live on the native stack via CALL/RET, so no frame slots
            // are reserved for them and inline nesting is not capped by this layout.
            // FrameBase+1080 is reserved exclusively for managed/HW callback continuations.

            // Windows x64: RCX=cycles. Preserve all state in nonvolatile registers.
            x.Vzeroupper();
            x.Push(X64Reg.RBX); x.RecordUnwindPush(X64Reg.RBX);
            x.Push(X64Reg.RBP); x.RecordUnwindPush(X64Reg.RBP);
            x.Push(X64Reg.RSI); x.RecordUnwindPush(X64Reg.RSI);
            x.Push(X64Reg.RDI); x.RecordUnwindPush(X64Reg.RDI);
            x.Push(X64Reg.R12); x.RecordUnwindPush(X64Reg.R12);
            x.Push(X64Reg.R13); x.RecordUnwindPush(X64Reg.R13);
            x.Push(X64Reg.R14); x.RecordUnwindPush(X64Reg.R14);
            x.Push(X64Reg.R15); x.RecordUnwindPush(X64Reg.R15);
            x.SubRspImm32(ChainFrameBytes); x.RecordUnwindStackAllocation(ChainFrameBytes);

            // Permanent chain frame base. Chain blocks address every local off this
            // register, so a CALL into an inlined-JAL footer cannot shift a local.
            x.MovReg64Reg64(X86BlockEmitter.FrameBase, X64Reg.RSP);

            // Preserve XMM6-XMM15 exactly once for the complete chain lifetime.
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm6Rsp, 6); x.RecordUnwindSaveXmm128(6, ChainSavedXmm6Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm7Rsp, 7); x.RecordUnwindSaveXmm128(7, ChainSavedXmm7Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm8Rsp, 8); x.RecordUnwindSaveXmm128(8, ChainSavedXmm8Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm9Rsp, 9); x.RecordUnwindSaveXmm128(9, ChainSavedXmm9Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm10Rsp, 10); x.RecordUnwindSaveXmm128(10, ChainSavedXmm10Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm11Rsp, 11); x.RecordUnwindSaveXmm128(11, ChainSavedXmm11Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm12Rsp, 12); x.RecordUnwindSaveXmm128(12, ChainSavedXmm12Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm13Rsp, 13); x.RecordUnwindSaveXmm128(13, ChainSavedXmm13Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm14Rsp, 14); x.RecordUnwindSaveXmm128(14, ChainSavedXmm14Rsp);
            x.MovdquStore(X86BlockEmitter.FrameBase, ChainSavedXmm15Rsp, 15); x.RecordUnwindSaveXmm128(15, ChainSavedXmm15Rsp);

            x.Stmxcsr(X86BlockEmitter.FrameBase, ChainSavedMxcsrRsp);
            x.CmpMem32Imm32(X86BlockEmitter.FrameBase, ChainSavedMxcsrRsp, unchecked((int)0xFFC0));
            int eeMxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X86BlockEmitter.FrameBase, ChainEeMxcsrRsp, unchecked((int)0xFFC0));
            x.Ldmxcsr(X86BlockEmitter.FrameBase, ChainEeMxcsrRsp);
            x.PatchRel32(eeMxcsrAlreadySet, x.Position);
            // Every VU chain this slice syncs reads the word from here instead of STMXCSR.
            x.MovReg64Imm64(X64Reg.RAX, EeThreadMxcsrAddress);
            x.MovMem32Imm32(X64Reg.RAX, 0, unchecked((int)0xFFC0));
            x.EmitSaveShadowStack(X86BlockEmitter.FrameBase, ChainEntrySspRsp);


            // Establish the permanent chain register ABI once. Dispatcher logic below uses
            // volatile registers only; blocks and block-local CALL/RET helpers retain these bases.
            // Store the invocation budget in the chain context, then establish the
            // fixed architectural ABI exactly once for the complete chain lifetime.
            // RunX86Chain receives a 32-bit cycle limit in ECX. The upper 32 bits of
            // RCX are undefined by the Windows x64 ABI, so store only the valid value.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.MovMem32(X86BlockEmitter.FrameBase, ChainCycleLimitRsp, X64Reg.RAX);
            x.MovReg64Imm64(X64Reg.RBX, (long)_chainEeRegisters);
            x.MovReg64Imm64(X64Reg.RSI, (long)_chainRunState);

            // Keep COUNT authoritative in R15D for the full native chain. Save the
            // invocation start once for exit accounting; R12D holds the absolute
            // COUNT deadline used by every compiled-block boundary.
            x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
            x.MovMem32(X86BlockEmitter.FrameBase, ChainCountStartRsp, X86BlockEmitter.ChainCountReg);

            // Exact RunX86 polling entry behavior:
            // if (PollingMode && !isInterrupted)
            // {
            //     PollingMode = ICache[GlobalIndex].isPolling;
            //     cycles = 1;
            // }
            //
            // PollingMode can survive a chain return. Revalidate it against the
            // authoritative current entry before using it for this invocation so a
            // stale parked state cannot leak into unrelated non-polling execution.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.TestMem8Imm8(X64Reg.RAX, RunStatePollingModeOffset, 1);
            int skipPollingEntry = x.JzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.RAX, RunStateIsInterruptedOffset, 1);
            int skipPollingEntryInterrupted = x.JnzRel32Placeholder();

            x.Mov32(X64Reg.RDX, X64Reg.RAX, RunStateGlobalIndexOffset);
            x.Mov64(X64Reg.RAX, X64Reg.RAX, RunStateICachePtrOffset);
            x.Imul64RegImm32(X64Reg.RDX, ICacheEntrySize);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RDX);
            X86BlockEmitter.EmitPollingModeFromEntry(x, X64Reg.RAX, X64Reg.RSI);
            x.MovMem32Imm32(X86BlockEmitter.FrameBase, ChainCycleLimitRsp, 1);

            int afterPollingEntry = x.Position;
            x.PatchRel32(skipPollingEntry, afterPollingEntry);
            x.PatchRel32(skipPollingEntryInterrupted, afterPollingEntry);

            // Keep the invocation COUNT start in R12D. COUNT is an unsigned 32-bit
            // wrapping counter, so block-boundary budget checks use modular elapsed
            // arithmetic: (uint)(COUNT - start) >= CycleLimit. CycleLimit itself stays
            // in the chain frame for the VU hand-off/tail.
            x.MovReg32Reg32(X86BlockEmitter.ChainDeadlineReg, X86BlockEmitter.ChainCountReg);

            // Vu0RegistersPtr may be published after InitializeEE. Load the authoritative
            // current pointer from EEJitContext for every chain invocation; never embed the
            // initialization-time snapshot into native code.
            x.MovReg64Imm64(X64Reg.RAX, (long)_chainJitContext);
            x.Mov64(X64Reg.RBP, X64Reg.RAX, EEJitContextVu0RegistersPtrOffset);

            // Permanent VU macro constants are initialized once for the full chain.
            if (NativeVu0PackedClampConstants != 0)
            {
                x.MovReg64Imm64(X64Reg.RDX, (long)NativeVu0PackedClampConstants);
                x.MovdquLoad(12, X64Reg.RDX, 0);
                x.MovdquLoad(13, X64Reg.RDX, 16);
                x.MovdquLoad(14, X64Reg.RDX, 32);
                x.MovdquLoad(11, X64Reg.RDX, 48);
                x.MovdquLoad(6, X64Reg.RDX, 64);
                x.PxorXmm(15, 15);
                // The aligned adder's shift bound; without AVX2 it needs the exponent mask there.
                if (X64Emitter.UseAvx2)
                    x.MovdquLoad(12, X64Reg.RBP, Vu0NearAlignShift);
                // XMM10 = XMM14 | XMM13 = 0xFF7FFFFF, the clamp's PMINUD bound (negative max).
                x.MovdquReg(10, 14);
                x.PorXmm(10, 13);
                x.MovReg32Imm32(X64Reg.RAX, 0x3F800000);
                x.MovdXmmFromReg32(9, X64Reg.RAX);
                x.Pshufd(9, 9, 0x00);
            }

            x.MovReg64Imm64(X86BlockEmitter.ChainTlbMapReg, (long)_chainTlbMap + X86BlockEmitter.ChainTlbMapBias);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.MovMem32Imm32(X64Reg.RAX, RunStateCyclesRanOffset, 0);
            // RDI is the permanent active ICache pointer for the native chain ABI.
            // RuntimeState.ICachePtr is authoritative and is loaded once at entry.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.Mov64(X64Reg.RDI, X64Reg.RAX, RunStateICachePtrOffset);

            // From here the slot holds the absolute COUNT budget, computed once:
            // budget = COUNT + limit. Every boundary tests COUNT >= budget. The limit
            // passed to RunX86Chain is never zero.
            x.Mov32(X64Reg.RAX, X86BlockEmitter.FrameBase, ChainCycleLimitRsp);
            x.Add32RegReg(X64Reg.RAX, X86BlockEmitter.ChainCountReg);
            x.MovMem32(X86BlockEmitter.FrameBase, ChainCycleLimitRsp, X64Reg.RAX);

            // Interrupt recognition is deliberately deferred to intermediate ChainLink
            // boundaries. Native blocks contain no per-instruction IRQ polling.

            int startChain = x.Position;
            // GlobalIndex is authoritative in RuntimeState. Resolve the one authoritative
            // ICacheEntry directly; no secondary dispatch cache/mirror exists.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.Mov32(X64Reg.R9, X64Reg.RAX, RunStateGlobalIndexOffset);
            x.Mov64(X64Reg.R10, X64Reg.RSI, RunStateICachePtrOffset); // RDI belongs to the block GPR cache
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.R9);
            x.Imul64RegImm32(X64Reg.RDX, ICacheEntrySize);
            x.Add64RegReg(X64Reg.R10, X64Reg.RDX);

            // Exact authoritative gate: if invalid, or JIT-capable but not a compiled head, recompile.
            int initialDispatchGate = x.Position;
            x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
            int callRecompileInvalid = x.JzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.R10, ChainCantJitOffset, 1);
            int initialCannotJit = x.JnzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.R10, ChainIsBlockJitOffset, 1);
            int callRecompileNotJit = x.JzRel32Placeholder();
            x.TestMem8Imm8(X64Reg.R10, ICacheIsBlockHeadOffset, 1);
            int callRecompileNotHead = x.JzRel32Placeholder();
            int initialDispatch = x.Position;

            // isBlockJit + isBlockHead is the native-entry invariant. A compiled head
            // always owns a valid delegate; emitted EE code never null-tests mandatory
            // host/JIT infrastructure after the authoritative gate has proved the state.
            x.Mov64(X64Reg.RAX, X64Reg.R10, ChainDelegatePtrOffset);
            x.JmpReg(X64Reg.RAX);

            // cantJIT is the only path that still needs blockHead to choose an
            // existing compiled head versus interpreter fallback. A block head likewise
            // guarantees its delegate.
            int initialCannotJitLabel = x.Position;
            x.PatchRel32(initialCannotJit, initialCannotJitLabel);
            x.TestMem8Imm8(X64Reg.R10, ICacheIsBlockHeadOffset, 1);
            int callInterpreterNoHead = x.JzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.R10, ChainDelegatePtrOffset);
            x.JmpReg(X64Reg.RAX);

            // Initial-entry recompile boundary.
            int recompile = x.Position;
            x.PatchRel32(callRecompileInvalid, recompile);
            x.PatchRel32(callRecompileNotJit, recompile);
            x.PatchRel32(callRecompileNotHead, recompile);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.Mov32(X64Reg.RCX, X64Reg.RAX, RunStateGlobalIndexOffset);
            x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);
            x.MovReg64Imm64(X64Reg.RAX, (long)_chainRecompilePtr);
            x.CallReg(X64Reg.RAX);
            x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
            // Negative is the recompiler's error code: return exactly that value.
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            chainErrorReturns.Add(x.JlRel32Placeholder());
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            x.Mov32(X64Reg.RAX, X64Reg.RDX, RunStateRecacheCounterOffset);
            x.Add32Imm(X64Reg.RAX, 1);
            x.MovMem32(X64Reg.RDX, RunStateRecacheCounterOffset, X64Reg.RAX);
            x.Mov64(X64Reg.RDI, X64Reg.RDX, RunStateICachePtrOffset);
            x.Mov32(X64Reg.R9, X64Reg.RDX, RunStateGlobalIndexOffset);
            x.Mov64(X64Reg.R10, X64Reg.RSI, RunStateICachePtrOffset); // RDI belongs to the block GPR cache
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.R9);
            x.Imul64RegImm32(X64Reg.RDX, ICacheEntrySize);
            x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
            int initialDispatchAfterRecompile = x.JmpRel32Placeholder();
            x.PatchRel32(initialDispatchAfterRecompile, initialDispatchGate);

            // Interpreter/macro fallback. Successful fallback returns the exact
            // ChainLink number (0..3), not a branch-state byte for native decoding.
            int interpreter = x.Position;
            x.PatchRel32(callInterpreterNoHead, interpreter);
            x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);
            x.MovReg64Imm64(X64Reg.RAX, (long)(nint)(delegate* unmanaged[Cdecl]<int>)&InterpreterFallback);
            x.CallReg(X64Reg.RAX);
            x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
            x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R11);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int interpreterOk = x.JgeRel32Placeholder();
            errorReturnFromInterpreter = x.JmpRel32Placeholder();
            x.PatchRel32(interpreterOk, x.Position);
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            // One interpreter-fallback instruction just retired. Nothing to credit to a
            // VU for it: it advanced COUNT, and a VU's debt is derived from COUNT, so both
            // units account for it with no idle test and no per-VU tally.

            x.Cmp32Imm(X64Reg.RAX, 0);
            interpreterToLink0 = x.JzRel32Placeholder();
            x.Cmp32Imm(X64Reg.RAX, 1);
            interpreterToLink1 = x.JzRel32Placeholder();
            x.Cmp32Imm(X64Reg.RAX, 2);
            interpreterToLink2 = x.JzRel32Placeholder();
            x.Cmp32Imm(X64Reg.RAX, 3);
            interpreterToLink3 = x.JzRel32Placeholder();
            x.MovEaxImm32(-1);
            errorReturnFromInvalidBranch = x.JmpRel32Placeholder();

            void EmitChainDispatchBody(int link, bool knownEntry)
            {
                // Preserve the existing exception/special-exit path exactly. Only a
                // normal ChainLink continuation is allowed to publish a successor or
                // recognize a pending IRQ.
                x.Cmp32Imm(X64Reg.RAX, 0);
                chainErrorReturns.Add(x.JlRel32Placeholder());

                // The asynchronous CDI worker consumes only published EE cycles.
                // Publish at chain boundaries, never at each guest instruction.
                if (PX86.PS2Emulator.HWController.Vif.instance?.vu1ThreadMode == true)
                    x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);

                // Commit the architectural continuation BEFORE IRQ recognition.
                // CheckInterrupts/ProcessException derive EPC from runState->GlobalIndex;
                // there is no separate candidate-PC state.
                if ((link == 0 || link == 2) && !knownEntry)
                {
                    // Generic Link0/2 callers still arrive with GlobalIndex naming the
                    // just-finished instruction, so advance it here. Known static exits
                    // publish their exact successor before entering ChainLink.
                    x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
                    x.Mov32(X64Reg.R11, X64Reg.RAX, RunStateGlobalIndexOffset);
                    x.Add32Imm(X64Reg.R11, 1);
                    x.MovMem32(X64Reg.RAX, RunStateGlobalIndexOffset, X64Reg.R11);
                }
                else if (link == 3)
                {
                    ramSwapError = EmitNativeRegisterJumpCommit(x);
                }

                // The overwhelmingly common path has no pending IRQ, so reject that
                // first and avoid touching isInterrupted at all. Only a pending IRQ needs
                // the nested-interrupt guard; CP0 EXL/ERL remains the architectural backstop.
                // pendingInterrupt and isInterrupted are adjacent bytes: "pending and not
                // already interrupted" is exactly the word 0x0001.
                int noPendingInterrupt, alreadyInterrupted;
                if (X86BlockEmitter.InterruptFlagsPacked)
                {
                    x.CmpMem16Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                    noPendingInterrupt = x.JnzRel32Placeholder();
                    alreadyInterrupted = -1;
                }
                else
                {
                    x.TestMem8Imm8(X64Reg.RSI, RunStatePendingInterruptOffset, 1);
                    noPendingInterrupt = x.JzRel32Placeholder();
                    x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                    alreadyInterrupted = x.JnzRel32Placeholder();
                }
                x.Cmp32(X86BlockEmitter.ChainCountReg, X64Reg.RSI, RunStateInterruptExecCountOffset);
                int interruptNotMature = x.JccRel32Placeholder(0x88); // js

                // EAX is the compiled block's exit/result value. Preserve it across a
                // mature-but-masked IRQ probe. A taken IRQ abandons any baked R10
                // continuation and redispatches through the generic authoritative path.
                x.Push(X64Reg.RAX);
                if (knownEntry)
                    x.Push(X64Reg.R10);
                chainInterruptCalls.Add(x.CallRel32Placeholder());
                if (knownEntry)
                    x.Pop(X64Reg.R10);
                x.Cmp32Imm(X64Reg.RAX, 0);
                x.Pop(X64Reg.R11);
                chainInterruptToLink1.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.R11);
                // The probe call clobbered the index the register-jump commit left in R9.
                if (link == 3 && !knownEntry)
                    x.Mov32(X64Reg.R9, X64Reg.RSI, RunStateGlobalIndexOffset);

                if (alreadyInterrupted >= 0)
                    x.PatchRel32(alreadyInterrupted, x.Position);
                x.PatchRel32(noPendingInterrupt, x.Position);
                x.PatchRel32(interruptNotMature, x.Position);

                // R9 = GlobalIndex for the generic links (link 3's commit already left it there).
                // A known-entry path never needs R9: the destination ICacheEntry* is already
                // authoritative in R10. RAX is dead until the delegate load below.
                if (!knownEntry && link != 3)
                    x.Mov32(X64Reg.R9, X64Reg.RSI, RunStateGlobalIndexOffset);

                // COUNT is an unsigned wrapping 32-bit counter. Use modular elapsed
                // arithmetic for the invocation budget; never signed-compare COUNT.
                x.Cmp32(X86BlockEmitter.ChainCountReg, X86BlockEmitter.FrameBase, ChainCycleLimitRsp);
                chainCycleReturns.Add(x.JnsRel32Placeholder());

                // Static CFG exits enter the known-entry gates with R10 already holding
                // the exact authoritative ICacheEntry*. Dynamic/interpreter exits retain
                // the general GlobalIndex -> ICacheEntry calculation.
                if (!knownEntry)
                {
                    x.Mov64(X64Reg.R10, X64Reg.RSI, RunStateICachePtrOffset); // RDI belongs to the block GPR cache
                    x.Imul64RegRegImm32(X64Reg.RDX, X64Reg.R9, ICacheEntrySize);
                    x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
                }

                if (link != 0)
                {
                    // RSI is the permanent RuntimeState* chain register. Do not use RAX
                    // here: a mature-but-masked CheckInterrupts call returns EAX=1 and
                    // therefore destroys the temporary RuntimeState pointer previously
                    // carried in RAX. Using RSI keeps this path valid across the call.
                    x.TestMem8Imm8(X64Reg.RSI, RunStateIsInterruptedOffset, 1);
                    int skipPollingUpdate = x.JnzRel32Placeholder();
                    X86BlockEmitter.EmitPollingModeFromEntry(x, X64Reg.R10, X64Reg.RSI);
                    x.PatchRel32(skipPollingUpdate, x.Position);
                }

                int dispatchGate = x.Position;
                if (X86BlockEmitter.DispatchGatesPacked)
                {
                    // Enterable is exactly DispatchGatesOpen in the dword they share; only a
                    // failure walks the individual tests below to pick the slow path.
                    x.CmpMem32Imm32(X64Reg.R10, X86BlockEmitter.DispatchGatesOffset, X86BlockEmitter.DispatchGatesOpen);
                    int gatesFailed = x.JnzRel32Placeholder();
                    x.Mov64(X64Reg.RAX, X64Reg.R10, ChainDelegatePtrOffset);
                    x.JmpReg(X64Reg.RAX);
                    x.PatchRel32(gatesFailed, x.Position);
                }
                x.TestMem8Imm8(X64Reg.R10, ICacheCacheValidOffset, 1);
                int recompileInvalid = x.JzRel32Placeholder();
                x.TestMem8Imm8(X64Reg.R10, ChainCantJitOffset, 1);
                int cannotJit = x.JnzRel32Placeholder();
                x.TestMem8Imm8(X64Reg.R10, ChainIsBlockJitOffset, 1);
                int recompileNotJit = x.JzRel32Placeholder();
                x.TestMem8Imm8(X64Reg.R10, ICacheIsBlockHeadOffset, 1);
                int recompileNotHead = x.JzRel32Placeholder();
                int dispatch = x.Position;

                // Normal JIT-capable path has already proved a compiled block head,
                // which guarantees a valid delegate.
                x.Mov64(X64Reg.RAX, X64Reg.R10, ChainDelegatePtrOffset);
                x.JmpReg(X64Reg.RAX);

                int cannotJitLabel = x.Position;
                x.PatchRel32(cannotJit, cannotJitLabel);
                x.TestMem8Imm8(X64Reg.R10, ICacheIsBlockHeadOffset, 1);
                chainInterpreterJumps.Add(x.JzRel32Placeholder());
                x.Mov64(X64Reg.RAX, X64Reg.R10, ChainDelegatePtrOffset);
                x.JmpReg(X64Reg.RAX);

                int linkRecompile = x.Position;
                x.PatchRel32(recompileInvalid, linkRecompile);
                x.PatchRel32(recompileNotJit, linkRecompile);
                x.PatchRel32(recompileNotHead, linkRecompile);
                x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
                x.Mov32(X64Reg.RCX, X64Reg.RAX, RunStateGlobalIndexOffset);
                x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);
                x.MovReg64Imm64(X64Reg.RAX, (long)_chainRecompilePtr);
                x.CallReg(X64Reg.RAX);
                x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
                // Negative is the recompiler's error code: return exactly that value.
                x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
                chainErrorReturns.Add(x.JlRel32Placeholder());
                x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
                x.Mov32(X64Reg.RAX, X64Reg.RDX, RunStateRecacheCounterOffset);
                x.Add32Imm(X64Reg.RAX, 1);
                x.MovMem32(X64Reg.RDX, RunStateRecacheCounterOffset, X64Reg.RAX);
                x.Mov64(X64Reg.RDI, X64Reg.RDX, RunStateICachePtrOffset);
                x.Mov32(X64Reg.R9, X64Reg.RDX, RunStateGlobalIndexOffset);
                x.Mov64(X64Reg.R10, X64Reg.RSI, RunStateICachePtrOffset); // RDI belongs to the block GPR cache
                x.MovReg64Reg64(X64Reg.RDX, X64Reg.R9);
                x.Imul64RegImm32(X64Reg.RDX, ICacheEntrySize);
                x.Add64RegReg(X64Reg.R10, X64Reg.RDX);
                int dispatchAfterRecompile = x.JmpRel32Placeholder();
                x.PatchRel32(dispatchAfterRecompile, dispatchGate);
            }

            chainLink0Offset = x.Position;
            x.PatchRel32(interpreterToLink0, chainLink0Offset);
            EmitChainDispatchBody(0, false);

            chainLink1Offset = x.Position;
            x.PatchRel32(interpreterToLink1, chainLink1Offset);
            EmitChainDispatchBody(1, false);

            chainLink2Offset = x.Position;
            x.PatchRel32(interpreterToLink2, chainLink2Offset);
            EmitChainDispatchBody(2, false);

            chainLink3Offset = x.Position;
            x.PatchRel32(interpreterToLink3, chainLink3Offset);
            EmitChainDispatchBody(3, false);

            // Static CFG exits bake the authoritative destination ICacheEntry* into R10
            // and land here. These gates retain every validity/JIT/polling check while
            // deleting the runtime GlobalIndex multiply/add used only to recover R10.
            chainKnownLink0Offset = x.Position;
            EmitChainDispatchBody(0, true);

            chainKnownLink1Offset = x.Position;
            EmitChainDispatchBody(1, true);

            chainKnownLink2Offset = x.Position;
            EmitChainDispatchBody(2, true);

            // Every intermediate-link IRQ-taken edge must abandon its current
            // continuation -- especially the baked static successor in R10 -- and
            // redispatch from the exception vector GlobalIndex committed by
            // ProcessException. Patch these only after ALL generic and known-entry
            // link bodies have emitted their taken-IRQ branch placeholders.
            for (int i = 0; i < chainInterruptToLink1.Count; i++)
                x.PatchRel32(chainInterruptToLink1[i], chainLink1Offset);
            chainInterruptToLink1.Clear();

            int chainInterpreterLabel = x.Position;
            for (int i = 0; i < chainInterpreterJumps.Count; i++)
                x.PatchRel32(chainInterpreterJumps[i], chainInterpreterLabel);
            chainInterpreterJumps.Clear();
            int jumpToInterpreter = x.JmpRel32Placeholder();
            x.PatchRel32(jumpToInterpreter, interpreter);

            // Native CheckInterrupts subroutine, entered only from intermediate
            // ChainLink after the normal successor has already been committed to
            // runState->GlobalIndex.
            //   out: EAX = 0 interrupt taken (GlobalIndex is the vector, jump to link 1)
            //        EAX = 1 masked, caller continues in place
            // Clobbers RAX RCX RDX R8 R9 R10 R11 (and RDI when vectoring), never XMM.
            int checkInterrupts = x.Position;
            for (int i = 0; i < chainInterruptCalls.Count; i++)
                x.PatchRel32(chainInterruptCalls[i], checkInterrupts);
            chainInterruptCalls.Clear();

            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RAX, RunStatePollingModeOffset);
            x.MovMem8FromReg8(X64Reg.RAX, RunStateWasPollingOffset, X64Reg.RDX);

            x.MovReg64Imm64(X64Reg.R8, (long)(_chainEeRegisters + X64RegPlan.CprBankOffset));
            x.Mov32(X64Reg.RAX, X64Reg.R8, 12 * 4);
            x.Mov32(X64Reg.RDX, X64Reg.R8, 13 * 4);

            x.Test32Imm(X64Reg.RAX, 0x1);
            int irqRejected1 = x.JzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 0x2);
            int irqRejected2 = x.JnzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 0x4);
            int irqRejected3 = x.JnzRel32Placeholder();
            // EIE (bit 16) -- DI clears this; while clear, no interrupt is taken
            // regardless of IE. Must mirror the interpreter's CheckInterrupts
            // (EE/Exceptions/Handler.cs) exactly, since both paths run the same game.
            x.Test32Imm(X64Reg.RAX, 0x10000);
            int irqRejected5 = x.JzRel32Placeholder();

            x.And32RegReg(X64Reg.RAX, X64Reg.RDX);
            x.And32Imm(X64Reg.RAX, 0x0000FF00);
            x.Test32Imm(X64Reg.RAX, 0x00000C00);
            int irqRejected4 = x.JzRel32Placeholder();

            // The ChainLink has already committed the architectural successor into
            // GlobalIndex/BaseAddress. ProcessException derives EPC from that state.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.MovMem8Imm8(X64Reg.RAX, RunStatePollingModeOffset, 0);
            x.MovMem8Imm8(X64Reg.RAX, RunStatePendingInterruptOffset, 0);
            x.MovMem8Imm8(X64Reg.RAX, RunStateIsInterruptedOffset, 1);
            x.MovEaxImm32(EXC_Interrupt);
            int callProcessException = x.CallRel32Placeholder();
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            x.Ret();

            int checkInterruptsReturn = x.Position;
            x.PatchRel32(irqRejected1, checkInterruptsReturn);
            x.PatchRel32(irqRejected2, checkInterruptsReturn);
            x.PatchRel32(irqRejected3, checkInterruptsReturn);
            x.PatchRel32(irqRejected4, checkInterruptsReturn);
            x.PatchRel32(irqRejected5, checkInterruptsReturn);
            x.MovEaxImm32(1);
            x.Ret();

            // Native ProcessException(EXC_Interrupt) subroutine. In recompiled modes
            // isBranching is always zero, so this emits only that exact case.
            int processException = x.Position;
            x.PatchRel32(callProcessException, processException);

            x.MovReg64Imm64(X64Reg.R8, (long)(_chainEeRegisters + X64RegPlan.CprBankOffset));

            // GlobalAddress = BaseAddress | (GlobalIndex * 4). ChainLink committed
            // GlobalIndex before IRQ recognition, so this is the exact EPC source.
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            x.Mov32(X64Reg.RAX, X64Reg.RDX, RunStateGlobalIndexOffset);
            x.Shl32Imm(X64Reg.RAX, 2);
            x.Mov32(X64Reg.RCX, X64Reg.RDX, RunStateBaseAddressOffset);
            x.Or32RegReg(X64Reg.RAX, X64Reg.RCX);
            x.MovMem32(X64Reg.RDX, RunStateGlobalAddressOffset, X64Reg.RAX);

            // Cause.ExcCode for EXC_Interrupt.
            x.Mov32(X64Reg.RAX, X64Reg.R8, 13 * 4);
            x.And32Imm(X64Reg.RAX, unchecked((int)~CAUSE_EXCCODE_MASK));
            x.MovMem32(X64Reg.R8, 13 * 4, X64Reg.RAX);

            // EPC = GlobalAddress; BD = 0. isBranching is always 0 here.
            x.Mov32(X64Reg.RAX, X64Reg.RDX, RunStateGlobalAddressOffset);
            x.MovMem32(X64Reg.R8, 14 * 4, X64Reg.RAX);
            x.Mov32(X64Reg.RAX, X64Reg.R8, 13 * 4);
            x.And32Imm(X64Reg.RAX, unchecked((int)~CAUSE_BD));
            x.MovMem32(X64Reg.R8, 13 * 4, X64Reg.RAX);

            x.Mov32(X64Reg.R9, X64Reg.R8, 12 * 4);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R9);
            x.Or32Imm(X64Reg.RAX, unchecked((int)SR_EXL));
            x.MovMem32(X64Reg.R8, 12 * 4, X64Reg.RAX);

            x.Test32Imm(X64Reg.R9, unchecked((int)SR_BEV));
            int noBev = x.JzRel32Placeholder();
            x.MovReg64Imm32(X64Reg.RCX, unchecked((int)0xBFC00400u));
            int vectorChosen = x.JmpRel32Placeholder();
            x.PatchRel32(noBev, x.Position);
            x.MovReg64Imm32(X64Reg.RCX, unchecked((int)0x80000200u));
            x.PatchRel32(vectorChosen, x.Position);
            EmitNativeExceptionVectorCommit(x, 16);
            x.Ret();

            // Normal cycle-budget exit returns CyclesRan.  Error exits—including
            // the syscall hook's -2 and breakOnException returns—must preserve the
            // exact negative value regardless of the accumulated cycle count.
            int normalReturnLabel = x.Position;
            for (int i = 0; i < chainCycleReturns.Count; i++)
                x.PatchRel32(chainCycleReturns[i], normalReturnLabel);
            chainCycleReturns.Clear();
            // Absolute-deadline checks do not manufacture an elapsed delta. Compute
            // it once here from the saved invocation COUNT.
            x.MovReg32Reg32(X64Reg.RAX, X86BlockEmitter.ChainCountReg);
            x.Sub32(X64Reg.RAX, X86BlockEmitter.FrameBase, ChainCountStartRsp);
            x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX);
            int syncAndReturn = x.JmpRel32Placeholder();

            int errorReturnLabel = x.Position;
            x.PatchRel32(errorReturnFromInterpreter, errorReturnLabel);
            x.PatchRel32(errorReturnFromInvalidBranch, errorReturnLabel);
            if (ramSwapError >= 0)
                x.PatchRel32(ramSwapError, errorReturnLabel);
            for (int i = 0; i < chainErrorReturns.Count; i++)
                x.PatchRel32(chainErrorReturns[i], errorReturnLabel);
            chainErrorReturns.Clear();
            x.MovReg32Reg32(X64Reg.R11, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X86BlockEmitter.ChainCountReg);
            x.Sub32(X64Reg.RAX, X86BlockEmitter.FrameBase, ChainCountStartRsp);

            int syncAndReturnLabel = x.Position;
            x.PatchRel32(syncAndReturn, syncAndReturnLabel);
            // Publish elapsed COUNT on both normal and error exits, preserving the
            // negative error result in R11. No separate execution counter is maintained.
            x.MovMem32(X64Reg.RSI, RunStateCyclesRanOffset, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R11);

            // COUNT is register-authoritative for the entire chain. Publish it once at
            // the external boundary before the VU tail/return can expose EE state.
            x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);

            // The only chain restore and the only chain RET.
            x.MovdquLoad(6, X86BlockEmitter.FrameBase, ChainSavedXmm6Rsp);
            x.MovdquLoad(7, X86BlockEmitter.FrameBase, ChainSavedXmm7Rsp);
            x.MovdquLoad(8, X86BlockEmitter.FrameBase, ChainSavedXmm8Rsp);
            x.MovdquLoad(9, X86BlockEmitter.FrameBase, ChainSavedXmm9Rsp);
            x.MovdquLoad(10, X86BlockEmitter.FrameBase, ChainSavedXmm10Rsp);
            x.MovdquLoad(11, X86BlockEmitter.FrameBase, ChainSavedXmm11Rsp);
            x.MovdquLoad(12, X86BlockEmitter.FrameBase, ChainSavedXmm12Rsp);
            x.MovdquLoad(13, X86BlockEmitter.FrameBase, ChainSavedXmm13Rsp);
            x.MovdquLoad(14, X86BlockEmitter.FrameBase, ChainSavedXmm14Rsp);
            x.MovdquLoad(15, X86BlockEmitter.FrameBase, ChainSavedXmm15Rsp);
            x.MovReg64Reg64(X64Reg.RSP, X86BlockEmitter.FrameBase);

            // ---- VU tail ------------------------------------------------------
            // Instead of returning to the main loop so it can call VU0 and then VU1
            // and then come back, the chain runs them itself on the way out. Each
            // bounce is a managed transition, a re-entry and a fresh frame, and at
            // tens of thousands of slices a second that is the overhead, not the VU
            // work. Emitted only for a VU that is actually in recompiler mode, which
            // is why the chain has to be rebuilt when that changes.
            //
            // RSP is FrameBase here, which the prologue left 16-byte aligned, so the
            // 32 bytes below it are a correctly aligned home area for the callees.
            // Only an ordinary return runs them: a negative result is an exception
            // the EE has to report before anything else advances.
            EmitVuTail(x);

            // Hand the host its own FP control word back (after the VU tail, which runs
            // in the EE's). RSP is FrameBase here.
            x.CmpMem32Imm32(X64Reg.RSP, ChainSavedMxcsrRsp, unchecked((int)0xFFC0));
            int hostMxcsrUnchanged = x.JzRel32Placeholder();
            x.Ldmxcsr(X64Reg.RSP, ChainSavedMxcsrRsp);
            x.PatchRel32(hostMxcsrUnchanged, x.Position);
            x.Mov32(X64Reg.RDX, X64Reg.RSP, ChainSavedMxcsrRsp);
            x.MovReg64Imm64(X64Reg.R11, EeThreadMxcsrAddress);
            x.MovMem32(X64Reg.R11, 0, X64Reg.RDX);
            x.EmitRestoreShadowStack(X64Reg.RSP, ChainEntrySspRsp);

            x.AddRspImm32(ChainFrameBytes);
            x.Pop(X64Reg.R15); x.Pop(X64Reg.R14); x.Pop(X64Reg.R13); x.Pop(X64Reg.R12);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBP); x.Pop(X64Reg.RBX);
            x.Ret();

            windowsUnwindInfo = x.BuildWindowsUnwindInfo();
            return x.Code.ToArray();
        }



        // The one instruction the fallback runs: decoded here, executed, and overwritten by the
        // next. Compiled code never reads it, and nothing is decoded for it ahead of time.
        private static readonly R5900.ICacheEntry* _fallbackOp =
            (R5900.ICacheEntry*)NativeMemory.AllocZeroed((nuint)sizeof(R5900.ICacheEntry));
        private static readonly global::PX86.PS2Emulator.EE.EE.XCacheEntry* _fallbackHandler =
            (global::PX86.PS2Emulator.EE.EE.XCacheEntry*)NativeMemory.AllocZeroed((nuint)sizeof(global::PX86.PS2Emulator.EE.EE.XCacheEntry));

        // Decodes the word at 'index' into the single-use entry. False when it is no instruction.
        private static bool DecodeFallback(global::PX86.PS2Emulator.EE.EE ee, int index)
        {
            if (ee.execRAM == null || (uint)index >= (uint)RAM.Words(ee.execRAM))
                return false;
            global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
            return DecodeOp(ee, index, ee.execRAM[index], ee.runState->BaseAddress, _fallbackOp, _fallbackHandler);
        }

        // Both the chain and a paused recompiler step use this one-word bounce.
        // The caller owns PC retirement and decides when to run the delay slot.
        internal static int ExecuteFallback(global::PX86.PS2Emulator.EE.EE ee, int index, bool trace, out int macro)
        {
            macro = -1;
            if (!DecodeFallback(ee, index))
                return UnknownInstruction;

            ref R5900.ICacheEntry entry = ref *_fallbackOp;
            if (entry.Index == -2)
            {
                macro = entry.MacroIndex;
                if (trace)
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"Interpreter Executing MACRO {ee.Position:X8} {entry.u32:X8} {MacroAsm.Instructions[macro].Instruction}");
                int result = _fallbackHandler->MacroExec(ee, ee.VectorUnit0, ref entry);
                ee.macroCounter++;
                return result;
            }

            if (trace && entry.Index != R5900.OpIndexes.ASM_TLBP &&
                entry.Index != R5900.OpIndexes.ASM_TLBR && entry.Index != R5900.OpIndexes.ASM_TLBWI &&
                entry.Index != R5900.OpIndexes.ASM_TLBWR)
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"Interpreter Executing {ee.Position:X8} {entry.u32:X8} {R5900.Disassemble(entry.u32)}");
            return _fallbackHandler->Exec(ee, ref entry);
        }

        // The emitted dispatcher's way out for a word it may not compile: a breakpoint, an
        // instruction the recompiler leaves to the interpreter's handler (marked bounce), a word
        // that is no instruction. Runs that one instruction -- with its delay slot when it is
        // a branch -- and hands the dispatcher the link to continue at.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int InterpreterFallback()
        {
            global::PX86.PS2Emulator.EE.EE ee = _ee;
            int index = ee.runState->GlobalIndex;
            if ((uint)index >= (uint)global::PX86.PS2Emulator.EE.EE.Entries(ee.JitICache))
                return EXC_AddressError_LoadFetch;

            bool breakpoint = ee.BreakpointCount != 0 && ee.Breakpoints[index].OpType > 0;
            if (breakpoint)
            {
                int brt = ee.HandleBreakpoint();
                if (brt < 0) return brt;
            }

            bool slotBreakpoint = ee.BreakpointCount != 0 && (uint)index + 1 < (uint)global::PX86.PS2Emulator.EE.EE.Entries(ee.JitICache) &&
                ee.Breakpoints[index + 1].OpType > 0;
            int result = ExecuteFallback(ee, index, !breakpoint && !slotBreakpoint, out int macro);
            bool didBranch = false;
            if (macro < 0 && result == 0 && ee.runState->isBranching > 0)
            {
                index++;
                ee.CPr[9]++;
                ee.runState->GlobalIndex++;
                byte doJump = ee.runState->isBranching;

                // Its breakpoint first. A pause leaves the branch pending in front of it, as a step
                // does: resuming runs the slot and takes the branch (Program.PrepareLaunch).
                if (slotBreakpoint)
                {
                    int brt = ee.HandleBreakpoint();
                    if (brt < 0) return brt;
                }

                // The delay slot, into the same entry.
                result = ExecuteFallback(ee, index, false, out _);

                if (result < 0)
                    return result;

                didBranch = true;

                ee.runState->isBranching = 0;
                switch (doJump)
                {
                    case 1: //------------------------------------------------- Branch
                        ee.runState->GlobalIndex = ee.runState->GlobalNewIndex;
                        if (ee.runState->GlobalIndex < 0)
                        {
                            if (ee.breakOnException)
                                return EXC_AddressError_LoadFetch;
                            else
                                ee.ProcessException(EXC_AddressError_LoadFetch);
                        }
                        break;
                    case 2: //------------------------------------------------- Jump
                        if (ee.execRAM != ee.newRAM)
                        {
                            if (ee.newRAM == RAM.EE)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to EE RAM.");
                                ee.SelectCaches(RAM.EE);
                            }
                            else if (ee.newRAM == RAM.ROM0)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0");
                                ee.SelectCaches(RAM.ROM0);
                            }
                            else if (ee.newRAM == RAM.EE_EXPANSION_RAM)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM.");
                                ee.SelectCaches(RAM.EE_EXPANSION_RAM);
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE went rogue and leaped into unknown memory.");
                                return InvalidExecutionMemory;
                            }

                            ee.execRAM = ee.newRAM;
                            ee.tlb.TranslateAddress((uint)ee.runState->GlobalNewAddress, ref ee.execMem);
                        }

                        ee.execRAM = ee.newRAM;
                        ee.runState->BaseAddress = ee.runState->NewBaseAddress;
                        ee.runState->GlobalIndex = ee.runState->GlobalNewIndex;
                        break;
                    default:
                        return -1;
                }
            }

            ee.RunX86_RT = result;
            if (result < 0)
                return result;

            // One successfully retired EE instruction always advances COUNT by one.
            ee.CPr[9]++;

            if (didBranch) return 1;

            return 0;
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int RAMSwap()
        {
            global::PX86.PS2Emulator.EE.EE ee = _ee;
            byte oldRam = ee.runState->OldRam;
            byte newRam = ee.runState->NewRam;


            if (newRam == 1)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to RAM");

                ee.execRAM = PX86.PS2Emulator.Memory.RAM.EE;
                ee.SelectCaches(RAM.EE);
            }
            else if (newRam == 0)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to ROM0");

                ee.execRAM = PX86.PS2Emulator.Memory.RAM.ROM0;
                ee.SelectCaches(RAM.ROM0);
            }
            else if (newRam == 2)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"EE moved to expansion RAM");

                ee.execRAM = PX86.PS2Emulator.Memory.RAM.EE_EXPANSION_RAM;
                ee.SelectCaches(RAM.EE_EXPANSION_RAM);
            }
            else
            {
                return InvalidExecutionMemory;
            }

            ee.runState->OldRam = newRam;
            return 0;
        }

        // Leaves the committed GlobalIndex in R9 (EmitChainDispatchBody's link 3 uses it).
        private static int EmitNativeRegisterJumpCommit(X64Emitter x)
        {
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RSI, RunStateOldRamOffset);
            x.Movzx32FromMem8(X64Reg.R10, X64Reg.RSI, RunStateNewRamOffset);
            x.Cmp32RegReg(X64Reg.RDX, X64Reg.R10);
            int noRamSwap = x.JzRel32Placeholder();

            x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);
            x.MovReg64Imm64(X64Reg.RAX, (long)(nint)(delegate* unmanaged[Cdecl]<int>)&RAMSwap);
            x.CallReg(X64Reg.RAX);
            x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));
            x.Cmp32Imm(X64Reg.RAX, 0);
            int ramSwapError = x.JlRel32Placeholder();
            x.Mov64(X64Reg.RDI, X64Reg.RSI, RunStateICachePtrOffset);

            x.PatchRel32(noRamSwap, x.Position);
            x.Mov32(X64Reg.RDX, X64Reg.RSI, RunStateNewBaseAddressOffset);
            x.MovMem32(X64Reg.RSI, RunStateBaseAddressOffset, X64Reg.RDX);
            x.Mov32(X64Reg.R9, X64Reg.RSI, RunStateGlobalNewIndexOffset);
            x.MovMem32(X64Reg.RSI, RunStateGlobalIndexOffset, X64Reg.R9);
            return ramSwapError;
        }

        private static void EmitNativeExceptionVectorCommit(X64Emitter x, int callStackBytes)
        {
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.And32Imm(X64Reg.RDX, unchecked((int)0xFFF00000u));
            x.Cmp32Imm(X64Reg.RDX, unchecked((int)0xBFC00000u));
            int useRam = x.JnzRel32Placeholder();

            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            x.MovReg64Imm32(X64Reg.RAX, unchecked((int)0xBFC00000u));
            x.MovMem32(X64Reg.RDX, RunStateBaseAddressOffset, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, 0x003FFFFF);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.MovMem32(X64Reg.RDX, RunStateGlobalIndexOffset, X64Reg.RAX);
            x.MovMem32(X64Reg.RDX, RunStateGlobalNewIndexOffset, X64Reg.RAX);
            x.MovMem8Imm8(X64Reg.RDX, RunStateNewRamOffset, 0);
            int done = x.JmpRel32Placeholder();

            x.PatchRel32(useRam, x.Position);
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            x.MovReg64Imm32(X64Reg.RAX, unchecked((int)0x80000000u));
            x.MovMem32(X64Reg.RDX, RunStateBaseAddressOffset, X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
            x.And32Imm(X64Reg.RAX, 0x01FFFFFF);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.MovMem32(X64Reg.RDX, RunStateGlobalIndexOffset, X64Reg.RAX);
            x.MovMem32(X64Reg.RDX, RunStateGlobalNewIndexOffset, X64Reg.RAX);
            x.MovMem8Imm8(X64Reg.RDX, RunStateNewRamOffset, 1);

            x.PatchRel32(done, x.Position);

            // The vector's region becomes the active cache through the same swap a register
            // jump takes (RAMSwap): managed ICache/XCache/execRAM and the chain's
            // runState->ICachePtr change together. Forcing only the chain side left the
            // managed cache on the interrupted region, so the handler compiled into -- and
            // decoded from -- that region's cache (an expansion-RAM interrupt re-decoded the
            // expansion entries at the handler's indices and wiped their polling tags).
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RSI);
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RDX, RunStateOldRamOffset);
            x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RDX, RunStateNewRamOffset);
            x.Cmp32RegReg(X64Reg.RAX, X64Reg.RCX);
            int noSwap = x.JzRel32Placeholder();

            // Reached through nested native calls, so RSP alignment depends on the path:
            // align for the call (shadow space included) either way.
            x.MovMem32(X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4), X86BlockEmitter.ChainCountReg);
            x.Test32Imm(X64Reg.RSP, 8);
            int rspOdd = x.JnzRel32Placeholder();
            x.SubRspImm32(32);
            x.MovReg64Imm64(X64Reg.RAX, (long)(nint)(delegate* unmanaged[Cdecl]<int>)&RAMSwap);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm32(32);
            int swapped = x.JmpRel32Placeholder();
            x.PatchRel32(rspOdd, x.Position);
            x.SubRspImm32(40);
            x.MovReg64Imm64(X64Reg.RAX, (long)(nint)(delegate* unmanaged[Cdecl]<int>)&RAMSwap);
            x.CallReg(X64Reg.RAX);
            x.AddRspImm32(40);
            x.PatchRel32(swapped, x.Position);
            x.Mov32(X86BlockEmitter.ChainCountReg, X64Reg.RBX, X64RegPlan.CprBankOffset + (9 * 4));

            x.PatchRel32(noSwap, x.Position);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.RSI);
            x.Mov64(X64Reg.RDI, X64Reg.RAX, RunStateICachePtrOffset);
        }
    }
}
