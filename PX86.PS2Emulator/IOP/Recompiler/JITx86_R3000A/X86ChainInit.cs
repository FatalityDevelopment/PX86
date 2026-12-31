using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using static global::PX86.PS2Emulator.IOP.IOP;

using ICacheEntry = global::PX86.R3000A.ICacheEntry;
namespace PX86.PS2Emulator.IOP.Recompiler
{
    public static unsafe partial class JITx86_R3000A
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct IopChainContext
        {
            public JitICacheEntry* ICachePtr;
            public int ICacheCount;
            public int* GlobalIndexPtr;
            public uint* BaseAddressPtr;
            public byte* ActiveRamPtr;
            public int* GlobalNewIndexPtr;
            public uint* NewBaseAddressPtr;
            public byte* NewRamPtr;
            public long* InstructionsRanPtr;
            public byte* IsBranchingPtr;
            public IOP.RuntimeState* RunStatePtr;
            public Register32* GPrPtr;
            public Register32* HIloSAPtr;
            public uint* CPrPtr;
            public uint* IntcStatPtr;
            public uint* IntcMaskPtr;
            public uint* IntcCtrlPtr;
            public JitICacheEntry* RamICachePtr;
            public int RamICacheCount;
            public JitICacheEntry* RomICachePtr;
            public int RomICacheCount;
            public IntPtr RecompilePtr;
            public IntPtr PendingDelayCode;
            public long InstructionsRanValue;
            public byte NativeStateActiveValue;
            public int GlobalIndexValue;
            public uint BaseAddressValue;
            public int ActiveRamValue;
        }

        private static IopChainContext* _iopChain;
        private static IntPtr _iopChainCode;
        private static int _iopChainCodeSize;
        private static delegate* unmanaged<long, int> _iopChainEntry;
        private static IntPtr _iopChainLinkPtr;
        private static IntPtr _iopNormalChainLinkPtr;
        private static IntPtr _iopStaticBranchChainLinkPtr;
        // Inside the chain: the generic loop's top (GlobalIndex published), the interrupt
        // footer (ChainInterruptModeRsp set) and the finish (RDX = the elapsed COUNT). A
        // block exit that links in place jumps to them where the shared links would.
        private static int _iopLoopOffset, _iopFooterOffset, _iopFinishOffset;
        internal static IntPtr _iopChainLoopPtr, _iopChainFooterPtr, _iopChainFinishPtr;
        private static readonly List<IntPtr> _retiredIopChainCode = new();
        private static readonly List<IntPtr> _retiredIopChainContexts = new();
        [ThreadStatic] private static X64Emitter _chainEmitter;

        // Native dispatcher state and branch-publication state are deliberately
        // separate. Generated JR/JALR code writes the publication pointers; only
        // the dispatcher commits those values into the current execution pointers.
        private static int ChainOffset(void* field, IopChainContext* root) => (int)((byte*)field - (byte*)root);
        private static int CtxOffsetGlobalIndex() { IopChainContext v = default; return ChainOffset(&v.GlobalIndexPtr, &v); }
        private static int CtxOffsetBaseAddress() { IopChainContext v = default; return ChainOffset(&v.BaseAddressPtr, &v); }
        private static int CtxOffsetActiveRam() { IopChainContext v = default; return ChainOffset(&v.ActiveRamPtr, &v); }
        private static int CtxOffsetGlobalNewIndex() { IopChainContext v = default; return ChainOffset(&v.GlobalNewIndexPtr, &v); }
        private static int CtxOffsetNewBaseAddress() { IopChainContext v = default; return ChainOffset(&v.NewBaseAddressPtr, &v); }
        private static int CtxOffsetNewRam() { IopChainContext v = default; return ChainOffset(&v.NewRamPtr, &v); }
        private static int CtxOffsetInstructionsRan() { IopChainContext v = default; return ChainOffset(&v.InstructionsRanPtr, &v); }
        private static int CtxOffsetIsBranching() { IopChainContext v = default; return ChainOffset(&v.IsBranchingPtr, &v); }
        private static int CtxOffsetRunState() { IopChainContext v = default; return ChainOffset(&v.RunStatePtr, &v); }
        private static int CtxOffsetGPr() { IopChainContext v = default; return ChainOffset(&v.GPrPtr, &v); }
        private static int CtxOffsetHIloSA() { IopChainContext v = default; return ChainOffset(&v.HIloSAPtr, &v); }
        private static int CtxOffsetCPr() { IopChainContext v = default; return ChainOffset(&v.CPrPtr, &v); }
        private static int CtxOffsetIntcStat() { IopChainContext v = default; return ChainOffset(&v.IntcStatPtr, &v); }
        private static int CtxOffsetIntcMask() { IopChainContext v = default; return ChainOffset(&v.IntcMaskPtr, &v); }
        private static int CtxOffsetIntcCtrl() { IopChainContext v = default; return ChainOffset(&v.IntcCtrlPtr, &v); }
        private static int CtxOffsetRamICache() { IopChainContext v = default; return ChainOffset(&v.RamICachePtr, &v); }
        private static int CtxOffsetRamICacheCount() { IopChainContext v = default; return ChainOffset(&v.RamICacheCount, &v); }
        private static int CtxOffsetRomICache() { IopChainContext v = default; return ChainOffset(&v.RomICachePtr, &v); }
        private static int CtxOffsetRomICacheCount() { IopChainContext v = default; return ChainOffset(&v.RomICacheCount, &v); }
        private static int CtxOffsetRecompile() { IopChainContext v = default; return ChainOffset(&v.RecompilePtr, &v); }
        private static int CtxOffsetPendingDelay() { IopChainContext v = default; return ChainOffset(&v.PendingDelayCode, &v); }

        private static readonly int CtxICache = 0;
        private static readonly int CtxICacheCount = 8;
        private static readonly int CtxGlobalIndex = CtxOffsetGlobalIndex();
        private static readonly int CtxBaseAddress = CtxOffsetBaseAddress();
        private static readonly int CtxOldRam = CtxOffsetActiveRam();
        private static readonly int CtxGlobalNewIndex = CtxOffsetGlobalNewIndex();
        private static readonly int CtxNewBaseAddress = CtxOffsetNewBaseAddress();
        private static readonly int CtxNewRam = CtxOffsetNewRam();
        private static readonly int CtxInstructionsRan = CtxOffsetInstructionsRan();
        internal static readonly int CtxIsBranching = CtxOffsetIsBranching();
        private static readonly int CtxRunState = CtxOffsetRunState();
        internal static readonly int CtxGPr = CtxOffsetGPr();
        internal static readonly int CtxHIloSA = CtxOffsetHIloSA();
        internal static readonly int CtxCPr = CtxOffsetCPr();
        private static readonly int CtxIntcStat = CtxOffsetIntcStat();
        private static readonly int CtxIntcMask = CtxOffsetIntcMask();
        private static readonly int CtxIntcCtrl = CtxOffsetIntcCtrl();
        private static readonly int CtxRamICache = CtxOffsetRamICache();
        private static readonly int CtxRamICacheCount = CtxOffsetRamICacheCount();
        private static readonly int CtxRomICache = CtxOffsetRomICache();
        private static readonly int CtxRomICacheCount = CtxOffsetRomICacheCount();
        private static readonly int CtxRecompile = CtxOffsetRecompile();
        private static readonly int CtxPendingDelay = CtxOffsetPendingDelay();

