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
            // The primitive batch pool by index (InitializeVkPrimitiveBatchPool): free-running
            // rent/return counters, the free stack (top index, -1 empty, and each free batch's
            // next in BatchFreeRing), every batch's items, and the pending batch's index.
            public int BatchRent;                  // the renting (GS front) thread only
            public int BatchReturn;                // the returning (GS worker) thread only
            public int BatchIndex;                 // vkPendBatch.Index
            public int BatchFreeTop;
            // The worker writes all of the above for every primitive or batch, and the emulation
            // thread tests what follows for every packet: a cache line apart.
            public fixed byte WorkerLine[16];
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
            public int* BatchFreeRing;
            public VkPendingPrim** BatchItems;
        }

        // Process-lifetime: the GIF's emitted publish may hold it, so it is never freed.
        internal readonly GsFrontState* front = AllocFrontState();
        private static GsFrontState* AllocFrontState()
        {
            GsFrontState* f = (GsFrontState*)NativeMemory.AlignedAlloc((nuint)((sizeof(GsFrontState) + 63) & ~63), 64);
            *f = default;
            return f;
        }

        // The rest of what the emitted draw-state apply reads and writes (offsets by pointer
        // arithmetic: it holds bools). Every field is the one copy behind the PS2Vulkan field
        // of the old name.
        internal struct FrontExtraState
        {
            public bool ScaleModeDirty;            // vkScaleModeDirty
            public bool PictureGeometryDirty;      // vkPictureGeometryDirty
            public bool HasLastTexturedCfg;        // vkHasLastTexturedCfg
            public bool Reserved;
            public int SameScaleRebuildRequested;  // vkSameScaleRebuildRequested
            public int QueuedRenderLines;          // vkQueuedRenderLines
            public float QueuedRenderScale;        // vkQueuedRenderScale
            public Vulkan.VkDrawConfig LastTexturedCfg;  // vkLastTexturedCfg
            public Vulkan.VkDrawConfig Scratch;          // the config the emitted apply builds
        }
        internal readonly FrontExtraState* frontExtra = (FrontExtraState*)NativeMemory.AllocZeroed((nuint)sizeof(FrontExtraState));
        internal static readonly int ExtraScaleDirtyOff, ExtraPictureDirtyOff, ExtraHasLastOff, ExtraSameScaleOff,
            ExtraQueuedLinesOff, ExtraQueuedScaleOff, ExtraLastCfgOff, ExtraScratchOff;
        static PS2Vulkan()
        {
            FrontExtraState e = default;
            byte* b = (byte*)&e;
            ExtraScaleDirtyOff = (int)((byte*)&e.ScaleModeDirty - b);
            ExtraPictureDirtyOff = (int)((byte*)&e.PictureGeometryDirty - b);
            ExtraHasLastOff = (int)((byte*)&e.HasLastTexturedCfg - b);
            ExtraSameScaleOff = (int)((byte*)&e.SameScaleRebuildRequested - b);
            ExtraQueuedLinesOff = (int)((byte*)&e.QueuedRenderLines - b);
            ExtraQueuedScaleOff = (int)((byte*)&e.QueuedRenderScale - b);
            ExtraLastCfgOff = (int)((byte*)&e.LastTexturedCfg - b);
            ExtraScratchOff = (int)((byte*)&e.Scratch - b);
        }

        // First thing the constructor does: the slots behind fields that had initializers,
        // the fixed addresses the run setup copies, the run block and the kernels.
        private void InitializeFrontState()
        {
            // The initial values of the fields frontExtra holds.
            frontExtra->ScaleModeDirty = true;
            frontExtra->PictureGeometryDirty = true;
            frontExtra->QueuedRenderLines = -1;
            frontExtra->QueuedRenderScale = -1f;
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
