using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.N64Emulator.HWController
{
    // Owns Vulkan resources, not the PX86 window. Calls run on the emulation
    // thread; Resize only records the window thread's notification.
    public sealed unsafe partial class RDPVulkan : IDisposable
    {
        private readonly GraphicsSystem graphics;
        private readonly VI vi;
        private readonly DPC dpc;
        private readonly MI mi;
        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        // Command slots: the GPU runs up to CommandSlots submissions behind the
        // emulation thread. A slot is reused (and its staging operations
        // rewritten) only after its fence signals.
        private const int CommandSlots = 16;
        private readonly VkCommandPool[] commandPools = new VkCommandPool[CommandSlots];
        private readonly VkCommandBuffer[] commandBuffers = new VkCommandBuffer[CommandSlots];
        private readonly VkFence[] fences = new VkFence[CommandSlots];
        // Only a slot with a submitted command buffer needs a reuse fence wait.
        private readonly bool[] submittedSlots = new bool[CommandSlots];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[CommandSlots];
        private int slot;
        // The fence of the newest submission; it also covers every earlier one.
        private VkFence lastFence;
        // The current slot's objects (SelectSlot).
        private VkCommandPool commandPool;
        private VkCommandBuffer command;
        private VkFence frameFence;
        private VkSemaphore acquireSemaphore;
        // Operations accumulate across DPC_END writes; past this many they go to
        // the GPU without waiting, so it works alongside the CPUs.
        // Fewer partial uploads and Vulkan submissions during long command lists.
        // Full-sync and buffer-full events still submit immediately.
        private const int SubmitThreshold = DPC.MaximumOperations - 512;
        private VkSwapchainKHR swapchain;
        private VkImage[] images = [];
        private VkSemaphore[] presentSemaphores = [];
        private int width, height;
        private int surfaceRevision;
        private int swapchainRevision = -1;
        private bool initialized, active, disposed;
        // Presentation size is independent of emulated video resolution.
        private int graphicsMode;
        // renderScale is the number of storage slots per native pixel;
        // renderFactor is the actual subpixel lattice spacing. Fractional
        // pixel-count scales keep their requested pixel dimensions.
        private int renderScale = 1;
        private int requestedRenderScale = 1;
        private float renderFactor = 1f;
        private float requestedRenderFactor = 1f;

        public void SetRenderSize(string? value)
        {
            float factor = 1f;
            if (!string.IsNullOrEmpty(value))
            {
                if (value.Contains("x Pixels", StringComparison.Ordinal) &&
                    int.TryParse(value.AsSpan(0, 1), out int pixels))
                    factor = MathF.Sqrt(pixels);
                else if (value.StartsWith("HD (", StringComparison.Ordinal))
                    factor = 720f / GetOutputResolution().Height;
                else if (value.StartsWith("FHD (", StringComparison.Ordinal))
                    factor = 1080f / GetOutputResolution().Height;
                else if (value.StartsWith("QHD (", StringComparison.Ordinal))
                    factor = 1440f / GetOutputResolution().Height;
                else if (value.StartsWith("UHD (", StringComparison.Ordinal))
                    factor = 2160f / GetOutputResolution().Height;
                else if (value[0] >= '2' && value[0] <= '8')
                    factor = value[0] - '0';
            }
            factor = Math.Clamp(factor, 1f, 9f);
            int slots = (int)MathF.Ceiling(factor);
            Volatile.Write(ref requestedRenderFactor, factor);
            Volatile.Write(ref requestedRenderScale, slots);
            if (!initialized)
            {
                renderFactor = factor;
                renderScale = slots;
            }
        }

        private int outputHalfScale;

        public void SetGraphicsMode(string? value)
        {
            int mode = value switch
            {
                "Bilinear" or "Smooth" => 1,
                "Sharp Bilinear" => 2,
                "Bicubic (Mitchell)" => 3,
                "Bicubic (Catmull-Rom)" => 4,
                "Lanczos 2" => 5,
                "Lanczos 3" => 6,
                "Edge-Aware" => 7,
                "Adaptive Sharpen" => 8,
                _ => 0
            };
            Volatile.Write(ref graphicsMode, mode);
        }

        public void SetOutputSize(string? value)
        {
            int halfScale = 0;
            if (!string.IsNullOrEmpty(value) && value != "Fit to Window")
            {
                halfScale = 2;
                int start = value.LastIndexOf('(');
                int end = value.LastIndexOf('x');
                if (start >= 0 && end > start)
                {
                    if (float.TryParse(value.AsSpan(start + 1, end - start - 1),
                        System.Globalization.NumberStyles.AllowDecimalPoint,
                        System.Globalization.CultureInfo.InvariantCulture, out float factor) &&
                        factor >= 1f && factor <= 40f && factor * 2 == (int)(factor * 2))
                        halfScale = (int)(factor * 2);
                    else
                        halfScale = 0;
                }
            }
            Volatile.Write(ref outputHalfScale, halfScale);
        }


        public string ErrorContext = string.Empty;
        public ulong PresentedFrames;
        // Counts completed RDP drawing batches that modify the VI scanout buffer.
        // A batch can contain many triangles; the emulator counts at most one
        // new displayed frame per VI retrace, not one frame per draw command.
        public ulong ScanoutWrites;

        public (int Width, int Height) GetOutputResolution()
        {
            uint stepX = vi.Registers[VI.XScale] & 4095u;
            uint stepY = scanoutStepY;
            int sourceWidth = (int)Math.Max(1, (long)scanoutWidth * (stepX == 0 ? 1024 : stepX) / 1024);
            int sourceHeight = (int)Math.Max(1, (long)scanoutHeight * (stepY == 0 ? 1024 : stepY) / 1024);
            if (scanoutWidth <= 1 || scanoutHeight <= 1)
                return (320, 240);
            return (sourceWidth, sourceHeight);
        }

        public RDPVulkan(GraphicsSystem graphics, VI vi, DPC dpc, MI mi)
        {
            this.graphics = graphics;
            this.vi = vi;
            this.dpc = dpc;
            this.mi = mi;
        }

        public int Init()
        {
            if (initialized)
                return 0;
            if (disposed)
            {
                ErrorContext = "N64 Vulkan renderer has been disposed.";
                return -2;
            }

            VkResult result = vkInitialize();
            if (result != VkResult.Success)
                ErrorContext = $"N64 Vulkan loader initialization failed: {result}.";
            else if (CreateInstance() == 0 && CreateDevice() == 0 &&
                     CreateCommands() == 0 && ImportRDRAM() == 0 &&
                     CreateRDPBuffers() == 0 && CreateOutputImage() == 0 && CreateEnhancedImage() == 0 && CreateVIPipeline() == 0 && InitializeUpscaling() == 0)
            {
                initialized = true;
                return 0;
            }

            Dispose();
            return -2;
        }

        // PX86 must suspend its UI presentation before handing over the surface.
        public int ResetGraphics(string renderSize)
        {
            if (!initialized || active || disposed)
                return -2;

            // The renderer survives Stop(). Reset both its scanout state and
            // persistent Vulkan images before starting a different cartridge.
            scanoutWidth = 320;
            scanoutHeight = 240;
            scanoutStepY = 1024;
            lastFieldStart = 0;
            coverageInitialized = false;
            ScanoutWrites = 0;
            SetRenderSize(renderSize);
            return ReconfigureRenderSize();
        }

        public int Activate()
        {
            if (!initialized || disposed)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = disposed ? "N64 Vulkan renderer has been disposed." :
                        "N64 Vulkan renderer has not been initialized.";
                return -2;
            }

            if (active)
                return 0;
            if (CreateSwapchain() < 0)
                return -2;

            graphics.LinkResize(Resize);
            active = true;
            PresentedFrames = 0;
            return 0;
        }

        public void Resize()
        {
            Interlocked.Increment(ref surfaceRevision);
        }

        // Decodes submitted RDP commands. Operations are not executed at each
        // DPC_END: they accumulate and go to the GPU in one recording. The CPU
        // observes RDP results after DP's full-sync interrupt, which is raised
        // once the GPU has finished everything before the full sync; VI
        // scanout runs on the same queue after every operation submitted
        // before it.
        public int ExecuteRDP()
        {
            if (!active || (dpc.Status & 2u) != 0 || dpc.Current >= dpc.End)
                return 0;

            bool fullSync = false;
            uint scanout = vi.Registers[VI.Origin] & 0x00fffff8u;
            while (true)
            {
                int decoded = dpc.OperationCount;
                int prepared = dpc.Prepare(out uint completedAddress, out bool sync);
                if (prepared < 0)
                {
                    ErrorContext = dpc.Error;
                    return prepared;
                }
                // Count drawing into the framebuffer VI currently scans; drawing
                // into a backbuffer is counted when VI switches to that buffer.
                for (int i = decoded; i < dpc.OperationCount; i++)
                {
                    ref DPC.DrawOperation op = ref dpc.Operations[i];
                    if (op.Kind == DPC.OperationLoad || (op.Address & 0x00fffff8u) != scanout)
                        continue;
                    ScanoutWrites++;
                    break;
                }
                dpc.Complete(completedAddress);
                fullSync |= sync;
                if (prepared == 0)
                    break;
                if (SubmitRDP(false) < 0)
                    return -2;
            }

            // A full sync completes before DP raises: the RDP finishes its work in the
            // emulated time the game expects (no GPU queue latency becomes RDP time,
            // which made games miss VI deadlines and drop frames). Batches submitted
            // earlier in the frame have overlapped the CPUs.
            if (fullSync)
            {
                if (SubmitRDP(true) < 0)
                    return -2;
                mi.Pending |= MI.DP;
            }
            else if (dpc.OperationCount >= SubmitThreshold && SubmitRDP(false) < 0)
                return -2;
            return 0;
        }

        // Submits the accumulated operations; with wait, returns once the GPU
        // has finished everything submitted.
        private int SubmitRDP(bool wait)
        {
            if (dpc.OperationCount != 0)
            {
                if (BeginCommands() < 0)
                    return -2;
                RecordRDP();
                if (SubmitCommands(null, null) < 0)
                    return -2;
            }
            if (!wait || lastFence == VkFence.Null)
                return 0;
            VkResult result = api.vkWaitForFences(lastFence, true, ulong.MaxValue);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 RDP GPU execution failed: {result}.";
                return -2;
            }
            return 0;
        }

        private void SelectSlot(int index)
        {
            slot = index;
            commandPool = commandPools[index];
            command = commandBuffers[index];
            frameFence = fences[index];
            acquireSemaphore = acquireSemaphores[index];
        }

        private int BeginCommands()
        {
            VkResult result = api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None);
            if (result == VkResult.Success)
                result = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (result == VkResult.Success)
                return 0;
            ErrorContext = $"N64 Vulkan command recording failed: {result}.";
            return -2;
        }

        // Submits the current slot and moves to the next, waiting for that
        // slot's previous submission before DPC decodes into its staging.
        private int SubmitCommands(VkSemaphoreSubmitInfo* wait, VkSemaphoreSubmitInfo* signal)
        {
            VkResult result = api.vkEndCommandBuffer(command);
            if (result == VkResult.Success)
                result = api.vkResetFences(frameFence);
            if (result == VkResult.Success)
            {
                var commands = new VkCommandBufferSubmitInfo { commandBuffer = command };
                var submit = new VkSubmitInfo2
                {
                    waitSemaphoreInfoCount = wait == null ? 0u : 1u, pWaitSemaphoreInfos = wait,
                    commandBufferInfoCount = 1, pCommandBufferInfos = &commands,
                    signalSemaphoreInfoCount = signal == null ? 0u : 1u, pSignalSemaphoreInfos = signal
                };
                result = api.vkQueueSubmit2(queue, submit, frameFence);
            }
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan submission failed: {result}.";
                return -2;
            }
            lastFence = frameFence;
            submittedSlots[slot] = true;
            SelectSlot((slot + 1) % CommandSlots);
            if (submittedSlots[slot])
            {
                result = api.vkWaitForFences(frameFence, true, ulong.MaxValue);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 Vulkan command slot wait failed: {result}.";
                    return -2;
                }
                submittedSlots[slot] = false;
            }

            dpc.Operations = (DPC.DrawOperation*)(stagingMapped + OperationBytes * (ulong)slot);
            dpc.OperationCount = 0;
            return 0;
        }

        // Video scanout uses the latest RDP output in queue order: operations
        // not yet submitted are recorded ahead of the VI pass.
        public int Present()
        {
            if (!active)
                return 0;

            if ((renderScale != Volatile.Read(ref requestedRenderScale) ||
                renderFactor != Volatile.Read(ref requestedRenderFactor)) && ReconfigureRenderSize() < 0)
                return -2;

            if (swapchainRevision != Volatile.Read(ref surfaceRevision) || swapchain == VkSwapchainKHR.Null)
            {
                VkResult idle = api.vkDeviceWaitIdle();
                if (idle != VkResult.Success)
                {
                    ErrorContext = $"N64 Vulkan resize wait failed: {idle}.";
                    return -2;
                }
                int resized = CreateSwapchain();
                if (resized != 0)
                    return resized < 0 ? -2 : 0;
            }

            VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 0, acquireSemaphore, VkFence.Null, out uint imageIndex);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                Interlocked.Increment(ref surfaceRevision);
                return 0;
            }
            if (acquired is VkResult.NotReady or VkResult.Timeout)
                return 0;
            if (acquired is not (VkResult.Success or VkResult.SuboptimalKHR))
            {
                ErrorContext = $"N64 Vulkan image acquisition failed: {acquired}.";
                return -2;
            }
            if (acquired == VkResult.SuboptimalKHR)
                Interlocked.Increment(ref surfaceRevision);

            if (BeginCommands() < 0)
                return -2;
            RecordRDP();
            RecordVI();
            RecordPresentation(imageIndex);

            var wait = new VkSemaphoreSubmitInfo
            {
                semaphore = acquireSemaphore,
                stageMask = VkPipelineStageFlags2.AllTransfer
            };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = presentSemaphores[imageIndex],
                stageMask = VkPipelineStageFlags2.AllCommands
            };
            if (SubmitCommands(&wait, &signal) < 0)
                return -2;

            VkResult result = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)
                Interlocked.Increment(ref surfaceRevision);
            else if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan presentation failed: {result}.";
                return -2;
            }
            if (result is VkResult.Success or VkResult.SuboptimalKHR)
                PresentedFrames++;
            return 0;
        }

        public int Stop()
        {
            if (!active)
                return 0;

            active = false;
            graphics.LinkResize(null);
            VkResult result = api.vkDeviceWaitIdle();
            DestroySwapchain();
            if (result == VkResult.Success)
                return 0;

            ErrorContext = $"N64 Vulkan stop wait failed: {result}.";
            return -2;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (active)
                graphics.LinkResize(null);
            active = false;

            if (device != VkDevice.Null)
            {
                api.vkDeviceWaitIdle();
                DestroySwapchain();
                ReleaseGPU();
                for (int i = 0; i < CommandSlots; i++)
                {
                    if (fences[i] != VkFence.Null) api.vkDestroyFence(fences[i]);
                    if (acquireSemaphores[i] != VkSemaphore.Null) api.vkDestroySemaphore(acquireSemaphores[i]);
                    if (commandPools[i] != VkCommandPool.Null) api.vkDestroyCommandPool(commandPools[i]);
                }
                api.vkDestroyDevice();
                device = VkDevice.Null;
            }
            if (instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null) instanceApi.vkDestroySurfaceKHR(surface);
                instanceApi.vkDestroyInstance();
                instance = VkInstance.Null;
                surface = VkSurfaceKHR.Null;
            }
        }
    }
}