        private const int RunStateIsParked = 0;
        private const int RunStateIsInterrupted = 1;
        private const int RunStateSystemHault = 2;
        private const int RunStatePollingMode = 3;
        private const int RunStateWasPolling = 4;
        private const int RunStateBreakOnException = 5;
        private const int RunStateIsBranching = 0x07;
        private const int RunStateOldRam = 0x08;
        private const int RunStateNewRam = 0x09;
        private const int RunStateGlobalIndex = 0x0C;
        private const int RunStateGlobalNewIndex = 0x10;
        private const int RunStateGlobalMaxIndex = 0x14;
        private const int RunStateGlobalAddress = 0x18;
        private const int RunStateGlobalNewAddress = 0x1C;
        private const int RunStateBaseAddress = 0x20;
        private const int RunStateNewBaseAddress = 0x24;
        private const int RunStateLoadStoreAddress = 0x28;
        private const int RunStateCacheCounter = 0x2C;
        private const int RunStateRecacheCounter = 0x30;
        private const int RunStateRedirectAddress = 0x34;

        private static int EntryCacheValidOffset() { JitICacheEntry e = default; return (int)((byte*)&e.cacheValid - (byte*)&e); }
        private static int EntryCantJitOffset() { JitICacheEntry e = default; return (int)((byte*)&e.cantJIT - (byte*)&e); }
        private static int EntryBlockHeadOffset() { JitICacheEntry e = default; return (int)((byte*)&e.isBlockHead - (byte*)&e); }
        private static int EntryBlockJitOffset() { JitICacheEntry e = default; return (int)((byte*)&e.isBlockJit - (byte*)&e); }
        private static int EntryDelegateOffset() { JitICacheEntry e = default; return (int)((byte*)&e.x86DelegatePtr - (byte*)&e); }

        private static readonly int EntryCacheValid = EntryCacheValidOffset();
        private static readonly int EntryCantJit = EntryCantJitOffset();
        private static readonly int EntryIsBlockHead = EntryBlockHeadOffset();
        private static readonly int EntryIsBlockJit = EntryBlockJitOffset();
        private static readonly int EntryDelegate = EntryDelegateOffset();
        // Shared RunX86Chain frame. 0..47 is the block-local ABI: the callees' home space and
        // the managed-call continuation slot.
        private const int ChainOldBranchRsp = 48;   // dword: branch state snapshot carried across a native block
        private const int ChainCountStartRsp = 52;  // dword
        private const int ChainCycleLimitRsp = 56;  // qword
        private const int ChainInterruptModeRsp = 64; // dword: 0 normal, 1 entry-parked
        private const int ChainEntrySspRsp = 72;    // qword: shadow-stack pointer at entry (X64Emitter.EmitSaveShadowStack)
        private const int ChainFrameBytes = 88;     // 8 mod 16

        private const int IopIntcStatIndex = (0x1070 & 0x0FFF) >> 2;
        private const int IopIntcMaskIndex = (0x1074 & 0x0FFF) >> 2;
        private const int IopIntcCtrlIndex = (0x1078 & 0x0FFF) >> 2;

        private static GCHandle _iopHwRegsHandle;
        private static uint* _iopHwRegsPtr;

        private static void EnsureIopHwRegsPinned()
        {
            if (!_iopHwRegsHandle.IsAllocated)
                _iopHwRegsHandle = GCHandle.Alloc(RAM.IOP_HW_REGS, GCHandleType.Pinned);
            _iopHwRegsPtr = (uint*)_iopHwRegsHandle.AddrOfPinnedObject();
        }

        // The block the next slice starts at: out of the caches since the last one.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void PrefetchNextBlock()
        {
            IopChainContext* c = _iopChain;
            uint index = (uint)*c->GlobalIndexPtr;
            if (index >= (uint)c->ICacheCount)
                return;
            JitICacheEntry* e = (JitICacheEntry*)c->ICachePtr + index;
            System.Runtime.Intrinsics.X86.Sse.Prefetch0(c->GPrPtr);
            System.Runtime.Intrinsics.X86.Sse.Prefetch0((byte*)c->GPrPtr + 64);
            byte* code = (byte*)e->x86DelegatePtr;
            System.Runtime.Intrinsics.X86.Sse.Prefetch0(code);
            System.Runtime.Intrinsics.X86.Sse.Prefetch0(code + 64);
        }

