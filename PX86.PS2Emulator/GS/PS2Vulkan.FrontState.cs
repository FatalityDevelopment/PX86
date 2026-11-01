using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.GS
{
    // The GS state the front-end run setup reads (LoadPackedRunContext/LoadPackedRunBatch,
    // the direct-Vulkan gate of the GIF entry points, MarkFrameDirty), held in native
    // memory so the emitted GIF PATH1 publish enters the kernels with the same values.
    // Every slot is the one copy: the PS2Vulkan field of the same name addresses it.
    internal unsafe partial class PS2Vulkan
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct GsFrontState
        {
            public GsPackedRun* Run;               // packedRun
            public VkPendingPrim* PendItems;       // vkPendBatch.Items (pinned)
            public int PendCount;                  // vkPendCount
            public int PendCapacity;               // vkPendBatch.Items.Length
            public uint LastPopulatedFrameBase;    // lastPopulatedFrameBase
            public int FrameDirty;                 // frameDirty
            public int NoRender;                   // noRender
            public int VkEnabled;                  // renderMode == GsRenderMode.Vulkan
            public int HasRenderer;                // vkRenderer != null
            public int VkDisposed;                 // vkDisposed
            public int HasPendingRestore;          // vkPendingRestoreState != null
            public int VkFrameActive;              // vkFrameActive
            public int RasterizeCurrentFrame;      // rasterizeCurrentFrame
            public int DebugGraphicsLightMode;     // debugGraphicsLightMode
            public int DebugSkipPrimitiveRasterization; // debugSkipPrimitiveRasterization
            public int DebugRenderCurrentFrame;    // debugRenderCurrentFrame
            public int GsFinishPending;            // gsFinishPending
            public int Reserved;
            public int* ImageActive;               // the current IMAGE queue's active flag
            public DrawCacheFlags* Flags;          // drawFlags
            public ulong* Epoch;                   // vkRenderer.RenderTargetEpochPtr
            public ulong* ClutElide;               // vkRenderer.ClutElideKeyPtr
            public GSState.FrameContext* Ctx;      // state.Context (pinned)
            public GSState.VertexRegisters* Vr;    // state.VertexRegs
            public PrimitiveStream* Ps;            // primitiveStreamPtr
            public void* PackedKernel;             // PackedKernel (emitted)
            public void* AdKernel;                 // AdKernel (emitted)
        }

        // Process-lifetime: the GIF's emitted publish may hold it, so it is never freed.
        internal readonly GsFrontState* front = (GsFrontState*)NativeMemory.AllocZeroed((nuint)sizeof(GsFrontState));

        // First thing the constructor does: the slots behind fields that had initializers,
        // the fixed addresses the run setup copies, the run block and the kernels.
        private void InitializeFrontState()
        {
            front->RasterizeCurrentFrame = 1;
            front->DebugRenderCurrentFrame = 1;
            front->LastPopulatedFrameBase = uint.MaxValue;
            front->ImageActive = vkImageTransferQueueRef != null ? vkImageTransferQueueRef.ActiveSlot : null;
            front->Flags = drawFlags;
            front->Ctx = (GSState.FrameContext*)System.Runtime.CompilerServices.Unsafe.AsPointer(
                ref MemoryMarshal.GetArrayDataReference(state.Context));
            front->Vr = state.VertexRegs;
            front->Ps = primitiveStreamPtr;
            packedRun = (GsPackedRun*)NativeMemory.AllocZeroed((nuint)sizeof(GsPackedRun));
            front->Run = packedRun;
            EnsurePackedKernel();
            front->PackedKernel = PackedKernel;
            front->AdKernel = AdKernel;
        }

        // The GIF's emitted PATH1 publish reaches the GS through this block; it is handed
        // over whichever of the two is built second, and withdrawn when the GS goes.
        private void BindFrontToGif(bool bind)
        {
            PX86.PS2Emulator.HWController.Gif gif = PX86.PS2Emulator.HWController.Gif.instance;
            if (gif == null)
                return;
            if (bind)
                gif.runState->GsFront = (ulong)front;
            else if (gif.runState->GsFront == (ulong)front)
                gif.runState->GsFront = 0;
        }
    }
}
