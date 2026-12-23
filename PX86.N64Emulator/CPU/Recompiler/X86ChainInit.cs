using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using ICacheEntry = global::PX86.VR4300.ICacheEntry;

    public static unsafe partial class JITx86_VR4300
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct VrChainContext
        {
            public ICacheEntry* CodeICache;
            public IntPtr RecompilePtr;
            public IntPtr SelectPtr;
            public IntPtr PendingDelayCode;
            public ICacheEntry* SelectedEntry;
        }

        private static VrChainContext* _vrChain;
        internal static IntPtr _vrChainCode;
        private static IntPtr _vrChainLinkPtr;
        private static IntPtr _vrNormalChainLinkPtr;
        private static IntPtr _vrStaticBranchChainLinkPtr;
        // Native routines inside the chain code that compiled blocks CALL.
        internal static IntPtr InterruptCheckPtr;
        internal static IntPtr InterruptLinkPtr;
        internal static IntPtr CompareRefreshPtr;
        internal static IntPtr StatusRefreshPtr;
        internal static IntPtr RandomSyncPtr;
        [ThreadStatic] private static X64Emitter _chainEmitter;
        // Time spent compiling (Stopwatch ticks; the tools report it).
        internal static long CompileTicks;

        private static int ChainOffset(void* field, VrChainContext* root) => (int)((byte*)field - (byte*)root);
        private static int CtxOffsetCodeICache() { VrChainContext v = default; return ChainOffset(&v.CodeICache, &v); }
        private static int CtxOffsetRecompile() { VrChainContext v = default; return ChainOffset(&v.RecompilePtr, &v); }
        private static int CtxOffsetSelect() { VrChainContext v = default; return ChainOffset(&v.SelectPtr, &v); }
        private static int CtxOffsetPendingDelay() { VrChainContext v = default; return ChainOffset(&v.PendingDelayCode, &v); }
        private static int CtxOffsetSelectedEntry() { VrChainContext v = default; return ChainOffset(&v.SelectedEntry, &v); }

        private static readonly int CtxCodeICache = CtxOffsetCodeICache();
        private static readonly int CtxRecompile = CtxOffsetRecompile();
        private static readonly int CtxSelect = CtxOffsetSelect();
        private static readonly int CtxPendingDelay = CtxOffsetPendingDelay();
        private static readonly int CtxSelectedEntry = CtxOffsetSelectedEntry();

        private static readonly int EntryCacheValid = ICacheCacheValidOffset;
        private static readonly int EntryDelegate = ICacheDelegateOffset;

        // Shared RunX86Chain frame. 0..295 is the block-local ABI (call shadow space and
        // the resolved-map slots); compiled blocks run on this frame and use the slots
        // above it.
        internal const int ChainNopRunRsp = 680;    // qword: NOPs retired before an interrupt test
        internal const int ChainCountStartRsp = 688; // qword: R15 at chain entry
        internal const int ChainCycleLimitRsp = 696; // qword
        internal const int ChainResultRsp = 704;     // qword
        internal const int ChainStopTickRsp = 712;   // qword: CountStart + CycleLimit
        private const int ChainFrameBytes = 728;     // 8 mod 16

        private const long CompareWrap = 1L << 33;

        internal static void InitializeX86Chain(CPU cpu)
        {
            if (_vrChain == null)
                _vrChain = (VrChainContext*)NativeMemory.AllocZeroed((nuint)sizeof(VrChainContext));
            _vrChain->CodeICache = cpu.CodeICache;
            _vrChain->RecompilePtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&ChainRecompile;
            _vrChain->SelectPtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&ChainSelect;

            X64Emitter chainCode = EmitRunX86Chain(cpu, (nint)_vrChain,
                out int chainLinkOffset, out int normalChainLinkOffset, out int staticBranchChainLinkOffset,
                out int interruptLinkOffset, out int interruptCheckOffset, out int compareRefreshOffset,
                out int statusRefreshOffset, out int randomSyncOffset);
            byte[] unwind = chainCode.GetWindowsUnwindBuffer(out int unwindLength);
            _vrChainCode = JITx86ExecutableMemory.Allocate(chainCode.Code.Buffer, chainCode.Code.Count, unwind, unwindLength);
            _vrChainLinkPtr = _vrChainCode + chainLinkOffset;
            _vrNormalChainLinkPtr = _vrChainCode + normalChainLinkOffset;
            _vrStaticBranchChainLinkPtr = _vrChainCode + staticBranchChainLinkOffset;
            InterruptLinkPtr = _vrChainCode + interruptLinkOffset;
            InterruptCheckPtr = _vrChainCode + interruptCheckOffset;
            CompareRefreshPtr = _vrChainCode + compareRefreshOffset;
            StatusRefreshPtr = _vrChainCode + statusRefreshOffset;
            RandomSyncPtr = _vrChainCode + randomSyncOffset;
            cpu.RunX86Chain = (delegate* unmanaged<long, long>)_vrChainCode;
        }

        // The dispatcher compiles the block headed at GlobalIndex (1), or the pending
        // delay slot when the chain stands between a branch and its slot (2).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int ChainRecompile()
        {
            CPU cpu = _cpu;
            // Blocks leave only by jumping to the dispatcher, which is what called us: no
            // compiled block is running or on the stack, so the places parked since the
            // last recompile (replaced or invalidated heads) are free for this one.
            JITx86ExecutableMemory.RecycleParkedEeBlocks();
            // A word with a breakpoint (the scanner compiles none): its operation first. A pause
            // leaves the chain (3); otherwise the word runs once, compiled alone and never
            // published, so every arrival comes back here (2).
            if (cpu.BreakpointCount != 0)
            {
                int marked = cpu.BreakpointIndex(cpu.runState->GlobalIndex << 2);
                if (marked >= 0 && cpu.Breakpoints[marked].OpType != 0)
                {
                    int handled = cpu.HandleBreakpoint(cpu.Breakpoints + marked);
                    if (handled == CPU.BreakPointOperation)
                        return 3;
                    if (handled < 0)
                    {
                        cpu.LastError = $"VR4300 breakpoint operation {cpu.Breakpoints[marked].OpType} is unknown.";
                        return 0;
                    }
                    if (cpu.runState->BranchPending == 0)
                    {
                        ICacheEntry* head = cpu.CodeICache + marked;
                        _breakpointHead = head;
                        IntPtr alone = RecompileChain(cpu, cpu.runState->GlobalIndex, 1,
                            X86InstructionDispatch.ActiveInstructionSet,
                            _vrChainLinkPtr, _vrNormalChainLinkPtr, _vrStaticBranchChainLinkPtr);
                        _breakpointHead = null;
                        if (alone == IntPtr.Zero)
                        {
                            cpu.LastError = $"VR4300 recompiler could not compile the breakpoint word at 0x{cpu.runState->GlobalIndex << 2:X16}.";
                            return 0;
                        }
                        head->x86DelegatePtr = IntPtr.Zero;
                        _vrChain->PendingDelayCode = alone;
                        return 2;
                    }
                }
            }
            if (cpu.runState->BranchPending != 0)
            {
                IntPtr slot = CompilePendingDelaySlot(cpu);
                if (slot == IntPtr.Zero)
                {
                    cpu.LastError = $"VR4300 recompiler could not compile the delay slot at 0x{cpu.runState->GlobalIndex << 2:X16}.";
                    return 0;
                }
                _vrChain->PendingDelayCode = slot;
                return 2;
            }

            long compileStart = System.Diagnostics.Stopwatch.GetTimestamp();
            IntPtr mem = RecompileChain(cpu, cpu.runState->GlobalIndex, DefaultLinearScanLimit,
                X86InstructionDispatch.ActiveInstructionSet,
                _vrChainLinkPtr, _vrNormalChainLinkPtr, _vrStaticBranchChainLinkPtr);
            CompileTicks += System.Diagnostics.Stopwatch.GetTimestamp() - compileStart;
            if (mem == IntPtr.Zero)
            {
                ulong stop = unchecked(LastCompileFailureBase + (ulong)(long)LastCompileFailure);
                cpu.LastError = $"VR4300 recompiler could not compile the block at 0x{cpu.runState->GlobalIndex << 2:X16} " +
                    $"(stopped at 0x{stop << 2:X16}).";
                return 0;
            }
            return 1;
        }

        // The fetch translation the dispatcher's map lookup does not settle inline: an
        // address outside the 32-bit compatibility space, a TLB miss, a mode violation,
        // or code outside RDRAM. 0 = SelectedEntry holds the entry, > 0 = the fetch's
        // exception (Translate has set BadVAddr/Context/EntryHi), < 0 = failure.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int ChainSelect()
        {
            CPU cpu = _cpu;
            ulong address = cpu.runState->GlobalIndex << 2;
            int translated = cpu.tlb.Translate(address, false, out uint physical, out byte* memory, out _);
            if (translated != 0)
                return translated;
            if (memory == null)
            {
                cpu.LastError = $"N64 executable memory unavailable at 0x{address:X16}.";
                return CPU.HardwareUnavailable;
            }
            ICacheEntry* entry;
            if (physical < RAM.RDRAMSize)
                entry = cpu.CodeICache + (physical >> 2);
            else if (physical >= CPU.SPPhysicalBase && physical < CPU.SPPhysicalBase + (uint)(CPU.SPICacheEntries << 2))
                entry = cpu.SPICache + ((physical - CPU.SPPhysicalBase) >> 2);
            else
                entry = cpu.ICachePage(physical) + ((physical >> 2) & 1023);
            // A non-direct fetch (SP memory, PIF, or a guest TLB mapping) can
            // also be reached from compiled code. Validate its backing before
            // accepting a cached head, just as the direct RDRAM path does.
            if (entry->cacheValid && entry->Raw32 != *(uint*)memory)
            {
                if (physical < RAM.RDRAMSize ||
                    physical >= CPU.SPPhysicalBase && physical < CPU.SPPhysicalBase + (uint)(CPU.SPICacheEntries << 2))
                    InvalidateOverlappingBlocksForWrite(cpu.CodeICache, CPU.CodeICacheEntries,
                        physical < RAM.RDRAMSize ? (int)(physical >> 2) :
                        CPU.RDRAMICacheEntries + (int)((physical - CPU.SPPhysicalBase) >> 2), 1);
                else
                    entry->cacheValid = false;
            }
            _vrChain->SelectedEntry = entry;
            return 0;
        }

        // Called only on an actual -1 exit. In particular, report the live RAM
        // instruction rather than treating the JIT's old decoded word as evidence.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static void ReportUnknownInstruction()
        {
            CPU cpu = _cpu;
            ulong address = cpu.runState->GlobalIndex << 2;
            uint physical = (uint)address & 0x1fffffffu;
            if (address >= 0xffffffff80000000UL && address < 0xffffffffc0000000UL &&
                physical < RAM.InstalledRDRAMSize)
            {
                ICacheEntry* cached = cpu.CodeICache + (physical >> 2);
                uint word = *(uint*)(RAM.RDRAMPtr + physical);
                cpu.LastError = $"N64 VR4300 unknown-instruction exit (-1) at 0x{address:X16}: " +
                    $"RDRAM=0x{word:X8}, cached=0x{cached->Raw32:X8}, " +
                    $"width={cached->Width}, valid={cached->cacheValid}, delay={cpu.runState->BranchPending}, " +
                    $"Status=0x{cpu.CPr[CPU.Status]:X8}, Cause=0x{cpu.CPr[CPU.Cause]:X8}, " +
                    $"EPC=0x{cpu.CPr[CPU.EPC]:X16}, " +
                    $"MI=0x{cpu.bus.mi.Pending:X2}, mask=0x{cpu.bus.mi.Mask:X2}.";
            }
            else
                cpu.LastError = $"N64 VR4300 unknown-instruction exit (-1) at 0x{address:X16}; " +
                    $"Status=0x{cpu.CPr[CPU.Status]:X8}, Cause=0x{cpu.CPr[CPU.Cause]:X8}, " +
                    $"EPC=0x{cpu.CPr[CPU.EPC]:X16}.";
        }

        private static X64Emitter EmitRunX86Chain(CPU cpu, nint context,
            out int chainLinkOffset, out int normalChainLinkOffset, out int staticBranchChainLinkOffset,
            out int interruptLinkOffset, out int interruptCheckOffset, out int compareRefreshOffset,
            out int statusRefreshOffset, out int randomSyncOffset)
        {
            X64Emitter x = _chainEmitter ??= new X64Emitter();
            x.Reset();
            List<int> loopJumps = new();
            List<int> returnJumps = new();
            List<int> finishJumps = new();
            List<int> exceptionJumps = new();
            List<int> recompileJumps = new();
            List<int> interruptCheckCalls = new();
            List<int> compareRefreshCalls = new();
            List<int> statusRefreshCalls = new();
            List<int> randomSyncCalls = new();

            int statusOffset = X64RegPlan.CprOffset(CPU.Status);
            int causeOffset = X64RegPlan.CprOffset(CPU.Cause);

            // Match the proven EE/IOP dispatcher ABI. At entry RSP is 8 mod 16; eight
            // pushes leave it 8 mod 16 and the shared private frame restores 16-byte
            // alignment for every nested call.
            x.Push(X64Reg.RBX); x.RecordUnwindPush(X64Reg.RBX);
            x.Push(X64Reg.RBP); x.RecordUnwindPush(X64Reg.RBP);
            x.Push(X64Reg.RSI); x.RecordUnwindPush(X64Reg.RSI);
            x.Push(X64Reg.RDI); x.RecordUnwindPush(X64Reg.RDI);
            x.Push(X64Reg.R12); x.RecordUnwindPush(X64Reg.R12);
            x.Push(X64Reg.R13); x.RecordUnwindPush(X64Reg.R13);
            x.Push(X64Reg.R14); x.RecordUnwindPush(X64Reg.R14);
            x.Push(X64Reg.R15); x.RecordUnwindPush(X64Reg.R15);
            x.SubRspImm32(ChainFrameBytes); x.RecordUnwindStackAllocation(ChainFrameBytes);

            // Permanent VR4300 chain ABI, matching the registers used by compiled blocks:
            //   RBX=GPr, R12=HI/LO, R13=CPr, R14=RuntimeState, RBP=TLB map,
            //   RSI=context, R15=ticks (COUNT * 2 + CountPhase, one per instruction).
            x.MovReg64Imm64(X64Reg.RSI, context);
            x.MovReg64Imm64(X64Reg.RBX, (long)cpu.GPr);
            x.MovReg64Imm64(X64Reg.R12, (long)cpu.HIlo);
            x.MovReg64Imm64(X64Reg.R13, (long)cpu.CPr);
            x.MovReg64Imm64(X64Reg.R14, (long)cpu.runState);
            x.MovReg64Imm64(X64Reg.RBP, MapTablePtr);
            x.MovMem64(X64Reg.RSP, ChainCycleLimitRsp, X64Reg.RCX);
            x.Mov32(X64Reg.R15, X64Reg.R13, X64RegPlan.CprOffset(CPU.Count));
            x.Add64RegReg(X64Reg.R15, X64Reg.R15);
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R14, RunStateCountPhase);
            x.And32Imm(X64Reg.RAX, 1);
            x.Or64RegReg(X64Reg.R15, X64Reg.RAX);
            x.MovMem64(X64Reg.RSP, ChainCountStartRsp, X64Reg.R15);
            // The slice ends at this tick: one compare at each block link, where
            // (R15 - CountStart) >= CycleLimit took a subtract as well.
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.R15);
            x.Add64(X64Reg.RDX, X64Reg.RSP, ChainCycleLimitRsp);
            x.MovMem64(X64Reg.RSP, ChainStopTickRsp, X64Reg.RDX);
            x.MovMem64(X64Reg.R14, RunStateRandomAnchor, X64Reg.R15);
            statusRefreshCalls.Add(x.CallRel32Placeholder());
            compareRefreshCalls.Add(x.CallRel32Placeholder());
            interruptCheckCalls.Add(x.CallRel32Placeholder());

            // ---- generic loop ----
            int loop = x.Position;
            x.Cmp64(X64Reg.R15, X64Reg.RSP, ChainStopTickRsp);
            finishJumps.Add(x.JgeRel32Placeholder());

            // The interpreter tests for an interrupt before every fetch.
            x.Cmp64(X64Reg.R15, X64Reg.R14, RunStateDeadline);
            int noInterrupt = x.JbRel32Placeholder();
            interruptCheckCalls.Add(x.CallRel32Placeholder());
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            int takeInterrupt = x.JnzRel32Placeholder();
            x.PatchRel32(noInterrupt, x.Position);

            // Fetch translation through the pinned host page map: a 32-bit compatibility
            // address whose page is present, valid, accessible in this mode and RDRAM.
            x.Mov64(X64Reg.RDX, X64Reg.R14, RunStateGlobalIndex);
            x.Shl64Imm(X64Reg.RDX, 2);
            x.Movsxd32To64(X64Reg.RCX, X64Reg.RDX);
            x.Cmp64RegReg(X64Reg.RCX, X64Reg.RDX);
            int selectWide = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RDX);
            x.Shr32Imm(X64Reg.RCX, 12);
            x.Shl64Imm(X64Reg.RCX, 4);
            x.Add64RegReg(X64Reg.RCX, X64Reg.RBP);
            x.Mov32(X64Reg.RAX, X64Reg.RCX, MapEntryFlagsOffset);
            x.And32(X64Reg.RAX, X64Reg.R14, RunStateLoadMask);
            x.Cmp32(X64Reg.RAX, X64Reg.R14, RunStateLoadExpect);
            int selectMap = x.JnzRel32Placeholder();
            x.Mov32(X64Reg.RAX, X64Reg.RCX, MapEntryPhysicalOffset);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RDX);
            x.And32Imm(X64Reg.R8, 0xfff);
            x.Or32RegReg(X64Reg.RAX, X64Reg.R8);
            // Retain the physical byte offset for the live instruction-word check.
            // CPU, SP and PI DMA invalidation normally keep this cache coherent, but
            // the framebuffer shares RDRAM and can be written without those callbacks.
            x.MovReg32Reg32(X64Reg.R9, X64Reg.RAX);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.Shl64Imm(X64Reg.RAX, 6);
            x.Mov64(X64Reg.RDI, X64Reg.RSI, CtxCodeICache);
            x.Add64RegReg(X64Reg.RDI, X64Reg.RAX);

            // Only the inline RDRAM path has a physical RDRAM byte offset in R9.
            // The translated path selects its own backing (including SP memory)
            // in ChainSelect and must jump past this RDRAM-only comparison.
            x.MovReg64Imm64(X64Reg.R8, (long)RAM.RDRAMPtr);
            x.Mov32BaseIndex(X64Reg.R8, X64Reg.R8, X64Reg.R9);
            x.Cmp32(X64Reg.R8, X64Reg.RDI, ICacheRaw32Offset);
            recompileJumps.Add(x.JnzRel32Placeholder());

            // RDI = the entry. cacheValid is the freshness authority; a non-zero
            // x86DelegatePtr publishes a compiled head; its PC names the virtual alias
            // it was compiled under (its exits publish that alias's addresses).
            int haveEntry = x.Position;
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RDI, EntryCacheValid);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            recompileJumps.Add(x.JzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.RDI, EntryDelegate);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            recompileJumps.Add(x.JzRel32Placeholder());
            x.Mov32(X64Reg.RDX, X64Reg.R14, RunStateGlobalIndex);
            x.Shl32Imm(X64Reg.RDX, 2);
            x.Cmp32(X64Reg.RDX, X64Reg.RDI, ICachePCOffset);
            recompileJumps.Add(x.JnzRel32Placeholder());
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateBranchPending);
            x.Test32RegReg(X64Reg.RDX, X64Reg.RDX);
            recompileJumps.Add(x.JnzRel32Placeholder());
            // True chain entry: no CALL return slot and no per-block frame.
            x.JmpReg(X64Reg.RAX);

            int select = x.Position;
            x.PatchRel32(selectWide, select);
            x.PatchRel32(selectMap, select);
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxSelect);
            x.CallReg(X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, 0);
            returnJumps.Add(x.JlRel32Placeholder());
            exceptionJumps.Add(x.JgRel32Placeholder());
            x.Mov64(X64Reg.RDI, X64Reg.RSI, CtxSelectedEntry);
            int toHaveEntry = x.JmpRel32Placeholder();
            x.PatchRel32(toHaveEntry, haveEntry);

            // ---- generic link: every exit that published its own GlobalIndex ----
            chainLinkOffset = x.Position;
            x.Cmp32Imm(X64Reg.RAX, 0);
            returnJumps.Add(x.JlRel32Placeholder());
            exceptionJumps.Add(x.JgRel32Placeholder());
            loopJumps.Add(x.JmpRel32Placeholder());

            // ---- normal / static-branch link: R10 = successor entry*, R11 = its index ----
            normalChainLinkOffset = x.Position;
            staticBranchChainLinkOffset = x.Position;
            x.MovMem64(X64Reg.R14, RunStateGlobalIndex, X64Reg.R11);
            x.Cmp64(X64Reg.R15, X64Reg.RSP, ChainStopTickRsp);
            finishJumps.Add(x.JgeRel32Placeholder());
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R10, EntryCacheValid);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            loopJumps.Add(x.JzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.R10, EntryDelegate);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            loopJumps.Add(x.JzRel32Placeholder());
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R11);
            x.Shl32Imm(X64Reg.RDX, 2);
            x.Cmp32(X64Reg.RDX, X64Reg.R10, ICachePCOffset);
            loopJumps.Add(x.JnzRel32Placeholder());
            x.MovReg64Reg64(X64Reg.RDI, X64Reg.R10);
            x.JmpReg(X64Reg.RAX);

            // ---- recompile ----
            int recompile = x.Position;
            foreach (int pj in recompileJumps) x.PatchRel32(pj, recompile);
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxRecompile);
            x.CallReg(X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int recompileOk = x.JgRel32Placeholder();
            x.MovEaxImm32(CPU.CriticalError);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(recompileOk, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 3);
            int notBreakpoint = x.JnzRel32Placeholder();
            x.MovEaxImm32(CPU.BreakPointOperation);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notBreakpoint, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 2);
            loopJumps.Add(x.JnzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxPendingDelay);
            x.JmpReg(X64Reg.RAX);

            // ---- interrupt: CPU.ProcessException(0) at GlobalIndex ----
            interruptLinkOffset = x.Position;
            x.PatchRel32(takeInterrupt, x.Position);
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);

            // ---- exception: EAX = the code (CPU.ProcessException, natively) ----
            int deliver = x.Position;
            foreach (int pj in exceptionJumps) x.PatchRel32(pj, deliver);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
            x.Mov64(X64Reg.RAX, X64Reg.R13, statusOffset);
            x.Test32Imm(X64Reg.RAX, 2);
            int inException = x.JnzRel32Placeholder();
            // EPC and BD: a fault in a delay slot reports its branch.
            x.Mov64(X64Reg.RCX, X64Reg.R14, RunStateGlobalIndex);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateBranchPending);
            x.Sub64RegReg(X64Reg.RCX, X64Reg.RDX);
            x.Shl64Imm(X64Reg.RCX, 2);
            x.MovMem64(X64Reg.R13, X64RegPlan.CprOffset(CPU.EPC), X64Reg.RCX);
            x.Mov64(X64Reg.RCX, X64Reg.R13, causeOffset);
            x.MovReg64Imm64(X64Reg.R9, ~0x80000000L);
            x.And64RegReg(X64Reg.RCX, X64Reg.R9);
            x.Shl64Imm(X64Reg.RDX, 31);
            x.Or64RegReg(X64Reg.RCX, X64Reg.RDX);
            x.MovMem64(X64Reg.R13, causeOffset, X64Reg.RCX);
            x.PatchRel32(inException, x.Position);
            // ExcCode and CE.
            x.Mov64(X64Reg.RCX, X64Reg.R13, causeOffset);
            x.And64Imm(X64Reg.RCX, unchecked((int)~0x3000007Cu));
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.R8);
            x.And32Imm(X64Reg.RDX, 0xff);
            x.Shl32Imm(X64Reg.RDX, 2);
            x.Or64RegReg(X64Reg.RCX, X64Reg.RDX);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateExceptionCoprocessor);
            x.Shl32Imm(X64Reg.RDX, 28);
            x.Or64RegReg(X64Reg.RCX, X64Reg.RDX);
            x.MovMem64(X64Reg.R13, causeOffset, X64Reg.RCX);
            x.MovMem8Imm8(X64Reg.R14, RunStateExceptionCoprocessor, 0);
            // Vector: a TLB refill outside EXL uses 0x000 (0x080 extended), else 0x180.
            x.MovReg32Imm32(X64Reg.RCX, 0x180);
            x.Test32Imm(X64Reg.R8, 0x100);
            int notRefill = x.JzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 2);
            int notRefill2 = x.JnzRel32Placeholder();
            x.Xor32RegReg(X64Reg.RCX, X64Reg.RCX);
            x.Test32Imm(X64Reg.R8, 0x200);
            int notExtended = x.JzRel32Placeholder();
            x.MovReg32Imm32(X64Reg.RCX, 0x80);
            x.PatchRel32(notRefill, x.Position);
            x.PatchRel32(notRefill2, x.Position);
            x.PatchRel32(notExtended, x.Position);
            x.MovReg64Imm32(X64Reg.RDX, unchecked((int)0x80000000u));
            x.Test32Imm(X64Reg.RAX, 0x00400000);
            int normalBase = x.JzRel32Placeholder();
            x.MovReg64Imm32(X64Reg.RDX, unchecked((int)0xbfc00200u));
            x.PatchRel32(normalBase, x.Position);
            x.Add64RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Shr64Imm(X64Reg.RDX, 2);
            x.MovMem64(X64Reg.R14, RunStateGlobalIndex, X64Reg.RDX);
            x.Or64Imm(X64Reg.RAX, 2);
            x.MovMem64(X64Reg.R13, statusOffset, X64Reg.RAX);
            x.MovMem8Imm8(X64Reg.R14, RunStateBranchPending, 0);
            x.MovMem8Imm8(X64Reg.R14, RunStateSkipDelay, 0);
            x.MovMem8Imm8(X64Reg.R14, RunStateRedirect, 0);
            x.MovMem8Imm8(X64Reg.R14, RunStateLinked, 0);
            x.MovMem64Imm32(X64Reg.R14, RunStateExecRAM, 0);
            // Exception entry takes one tick.
            x.Add64Imm(X64Reg.R15, 1);
            statusRefreshCalls.Add(x.CallRel32Placeholder());
            interruptCheckCalls.Add(x.CallRel32Placeholder());
            loopJumps.Add(x.JmpRel32Placeholder());

            // ---- return ----
            int finish = x.Position;
            foreach (int pj in finishJumps) x.PatchRel32(pj, finish);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R15);
            x.Sub64(X64Reg.RAX, X64Reg.RSP, ChainCountStartRsp);
            int toCommon = x.JmpRel32Placeholder();

            int returnLabel = x.Position;
            foreach (int pj in returnJumps) x.PatchRel32(pj, returnLabel);
            x.Cmp32Imm(X64Reg.RAX, CPU.UnknownInstruction);
            int notUnknown = x.JnzRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RAX, (long)(delegate* unmanaged[Cdecl]<void>)&ReportUnknownInstruction);
            x.CallReg(X64Reg.RAX);
            x.MovEaxImm32(CPU.UnknownInstruction);
            x.PatchRel32(notUnknown, x.Position);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);

            x.PatchRel32(toCommon, x.Position);
            x.MovMem64(X64Reg.RSP, ChainResultRsp, X64Reg.RAX);
            // Publish COUNT, CountPhase and Random once at the chain boundary; a tick that
            // reached Compare raises IP7 now, as the interpreter's would have.
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R15);
            x.Shr64Imm(X64Reg.RAX, 1);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.RAX);
            x.MovMem64(X64Reg.R13, X64RegPlan.CprOffset(CPU.Count), X64Reg.RAX);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R15);
            x.And32Imm(X64Reg.RAX, 1);
            x.MovMem8FromReg8(X64Reg.R14, RunStateCountPhase, X64Reg.RAX);
            randomSyncCalls.Add(x.CallRel32Placeholder());
            interruptCheckCalls.Add(x.CallRel32Placeholder());
            x.MovMem64Imm32(X64Reg.R14, RunStateExecRAM, 0);
            x.MovMem64Imm32(X64Reg.R14, RunStateExecCache, 0);
            x.Mov64(X64Reg.RAX, X64Reg.RSP, ChainResultRsp);
            x.AddRspImm32(ChainFrameBytes);
            x.Pop(X64Reg.R15); x.Pop(X64Reg.R14); x.Pop(X64Reg.R13); x.Pop(X64Reg.R12);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBP); x.Pop(X64Reg.RBX);
            x.Ret();

            foreach (int pj in loopJumps) x.PatchRel32(pj, loop);

            // ---- InterruptCheck: settle a tick that reached CompareTick (Cause.IP7) and
            // set Deadline: 0 while an enabled interrupt is pending, else CompareTick.
            // EAX = 1 when an interrupt is to be taken. Clobbers RAX, RCX, RDX. ----
            interruptCheckOffset = x.Position;
            foreach (int pj in interruptCheckCalls) x.PatchRel32(pj, interruptCheckOffset);
            x.Mov64(X64Reg.RAX, X64Reg.R14, RunStateCompareTick);
            x.Cmp64RegReg(X64Reg.R15, X64Reg.RAX);
            int noTick = x.JbRel32Placeholder();
            x.Mov64(X64Reg.RCX, X64Reg.R13, causeOffset);
            x.Or64Imm(X64Reg.RCX, 0x8000);
            x.MovMem64(X64Reg.R13, causeOffset, X64Reg.RCX);
            x.MovReg64Imm64(X64Reg.RCX, CompareWrap);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RCX);
            x.MovMem64(X64Reg.R14, RunStateCompareTick, X64Reg.RAX);
            x.PatchRel32(noTick, x.Position);
            x.Mov64(X64Reg.RAX, X64Reg.R13, statusOffset);
            x.MovReg32Reg32(X64Reg.RCX, X64Reg.RAX);
            x.And32Imm(X64Reg.RCX, 7);
            x.Cmp32Imm(X64Reg.RCX, 1);
            int disabled = x.JnzRel32Placeholder();
            x.And64(X64Reg.RAX, X64Reg.R13, causeOffset);
            x.Test32Imm(X64Reg.RAX, 0xff00);
            int nonePending = x.JzRel32Placeholder();
            x.MovMem64Imm32(X64Reg.R14, RunStateDeadline, 0);
            x.MovEaxImm32(1);
            x.Ret();
            x.PatchRel32(disabled, x.Position);
            x.PatchRel32(nonePending, x.Position);
            x.Mov64(X64Reg.RAX, X64Reg.R14, RunStateCompareTick);
            x.MovMem64(X64Reg.R14, RunStateDeadline, X64Reg.RAX);
            x.Xor32RegReg(X64Reg.RAX, X64Reg.RAX);
            x.Ret();

            // ---- CompareRefresh: the next tick after R15 at which COUNT becomes Compare
            // (COUNT = ticks >> 1 modulo 2^32). Clobbers RAX, RCX, RDX. ----
            compareRefreshOffset = x.Position;
            foreach (int pj in compareRefreshCalls) x.PatchRel32(pj, compareRefreshOffset);
            x.Mov32(X64Reg.RAX, X64Reg.R13, X64RegPlan.CprOffset(CPU.Compare));
            x.Add64RegReg(X64Reg.RAX, X64Reg.RAX);
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.R15);
            x.MovReg64Imm64(X64Reg.RCX, ~(CompareWrap - 1));
            x.And64RegReg(X64Reg.RDX, X64Reg.RCX);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RDX);
            x.Cmp64RegReg(X64Reg.RAX, X64Reg.R15);
            int ahead = x.JaRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RCX, CompareWrap);
            x.Add64RegReg(X64Reg.RAX, X64Reg.RCX);
            x.PatchRel32(ahead, x.Position);
            x.MovMem64(X64Reg.R14, RunStateCompareTick, X64Reg.RAX);
            x.Ret();

            // ---- StatusRefresh: everything derived from Status -- the TLB mode, the
            // fast-path map tests, 64-bit and coprocessor usability. Clobbers RAX, RCX,
            // RDX, R8. ----
            statusRefreshOffset = x.Position;
            foreach (int pj in statusRefreshCalls) x.PatchRel32(pj, statusRefreshOffset);
            x.Mov64(X64Reg.RAX, X64Reg.R13, statusOffset);
            // Every chain entry refreshes, yet Status rarely changes between slices.
            // The derived fields depend only on Status; the mode byte is also compared
            // because managed code (the interpreter, exceptions, boot) writes it too.
            x.Cmp64(X64Reg.RAX, X64Reg.R14, RunStateRefreshedStatus);
            int statusChanged = x.JnzRel32Placeholder();
            x.MovReg64Imm64(X64Reg.RDX, (long)cpu.tlb.Mode);
            x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RDX, 0);
            x.Movzx32FromMem8(X64Reg.RDX, X64Reg.R14, RunStateRefreshedMode);
            x.Cmp32RegReg(X64Reg.RCX, X64Reg.RDX);
            int modeChanged = x.JnzRel32Placeholder();
            x.Ret();
            x.PatchRel32(statusChanged, x.Position);
            x.PatchRel32(modeChanged, x.Position);
            x.MovReg32Imm32(X64Reg.RCX, TLB.Kernel);
            x.Test32Imm(X64Reg.RAX, 6);
            int modeKernel = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.And32Imm(X64Reg.RDX, 0x18);
            x.Cmp32Imm(X64Reg.RDX, 0x10);
            int notUser = x.JnzRel32Placeholder();
            x.MovReg32Imm32(X64Reg.RCX, TLB.User);
            int modeUser = x.JmpRel32Placeholder();
            x.PatchRel32(notUser, x.Position);
            x.Cmp32Imm(X64Reg.RDX, 0x08);
            int notSupervisor = x.JnzRel32Placeholder();
            x.MovReg32Imm32(X64Reg.RCX, TLB.Supervisor);
            x.PatchRel32(modeKernel, x.Position);
            x.PatchRel32(modeUser, x.Position);
            x.PatchRel32(notSupervisor, x.Position);
            x.MovReg64Imm64(X64Reg.RDX, (long)cpu.tlb.Mode);
            x.MovMem8FromReg8(X64Reg.RDX, 0, X64Reg.RCX);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RCX);
            x.Shl32Imm(X64Reg.RDX, 8);
            // A page a debugger memory watch covers (TLB.ReadWatched / WriteWatched) fails
            // the test of the accesses it watches: they take the bus, which tests the bytes.
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RDX);
            x.Or32Imm(X64Reg.R8, 0x00ff0003 | TLB.ReadWatched);
            x.MovMem32(X64Reg.R14, RunStateLoadMask, X64Reg.R8);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RDX);
            x.Or32Imm(X64Reg.R8, 0x00ff0007 | TLB.WriteWatched);
            x.MovMem32(X64Reg.R14, RunStateStoreMask, X64Reg.R8);
            x.MovReg32Reg32(X64Reg.R8, X64Reg.RDX);
            x.Or32Imm(X64Reg.R8, 0x00010003);
            x.MovMem32(X64Reg.R14, RunStateLoadExpect, X64Reg.R8);
            x.Or32Imm(X64Reg.R8, 4);
            x.MovMem32(X64Reg.R14, RunStateStoreExpect, X64Reg.R8);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.Shr32Imm(X64Reg.RDX, 29);
            x.And32Imm(X64Reg.RDX, 1);
            x.MovMem8FromReg8(X64Reg.R14, RunStateCop1Usable, X64Reg.RDX);
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.Shr32Imm(X64Reg.RDX, 26);
            x.And32Imm(X64Reg.RDX, 1);
            x.MovMem8FromReg8(X64Reg.R14, RunStateFr, X64Reg.RDX);
            x.MovMem8Imm8(X64Reg.R14, RunStateCop0Usable, 1);
            x.MovMem8Imm8(X64Reg.R14, RunStateAllow64, 1);
            x.Test32Imm(X64Reg.RAX, 6);
            int statusDone0 = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.And32Imm(X64Reg.RDX, 0x18);
            int statusDone1 = x.JzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 0x10000000);
            int cu0 = x.JnzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.R14, RunStateCop0Usable, 0);
            x.PatchRel32(cu0, x.Position);
            x.Cmp32Imm(X64Reg.RDX, 0x10);
            int notUser32 = x.JnzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 0x20);
            int statusDone2 = x.JnzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.R14, RunStateAllow64, 0);
            int statusDone3 = x.JmpRel32Placeholder();
            x.PatchRel32(notUser32, x.Position);
            x.Cmp32Imm(X64Reg.RDX, 0x08);
            int statusDone4 = x.JnzRel32Placeholder();
            x.Test32Imm(X64Reg.RAX, 0x40);
            int statusDone5 = x.JnzRel32Placeholder();
            x.MovMem8Imm8(X64Reg.R14, RunStateAllow64, 0);
            int statusDone = x.Position;
            x.PatchRel32(statusDone0, statusDone); x.PatchRel32(statusDone1, statusDone);
            x.PatchRel32(statusDone2, statusDone); x.PatchRel32(statusDone3, statusDone);
            x.PatchRel32(statusDone4, statusDone); x.PatchRel32(statusDone5, statusDone);
            // RAX = Status and CL = the mode written above (neither changed since).
            x.MovMem64(X64Reg.R14, RunStateRefreshedStatus, X64Reg.RAX);
            x.MovMem8FromReg8(X64Reg.R14, RunStateRefreshedMode, X64Reg.RCX);
            x.Ret();

            // ---- RandomSync: fold the ticks since RandomAnchor into CPr[Random] (one
            // decrement per tick, wrapping from Wired to 31). Clobbers RAX, RCX, RDX,
            // R8, R9. ----
            randomSyncOffset = x.Position;
            foreach (int pj in randomSyncCalls) x.PatchRel32(pj, randomSyncOffset);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R15);
            x.Sub64(X64Reg.RAX, X64Reg.R14, RunStateRandomAnchor);
            x.MovMem64(X64Reg.R14, RunStateRandomAnchor, X64Reg.R15);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            int randomDone = x.JzRel32Placeholder();
            x.Mov32(X64Reg.R8, X64Reg.R13, X64RegPlan.CprOffset(CPU.Wired));
            x.And32Imm(X64Reg.R8, 31);
            x.Mov32(X64Reg.R9, X64Reg.R13, X64RegPlan.CprOffset(CPU.Random));
            x.Cmp32RegReg(X64Reg.R9, X64Reg.R8);
            int inCycle = x.JaRel32Placeholder();
            // From Random <= Wired the first step lands on 31.
            x.MovReg32Imm32(X64Reg.R9, 31);
            x.Add64Imm(X64Reg.RAX, -1);
            int moreSteps = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R9);
            int storeRandom = x.JmpRel32Placeholder();
            x.PatchRel32(inCycle, x.Position);
            x.PatchRel32(moreSteps, x.Position);
            // Within the cycle Wired..31: position (Random - Wired) steps down n mod period.
            // Runs at every chain exit. Wired is 0 unless a game pins TLB entries: the
            // period is then 32 and the remainder a mask. Otherwise a slice's tick count
            // fits a 32-bit divide, far cheaper than the 64-bit one kept for the rest.
            x.MovReg32Imm32(X64Reg.RCX, 32);
            x.Sub32RegReg(X64Reg.RCX, X64Reg.R8);
            x.Test32RegReg(X64Reg.R8, X64Reg.R8);
            int wired = x.JnzRel32Placeholder();
            x.MovReg32Reg32(X64Reg.RDX, X64Reg.RAX);
            x.And32Imm(X64Reg.RDX, 31);
            int periodDone = x.JmpRel32Placeholder();
            x.PatchRel32(wired, x.Position);
            // RDX = the count's high half: zero (as EDX:EAX needs) when it fits.
            x.MovReg64Reg64(X64Reg.RDX, X64Reg.RAX);
            x.Shr64Imm(X64Reg.RDX, 32);
            int wide = x.JnzRel32Placeholder();
            x.Div32Reg(X64Reg.RCX);
            int divided = x.JmpRel32Placeholder();
            x.PatchRel32(wide, x.Position);
            x.Xor32RegReg(X64Reg.RDX, X64Reg.RDX);
            x.Div64Reg(X64Reg.RCX);
            x.PatchRel32(divided, x.Position);
            x.PatchRel32(periodDone, x.Position);
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R9);
            x.Sub32RegReg(X64Reg.RAX, X64Reg.R8);
            x.Sub32RegReg(X64Reg.RAX, X64Reg.RDX);
            int positive = x.JgeRel32Placeholder();
            x.Add32RegReg(X64Reg.RAX, X64Reg.RCX);
            x.PatchRel32(positive, x.Position);
            x.Add32RegReg(X64Reg.RAX, X64Reg.R8);
            x.PatchRel32(storeRandom, x.Position);
            x.MovMem64(X64Reg.R13, X64RegPlan.CprOffset(CPU.Random), X64Reg.RAX);
            x.PatchRel32(randomDone, x.Position);
            x.Ret();
            return x;
        }
    }
}