        internal static void InitializeX86Chain(IOP cpu)
        {
            if (_iopChainCode != IntPtr.Zero) _retiredIopChainCode.Add(_iopChainCode);
            if (_iopChain != null) _retiredIopChainContexts.Add((IntPtr)_iopChain);

            _iopChain = (IopChainContext*)NativeMemory.AllocZeroed((nuint)sizeof(IopChainContext));
            _iopChain->ICachePtr = cpu.JitICache;
            _iopChain->ICacheCount = global::PX86.PS2Emulator.IOP.IOP.Entries(cpu.JitICache);
            // RuntimeState is the authoritative execution state for both the
            // managed runner and the native chain. Do not maintain private PC/base
            // mirrors: callbacks, generated blocks, and the dispatcher must all
            // observe the same fields.
            _iopChain->GlobalIndexPtr = &cpu.runState->GlobalIndex;
            _iopChain->BaseAddressPtr = &cpu.runState->BaseAddress;
            _iopChain->ActiveRamPtr = &cpu.runState->OldRam;
            _iopChain->GlobalNewIndexPtr = &cpu.runState->GlobalNewIndex;
            _iopChain->NewBaseAddressPtr = &cpu.runState->NewBaseAddress;
            _iopChain->NewRamPtr = &cpu.runState->NewRam;
            _iopChain->InstructionsRanPtr = &_iopChain->InstructionsRanValue;
            _iopChain->IsBranchingPtr = &cpu.runState->isBranching;
            _iopChain->RunStatePtr = cpu.runState;
            _iopChain->NativeStateActiveValue = 0;

            // One-time ownership transfer. From this point forward the native chain and
            // emitted blocks use these CPU-owned pinned slots as the authoritative state.
            cpu.runState->GlobalNewIndex = cpu.runState->GlobalIndex;
            cpu.runState->NewBaseAddress = cpu.runState->BaseAddress;
            cpu.runState->NewRam = (byte)(cpu.execRAM == RAM.IOP ? 1 : 0);
            _iopChain->GPrPtr = cpu.GPrPtr;
            _iopChain->HIloSAPtr = cpu.HIloSAPtr;
            _iopChain->CPrPtr = cpu.CPrPtr;
            EnsureIopHwRegsPinned();
            _iopChain->IntcStatPtr = _iopHwRegsPtr + IopIntcStatIndex;
            _iopChain->IntcMaskPtr = _iopHwRegsPtr + IopIntcMaskIndex;
            _iopChain->IntcCtrlPtr = _iopHwRegsPtr + IopIntcCtrlIndex;
            _iopChain->RamICachePtr = cpu.IOP_RAM_JitCache;
            _iopChain->RamICacheCount = global::PX86.PS2Emulator.IOP.IOP.Entries(cpu.IOP_RAM_JitCache);
            _iopChain->RomICachePtr = cpu.IOP_ROM0_JitCache;
            _iopChain->RomICacheCount = global::PX86.PS2Emulator.IOP.IOP.Entries(cpu.IOP_ROM0_JitCache);
            _iopChain->RecompilePtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&IopChainRecompile;

            X64Emitter chainCode = EmitRunX86Chain((nint)_iopChain,
                out int chainLinkOffset, out int normalChainLinkOffset, out int staticBranchChainLinkOffset);
            byte[] unwind = chainCode.GetWindowsUnwindBuffer(out int unwindLength);
            _iopChainCode = JITx86ExecutableMemory.Allocate(chainCode.Code.Buffer, chainCode.Code.Count,
                unwind, unwindLength, out _);
            // Named for the profile (the EE allocator's region list; the IOP chain is placed here).
            PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.NameExternalRegion(_iopChainCode, chainCode.Code.Count, "IOP chain",
                new[] { "entry/dispatch", "ChainLink", "NormalChainLink", "StaticBranchLink" },
                new[] { 0, chainLinkOffset, normalChainLinkOffset, staticBranchChainLinkOffset });
            _iopChainLinkPtr = _iopChainCode + chainLinkOffset;
            _iopNormalChainLinkPtr = _iopChainCode + normalChainLinkOffset;
            _iopStaticBranchChainLinkPtr = _iopChainCode + staticBranchChainLinkOffset;
            _iopChainLoopPtr = _iopChainCode + _iopLoopOffset;
            _iopChainFooterPtr = _iopChainCode + _iopFooterOffset;
            _iopChainFinishPtr = _iopChainCode + _iopFinishOffset;
            _iopChainCodeSize = chainCode.Code.Count;
            _iopChainEntry = (delegate* unmanaged<long, int>)_iopChainCode;
            cpu.RunX86Chain = _iopChainEntry;
        }



