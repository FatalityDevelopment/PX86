using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    using X64Emitter = global::PX86.N64Emulator.JITx86_VR4300.X64Emitter;
    using X64Reg = global::PX86.N64Emulator.JITx86_VR4300.X64Reg;
    using JITx86ExecutableMemory = global::PX86.N64Emulator.JITx86_VR4300.JITx86ExecutableMemory;
    using ICacheEntry = global::PX86.RSP.ICacheEntry;

    public static unsafe partial class JITx86_RSP
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct RspChainContext
        {
            public ICacheEntry* Cache;
            public IntPtr RecompilePtr;
            public IntPtr PendingDelayCode;
        }

        private static RspChainContext* _rspChain;
        internal static IntPtr _rspChainCode;
        private static IntPtr _rspChainLinkPtr;
        private static IntPtr _rspNormalChainLinkPtr;
        private static IntPtr _rspStaticBranchChainLinkPtr;
        [ThreadStatic] private static X64Emitter _chainEmitter;

        private static readonly int CtxCache = (int)Marshal.OffsetOf<RspChainContext>(nameof(RspChainContext.Cache));
        private static readonly int CtxRecompile = (int)Marshal.OffsetOf<RspChainContext>(nameof(RspChainContext.RecompilePtr));
        private static readonly int CtxPendingDelay = (int)Marshal.OffsetOf<RspChainContext>(nameof(RspChainContext.PendingDelayCode));

        // The shared chain frame: 0..295 is the block ABI (call shadow space, slots).
        internal const int ChainVectorSaveRsp = 320; // XMM6..XMM9: Win64 nonvolatile register saves
        internal const int ChainSnapshotRsp = 600;      // 16 bytes: a VT the instruction overwrites
        internal const int ChainPendingTargetRsp = 680; // dword: a pending delay slot's branch target
        internal const int ChainCycleLimitRsp = 696;    // qword
        private const int ChainFrameBytes = 712;        // 8 mod 16

        internal static void InitializeX86Chain(RSP rsp)
        {
            if (_rspChain == null)
                _rspChain = (RspChainContext*)NativeMemory.AllocZeroed((nuint)sizeof(RspChainContext));
            _rspChain->Cache = rsp.instructionCache;
            _rspChain->RecompilePtr = (IntPtr)(delegate* unmanaged[Cdecl]<int>)&ChainRecompile;
            X64Emitter code = EmitRunX86Chain(rsp, (nint)_rspChain, out int chainLink, out int normalLink);
            byte[] unwind = code.GetWindowsUnwindBuffer(out int unwindLength);
            _rspChainCode = JITx86ExecutableMemory.Allocate(code.Code.Buffer, code.Code.Count, unwind, unwindLength);
            _rspChainLinkPtr = _rspChainCode + chainLink;
            _rspNormalChainLinkPtr = _rspChainCode + normalLink;
            _rspStaticBranchChainLinkPtr = _rspChainCode + normalLink;
            rsp.RunX86Chain = (delegate* unmanaged<long, long>)_rspChainCode;
        }

        // The dispatcher compiles the block at SP_PC (1), or the pending delay slot (2).
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int ChainRecompile()
        {
            RSP rsp = _rsp;
            // A word with a breakpoint (the scanner compiles none): its operation first. A stop
            // leaves the chain (3); otherwise the word runs once, compiled alone and never
            // published, so every arrival comes back here (2).
            if (rsp.BreakpointCount != 0)
            {
                int marked = (int)(rsp.State->PC >> 2) & 1023;
                if (rsp.Breakpoints[marked].OpType != 0)
                {
                    int handled = rsp.HandleBreakpoint(rsp.Breakpoints + marked);
                    if (handled == RSP.BreakPointOperation)
                        return 3;
                    if (handled < 0)
                    {
                        rsp.RecordFault(rsp.State->PC, -2);
                        return 0;
                    }
                    if (rsp.State->IsBranching == 0)
                    {
                        _breakpointHead = marked;
                        IntPtr alone = RecompileChain(rsp, marked, 1);
                        _breakpointHead = -1;
                        if (alone == IntPtr.Zero)
                        {
                            rsp.RecordFault(rsp.State->PC, -2);
                            return 0;
                        }
                        rsp.instructionCache[marked].x86DelegatePtr = IntPtr.Zero;
                        _rspChain->PendingDelayCode = alone;
                        return 2;
                    }
                }
            }
            if (rsp.State->IsBranching != 0)
            {
                IntPtr slot = CompilePendingDelaySlot(rsp);
                if (slot == IntPtr.Zero)
                {
                    rsp.RecordFault(rsp.State->PC, -2);
                    return 0;
                }
                _rspChain->PendingDelayCode = slot;
                return 2;
            }
            if (RecompileChain(rsp, (int)(rsp.State->PC >> 2)) == IntPtr.Zero)
            {
                rsp.RecordFault(((uint)LastCompileFailure & 1023) << 2, -2);
                return 0;
            }
            return 1;
        }

        private static X64Emitter EmitRunX86Chain(RSP rsp, nint context, out int chainLinkOffset, out int normalChainLinkOffset)
        {
            X64Emitter x = _chainEmitter ??= new X64Emitter();
            x.Reset();
            List<int> loopJumps = new();
            List<int> finishJumps = new();
            List<int> returnJumps = new();
            List<int> recompileJumps = new();

            x.Push(X64Reg.RBX); x.RecordUnwindPush(X64Reg.RBX);
            x.Push(X64Reg.RBP); x.RecordUnwindPush(X64Reg.RBP);
            x.Push(X64Reg.RSI); x.RecordUnwindPush(X64Reg.RSI);
            x.Push(X64Reg.RDI); x.RecordUnwindPush(X64Reg.RDI);
            x.Push(X64Reg.R12); x.RecordUnwindPush(X64Reg.R12);
            x.Push(X64Reg.R13); x.RecordUnwindPush(X64Reg.R13);
            x.Push(X64Reg.R14); x.RecordUnwindPush(X64Reg.R14);
            x.Push(X64Reg.R15); x.RecordUnwindPush(X64Reg.R15);
            x.SubRspImm32(ChainFrameBytes); x.RecordUnwindStackAllocation(ChainFrameBytes);
            // Block-local read-only vector residency uses the nonvolatile XMM6-XMM9.
            // Preserve the host caller's values over this entire native chain.
            for (byte reg = 6; reg < 10; reg++)
            {
                int saveOffset = ChainVectorSaveRsp + (reg - 6) * 16;
                x.MovdquStore(X64Reg.RSP, saveOffset, reg);
                x.RecordUnwindSaveXmm(reg, saveOffset);
            }

            x.MovReg64Imm64(X64Reg.RSI, context);
            x.MovReg64Imm64(X64Reg.RBX, (long)rsp.State);
            x.MovReg64Imm64(X64Reg.R14, (long)rsp.State);
            x.MovReg64Imm64(X64Reg.R12, (long)RAM.SPDMEMPtr);
            x.MovReg64Imm64(X64Reg.R13, (long)JITx86_VR4300.DmemHasCode);
            // RBP is preserved by native calls and unused by RSP instruction emitters.
            // Keep the packed vector-constant table resident for the entire native chain.
            x.MovReg64Imm64(X64Reg.RBP, (long)VectorConstants);
            x.Xor32RegReg(X64Reg.R15, X64Reg.R15);
            x.MovMem64(X64Reg.RSP, ChainCycleLimitRsp, X64Reg.RCX);
            x.MovMem8Imm8(X64Reg.R14, StateStop, 0);

            // ---- loop: the interpreter's `while (executed < budget && (Status & 1) == 0)` ----
            int loop = x.Position;
            x.Cmp64(X64Reg.R15, X64Reg.RSP, ChainCycleLimitRsp);
            finishJumps.Add(x.JgeRel32Placeholder());
            x.TestMem32Imm(X64Reg.R14, StateStatus, 1);
            finishJumps.Add(x.JnzRel32Placeholder());
            x.CmpMem8Imm8(X64Reg.R14, StateStop, 0);
            finishJumps.Add(x.JnzRel32Placeholder());
            x.Mov32(X64Reg.RAX, X64Reg.R14, StatePC);
            x.Shr32Imm(X64Reg.RAX, 2);
            x.And32Imm(X64Reg.RAX, 1023);
            x.Shl64Imm(X64Reg.RAX, 6);
            x.Mov64(X64Reg.RDI, X64Reg.RSI, CtxCache);
            x.Add64RegReg(X64Reg.RDI, X64Reg.RAX);
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.RDI, ICacheCacheValidOffset);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            recompileJumps.Add(x.JzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.RDI, ICacheDelegateOffset);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            recompileJumps.Add(x.JzRel32Placeholder());
            x.CmpMem8Imm8(X64Reg.R14, StateIsBranching, 0);
            recompileJumps.Add(x.JnzRel32Placeholder());
            x.JmpReg(X64Reg.RAX);

            // ---- generic link: EAX = 0, or a failure (< 0) ----
            chainLinkOffset = x.Position;
            x.Cmp32Imm(X64Reg.RAX, 0);
            returnJumps.Add(x.JlRel32Placeholder());
            loopJumps.Add(x.JmpRel32Placeholder());

            // ---- normal / static-branch link: R10 = the successor's entry, R11 = its index ----
            normalChainLinkOffset = x.Position;
            x.MovReg32Reg32(X64Reg.RAX, X64Reg.R11);
            x.Shl32Imm(X64Reg.RAX, 2);
            x.MovMem32(X64Reg.R14, StatePC, X64Reg.RAX);
            x.Cmp64(X64Reg.R15, X64Reg.RSP, ChainCycleLimitRsp);
            finishJumps.Add(x.JgeRel32Placeholder());
            x.TestMem32Imm(X64Reg.R14, StateStatus, 1);
            finishJumps.Add(x.JnzRel32Placeholder());
            x.CmpMem8Imm8(X64Reg.R14, StateStop, 0);
            finishJumps.Add(x.JnzRel32Placeholder());
            x.Movzx32FromMem8(X64Reg.RAX, X64Reg.R10, ICacheCacheValidOffset);
            x.Test32RegReg(X64Reg.RAX, X64Reg.RAX);
            loopJumps.Add(x.JzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.R10, ICacheDelegateOffset);
            x.Test64RegReg(X64Reg.RAX, X64Reg.RAX);
            loopJumps.Add(x.JzRel32Placeholder());
            x.MovReg64Reg64(X64Reg.RDI, X64Reg.R10);
            x.JmpReg(X64Reg.RAX);

            // ---- recompile ----
            int recompile = x.Position;
            foreach (int pj in recompileJumps) x.PatchRel32(pj, recompile);
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxRecompile);
            x.CallReg(X64Reg.RAX);
            x.Cmp32Imm(X64Reg.RAX, 0);
            int ok = x.JgRel32Placeholder();
            x.MovEaxImm32(-2);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(ok, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 3);
            int notBreakpoint = x.JnzRel32Placeholder();
            x.MovEaxImm32(RSP.BreakPointOperation);
            returnJumps.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notBreakpoint, x.Position);
            x.Cmp32Imm(X64Reg.RAX, 2);
            loopJumps.Add(x.JnzRel32Placeholder());
            x.Mov64(X64Reg.RAX, X64Reg.RSI, CtxPendingDelay);
            x.JmpReg(X64Reg.RAX);

            // ---- return: the instructions run, or a failure ----
            int finish = x.Position;
            foreach (int pj in finishJumps) x.PatchRel32(pj, finish);
            x.MovReg64Reg64(X64Reg.RAX, X64Reg.R15);
            int common = x.JmpRel32Placeholder();
            int fail = x.Position;
            foreach (int pj in returnJumps) x.PatchRel32(pj, fail);
            x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
            x.PatchRel32(common, x.Position);
            for (byte reg = 6; reg < 10; reg++)
                x.MovdquLoad(reg, X64Reg.RSP, ChainVectorSaveRsp + (reg - 6) * 16);
            x.AddRspImm32(ChainFrameBytes);
            x.Pop(X64Reg.R15); x.Pop(X64Reg.R14); x.Pop(X64Reg.R13); x.Pop(X64Reg.R12);
            x.Pop(X64Reg.RDI); x.Pop(X64Reg.RSI); x.Pop(X64Reg.RBP); x.Pop(X64Reg.RBX);
            x.Ret();

            foreach (int pj in loopJumps) x.PatchRel32(pj, loop);
            return x;
        }
    }
}
