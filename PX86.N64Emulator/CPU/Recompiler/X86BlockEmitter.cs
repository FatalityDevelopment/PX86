using ICacheEntry = global::PX86.VR4300.ICacheEntry;
namespace PX86.N64Emulator
{
    public static unsafe partial class JITx86_VR4300
    {
        public static class X86BlockEmitter
        {
            private const int BaseFrameBytes = 40;
            // The IOP chain frame's resolved-map slots, kept at the same place. The VR4300
            // map is a flat 4 KiB page table indexed in one step, so no slot is seeded.
            private const int ResolvedMapEntryBase = BaseFrameBytes;
            private const int ResolvedMapEntryStride = 8;
            internal const int ResolvedFrameBytes = ResolvedMapEntryBase + (32 * ResolvedMapEntryStride); // 296

            // One tick per completed instruction: R15 = COUNT * 2 + CountPhase.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitRetireCount(X64Emitter x, X64RegPlan p)
            {
                x.Add64Imm(p.Count, 1);
            }

            // Before every instruction: the interpreter tests for an enabled pending
            // interrupt at every instruction boundary, and COUNT reaching Compare raises
            // one. The tick that can do either is the Deadline, so the common path is one
            // compare. The cold path settles the tick at the block's end.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitInstructionCheck(X64Emitter x, X64RegPlan p, int index)
            {
                int check = x.Position;
                x.Cmp64(p.Count, p.IsBranchingBase, RunStateDeadline);
                int reached = x.JaeRel32Placeholder();
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = DeferredInstructionCheck, Entry = reached, Resume = check,
                    FaultIndex = index, DelaySlot = p.EmittingDelaySlot
                });
            }