        private static X64Emitter EmitRunX86Chain(nint context, out int chainLinkOffset, out int normalChainLinkOffset, out int staticBranchChainLinkOffset)
        {
            X64Emitter x = _chainEmitter ??= new X64Emitter();
            x.Reset();
            List<int> loopJumps = new();
            List<int> interruptJumps = new();
            List<int> parkedInterruptJumps = new();
            List<int> returnJumps = new();
            List<int> exceptionJumps = new();
            List<int> knownFinishedJumps = new();

            // Match the proven EE dispatcher ABI. At entry RSP is 8 mod 16; eight
            // pushes leave it 8 mod 16 and the shared private frame restores 16-byte
            // alignment for every nested call.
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
            x.EmitSaveShadowStack(X64Reg.RSP, ChainEntrySspRsp);

            // Permanent IOP chain ABI, matching the registers used by compiled blocks:
            //   RBX=GPr, R12=HI/LO/SA, R13=CPr, R14=RuntimeState, RBP=TLB map,
            //   RSI=context, R15D=live CP0 COUNT.
            // Keeping COUNT native removes a CP0-memory RMW from every guest instruction.
            x.MovReg64Imm64(X64Reg.RSI, context);
            x.MovReg64Imm64(X64Reg.RBX, (long)_iop.GPrPtr);
            x.MovReg64Imm64(X64Reg.R12, (long)_iop.HIloSAPtr);
            x.MovReg64Imm64(X64Reg.R13, (long)_iop.CPrPtr);
            x.MovReg64Imm64(X64Reg.R14, (long)_iop.runState);
            x.MovReg64Imm64(X64Reg.RBP, (long)_iop.tlbMapTablePtr);
            x.Mov32(X64Reg.R15, X64Reg.R13, 9 * 4);
            x.MovMem64(X64Reg.RSP, ChainCycleLimitRsp, X64Reg.RCX);
            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            LoadPtr(x, X64Reg.RAX, CtxInstructionsRan);
            x.MovMem64(X64Reg.RAX, 0, X64Reg.RDX);
            x.MovMem32(X64Reg.RSP, ChainCountStartRsp, X64Reg.R15);

            // A reported suicide loop stops only when exception breaking is enabled.
            // Ordinary entry skips the flag check; parked checks
            // the explicit IOP interrupt footer before any instruction executes.
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateSystemHault);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int notHalted = x.JzRel32Placeholder();
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateBreakOnException);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            int ignoreHalt = x.JzRel32Placeholder();
            x.MovEaxImm32(CriticalError);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notHalted, x.Position);
            x.PatchRel32(ignoreHalt, x.Position);

            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsParked);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int notParked = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, ChainInterruptModeRsp, 1); // entry-parked no-interrupt result returns 2
            parkedInterruptJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notParked, x.Position);

            // RunX86 polling entry contract: while polling and not already in an
            // exception, refresh the polling bit from the current instruction and
            // execute at most one cycle for this invocation.
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStatePollingMode);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int notPolling = x.JzRel32Placeholder();
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsInterrupted);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int pollingInterrupted = x.JnzRel32Placeholder();
            x.Movsxd64FromMem32(X64Reg.R9, X64Reg.R14, RunStateGlobalIndex);
            x.Mov64(X64Reg.RDI, X64Reg.RSI, CtxICache);
            x.MovReg64Reg64(X64Reg.R10, X64Reg.R9);
            if (ICacheEntryShift >= 0) x.Shl64Imm(X64Reg.R10, (byte)ICacheEntryShift);
            else x.Imul64RegImm32(X64Reg.R10, ICacheEntrySize);
            x.Add64RegReg(X64Reg.RDI, X64Reg.R10);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RDI, ICacheOwnersAndFlagsOffset);
            x.And32Imm(X64Reg.RDX, (int)JitICacheEntry.FlagPolling);
            x.MovMem8FromReg8(X64Reg.R14, RunStatePollingMode, X64Reg.RDX);
            x.MovMem64Imm32(X64Reg.RSP, ChainCycleLimitRsp, 1);
            x.PatchRel32(pollingInterrupted, x.Position);
            x.PatchRel32(notPolling, x.Position);

            int loop = x.Position;
            _iopLoopOffset = loop;
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R15);
            // SUB32 wraps modulo 2^32 and zero-extends the elapsed cycle count.
            x.Sub32(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
            x.Cmp64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
            int finished = x.JgeRel32Placeholder();

            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsBranching); // doJump snapshot
            x.MovMem32(X64Reg.RSP, ChainOldBranchRsp, X64Reg.RDX);

            x.Movsxd64FromMem32(X64Reg.R9, X64Reg.R14, RunStateGlobalIndex);
            x.Cmp32Imm(X64Reg.R9, 0);
            int badIndexLow = x.JlRel32Placeholder();
            x.Mov32(X64Reg.RAX, X64Reg.RSI, CtxICacheCount);
            x.Cmp32RegReg(X64Reg.R9, X64Reg.RAX);
            int badIndexHigh = x.JgeRel32Placeholder();

            x.Mov64(X64Reg.RDI, X64Reg.RSI, CtxICache);
            x.MovReg64Reg64(X64Reg.R10, X64Reg.R9);
            if (ICacheEntryShift >= 0) x.Shl64Imm(X64Reg.R10, (byte)ICacheEntryShift);
            else x.Imul64RegImm32(X64Reg.R10, ICacheEntrySize);
            x.Add64RegReg(X64Reg.RDI, X64Reg.R10);

            // cacheValid is the freshness authority. A non-zero x86DelegatePtr is
            // the publication authority for a compiled block head, so the hot entry
            // path does not retest cantJIT/isBlockJit/isBlockHead. Invalidation may
            // leave an old pointer resident, but cacheValid is cleared first.
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RDI, EntryCacheValid);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            int recompile1 = x.JzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.RDI, EntryDelegate);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            int noCompiledDelegate = x.JzRel32Placeholder();

            x.Mov32(X64Reg.RDX, X64Reg.RSP, ChainOldBranchRsp);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            int pendingDelay = x.JnzRel32Placeholder();

            // RDI=current ICacheEntry* is nonvolatile and is not allocated by Chain
            // blocks. True chain entry: no CALL return slot and no per-block frame.
            x.JmpReg(X64Reg.RAX);

            x.PatchRel32(noCompiledDelegate, x.Position);
            int recompile2 = x.JmpRel32Placeholder();

            // Every Chain-ABI block exits here by JMP.
            chainLinkOffset = x.Position;
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
            x.Cmp32Imm(X64Reg.R8, 0);
            int blockOk = x.JgeRel32Placeholder();
            // Chain blocks already published the authoritative GlobalIndex before
            // jumping here, including exception/fault exits.
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
            exceptionJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(blockOk, x.Position);

            // Compare CP0 COUNT directly against CP0 Compare in memory. This is
            // the same 32-bit equality test without two temporary register moves.
            x.Cmp32(X64Reg.R15, X64Reg.R13, 11 * 4);
            int noCompareIrq = x.JnzRel32Placeholder();
            x.Mov32(X64Reg.RDX, X64Reg.R13, 13 * 4);
            x.Or32Imm(X64Reg.RDX, 1 << 15);
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.RDX);
            x.PatchRel32(noCompareIrq, x.Position);
            int toBranch = x.JmpRel32Placeholder();

            // Dedicated hot path for ordinary static fallthroughs. Normal chain blocks
            // arrive here with R10 = exact successor ICacheEntry*, R11D = successor
            // index, and isBranching = 0. Keep the required
            // COUNT/Compare, parked, cycle-budget and freshness checks, but do not
            // rediscover branch state or re-run generic cache metadata tests.
            normalChainLinkOffset = x.Position;

            // Compare CP0 COUNT directly against CP0 Compare in memory. This is
            // the same 32-bit equality test without two temporary register moves.
            x.Cmp32(X64Reg.R15, X64Reg.R13, 11 * 4);
            int normalNoCompareIrq = x.JnzRel32Placeholder();
            x.Mov32(X64Reg.RDX, X64Reg.R13, 13 * 4);
            x.Or32Imm(X64Reg.RDX, 1 << 15);
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.RDX);
            x.PatchRel32(normalNoCompareIrq, x.Position);

            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsParked);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            int normalParked = x.JnzRel32Placeholder();

            // R11D is the compile-time successor index carried by the normal block
            // exit. Publish it directly instead of load/add/store on GlobalIndex.
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.R11);

            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R15);
            x.Sub32(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
            x.Cmp64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
            knownFinishedJumps.Add(x.JgeRel32Placeholder());

            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R10, EntryCacheValid);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            int normalFallback1 = x.JzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.R10, EntryDelegate);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            int normalFallback2 = x.JzRel32Placeholder();

            x.MovReg64Reg64(X64Reg.RDI, X64Reg.R10);
            x.JmpReg(X64Reg.RAX);

            int normalFallback = x.Position;
            x.PatchRel32(normalFallback1, normalFallback);
            x.PatchRel32(normalFallback2, normalFallback);
            loopJumps.Add(x.JmpRel32Placeholder());

            // A parked normal instruction does not advance. Restore the completed
            // instruction index (successor-1) before returning to the generic loop.
            int normalParkedLabel = x.Position;
            x.PatchRel32(normalParked, normalParkedLabel);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R11);
            x.Sub32Imm(X64Reg.RDX, 1);
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
            loopJumps.Add(x.JmpRel32Placeholder());

            // Dedicated path for compile-time-known taken branches (BEQ/BNE/etc.,
            // terminal J/JAL).  Static targets do not need isBranching=3 or a
            // GlobalIndex -> branch-state -> target reconstruction.  R10 carries the
            // exact target ICacheEntry*, R11D the exact target index, while RDI still
            // identifies the source block for the existing polling classification.
            staticBranchChainLinkOffset = x.Position;

            // Preserve the existing COUNT==Compare side effect at the same block
            // boundary used by the generic ChainLink.
            // Compare CP0 COUNT directly against CP0 Compare in memory. This is
            // the same 32-bit equality test without two temporary register moves.
            x.Cmp32(X64Reg.R15, X64Reg.R13, 11 * 4);
            int staticNoCompareIrq = x.JnzRel32Placeholder();
            x.Mov32(X64Reg.RDX, X64Reg.R13, 13 * 4);
            x.Or32Imm(X64Reg.RDX, 1 << 15);
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.RDX);
            x.PatchRel32(staticNoCompareIrq, x.Position);

            // State 3 used to publish this target before ResetBranch/SetPolling and
            // the interrupt footer.  Publish the same target directly, without ever
            // manufacturing an isBranching state that is already known statically.
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.R11);
            SetPolling(x);

            // SetPolling consumes the source RDI.  After that, preserve the exact
            // target entry in nonvolatile RDI across the interrupt footer so a
            // no-interrupt result can enter it without another cache-index lookup.
            x.MovReg64Reg64(X64Reg.RDI, X64Reg.R10);
            x.MovMem32Imm32(X64Reg.RSP, ChainInterruptModeRsp, 2); // static branch continuation
            int staticBranchToFooter = x.JmpRel32Placeholder();

            int recompile = x.Position;
            x.PatchRel32(recompile1, recompile); x.PatchRel32(recompile2, recompile);
            x.PatchRel32(pendingDelay, recompile);
            CallContext(x, CtxRecompile);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int recompileOk = x.JgRel32Placeholder();
            x.MovEaxImm32(CriticalError);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(recompileOk, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 3);
            int notBreakpoint = x.JnzRel32Placeholder();
            x.MovEaxImm32(global::PX86.PS2Emulator.IOP.IOP.BreakPointOperation);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notBreakpoint, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 2);
            int ordinaryCompile = x.JnzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxPendingDelay);
            x.JmpReg(X64Reg.RAX);
            x.PatchRel32(ordinaryCompile, x.Position);

            // RunX86Chain owns recache accounting. Recompile itself does not
            // mutate recacheCounter.
            x.Mov32(X64Reg.R8, X64Reg.R14, RunStateRecacheCounter);
            x.Add32Imm(X64Reg.R8, 1);
            x.MovMem32(X64Reg.R14, RunStateRecacheCounter, X64Reg.R8);
            loopJumps.Add(x.JmpRel32Placeholder());

            int badIndex = x.Position;
            x.PatchRel32(badIndexLow, badIndex); x.PatchRel32(badIndexHigh, badIndex);
            x.MovEaxImm32(EXC_AddrError_LoadFetch);
            exceptionJumps.Add(x.JmpRel32Placeholder());

            int branch = x.Position;
            x.Mov32(X64Reg.RDX, X64Reg.RSP, ChainOldBranchRsp);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            int oldJump = x.JnzRel32Placeholder();

            // Ordinary blocks have no old branch; resumed native slots commit it here.
            int currentBranch = x.Position;
            x.PatchRel32(toBranch, branch);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsBranching);
            x.Cmp32Imm(X64Reg.RDX, 2);
            int terminal = x.JgRel32Placeholder();
            // RunX86 case 0, isBranching <= 2: do not check interrupts here.
            // Advance only when the instruction did not park the IOP.
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsParked);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int regularParked = x.JnzRel32Placeholder();
            loopJumps.Add(regularParked);
            IncrementGlobalIndex(x);

            // Generic case 0/1/2 continuation. Ordinary compiled fallthroughs use
            // normalChainLinkOffset above; this path remains authoritative for
            // pending native delay slots and cold/dynamic continuations.
            loopJumps.Add(x.JmpRel32Placeholder());

            int terminalLabel = x.Position;
            x.PatchRel32(terminal, terminalLabel);
            x.Cmp32Imm(X64Reg.RDX, 3);
            int not3 = x.JnzRel32Placeholder();
            ResetBranch(x);
            SetPolling(x);
            interruptJumps.Add(x.JmpRel32Placeholder());
            int state4 = x.Position;
            x.PatchRel32(not3, state4);
            x.Cmp32Imm(X64Reg.RDX, 4);
            int state5 = x.JnzRel32Placeholder();
            ResetBranch(x); IncrementGlobalIndex(x); SetPolling(x);
            interruptJumps.Add(x.JmpRel32Placeholder());
            int state5Label = x.Position;
            x.PatchRel32(state5, state5Label);
            // Match RunX86 exactly: only isBranching == 5 is the JR/JALR
            // region/target publication path. Unknown values are not treated as 5.
            x.Cmp32Imm(X64Reg.RDX, 5);
            int not5 = x.JnzRel32Placeholder();
            EmitRegionCommit(x, exceptionJumps);
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalNewIndex);
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
            ResetBranch(x);
            interruptJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(not5, x.Position);
            loopJumps.Add(x.JmpRel32Placeholder());

            int oldJumpLabel = x.Position;
            x.PatchRel32(oldJump, oldJumpLabel);
            x.Mov32(X64Reg.RDX, X64Reg.RSP, ChainOldBranchRsp);
            x.Cmp32Imm(X64Reg.RDX, 1);
            int oldTwo = x.JnzRel32Placeholder();
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalNewIndex);
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
            ResetBranch(x); SetPolling(x);
            interruptJumps.Add(x.JmpRel32Placeholder());
            int oldTwoLabel = x.Position;
            x.PatchRel32(oldTwo, oldTwoLabel);
            EmitRegionCommit(x, exceptionJumps);
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalNewIndex);
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
            ResetBranch(x);
            interruptJumps.Add(x.JmpRel32Placeholder());

            int regularInterrupt = x.Position;
            foreach (int p in interruptJumps) x.PatchRel32(p, regularInterrupt);
            x.MovMem32Imm32(X64Reg.RSP, ChainInterruptModeRsp, 0); // normal no-interrupt path resumes loop
            int regularToFooter = x.JmpRel32Placeholder();

            int interrupt = x.Position;
            _iopFooterOffset = interrupt;
            x.PatchRel32(regularToFooter, interrupt);
            x.PatchRel32(staticBranchToFooter, interrupt);
            foreach (int p in parkedInterruptJumps) x.PatchRel32(p, interrupt);
            List<int> staticBranchResumeJumps = new();
            EmitInterruptFooter(x, loopJumps, returnJumps, staticBranchResumeJumps, out int exceptionVector);

            // No interrupt was taken for a statically known branch.  RDI still holds
            // the exact target entry.  Reproduce the normal top-of-loop budget/freshness
            // checks, then enter the compiled target directly.  Any stale/uncompiled
            // target falls back to the authoritative generic loop.
            int staticBranchResume = x.Position;
            foreach (int p in staticBranchResumeJumps) x.PatchRel32(p, staticBranchResume);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R15);
            x.Sub32(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
            x.Cmp64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
            knownFinishedJumps.Add(x.JgeRel32Placeholder());
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RDI, EntryCacheValid);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            int staticFallback1 = x.JzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.RDI, EntryDelegate);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            int staticFallback2 = x.JzRel32Placeholder();
            x.JmpReg(X64Reg.RAX);
            int staticFallback = x.Position;
            x.PatchRel32(staticFallback1, staticFallback);
            x.PatchRel32(staticFallback2, staticFallback);
            loopJumps.Add(x.JmpRel32Placeholder());

            // Only fault exits reach this path. Ordinary chaining pays no flag check.
            foreach (int p in exceptionJumps) x.PatchRel32(p, x.Position);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateBreakOnException);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            returnJumps.Add(x.JnzRel32Placeholder());
            x.Cmp32Imm(X64Reg.RAX, EXC_Overflow);
            returnJumps.Add(x.JlRel32Placeholder());
            x.Cmp32Imm(X64Reg.RAX, EXC_Interrupt);
            returnJumps.Add(x.JgRel32Placeholder());

            x.MovMem8Imm8(X64Reg.R14, RunStateIsInterrupted, 1);
            x.MovMem8Imm8(X64Reg.R14, RunStateIsParked, 0);
            x.Mov32(X64Reg.R8, X64Reg.R14, RunStateGlobalIndex);
            x.Shl32Imm(X64Reg.R8, 2);
            x.Mov32(X64Reg.R9, X64Reg.R14, RunStateBaseAddress);
            x.Or32RegReg(X64Reg.R8, X64Reg.R9);
            x.MovMem32(X64Reg.R14, RunStateGlobalAddress, X64Reg.R8);

            // ExcCode = -(result + 2); preserve pending interrupt bits.
            x.MovReg32Imm32(X64Reg.RDX, -2);
            x.Sub32RegReg(X64Reg.RDX, X64Reg.RAX);
            x.Shl32Imm(X64Reg.RDX, 2);
            x.Mov32(X64Reg.R9, X64Reg.R13, 13 * 4);
            x.And32Imm(X64Reg.R9, unchecked((int)~0x8000007Fu));
            x.Or32RegReg(X64Reg.R9, X64Reg.RDX);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsBranching);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            int faultNotInDelay = x.JzRel32Placeholder();
            x.Sub32Imm(X64Reg.R8, 4);
            x.Or32Imm(X64Reg.R9, unchecked((int)0x80000000u));
            x.PatchRel32(faultNotInDelay, x.Position);
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.R9);
            x.MovMem32(X64Reg.R13, 14 * 4, X64Reg.R8);
            int deliverException = x.JmpRel32Placeholder();
            x.PatchRel32(deliverException, exceptionVector);

            foreach (int p in loopJumps) x.PatchRel32(p, loop);
            int finishLabel = x.Position;
            _iopFinishOffset = finishLabel;
            x.PatchRel32(finished, finishLabel);
            foreach (int p in knownFinishedJumps) x.PatchRel32(p, finishLabel);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RDX);

            int returnLabel = x.Position;
            foreach (int p in returnJumps) x.PatchRel32(p, returnLabel);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
            // Publish the live COUNT once at the native-chain boundary.
            x.MovMem32(X64Reg.R13, 9 * 4, X64Reg.R15);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R15);
            x.Sub32(X64Reg.RDX, X64Reg.RSP, ChainCountStartRsp);
            LoadPtr(x, X64Reg.RAX, CtxInstructionsRan);
            x.MovMem64(X64Reg.RAX, 0, X64Reg.RDX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
            x.EmitRestoreShadowStack(X64Reg.RSP, ChainEntrySspRsp);
            x.AddRspImm32(ChainFrameBytes);
            x.Pop(X64Reg.R15); x.Pop(X64Reg.R14); x.Pop(X64Reg.R13); x.Pop(X64Reg.R12);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBP); x.Pop(X64Reg.RBX);
            x.Ret();
            return x;
        }

        private static void EmitInterruptFooter(X64Emitter x, List<int> toLoop, List<int> returns, List<int> staticBranchResume, out int exceptionVector)
        {
            // Native equivalent of IOP.CheckInterrupts() + ProcessException(EXC_Interrupt).
            // ChainInterruptModeRsp = 0 for normal branch-boundary checks, 1 for the entry parked check.
            // There are no managed calls from this footer.

            // wasPolling = PollingMode
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStatePollingMode);
            x.MovMem8FromReg8(X64Reg.R14, RunStateWasPolling, X64Reg.RDX);

            // externalIrqPending = (I_CTRL & 1) && (I_STAT & I_MASK)
            LoadPtr(x, X64Reg.RAX, CtxIntcCtrl);
            x.Mov32(X64Reg.RDX, X64Reg.RAX, 0);
            x.Test32Imm(X64Reg.RDX, 1);
            int noExternalCtrl = x.JzRel32Placeholder();
            LoadPtr(x, X64Reg.RAX, CtxIntcStat);
            x.Mov32(X64Reg.RDX, X64Reg.RAX, 0);
            LoadPtr(x, X64Reg.RAX, CtxIntcMask);
            x.And32(X64Reg.RDX, X64Reg.RAX, 0);
            int noExternalMask = x.JzRel32Placeholder();

            // Cause.IP2 = 1 while the external INTC level is asserted. CPr is
            // permanently pinned in R13 for the entire chain.
            x.Mov32(X64Reg.RDX, X64Reg.R13, 13 * 4);
            x.Or32Imm(X64Reg.RDX, 0x00000400);
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.RDX);

            // Status must have IEc and IM2 set.
            x.Mov32(X64Reg.RDX, X64Reg.R13, 12 * 4);
            x.And32Imm(X64Reg.RDX, 0x00000401);
            x.Cmp32Imm(X64Reg.RDX, 0x00000401);
            int notEnabled = x.JnzRel32Placeholder();

            // External INTC exceptions are deferred while any delay-slot state is live.
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsBranching);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int branchPending = x.JnzRel32Placeholder();

            // ProcessException(EXC_Interrupt): RuntimeState is permanently pinned in R14.
            x.MovMem8Imm8(X64Reg.R14, RunStateIsInterrupted, 1);
            x.MovMem8Imm8(X64Reg.R14, RunStateIsParked, 0);

            // savedPc = BaseAddress | (GlobalIndex * 4); GlobalAddress = savedPc.
            x.Mov32(X64Reg.R8, X64Reg.R14, RunStateGlobalIndex);
            x.Shl32Imm(X64Reg.R8, 2);
            x.Mov32(X64Reg.R9, X64Reg.R14, RunStateBaseAddress);
            x.Or32RegReg(X64Reg.R8, X64Reg.R9);
            x.MovMem32(X64Reg.R14, RunStateGlobalAddress, X64Reg.R8);

            // Interrupt ExcCode is zero; clear ExcCode/CE and BD, preserve pending bits.
            x.Mov32(X64Reg.R9, X64Reg.R13, 13 * 4);
            x.And32Imm(X64Reg.R9, unchecked((int)~0x8000007Fu));
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.R9);
            x.MovMem32(X64Reg.R13, 14 * 4, X64Reg.R8);

            // Status mode-stack push: (status & ~0x3f) | ((status & 0x0f) << 2).
            exceptionVector = x.Position;
            x.Mov32(X64Reg.R9, X64Reg.R13, 12 * 4);
            x.MovReg32Reg32(X64Reg.R10, X64Reg.R9);
            x.And32Imm(X64Reg.R9, unchecked((int)~0x3Fu));
            x.And32Imm(X64Reg.R10, 0x0F);
            x.Shl32Imm(X64Reg.R10, 2);
            x.Or32RegReg(X64Reg.R9, X64Reg.R10);
            x.MovMem32(X64Reg.R13, 12 * 4, X64Reg.R9);

            // Resolve the fixed exception vector natively. BEV selects ROM0 or IOP RAM.
            x.Test32Imm(X64Reg.R9, 0x00400000);
            int normalVector = x.JzRel32Placeholder();

            // BEV=1: 0xBFC00180 -> ROM0, base 0xBFC00000, index 0x60.
            x.Mov64(X64Reg.R10, X64Reg.RSI, CtxRomICache);
            x.MovMem64(X64Reg.RSI, CtxICache, X64Reg.R10);
            x.Mov32(X64Reg.R10, X64Reg.RSI, CtxRomICacheCount);
            x.MovMem32(X64Reg.RSI, CtxICacheCount, X64Reg.R10);
            x.MovReg32Imm32(X64Reg.R10, 0x60);
            StorePtr32(x, CtxGlobalIndex, X64Reg.R10);
            x.MovReg32Imm32(X64Reg.R10, unchecked((int)0xBFC00000u));
            StorePtr32(x, CtxBaseAddress, X64Reg.R10);
            x.MovMem8Imm8(X64Reg.R14, RunStateOldRam, 0);
            x.MovMem8Imm8(X64Reg.R14, RunStateNewRam, 0);
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalAddress, unchecked((int)0xBFC00180u));
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalNewAddress, unchecked((int)0xBFC00180u));
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalIndex, 0x60);
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalNewIndex, 0x60);
            x.MovMem32Imm32(X64Reg.R14, RunStateBaseAddress, unchecked((int)0xBFC00000u));
            x.MovMem32Imm32(X64Reg.R14, RunStateNewBaseAddress, unchecked((int)0xBFC00000u));
            int vectorDone = x.JmpRel32Placeholder();

            // BEV=0: 0x80000080 -> IOP RAM, base 0x80000000, index 0x20.
            x.PatchRel32(normalVector, x.Position);
            x.Mov64(X64Reg.R10, X64Reg.RSI, CtxRamICache);
            x.MovMem64(X64Reg.RSI, CtxICache, X64Reg.R10);
            x.Mov32(X64Reg.R10, X64Reg.RSI, CtxRamICacheCount);
            x.MovMem32(X64Reg.RSI, CtxICacheCount, X64Reg.R10);
            x.MovReg32Imm32(X64Reg.R10, 0x20);
            StorePtr32(x, CtxGlobalIndex, X64Reg.R10);
            x.MovReg32Imm32(X64Reg.R10, unchecked((int)0x80000000u));
            StorePtr32(x, CtxBaseAddress, X64Reg.R10);
            x.MovMem8Imm8(X64Reg.R14, RunStateOldRam, 1);
            x.MovMem8Imm8(X64Reg.R14, RunStateNewRam, 1);
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalAddress, unchecked((int)0x80000080u));
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalNewAddress, unchecked((int)0x80000080u));
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalIndex, 0x20);
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalNewIndex, 0x20);
            x.MovMem32Imm32(X64Reg.R14, RunStateBaseAddress, unchecked((int)0x80000000u));
            x.MovMem32Imm32(X64Reg.R14, RunStateNewBaseAddress, unchecked((int)0x80000000u));

            x.PatchRel32(vectorDone, x.Position);
            x.MovMem8Imm8(X64Reg.R14, RunStateIsBranching, 0);
            toLoop.Add(x.JmpRel32Placeholder());

            // No external level: clear Cause.IP2, matching CheckInterrupts().
            int noExternal = x.Position;
            x.PatchRel32(noExternalCtrl, noExternal);
            x.PatchRel32(noExternalMask, noExternal);
            x.Mov32(X64Reg.RDX, X64Reg.R13, 13 * 4);
            x.And32Imm(X64Reg.RDX, unchecked((int)~0x00000400u));
            x.MovMem32(X64Reg.R13, 13 * 4, X64Reg.RDX);

            int noInterrupt = x.Position;
            x.PatchRel32(notEnabled, noInterrupt);
            x.PatchRel32(branchPending, noInterrupt);
            x.Mov32(X64Reg.RDX, X64Reg.RSP, ChainInterruptModeRsp);
            x.Cmp32Imm(X64Reg.RDX, 1);
            int notEntryParked = x.JnzRel32Placeholder();
            x.MovEaxImm32(2);
            returns.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notEntryParked, x.Position);
            x.Cmp32Imm(X64Reg.RDX, 2);
            int normalResume = x.JnzRel32Placeholder();
            staticBranchResume.Add(x.JmpRel32Placeholder());
            x.PatchRel32(normalResume, x.Position);
            toLoop.Add(x.JmpRel32Placeholder());
        }

        private static void EmitRegionCommit(X64Emitter x, List<int> exceptions)
        {
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateNewRam);
            x.Cmp32Imm(X64Reg.RDX, 1);
            int rom = x.JnzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxRamICache);
            x.MovMem64(X64Reg.RSI, CtxICache, X64Reg.RAX);
            x.Mov32(X64Reg.RAX, X64Reg.RSI, CtxRamICacheCount);
            x.MovMem32(X64Reg.RSI, CtxICacheCount, X64Reg.RAX);
            int selected = x.JmpRel32Placeholder();
            int romLabel = x.Position;
            x.PatchRel32(rom, romLabel);
            x.Cmp32Imm(X64Reg.RDX, 0);
            int invalid = x.JnzRel32Placeholder();
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxRomICache);
            x.MovMem64(X64Reg.RSI, CtxICache, X64Reg.RAX);
            x.Mov32(X64Reg.RAX, X64Reg.RSI, CtxRomICacheCount);
            x.MovMem32(X64Reg.RSI, CtxICacheCount, X64Reg.RAX);
            x.PatchRel32(selected, x.Position);
            StorePtrByte(x, CtxOldRam, X64Reg.RDX);
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateNewBaseAddress);
            x.MovMem32(X64Reg.R14, RunStateBaseAddress, X64Reg.RDX);
            int done = x.JmpRel32Placeholder();
            int invalidLabel = x.Position;
            x.PatchRel32(invalid, invalidLabel);
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalNewAddress);
            x.MovMem32(X64Reg.R13, 8 * 4, X64Reg.RDX);
            x.MovMem32(X64Reg.R14, RunStateBaseAddress, X64Reg.RDX);
            x.MovMem32Imm32(X64Reg.R14, RunStateGlobalIndex, 0);
            ResetBranch(x);
            x.MovEaxImm32(EXC_AddrError_LoadFetch);
            exceptions.Add(x.JmpRel32Placeholder());
            x.PatchRel32(done, x.Position);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int IopChainRecompile()
        {
            SyncStateForCallback();
            int index = _iop.runState->GlobalIndex;
            // A word with a breakpoint (the scanner compiles none): its operation first. A pause
            // leaves the chain (3); otherwise the word runs once, compiled alone and never
            // published, so every arrival comes back here (2).
            if (_iop.BreakpointCount != 0 && (uint)index < (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(_iop.JitICache) &&
                _iop.Breakpoints[index].OpType != 0)
            {
                int handled = _iop.HandleBreakpoint();
                if (handled == global::PX86.PS2Emulator.IOP.IOP.BreakPointOperation)
                {
                    SyncNativeStateAfterCallback();
                    return 3;
                }
                if (handled < 0)
                    return 0;
                if (_iop.runState->isBranching == 0 && !DelaySlotHasBreakpoint(index))
                {
                    _breakpointHead = index;
                    IntPtr alone = RecompileChain(_iop, index,
                        1, X86InstructionDispatch.ActiveInstructionSet,
                        _iopChainLinkPtr, _iopNormalChainLinkPtr, _iopStaticBranchChainLinkPtr);
                    _breakpointHead = -1;
                    if (alone == IntPtr.Zero)
                        return 0;
                    _iop.JitICache[index].x86DelegatePtr = IntPtr.Zero;
                    _iopChain->PendingDelayCode = alone;
                    SyncNativeStateAfterCallback();
                    return 2;
                }
            }
            if (_iop.BreakpointCount != 0 && _iop.runState->isBranching == 0 && DelaySlotHasBreakpoint(index))
            {
                int ran = RunBranchAlone(index);
                SyncNativeStateAfterCallback();
                return ran;
            }
            if (_iop.runState->isBranching != 0)
            {
                _iopChain->PendingDelayCode = CompilePendingDelaySlot(_iop, true);
                SyncNativeStateAfterCallback();
                return _iopChain->PendingDelayCode != IntPtr.Zero ? 2 : 0;
            }
            int result = RecompileChain(_iop, index,
                DefaultLinearScanLimit, X86InstructionDispatch.ActiveInstructionSet,
                _iopChainLinkPtr, _iopNormalChainLinkPtr, _iopStaticBranchChainLinkPtr) != IntPtr.Zero ? 1 : 0;
            SyncNativeStateAfterCallback();
            return result;
        }

        // A branch or jump whose delay slot has a breakpoint: the pair is compiled as one, so the
        // branch cannot be compiled either.
        private static bool DelaySlotHasBreakpoint(int index)
        {
            if ((uint)index + 1 >= (uint)global::PX86.PS2Emulator.IOP.IOP.Entries(_iop.JitICache) ||
                _iop.Breakpoints[index + 1].OpType == 0)
                return false;
            _ops.Begin(_iop);
            return EnsureDecoded(_iop, _ops, index) && IsControlFlowWithDelaySlot(ref _ops[index]);
        }

        // It runs by itself, as a debugger's step runs it, and leaves the branch pending: the loop
        // comes back here at the delay slot, for its breakpoint and then its word. 1 = go on, 0 = failed.
        private static int RunBranchAlone(int index)
        {
            if (ExecuteFallback(_iop, index) < 0)
                return 0;
            // A step parks at a jump to itself; compiled code goes round it, by its delay slot.
            if (_iop.runState->isParked)
            {
                _iop.runState->isParked = false;
                _iop.runState->isBranching = 1;
                _iop.runState->GlobalNewIndex = index;
            }
            if (++_iop.CPr[9] == _iop.CPr[11])
                _iop.CPr[13] |= 1 << 15;
            _iop.runState->GlobalIndex = index + 1;
            return 1;
        }

        // Compilation synchronizes only the active backing/cache view.
        private static void SyncStateForCallback()
        {
            IOP cpu = _iop;
            int ram = *_iopChain->ActiveRamPtr;
            if (ram == 1)
            {
                cpu.execRAM = RAM.IOP;
                cpu.SelectCaches(RAM.IOP);
                _iopChain->ICachePtr = cpu.JitICache;
                _iopChain->ICacheCount = global::PX86.PS2Emulator.IOP.IOP.Entries(cpu.JitICache);
            }
            else
            {
                cpu.execRAM = RAM.ROM0;
                cpu.SelectCaches(RAM.ROM0);
                _iopChain->ICachePtr = cpu.JitICache;
                _iopChain->ICacheCount = global::PX86.PS2Emulator.IOP.IOP.Entries(cpu.JitICache);
            }
        }

        private static void SyncNativeStateAfterCallback()
        {
            *_iopChain->ActiveRamPtr = (byte)(_iop.execRAM == RAM.IOP ? 1 : 0);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void LoadPtr(X64Emitter x, X64Reg dst, int offset)
        {
            // Permanent chain ABI bases: do not chase context pointers for objects
            // that are already pinned in nonvolatile registers.
            if (offset == CtxRunState) { x.MovReg64Reg64(dst, X64Reg.R14); return; }
            if (offset == CtxGPr) { x.MovReg64Reg64(dst, X64Reg.RBX); return; }
            if (offset == CtxHIloSA) { x.MovReg64Reg64(dst, X64Reg.R12); return; }
            if (offset == CtxCPr) { x.MovReg64Reg64(dst, X64Reg.R13); return; }
            x.Mov64(dst, X64Reg.RSI, offset);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StorePtr32(X64Emitter x, int offset, X64Reg src)
        {
            if (offset == CtxGlobalIndex) { x.MovMem32(X64Reg.R14, RunStateGlobalIndex, src); return; }
            if (offset == CtxGlobalNewIndex) { x.MovMem32(X64Reg.R14, RunStateGlobalNewIndex, src); return; }
            if (offset == CtxBaseAddress) { x.MovMem32(X64Reg.R14, RunStateBaseAddress, src); return; }
            if (offset == CtxNewBaseAddress) { x.MovMem32(X64Reg.R14, RunStateNewBaseAddress, src); return; }
            LoadPtr(x, X64Reg.RAX, offset);
            x.MovMem32(X64Reg.RAX, 0, src);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StorePtrByte(X64Emitter x, int offset, X64Reg src)
        {
            if (offset == CtxOldRam) { x.MovMem8FromReg8(X64Reg.R14, RunStateOldRam, src); return; }
            if (offset == CtxNewRam) { x.MovMem8FromReg8(X64Reg.R14, RunStateNewRam, src); return; }
            if (offset == CtxIsBranching) { x.MovMem8FromReg8(X64Reg.R14, RunStateIsBranching, src); return; }
            LoadPtr(x, X64Reg.RAX, offset);
            x.MovMem8FromReg8(X64Reg.RAX, 0, src);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreByte(X64Emitter x, int offset, byte value)
        {
            if (offset == CtxIsBranching) { x.MovMem8Imm8(X64Reg.R14, RunStateIsBranching, value); return; }
            LoadPtr(x, X64Reg.RAX, offset);
            x.MovMem8Imm8(X64Reg.RAX, 0, value);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void StoreRunStateByte(X64Emitter x, int stateOffset, byte value) =>
            x.MovMem8Imm8(X64Reg.R14, stateOffset, value);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void CallContext(X64Emitter x, int offset)
        {
            // Managed callbacks must see architectural COUNT. Reload afterward so
            // compilation and authorized callbacks preserve the live COUNT contract.
            x.MovMem32(X64Reg.R13, 9 * 4, X64Reg.R15);
            x.Mov64(X64Reg.RAX, X64Reg.RSI, offset);
            x.CallReg(X64Reg.RAX);
            x.Mov32(X64Reg.R15, X64Reg.R13, 9 * 4);
        }

        private static void IncrementGlobalIndex(X64Emitter x)
        {
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalIndex);
            x.Add32Imm(X64Reg.RDX, 1);
            x.MovMem32(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
        }

        private static void ResetBranch(X64Emitter x) => x.MovMem8Imm8(X64Reg.R14, RunStateIsBranching, 0);

        private static void SetPolling(X64Emitter x)
        {
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateIsInterrupted);
            x.Test64RegReg(X64Reg.RDX, X64Reg.RDX);
            int skip = x.JnzRel32Placeholder();
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.RDI, ICacheOwnersAndFlagsOffset);
            x.And32Imm(X64Reg.RDX, (int)JitICacheEntry.FlagPolling);
            x.MovMem8FromReg8(X64Reg.R14, RunStatePollingMode, X64Reg.RDX);
            x.PatchRel32(skip, x.Position);
        }
    }
}
