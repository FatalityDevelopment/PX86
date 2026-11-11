using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS
{
    // The managed side of the front end (PS2Vulkan.PackedFront.cs): it enters the kernel
    // with the payload, the GS state and the pending batch, does what each exit asks, and
    // re-enters at the same qword.
    internal unsafe partial class PS2Vulkan
    {
        private GsPackedRun* packedRun;

        // The PACKED payload through the kernel. The caller has established the direct
        // Vulkan path (no trace, rasterizing, Vulkan up).
        private void WritePackedFront(ulong* words, int payloadIndex, int qwordCount, byte* regs, int regCount, int startRegIndex)
        {
            Diagnostics.Emu.FrontPackedCalls++; // DIAG
            Diagnostics.Emu.FrontPackedQwords += qwordCount; // DIAG
            RunFront(0, words + payloadIndex, qwordCount, regs, regCount, startRegIndex);
        }

        // An A+D run (no SIGNAL/FINISH/LABEL in it) through the kernel.
        private void WriteAdFront(ulong* words, int payloadIndex, int qwordCount)
        {
            RunFront(1, words + payloadIndex, qwordCount, null, 0, 0);
        }

        // A REGLIST run from the GIF as (value, register) pairs: each written exactly as
        // WriteGifRegister writes it (descriptors 0x0-0xD are the GS registers of the same
        // number, 0xE writes nothing; REGLIST carries no SIGNAL/FINISH/LABEL), so the run
        // goes through the A+D front end in one call.
        public void WriteGifReglistPairs(ulong* pairs, int count)
        {
            if (noRender || count <= 0)
                return;
            if (!vkEnabled || vkRenderer == null || SkipPrimitiveRasterization)
            {
                for (int i = 0; i < count; i++)
                    WriteGifRegister((uint)pairs[i * 2 + 1], pairs[i * 2]);
                return;
            }
            Diagnostics.Emu.FrontRegisterWrites += count; // DIAG
            RunFront(1, pairs, count, null, 0, 0);
        }

        private void RunFront(int mode, ulong* words, int qwordCount, byte* regList, int regCount, int startRegIndex)
        {
            GsPackedRun* run = packedRun;
            if (run == null)
            {
                packedRun = run = (GsPackedRun*)NativeMemory.AllocZeroed((nuint)sizeof(GsPackedRun));
                EnsurePackedKernel();
            }

            run->Mode = mode;
            run->Words = words;
            run->Regs = regList;
            run->Vr = state.VertexRegs;
            run->Ps = primitiveStreamPtr;
            run->Flags = drawFlags;
            run->Epoch = vkRenderer.RenderTargetEpochPtr;
            run->ClutElide = vkRenderer.ClutElideKeyPtr;
            run->Ctx = (GSState.FrameContext*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(state.Context));
            run->Q = 0;
            run->End = qwordCount;
            run->RegIndex = startRegIndex;
            run->RegCount = regCount;
            run->Prepared = 0;
            run->PrepareFailedQ = -1;
            run->Drew = 0;
            LoadPackedRunContext(run);
            LoadPackedRunBatch(run);

            var kernel = mode == 0 ? PackedKernel : AdKernel;
            while (true)
            {
                int exit = kernel != null ? kernel(run) : RunPackedManaged(run);
                vkPendCount = run->PendCount;
                if (exit == PackedExitDone)
                    break;
                ServiceFrontExit(run, mode, exit);
            }

            if (run->Drew != 0)
            {
                // PACKED marks the frame the run ends in; A+D recorded each primitive's
                // frame base as it drew (PackedExitMark) and only needs the dirty bit.
                if (mode == 0)
                    MarkFrameDirty();
                else
                    frameDirty = true;
            }
        }

        // What a kernel exit asks for, then the context and batch reloaded for the
        // re-entry at the same qword. The emitted GIF PATH1 publish (GIFx86Path1) runs the
        // kernels itself and calls this through NativeFrontExit.
        private void ServiceFrontExit(GsPackedRun* run, int mode, int exit)
        {
            if (exit == PackedExitPrepare)
            {
                Diagnostics.Emu.FrontExitPrepare++; // DIAG
                bool prepared = false;
                if (PreparePackedVulkanBatch(ref prepared, false))
                    run->Prepared = 1;
                else
                    run->PrepareFailedQ = run->Q;
            }
            else if (exit == PackedExitBatchFull)
            {
                Diagnostics.Emu.FrontExitFull++; // DIAG
                VkFlushPendingPrims();
            }
            else if (exit == PackedExitMark)
            {
                // An A+D primitive marks its frame when it is drawn, as AcceptVertex
                // does: the context or FRAME may change before the run ends.
                Diagnostics.Emu.FrontExitMark++; // DIAG
                MarkFrameDirty();
            }
            else if (mode == 1)
            {
                // An A+D register that changes something, or an A+D vertex.
                Diagnostics.Emu.FrontExitRegister++; // DIAG
                ulong value = run->Words[run->Q * 2];
                uint adReg = (uint)(run->Words[run->Q * 2 + 1] & 0x7FUL);
                Diagnostics.FrontExitByRegister[adReg]++; // DIAG
                WriteGifAdRegisterNoTrace(adReg, value);
                run->Q++;
            }
            else
            {
                // The register the kernel does not own, as the per-register loop
                // writes it: PRIM and the draw-environment registers end the
                // prepared run.
                Diagnostics.Emu.FrontExitRegister++; // DIAG
                uint r = run->Regs[run->RegIndex];
                Diagnostics.FrontExitByRegister[0x80 | (r & 0x7Fu)]++; // DIAG
                ulong lo = run->Words[run->Q * 2];
                bool prepared = run->Prepared != 0;
                if (prepared && PackedRegisterChangesDrawEnvironment(r))
                    prepared = false;
                if (r == GIF_PRIM)
                {
                    WriteGifRegister(GIF_PRIM, lo & 0x7FFUL);
                    prepared = false;
                }
                else
                {
                    WriteGifRegister(r, lo);
                    if (PackedRegisterChangesDrawEnvironment(r))
                        prepared = false;
                }
                run->Prepared = prepared ? 1 : 0;
                run->Q++;
                run->RegIndex = run->RegIndex + 1 == run->RegCount ? 0 : run->RegIndex + 1;
            }
            // Any of these can change the context, the frame, an IMAGE transfer, or
            // hand out a new batch.
            LoadPackedRunContext(run);
            LoadPackedRunBatch(run);
        }

        // The emitted GIF PATH1 publish's way back in: a kernel exit it does not service
        // itself, and a PACKED run's frame marking when the frame base moved.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeFrontExit(int mode, int exit)
        {
            PS2Vulkan gs = instance;
            gs.ServiceFrontExit(gs.packedRun, mode, exit);
        }

        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        internal static void NativeMarkFrameDirty() => instance.MarkFrameDirty();

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void LoadPackedRunContext(GsPackedRun* run)
        {
            int ctx = state.CurrentContext;
            ref GSState.FrameContext c = ref state.Context[ctx];
            run->CtxCur = run->Ctx + ctx;
            run->LastBase = lastPopulatedFrameBase;
            run->Ofx = c.OFX;
            run->Ofy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(c.OFY & ~0xFu) : (int)c.OFY;
            run->PrimType = state.CurrentPrimType;
            run->UseUV = state.UseUV ? 1 : 0;
            // What VulkanBeginIfNeeded and the IMAGE check of PreparePackedVulkanBatch see.
            run->FrameReady = vkEnabled && !vkDisposed && vkRenderer != null && vkPendingRestoreState == null && vkFrameActive ? 1 : 0;
            run->ImagePending = vkImageTransferQueue.HasUnpublishedData ? 1 : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void LoadPackedRunBatch(GsPackedRun* run)
        {
            VkPendingPrim[] items = vkPendBatch.Items;
            run->Items = (VkPendingPrim*)Unsafe.AsPointer(ref MemoryMarshal.GetArrayDataReference(items));
            run->PendCount = vkPendCount;
            run->PendCapacity = items.Length;
        }
    }
}