            // A run of NOPs retires in one add. Its one check covers every boundary in the
            // run: an interrupt due inside it is taken at its exact NOP.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitNopRun(X64Emitter x, X64RegPlan p, int firstIndex, int count)
            {
                int check = x.Position;
                x.Lea64(X64Reg.RAX, p.Count, count - 1);
                x.Cmp64(X64Reg.RAX, p.IsBranchingBase, RunStateDeadline);
                int reached = x.JaeRel32Placeholder();
                x.AddDeferredMemoryPath(new X64Emitter.DeferredMemoryPath
                {
                    Kind = DeferredNopRunCheck, Entry = reached, Resume = check,
                    FaultIndex = firstIndex, Bits = count
                });
                x.Add64Imm(p.Count, count);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal static void EmitPublishGlobalIndex(X64Emitter x, X64RegPlan p, int value)
            {
                x.MovReg64Imm64(X64Reg.RAX, unchecked((long)(p.BaseIndex + (ulong)(long)value)));
                x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            private static void EmitKnownNormalChainExit(X64Emitter x, X64RegPlan p, int result, int endIndex, int targetIndex)
            {
                if ((uint)targetIndex < (uint)p.ICacheCount)
                {
                    if (p.NormalChainLinkPtr == 0)
                        throw new System.InvalidOperationException("VR4300 chain block compiled without normal ChainLink pointer.");

                    // R10 is the exact successor ICacheEntry*, R11 its virtual index. The
                    // dedicated normal-link path publishes R11 and enters R10 directly when
                    // it is still the valid head of that address.
                    long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                    x.MovReg64Imm64(X64Reg.R10, entryPtr);
                    x.MovReg64Imm64(X64Reg.R11, unchecked((long)(p.BaseIndex + (ulong)(long)targetIndex)));
                    x.MovReg64Imm64(X64Reg.R9, p.NormalChainLinkPtr);
                    x.JmpReg(X64Reg.R9);
                    return;
                }

                // Outside this compile's window: the generic dispatcher translates it.
                EmitPublishGlobalIndex(x, p, targetIndex);
                x.MovEaxImm32(result);
                if (p.ChainLinkPtr == 0)
                    throw new System.InvalidOperationException("VR4300 chain block compiled without ChainLink pointer.");
                x.MovReg64Imm64(X64Reg.R9, p.ChainLinkPtr);
                x.JmpReg(X64Reg.R9);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNormalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                int epilogue = x.Position;
                x.PatchEpiloguePatches(epilogue);
                EmitKnownNormalChainExit(x, p, result, endIndex, endIndex + 1);
            }

            // After a TLB write or an EntryHi write: the mapping may have changed under
            // what follows, so the next fetch goes through the generic link, which
            // translates it under the new map -- never a static link into this window.
            // Code compiled for a page stays valid across remaps (every entry re-checks
            // the head's virtual PC), so a TLB change retires nothing.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitRemapExitBlock(X64Emitter x, X64RegPlan p, int targetIndex)
            {
                int epilogue = x.Position;
                x.PatchEpiloguePatches(epilogue);
                EmitPublishGlobalIndex(x, p, targetIndex);
                EmitReturnBlock(x, p, 0);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitTerminalBranchExitBlock(X64Emitter x, X64RegPlan p, int targetIndex)
            {
                int epilogue = x.Position;
                x.PatchEpiloguePatches(epilogue);

                if ((uint)targetIndex < (uint)p.ICacheCount)
                {
                    if (p.StaticBranchChainLinkPtr == 0)
                        throw new System.InvalidOperationException("VR4300 chain block compiled without static-branch ChainLink pointer.");

                    // Static branch targets are known by the emitter: carry the exact
                    // target entry/index directly to the dedicated branch linker.
                    long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                    x.MovReg64Imm64(X64Reg.R10, entryPtr);
                    x.MovReg64Imm64(X64Reg.R11, unchecked((long)(p.BaseIndex + (ulong)(long)targetIndex)));
                    x.MovReg64Imm64(X64Reg.R9, p.StaticBranchChainLinkPtr);
                    x.JmpReg(X64Reg.R9);
                    return;
                }

                // A target outside the window is resolved by the generic dispatcher.
                EmitPublishGlobalIndex(x, p, targetIndex);
                EmitReturnBlock(x, p, 0);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitVerticalBlockExitBlock(X64Emitter x, X64RegPlan p, int endIndex, int result)
            {
                // The retained up-branch body always returns to the statically known
                // branch head (endIndex + 1), through the static branch linker.
                int targetIndex = endIndex + 1;
                if ((uint)targetIndex < (uint)p.ICacheCount)
                {
                    if (p.StaticBranchChainLinkPtr == 0)
                        throw new System.InvalidOperationException("VR4300 chain block compiled without static-branch ChainLink pointer.");
                    long entryPtr = p.ICacheBasePtr + ((long)targetIndex * ICacheEntrySize);
                    x.MovReg64Imm64(X64Reg.R10, entryPtr);
                    x.MovReg64Imm64(X64Reg.R11, unchecked((long)(p.BaseIndex + (ulong)(long)targetIndex)));
                    x.MovReg64Imm64(X64Reg.R9, p.StaticBranchChainLinkPtr);
                    x.JmpReg(X64Reg.R9);
                    return;
                }

                EmitPublishGlobalIndex(x, p, targetIndex);
                EmitReturnBlock(x, p, result);
            }

            // JR/JALR resolved their target into BranchIndex before the delay slot; the
            // slot has completed, so that is the next instruction.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitRegisterJumpExitBlock(X64Emitter x, X64RegPlan p)
            {
                x.Mov64(X64Reg.RAX, p.IsBranchingBase, RunStateBranchIndex);
                x.MovMem64(p.IsBranchingBase, RunStateGlobalIndex, X64Reg.RAX);
                EmitReturnBlock(x, p, 0);
            }

            // An exception at faultIndex: the dispatcher's native exception entry vectors
            // it (CPU.ProcessException). A fault in a delay slot reports the branch.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitExceptionExitBlock(X64Emitter x, X64RegPlan p, int faultIndex, int result)
            {
                if (p.EmittingDelaySlot)
                    x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
                EmitPublishGlobalIndex(x, p, faultIndex);
                EmitReturnBlock(x, p, result);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitExceptionEaxExitBlock(X64Emitter x, X64RegPlan p, int faultIndex)
            {
                if (p.EmittingDelaySlot)
                    x.MovMem8Imm8(p.IsBranchingBase, RunStateBranchPending, 1);
                x.MovReg32Reg32(X64Reg.R8, X64Reg.RAX);
                EmitPublishGlobalIndex(x, p, faultIndex);
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.R8);
                EmitReturnEaxBlock(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitReturnBlock(X64Emitter x, X64RegPlan p, int result)
            {
                x.MovEaxImm32(result);
                EmitReturnEaxBlock(x, p);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitReturnEaxBlock(X64Emitter x, X64RegPlan p)
            {
                if (p.ChainLinkPtr == 0)
                    throw new System.InvalidOperationException("VR4300 chain block compiled without ChainLink pointer.");
                x.MovReg64Imm64(X64Reg.R9, p.ChainLinkPtr);
                x.JmpReg(X64Reg.R9);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNativeInvalidationCall(X64Emitter x)
            {
                int patch = x.CallRel32Placeholder();
                x.NativeInvalidationCallPatches.Add(patch);
            }

            // A store over decoded code. RCX = the word's region index (the code-valid
            // map's). Clears the word and every block head that owns it, exactly as
            // InvalidateOverlappingBlocksForWrite does for one word.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            public static void EmitNativeInvalidationFooter(X64Emitter x, X64RegPlan p)
            {
                if (x.NativeInvalidationCallPatches.Count == 0)
                    return;

                int footer = x.Position;
                for (int i = 0; i < x.NativeInvalidationCallPatches.Count; i++)
                    x.PatchRel32(x.NativeInvalidationCallPatches[i], footer);
                x.NativeInvalidationCallPatches.Clear();

                x.Push(X64Reg.RCX);

                long cacheBase = (long)_cpu.CodeICache;
                x.MovReg64Imm64(X64Reg.R10, (long)CodeValid);
                x.MovMem8Imm8BaseIndex(X64Reg.R10, X64Reg.RCX, 0);

                x.MovReg64Imm64(X64Reg.R10, cacheBase);
                x.MovReg32Reg32(X64Reg.RAX, X64Reg.RCX);
                x.Shl64Imm(X64Reg.RAX, 6);
                x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

                x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
                x.Mov32(X64Reg.RDX, X64Reg.RAX, ICacheOwnerCountOffset);
                x.MovMem32Imm32(X64Reg.RAX, ICacheOwnerCountOffset, 0);

                // ownerCount is authoritative. An empty owner list must not pay a
                // blockOwners pointer load/null test on the invalidation hot path.
                x.Cmp32Imm(X64Reg.RDX, 0);
                int doneNoCount = x.JleRel32Placeholder();
                x.Mov64(X64Reg.R11, X64Reg.RAX, ICacheBlockOwnersOffset);

                int loop = x.Position;
                x.Mov32(X64Reg.RAX, X64Reg.R11, 0);
                x.Movsxd32To64(X64Reg.RAX, X64Reg.RAX);
                x.Shl64Imm(X64Reg.RAX, 6);
                x.Add64RegReg(X64Reg.RAX, X64Reg.R10);

                x.Movzx32FromMem8(X64Reg.RCX, X64Reg.RAX, ICacheIsBlockHeadOffset);
                x.Cmp32Imm(X64Reg.RCX, 0);
                int nextOwner = x.JzRel32Placeholder();
                x.MovMem8Imm8(X64Reg.RAX, ICacheCacheValidOffset, 0);
                // Keep the code-valid map consistent with cacheValid. Without this,
                // later writes to an invalidated owner reenter this footer.
                x.Mov32(X64Reg.RCX, X64Reg.R11, 0);
                x.Cmp32Imm(X64Reg.RCX, CPU.CodeICacheEntries);
                int ownerOutside = x.JaeRel32Placeholder();
                x.MovReg64Imm64(X64Reg.RAX, (long)CodeValid);
                x.MovMem8Imm8BaseIndex(X64Reg.RAX, X64Reg.RCX, 0);
                x.PatchRel32(ownerOutside, x.Position);
                x.PatchRel32(nextOwner, x.Position);

                x.Add64Imm(X64Reg.R11, 4);
                x.Sub32Imm(X64Reg.RDX, 1);
                int back = x.JnzRel32Placeholder();
                x.PatchRel32(back, loop);

                x.PatchRel32(doneNoCount, x.Position);
                x.Pop(X64Reg.RCX);
                x.Ret();
            }
        }
    }
}
