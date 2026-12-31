using System;
using PX86.GCEmulator.Memory;

using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GCEmulator.GX
{
    // GX and VI advance after the processors return to the console loop.
    public sealed unsafe partial class GCVulkan : IDisposable
    {
        private const int FrameCount = 2;
        private const int NativeWidth = 720;
        private const int NativeHeight = 576;
        private readonly object renderSync = new();
        private bool frameQueued;
        private bool stopped = true;
        
        public int renderError;
        
        public string ErrorContext = string.Empty;

        private readonly GraphicsSystem graphics;
        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        private VkSwapchainKHR swapchain;
        private VkImage[] images = Array.Empty<VkImage>();
        private VkSemaphore[] presentSemaphores = Array.Empty<VkSemaphore>();
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FrameCount];
        private readonly VkCommandBuffer[] commands = new VkCommandBuffer[FrameCount];
        private VkFence acquireFence;
        private bool acquirePending;
        private uint acquiredImage;
        private VkSemaphore timeline;
        private ulong submittedFrames;
        public ulong PresentedFrames => submittedFrames;
        private int width;
        private int height;
        private volatile bool dirty;
        // The window has no surface to present to. Frames go undrawn until it is resized.
        private bool minimized;
        private bool assembledInterlaced;
        public GCVulkan(GraphicsSystem graphics)
        {
            this.graphics = graphics;
            HWController.VI.FrameReady = QueueFrame;
        }
        public void Reset()
        {
            lock (renderSync)
            {
                if (device != VkDevice.Null)
                {
                    FlushDraws(false);
                    WaitAllDraws();
                    ReleaseTextures();
                }
                // A new game/loaded state owns a different RAM snapshot.
                Array.Clear(vertexPageValid);
                Array.Clear(vertexArrayUsed);
                Array.Clear(vertexMapUsed);
                Array.Clear(vertexRangeChecked);
                Array.Clear(vertexLayoutRangeValid);
                drawGraphicsStateValid = drawIndexBufferBound = drawStateValid = false;
                drawLastDescriptor = VkDescriptorSet.Null;
                indirectUsed = indirectFirst = indirectCount = 0;
                boundAdvance = ulong.MaxValue;
                gpuEfbDirty = false;
                InvalidateCopyResults();
                EfbChanged = true;
                EfbReadRequired = false;
                HWController.PE.EfbReadPending = false;
                HWController.PE.EfbReadReady = false;
                DrawCount = 0;
                pendingEfbWrites.Clear();
                pendingPixelIndex.Clear();
                stopped = false;
                pendingWidth = pendingHeight = 0;
                Array.Fill(pendingWords, 0x10801080u);
                assembledInterlaced = false;
                frameQueued = false;
            }
        }
        public void Stop()
        {
            lock (renderSync)
            {
                stopped = true;

                frameQueued = false;

                if (device != VkDevice.Null && swapchain != VkSwapchainKHR.Null)
                {
                    api.vkDeviceWaitIdle();
                    DestroySwapchain();
                }
            }
        }

        // Only the active console may own the shared game-window swapchain.
        // Compute resources are initialized in Init(), but presentation is acquired at Start().
        public int Activate()
        {
            lock (renderSync)
            {
                if (device == VkDevice.Null)
                {
                    ErrorContext = "GameCube Vulkan device has not been initialized.";
                    return -2;
                }

                bool newPresentation = swapchain == VkSwapchainKHR.Null;
                if (newPresentation)
                {
                    int result = CreateSwapchain();
                    if (result < 0)
                        return result;
                }

                stopped = false;
                if (newPresentation)
                {
                    // Reset() clears previous-game output. A pause/resume or a
                    // loaded save state must retain its last completed VI image.
                    // The present is host-only and does not advance guest VI.
                    frameQueued = false;
                    int present = Present();
                    if (present < 0) return present;
                    if (present > 0) frameQueued = true;
                }
                if (minimized) dirty = true;
                return 0;
            }
        }
        public int Init()
        {
            if (graphics == null)
            {
                ErrorContext = "GraphicsSystem or GameCube VI was not initialized.";
                return -2;
            }

            // One authoritative Vulkan owner. GX commands and VI presentation
            // are issued on the console's emulation thread, as on the N64.
            // No worker, scheduling wakeup, or deferred guest completion.
            try
            {
                renderError = InitializeVulkan();
            }
            catch (Exception failure)
            {
                ErrorContext = failure.Message;
                renderError = -2;
            }
            return renderError;
        }

        private int InitializeVulkan()
        {
            if (vkInitialize() != VkResult.Success)
            {
                ErrorContext = "Vulkan loader initialization failed.";
                return -2;
            }

            int result = CreateInstance();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan instance creation failed.";
                return result;
            }

            result = CreateDevice();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan device creation failed.";
                return result;
            }

            result = CreateFrames();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan frame synchronization initialization failed.";
                return result;
            }

            result = InitializeGPU();
            if (result < 0 && ErrorContext.Length == 0)
                ErrorContext = "Vulkan GPU pipeline initialization failed.";

            if (result == 0) result = InitializeDraw();
            if (result == 0) result = InitializeCopies();
            if (result == 0)
            {
                FinishPipelineCache();
                Memory.RAM.GpuCopyResolver = ResolvePendingCopy;
                Memory.RAM.GpuRangeResolver = ResolvePendingRange;
            }

            return result;
        }

        // XFB rows Present copies from a pending copy's slot (copyOutput offset,
        // scanout input offset), valid while that copy has not resolved.
        private ulong xfbSlotSequence;
        private int xfbSlotRowBytes;
        private readonly System.Collections.Generic.List<(ulong Source, ulong Target)> xfbSlotRegions = new();

        private void QueueFrame()
        {
            lock (renderSync)
            {
                if (stopped) return;
                uint vertical = RAM.HW_REGS[HWController.VI.VERTICAL];
                bool interlaced = (vertical & 4) == 0;
                uint top = RAM.HW_REGS[HWController.VI.XFB_TOP];
                // XFB base of one field. POFF and XOF (the horizontal pixel
                // offset, bits 24-27) belong to the top XFB register and apply
                // to both fields; the bottom register holds only its base.
                uint FieldAddress(bool topField)
                {
                    uint selected = topField ? top : RAM.HW_REGS[HWController.VI.XFB_BOTTOM];
                    uint address = selected & 0x00FFFFFF;
                    if ((top & 0x10000000) != 0) address <<= 5;
                    return address + ((top >> 24) & 15) * 2;
                }
                int stride = (int)((RAM.HW_REGS[HWController.VI.PICTURE] >> 16) & 255) * 32;
                int scanWidth = (int)((RAM.HW_REGS[HWController.VI.WIDTH] >> 16) & 1023);
                if (scanWidth == 0) scanWidth = (int)((RAM.HW_REGS[HWController.VI.PICTURE] >> 24) & 127) * 16;
                int scanHeight = (int)((vertical >> 20) & 1023);
                int imageWidth = Math.Min(scanWidth, NativeWidth) & ~1;
                int fieldHeight = Math.Min(scanHeight, interlaced ? NativeHeight / 2 : NativeHeight);
                int imageHeight = interlaced ? fieldHeight * 2 : fieldHeight;
                bool FieldFits(uint address) =>
                    (ulong)address + (ulong)(fieldHeight - 1) * (uint)stride + (uint)imageWidth * 2 + (uint)(address & 2) <= RAM.SIZE_MAIN_RAM;
                // An interlaced picture is assembled from BOTH fields as they are
                // in RAM now, not from this field plus the previous field's rows:
                // weaving fields from different moments draws alternating
                // light/dark lines on any motion or fade. (Games normally render
                // one full frame whose lines the two VI fields scan in turn.)
                uint topAddress = FieldAddress(true);
                uint bottomAddress = interlaced ? FieldAddress(false) : topAddress;
                if ((vertical & 1) == 0 || stride == 0 || imageWidth == 0 || imageHeight == 0 ||
                    !FieldFits(topAddress) || !FieldFits(bottomAddress))
                {
                    pendingWidth = pendingHeight = 0;
                    presentRegions.Clear();
                    frameQueued = true;
                    return;
                }
                if (pendingWidth != imageWidth || pendingHeight != imageHeight || assembledInterlaced != interlaced)
                {
                    // Y=16 U=128 V=128 represents black.
                    Array.Fill(pendingWords, 0x10801080u);
                    assembledInterlaced = interlaced;
                }
                pendingWidth = imageWidth;
                pendingHeight = imageHeight;
                displayHeight = imageHeight;
                if (Enhanced) SelectPresentRegions(topAddress, bottomAddress, interlaced, stride, imageWidth, fieldHeight);
                // Rows a pending EFB copy will write (the usual case: the copy
                // just made) are filled from its readback slot when it resolves,
                // and Present uploads them from that slot on the GPU meanwhile.
                CancelPendingFills(pendingWords);
                xfbSlotSequence = 0;
                xfbSlotRegions.Clear();
                int fieldCount = interlaced ? 2 : 1;
                int rowWords = imageWidth / 2;
                uint fieldBytes = (uint)((fieldHeight - 1) * stride + imageWidth * 2 + 4);
                // VI scans the field(s) out of main RAM.
                if (Debugger.MemoryWatches.Active)
                {
                    Debugger.MemoryWatches.Device(topAddress, fieldBytes, false);
                    if (interlaced) Debugger.MemoryWatches.Device(bottomAddress, fieldBytes, false);
                }
                if (RAM.GpuPendingCopies != 0)
                {
                    Span<int> spans = stackalloc int[2] { (int)topAddress, (int)bottomAddress };
                    Span<int> spanBytes = stackalloc int[2] { (fieldHeight - 1) * stride + rowWords * 4, (fieldHeight - 1) * stride + rowWords * 4 };
                    int slotCopy = ((topAddress | bottomAddress | (uint)stride) & 3) == 0
                        ? CoveringPendingCopy(spans[..fieldCount], spanBytes[..fieldCount]) : -2;
                    if (slotCopy >= 0)
                    {
                        xfbSlotSequence = pendingCopies[slotCopy].Sequence;
                        xfbSlotRowBytes = rowWords * 4;
                        for (int field = 0; field < fieldCount; field++)
                        {
                            uint address = field == 0 ? topAddress : bottomAddress;
                            for (int row = 0; row < fieldHeight; row++)
                            {
                                uint source = address + (uint)(row * stride);
                                int outputRow = interlaced ? row * 2 + field : row;
                                int target = outputRow * NativeWidth / 2 * 4;
                                AddPendingFill(slotCopy, pendingWords, target, source, rowWords * 4);
                                xfbSlotRegions.Add((PendingCopySlotOffset(slotCopy, source), (ulong)target));
                            }
                        }
                        frameQueued = true;
                        return;
                    }
                    RAM.ResolveGpuWrites(topAddress, fieldBytes);
                    if (interlaced) RAM.ResolveGpuWrites(bottomAddress, fieldBytes);
                }
                uint* ram = RAM.MAIN_RAM;
                fixed (uint* output = pendingWords)
                {
                    for (int field = 0; field < (interlaced ? 2 : 1); field++)
                    {
                        uint address = field == 0 ? topAddress : bottomAddress;
                        for (int row = 0; row < fieldHeight; row++)
                        {
                            uint source = address + (uint)(row * stride);
                            int outputRow = interlaced ? row * 2 + field : row;
                            uint* destination = output + outputRow * NativeWidth / 2;
                            int words = imageWidth / 2;
                            if ((source & 3) == 0)
                            {
                                // The guest XFB stores already-packed YUYV words.
                                // Transfer the row; its color conversion runs in Vulkan.
                                Buffer.MemoryCopy(ram + (source >> 2), destination,
                                    words * sizeof(uint), words * sizeof(uint));
                            }
                            else
                            {
                                // A two-byte POFF requires adjacent word lanes.
                                uint* input = ram + (source >> 2);
                                for (int word = 0; word < words; word++)
                                    destination[word] = (input[word] << 16) | (input[word + 1] >> 16);
                            }
                        }
                    }
                }
                frameQueued = true;
            }
        }
        // Call immediately after SystemAdvance: GX copies have completed before
        // VI reads the XFB. A timeout/out-of-date swapchain retains the request
        // for retry on the next cycle slice without fabricating a guest field.
        private long presentRetry;
        public int PresentPending()
        {
            // The guest executes many CPU slices between VI fields. Keep the
            // normal path free of a managed lock and Vulkan calls.
            if (!frameQueued && !dirty) return 0;
            if (presentRetry != 0 && System.Diagnostics.Stopwatch.GetTimestamp() < presentRetry) return 0;
            lock (renderSync)
            {
                if (stopped || (!frameQueued && !dirty) || (minimized && !dirty) ||
                    (swapchain == VkSwapchainKHR.Null && !dirty))
                    return 0;

                int result = Present();
                if (result < 0)
                {
                    renderError = result;
                    return result;
                }
                frameQueued = result > 0;
                // Asking the driver costs more than a slice: once a millisecond is enough.
                presentRetry = frameQueued ? System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 1000 : 0;

                return 0;
            }
        }
    }
}
