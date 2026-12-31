using System.Runtime.InteropServices;
using PX86.PS1Emulator.GPU.Vulkan;
using Vortice.Vulkan;

namespace PX86.PS1Emulator.GPU
{
    public sealed unsafe partial class PS1Vulkan
    {
        private const ulong VramBytes = 1024 * 512 * sizeof(uint);
        private VkBuffer vram, transfer, readback, drawBuffer, scaledVram, scaledTransfer;
        private VkDeviceMemory scaledMemory, scaledTransferMemory;
        private int scaleNumerator = 1, scaleDenominator = 1;
        private int activeRenderLines;
        private const int StandardRasterHeight = 240;
        private string activeRenderSize = string.Empty;
        private bool Enhanced => scaleNumerator != scaleDenominator;
        private int GridEnd(int value) => (int)(((long)value * scaleNumerator + scaleDenominator - 1) / scaleDenominator);
        private ulong ScaledBytes => (ulong)GridEnd(1024) * (ulong)GridEnd(512) * sizeof(uint);

        private static (int Numerator, int Denominator) RenderRatio(string setting)
        {
            int lines = PX86.Menus.ConsoleSettings.Playstation1.RenderLinesOf(setting);
            // GP1 display ranges select a crop, not the resolution of VRAM.
            // Keep a persistent enhanced lattice at the 240-line reference scale.
            if (lines != 0) return (lines / 120, StandardRasterHeight / 120);
            float factor = PX86.Menus.ConsoleSettings.Playstation1.RenderScaleOf(setting);
            if (factor == (int)factor) return ((int)factor, 1);
            return ((int)Math.Round(factor * 65536.0), 65536);
        }
        private VkDeviceMemory vramMemory, transferMemory, readMemory, drawMemory;
        private void* readMapped;
        private VkImage scanout, previousScanout;
        private VkDeviceMemory scanoutMemory, previousScanoutMemory;
        private VkImageView scanoutView, previousScanoutView;
        private VkBuffer frameDifference, frameResult;
        private VkDeviceMemory frameDifferenceMemory, frameResultMemory;
        private uint* frameResultMapped;
        private readonly ulong[] frameResultSubmission = new ulong[VkGpuDevice.FramesInFlight];
        private readonly bool[] frameResultAccepted = new bool[VkGpuDevice.FramesInFlight];
        // Pictures shown: the game moved the display to another one, or, where it draws into the
        // one on screen, the pixels changed. A picture that looks like the last one counts.
        private long changedPresentedFrames;
        private long pendingPicture, presentedPicture;
        private bool hasPresentedScanout;
        private int presentedWidth, presentedHeight;
        private VkImageLayout scanoutLayout = VkImageLayout.Undefined;
        private VkDescriptorSetLayout setLayout;
        private VkDescriptorPool pool;
        private VkDescriptorSet set, alternateSet;
        private VkPipelineLayout pipelineLayout;
        private VkPipeline pipeline, batchPipeline, comparePipeline, imageTransferPipeline, boundPipeline;
        private int pendingScanoutWidth, pendingScanoutHeight;
        private ulong boundRecording;
        private const int MaxBatchDraws = 512;
        // The draws of a submission, read by the card where they are written: first the corners of all, then the draws.
        private const int DrawListDraws = MaxBatchDraws * VkGpuDevice.FramesInFlight;
        private const int DrawListBytes = DrawListDraws * (sizeof(ulong) + 128);
        private byte* drawList;
        private int drawListUsed;
        private ulong drawListRecording;

        [StructLayout(LayoutKind.Sequential)]
        private struct RasterPush { public Draw Command; public int Numerator, Denominator; }

        private int InitializeGPU()
        {
            VkDeviceApi api = device.Api;
            VkBufferUsageFlags storage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst;
            vram = device.CreateBuffer(VramBytes, storage, VkMemoryPropertyFlags.DeviceLocal, out vramMemory, out _);
            transfer = device.CreateBuffer(VramBytes, storage, VkMemoryPropertyFlags.DeviceLocal, out transferMemory, out _);
            readback = device.CreateBuffer(VramBytes / 2, storage, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out readMemory, out readMapped);
            VkMemoryPropertyFlags written = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            drawBuffer = device.CreateBuffer(DrawListBytes, storage,
                device.HasMemoryType(written | VkMemoryPropertyFlags.DeviceLocal) ? written | VkMemoryPropertyFlags.DeviceLocal : written, out drawMemory, out void* drawMapped);
            drawList = (byte*)drawMapped;
            frameDifference = device.CreateBuffer(sizeof(uint), storage, VkMemoryPropertyFlags.DeviceLocal,
                out frameDifferenceMemory, out _);
            frameResult = device.CreateBuffer((ulong)(VkGpuDevice.FramesInFlight * sizeof(uint)), VkBufferUsageFlags.TransferDst,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out frameResultMemory, out void* resultMapped);
            frameResultMapped = (uint*)resultMapped;
            activeRenderSize = requestedRenderSize;
            activeRenderLines = PX86.Menus.ConsoleSettings.Playstation1.RenderLinesOf(activeRenderSize);
            (scaleNumerator, scaleDenominator) = RenderRatio(activeRenderSize);
            int resourceResult = CreateScaledResources();
            if (resourceResult < 0) return resourceResult;

            var bindings = stackalloc VkDescriptorSetLayoutBinding[9];
            for (uint i = 0; i < 9; i++)
            {
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i,
                    descriptorType = i is 3 or 7 ? VkDescriptorType.StorageImage : VkDescriptorType.StorageBuffer,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute
                };
            }
            var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 9, pBindings = bindings };
            VkGpuDevice.CheckResult(api.vkCreateDescriptorSetLayout(in layoutInfo, out setLayout), "vkCreateDescriptorSetLayout (PS1)");

            VkDescriptorSetLayout layout = setLayout;
            var push = new VkPushConstantRange { offset = 0, size = (uint)sizeof(RasterPush), stageFlags = VkShaderStageFlags.Compute };
            var pipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &layout,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &push
            };
            VkGpuDevice.CheckResult(api.vkCreatePipelineLayout(in pipelineInfo, out pipelineLayout), "vkCreatePipelineLayout (PS1)");

            var sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 14 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 4 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 2, poolSizeCount = 2, pPoolSizes = sizes };
            VkGpuDevice.CheckResult(api.vkCreateDescriptorPool(in poolInfo, out pool), "vkCreateDescriptorPool (PS1)");
            var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &layout };
            VkGpuDevice.CheckResult(api.vkAllocateDescriptorSets(in allocation, out set), "vkAllocateDescriptorSets (PS1)");

            VkGpuDevice.CheckResult(api.vkAllocateDescriptorSets(in allocation, out alternateSet), "vkAllocateDescriptorSets (PS1 alternate scanout)");
            UpdateDescriptors();

            imageTransferPipeline = CreateComputePipeline(VkShaders.ImageTransfer, "ps1_image_transfer");
            pipeline = CreateComputePipeline(VkShaders.Raster, "ps1_native_raster");
            batchPipeline = CreateComputePipeline(VkShaders.RasterBatch, "ps1_raster_batch");
            comparePipeline = CreateComputePipeline(VkShaders.Compare, "ps1_compare");

            device.BeginRecording();
            api.vkCmdFillBuffer(device.CurrentCommandBuffer, vram, 0, VramBytes, 0);
            if (Enhanced) api.vkCmdFillBuffer(device.CurrentCommandBuffer, scaledVram, 0, ScaledBytes, 0);
            device.ImageBarrier(scanout, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
            device.ImageBarrier(previousScanout, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            scanoutLayout = VkImageLayout.General;
            device.GlobalMemoryBarrier();
            device.SubmitRecordedWork();
            return 0;
        }

        private VkPipeline CreateComputePipeline(string source, string name)
        {
            VkDeviceApi api = device.Api;
            byte[] spirv = ShadercNative.CompileCompute(source, name);
            fixed (byte* code = spirv)
            fixed (byte* entry = "main\0"u8)
            {
                var module = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)code };
                VkGpuDevice.CheckResult(api.vkCreateShaderModule(in module, out VkShaderModule shader), "vkCreateShaderModule (PS1)");
                var create = new VkComputePipelineCreateInfo
                {
                    layout = pipelineLayout,
                    stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = shader, pName = entry }
                };
                VkResult result = api.vkCreateComputePipeline(VkPipelineCache.Null, create, out VkPipeline compiled);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(shader);
                VkGpuDevice.CheckResult(result, "vkCreateComputePipeline (PS1)");
                return compiled;
            }
        }

        private int CreateScaledResources()
        {
            VkBufferUsageFlags storage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst;
            ulong bytes = Enhanced ? ScaledBytes : 4;
            var limits = device.InstanceApi.vkGetPhysicalDeviceProperties(device.PhysicalDevice).limits;
            // Standard output is a separate 4:3 scanout, not a second full VRAM grid.
            int scanoutWidth = activeRenderLines != 0 ? activeRenderLines * 4 / 3 : GridEnd(1024);
            int scanoutHeight = activeRenderLines != 0 ? activeRenderLines : GridEnd(512);
            if (bytes > limits.maxStorageBufferRange || scanoutWidth > limits.maxImageDimension2D || scanoutHeight > limits.maxImageDimension2D)
            {
                ErrorContext = $"PS1 render size {activeRenderSize} requires a {GridEnd(1024)}x{GridEnd(512)} VRAM grid ({bytes} bytes per buffer) and a {scanoutWidth}x{scanoutHeight} scanout, beyond this Vulkan device's limits.";
                return PX86.PS1Emulator.CPU.CPU.CriticalError;
            }
            scaledVram = device.CreateBuffer(bytes, storage, VkMemoryPropertyFlags.DeviceLocal, out scaledMemory, out _);
            scaledTransfer = device.CreateBuffer(bytes, storage, VkMemoryPropertyFlags.DeviceLocal, out scaledTransferMemory, out _);
            scanout = device.CreateImage2D(VkFormat.R8G8B8A8Unorm, scanoutWidth, scanoutHeight,
                VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc, out scanoutMemory);
            scanoutView = device.CreateImageView(scanout, VkFormat.R8G8B8A8Unorm, VkImageAspectFlags.Color);
            previousScanout = device.CreateImage2D(VkFormat.R8G8B8A8Unorm, scanoutWidth, scanoutHeight,
                VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc, out previousScanoutMemory);
            previousScanoutView = device.CreateImageView(previousScanout, VkFormat.R8G8B8A8Unorm, VkImageAspectFlags.Color);
            hasPresentedScanout = false;
            return 0;
        }

        private void UpdateDescriptors()
        {
            VkDeviceApi api = device.Api;
            var buffers = stackalloc VkDescriptorBufferInfo[7];
            buffers[0] = new VkDescriptorBufferInfo { buffer = vram, range = VramBytes };
            buffers[1] = new VkDescriptorBufferInfo { buffer = transfer, range = VramBytes };
            buffers[2] = new VkDescriptorBufferInfo { buffer = readback, range = VramBytes / 2 };
            buffers[3] = new VkDescriptorBufferInfo { buffer = drawBuffer, range = DrawListBytes };
            buffers[4] = new VkDescriptorBufferInfo { buffer = scaledVram, range = Enhanced ? ScaledBytes : 4 };
            buffers[5] = new VkDescriptorBufferInfo { buffer = scaledTransfer, range = Enhanced ? ScaledBytes : 4 };
            buffers[6] = new VkDescriptorBufferInfo { buffer = frameDifference, range = sizeof(uint) };
            var images = stackalloc VkDescriptorImageInfo[2];
            images[0] = new VkDescriptorImageInfo { imageView = scanoutView, imageLayout = VkImageLayout.General };
            images[1] = new VkDescriptorImageInfo { imageView = previousScanoutView, imageLayout = VkImageLayout.General };
            var writes = stackalloc VkWriteDescriptorSet[9];
            for (int pass = 0; pass < 2; pass++)
            {
                for (uint i = 0; i < 9; i++)
                {
                    bool imageBinding = i is 3 or 7;
                    writes[i] = new VkWriteDescriptorSet
                    {
                        dstSet = pass == 0 ? set : alternateSet,
                        dstBinding = i,
                        descriptorCount = 1,
                        descriptorType = imageBinding ? VkDescriptorType.StorageImage : VkDescriptorType.StorageBuffer,
                        pBufferInfo = imageBinding ? null : buffers + (i > 7 ? i - 2 : i > 3 ? i - 1 : i),
                        pImageInfo = imageBinding ? images + (i == 3 ? pass : 1 - pass) : null
                    };
                }
                api.vkUpdateDescriptorSets(9, writes, 0, null);
            }

        }

        private void BindRaster(VkPipeline wanted)
        {
            if (boundRecording == device.RecordingSerial && boundPipeline == wanted) return;
            boundRecording = device.RecordingSerial;
            boundPipeline = wanted;
            VkDescriptorSet descriptors = set;
            device.Api.vkCmdBindPipeline(device.CurrentCommandBuffer, VkPipelineBindPoint.Compute, wanted);
            device.Api.vkCmdBindDescriptorSets(device.CurrentCommandBuffer, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &descriptors, 0, null);
        }

        private void DispatchRaster(Draw draw)
        {
            // Native guest rasterization remains identical; the enhanced surface is a
            // second GPU raster pass, never the source for guest readback or DMA.
            VkDeviceApi api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            var push = new RasterPush { Command = draw, Numerator = scaleNumerator, Denominator = scaleDenominator };
            bool segment = draw.Kind == 8 && (draw.Flags & 512u) != 0;
            int nativeRows = segment ? (int)draw.Count : draw.Height;
            if ((draw.Kind != 8 || !Enhanced) && draw.Kind != 11)
            {
                api.vkCmdPushConstants(cmd, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RasterPush), &push);
                api.vkCmdDispatch(cmd, (uint)(draw.Width + 7) / 8, (uint)(nativeRows + 7) / 8, 1);
            }
            // The second pass writes none of what the first one reads or writes: they run side by side.
            if (!Enhanced) return;
            int width = draw.Width, height = draw.Height;
            if (draw.Kind is 0 or 1 or 9)
            {
                width = GridEnd(draw.Left + draw.Width) - GridEnd(draw.Left);
                height = GridEnd(draw.Top + draw.Height) - GridEnd(draw.Top);
            }
            else if (draw.Kind == 8)
            {
                // The complete scanout is resampled on the GPU independently
                // of the persistent VRAM lattice. Actual GP1 crop dimensions
                // remain in Width/Height (including packed 24-bit output).
                if (activeRenderLines != 0)
                {
                    width = activeRenderLines * 4 / 3;
                    height = activeRenderLines;
                    push.Command.TransferWidth = (uint)width;
                    push.Command.TransferHeight = (uint)height;
                    if (segment)
                    {
                        int first = (int)(((long)draw.Top * height + draw.Height - 1) / draw.Height);
                        int last = (int)(((long)(draw.Top + nativeRows) * height + draw.Height - 1) / draw.Height);
                        height = last - first;
                    }
                }
                else
                {
                    width = GridEnd(draw.Width);
                    height = segment ? GridEnd(draw.Top + nativeRows) - GridEnd(draw.Top) : GridEnd(draw.Height);
                }
                if (height == 0) return;
            }
            push.Command.Kind |= 0x80000000u;
            api.vkCmdPushConstants(cmd, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RasterPush), &push);
            api.vkCmdDispatch(cmd, (uint)(width + 7) / 8, (uint)(height + 7) / 8, 1);
        }

        private void SeedScaledVRAM()
        {
            if (!Enhanced) return;
            BindRaster(pipeline);
            DispatchRaster(new Draw { Kind = 11, Width = 1024, Height = 512 });
            device.GlobalMemoryBarrier();
        }

        private void ReleaseScaledResources()
        {
            pendingScanoutWidth = pendingScanoutHeight = 0;
            VkDeviceApi api = device.Api;
            if (previousScanoutView != VkImageView.Null) api.vkDestroyImageView(previousScanoutView);
            if (previousScanout != VkImage.Null) api.vkDestroyImage(previousScanout);
            if (previousScanoutMemory != VkDeviceMemory.Null) api.vkFreeMemory(previousScanoutMemory);
            previousScanoutView = default; previousScanout = default; previousScanoutMemory = default;
            hasPresentedScanout = false;
            if (scanoutView != VkImageView.Null) api.vkDestroyImageView(scanoutView);
            if (scanout != VkImage.Null) api.vkDestroyImage(scanout);
            if (scanoutMemory != VkDeviceMemory.Null) api.vkFreeMemory(scanoutMemory);
            if (scaledVram != VkBuffer.Null) api.vkDestroyBuffer(scaledVram);
            if (scaledTransfer != VkBuffer.Null) api.vkDestroyBuffer(scaledTransfer);
            if (scaledMemory != VkDeviceMemory.Null) api.vkFreeMemory(scaledMemory);
            if (scaledTransferMemory != VkDeviceMemory.Null) api.vkFreeMemory(scaledTransferMemory);
            scanoutView = default; scanout = default; scanoutMemory = default;
            scaledVram = scaledTransfer = default; scaledMemory = scaledTransferMemory = default;
        }

        private int ChangeRenderScale()
        {
            string setting = requestedRenderSize;
            if (setting == activeRenderSize) return 0;
            int lines = PX86.Menus.ConsoleSettings.Playstation1.RenderLinesOf(setting);
            (int numerator, int denominator) = RenderRatio(setting);
            activeRenderSize = setting;
            if (lines == activeRenderLines && (long)numerator * scaleDenominator == (long)scaleNumerator * denominator) return 0;
            activeRenderLines = lines;
            device.SubmitRecordedWork();
            device.WaitForSubmittedWork();
            ReleaseScaledResources();
            scaleNumerator = numerator;
            scaleDenominator = denominator;
            int resourceResult = CreateScaledResources();
            if (resourceResult < 0) return resourceResult;
            UpdateDescriptors();
            device.BeginRecording();
            device.ImageBarrier(scanout, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
            device.ImageBarrier(previousScanout, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            scanoutLayout = VkImageLayout.General;
            SeedScaledVRAM();
            device.SubmitRecordedWork();
            return 0;
        }

        // Batch only commands which cannot read other destination pixels. A
        // workgroup owns an 8x8 tile, and each invocation applies the overlapping
        // primitives in original GP0 order. Texture feedback and transfers split batches.
        private void RecordDrawBatch(Job[] jobs, int first, int count)
        {
            device.BeginRecording();
            if (drawListRecording != device.RecordingSerial)
            {
                drawListRecording = device.RecordingSerial;
                drawListUsed = 0;
            }
            int start = device.GuestSlot * MaxBatchDraws + drawListUsed;
            drawListUsed += count;
            uint* corners = (uint*)drawList + start * 2;
            Draw* commands = (Draw*)(drawList + DrawListDraws * sizeof(ulong)) + start;
            int left = 1024, top = 512, right = 0, bottom = 0;

            for (int i = 0; i < count; i++)
            {
                Draw draw = jobs[first + i].Command;
                commands[i] = draw;
                corners[i * 2] = (uint)(draw.Left | draw.Top << 16);
                corners[i * 2 + 1] = (uint)(draw.Left + draw.Width | draw.Top + draw.Height << 16) |
                    ((draw.Flags & 4) != 0 || (draw.Mode & 4096) != 0 ? 0x80000000u : 0u);
                left = Math.Min(left, draw.Left);
                top = Math.Min(top, draw.Top);
                right = Math.Max(right, draw.Left + draw.Width);
                bottom = Math.Max(bottom, draw.Top + draw.Height);
                jobs[first + i] = default;
            }

            left &= ~7;
            top &= ~7;
            Draw batch = new Draw
            {
                Kind = 9,
                Left = left,
                Top = top,
                Width = right - left,
                Height = bottom - top,
                Count = (uint)count,
                Start = (uint)start
            };

            device.GlobalMemoryBarrier();

            BindRaster(batchPipeline);

            DispatchRaster(batch);
            Interlocked.Add(ref draws, count);
            Interlocked.Add(ref mergedDraws, count - 1);
            Interlocked.Increment(ref dispatches);
        }

        private void Record(ref Job job)
        {
            Draw draw = job.Command;
            if (draw.Kind == 12)
            {
                pendingScanoutWidth = activeRenderLines != 0 ? activeRenderLines * 4 / 3 : GridEnd(draw.Width);
                pendingScanoutHeight = activeRenderLines != 0 ? activeRenderLines : GridEnd(draw.Height);
                return;
            }
            device.BeginRecording();
            VkDeviceApi api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            // C0 reads only native VRAM. Do not impose a full memory visibility
            // barrier on unrelated scaled VRAM, scanout or presentation resources.
            if (draw.Kind == 7)
            {
                var sourceBarrier = new VkBufferMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = VkAccessFlags2.ShaderStorageRead,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    buffer = vram,
                    offset = 0,
                    size = VramBytes
                };
                var sourceDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &sourceBarrier };
                VkGpuDevice.CountBarrier();
                api.vkCmdPipelineBarrier2(cmd, &sourceDependency);
            }
            else
                device.GlobalMemoryBarrier();
            if ((draw.Flags & 16) != 0)
            {
                // Keep the native VRAM address space in the snapshot, but copy only
                // the rows this primitive can sample (and its palette, if separate).
                VkBufferCopy* copies = stackalloc VkBufferCopy[2];
                ulong offset = (ulong)job.TextureRead.Top * 1024 * sizeof(uint);
                copies[0] = new VkBufferCopy
                {
                    srcOffset = offset,
                    dstOffset = offset,
                    size = (ulong)job.TextureRead.Height * 1024 * sizeof(uint)
                };
                uint count = 1;
                if (job.PaletteRead.Width != 0 &&
                    (job.PaletteRead.Top < job.TextureRead.Top || job.PaletteRead.Top >= job.TextureRead.Bottom))
                {
                    offset = (ulong)job.PaletteRead.Top * 1024 * sizeof(uint);
                    copies[1] = new VkBufferCopy
                    {
                        srcOffset = offset,
                        dstOffset = offset,
                        size = 1024 * sizeof(uint)
                    };
                    count = 2;
                }
                api.vkCmdCopyBuffer(cmd, vram, transfer, count, copies);
                if (Enhanced)
                {
                    ulong rowBytes = (ulong)GridEnd(1024) * sizeof(uint);
                    for (uint i = 0; i < count; i++)
                    {
                        int firstRow = (int)(copies[i].srcOffset / (1024 * sizeof(uint)));
                        int rows = (int)(copies[i].size / (1024 * sizeof(uint)));
                        copies[i].srcOffset = copies[i].dstOffset = (ulong)GridEnd(firstRow) * rowBytes;
                        copies[i].size = (ulong)(GridEnd(firstRow + rows) - GridEnd(firstRow)) * rowBytes;
                    }
                    api.vkCmdCopyBuffer(cmd, scaledVram, scaledTransfer, count, copies);
                }
                device.GlobalMemoryBarrier();
            }

            if (job.Data != null)
            {
                fixed (uint* data = job.Data)
                {
                    int words = job.Data.Length;
                    for (int i = 0; i < words; i += 16384)
                    {
                        int count = Math.Min(16384, words - i);
                        api.vkCmdUpdateBuffer(cmd, transfer, (ulong)i * 4, (ulong)count * 4, data + i);
                    }
                }
                device.GlobalMemoryBarrier();
            }

            if (draw.Kind == 8 && scanoutLayout != VkImageLayout.General)
            {
                device.ImageBarrier(scanout, scanoutLayout, VkImageLayout.General,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
                scanoutLayout = VkImageLayout.General;
            }

            if (draw.Kind is 4 or 7)
            {
                VkDescriptorSet descriptors = set;
                api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, imageTransferPipeline);
                api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &descriptors, 0, null);
                var push = new RasterPush { Command = draw, Numerator = scaleNumerator, Denominator = scaleDenominator };
                api.vkCmdPushConstants(cmd, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RasterPush), &push);
                uint pixels = draw.Kind == 4 ? draw.Count : draw.TransferWidth * draw.TransferHeight;
                api.vkCmdDispatch(cmd, (pixels + 127u) / 128u, 1, 1);
                boundRecording = 0; // Next raster operation must bind its own pipeline.
            }
            else
            {
                BindRaster(pipeline);
                DispatchRaster(draw);
            }

            Interlocked.Increment(ref dispatches);
            switch (draw.Kind)
            {
                case 0:
                case 1:
                case 2:
                    Interlocked.Increment(ref draws);
                    break;

                case 3:
                case 4:
                case 5:
                case 6:
                    Interlocked.Increment(ref transfers);
                    break;

                case 7:
                    Interlocked.Increment(ref readbacks);
                    // Make the GPU-produced transfer words visible to the explicit GPUREAD.
                    var barrier = new VkBufferMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.ComputeShader,
                        srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                        dstStageMask = VkPipelineStageFlags2.Host,
                        dstAccessMask = VkAccessFlags2.HostRead,
                        srcQueueFamilyIndex = uint.MaxValue,
                        dstQueueFamilyIndex = uint.MaxValue,
                        buffer = readback,
                        offset = 0,
                        size = ((ulong)draw.TransferWidth * draw.TransferHeight + 1u) / 2u * sizeof(uint)
                    };
                    var dep = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &barrier };
                    VkGpuDevice.CountBarrier();
                    api.vkCmdPipelineBarrier2(cmd, &dep);
                    break;

                case 8:
                    if ((draw.Flags & 512u) == 0)
                    {
                        pendingScanoutWidth = activeRenderLines != 0 ? activeRenderLines * 4 / 3 : GridEnd(draw.Width);
                        pendingScanoutHeight = activeRenderLines != 0 ? activeRenderLines : GridEnd(draw.Height);
                    }
                    break;
            }
        }

        // Only inspect a four-byte GPU result after its existing timeline signal.
        // Neither scanout image is mapped, and no new fence wait is introduced.
        private void CollectPresentedFrames()
        {
            bool pendingResult = false;
            for (int i = 0; i < frameResultSubmission.Length; i++)
                pendingResult |= frameResultSubmission[i] != 0;
            if (!pendingResult) return;
            ulong completed = device.CompletedSubmissionCount();
            for (int i = 0; i < frameResultSubmission.Length; i++)
            {
                ulong submission = frameResultSubmission[i];
                if (submission == 0 || submission > completed) continue;
                if (frameResultAccepted[i] && frameResultMapped[i] != 0)
                    Interlocked.Increment(ref changedPresentedFrames);
                frameResultSubmission[i] = 0;
            }
        }

        // Host presentation is never recorded inside a guest GP0 submission.
        // Retain the latest GPU scanout until a swapchain image is available.
        private void PresentPendingScanout()
        {
            if (pendingScanoutWidth == 0 || pendingScanoutHeight == 0 ||
                Volatile.Read(ref issuedReadbackSerial) != Volatile.Read(ref completedReadbackSerial))
                return;
            // A busy guest queue may still present periodically, but never wait
            // for an in-flight command slot merely to service a host frame.
            if ((!queue.IsEmpty && lastPresentationTicks != 0 &&
                    System.Diagnostics.Stopwatch.GetTimestamp() - lastPresentationTicks < HostPresentInterval) ||
                !device.PresentationSlotAvailable())
                return;
            if (host.WindowHandle == IntPtr.Zero)
                return;
            (int width, int height) = host.GetClientSize();
            if (!device.AcquireSwapchainImage(width, height))
                return;
            int nativeWidth = pendingScanoutWidth, nativeHeight = pendingScanoutHeight;
            pendingScanoutWidth = pendingScanoutHeight = 0;
            int shapeWidth = Math.Max(nativeWidth, nativeHeight * 4 / 3);
            host.FitPicture(nativeWidth, nativeHeight, shapeWidth, shapeWidth * 3 / 4);
            device.BeginPresentationRecording();
            VkDeviceApi api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            CollectPresentedFrames();
            int resultSlot = device.CurrentPresentationSlot;
            // This host-only slot has already retired its previous submission.
            bool compare = hasPresentedScanout && pendingPicture == presentedPicture &&
                presentedWidth == nativeWidth && presentedHeight == nativeHeight;
            device.GlobalMemoryBarrier();
            api.vkCmdFillBuffer(cmd, frameDifference, 0, sizeof(uint), compare ? 0u : 1u);
            if (compare)
            {
                device.GlobalMemoryBarrier();
                BindRaster(comparePipeline);
                var push = new RasterPush { Command = new Draw { Kind = 13, Width = nativeWidth, Height = nativeHeight },
                    Numerator = scaleNumerator, Denominator = scaleDenominator };
                api.vkCmdPushConstants(cmd, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RasterPush), &push);
                api.vkCmdDispatch(cmd, (uint)(nativeWidth + 31) / 32, (uint)(nativeHeight + 31) / 32, 1);
                Interlocked.Increment(ref dispatches);
            }
            device.GlobalMemoryBarrier();
            var resultCopy = new VkBufferCopy { dstOffset = (ulong)resultSlot * sizeof(uint), size = sizeof(uint) };
            api.vkCmdCopyBuffer(cmd, frameDifference, frameResult, 1, &resultCopy);
            var resultBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host,
                dstAccessMask = VkAccessFlags2.HostRead
            };
            var resultDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &resultBarrier };
            api.vkCmdPipelineBarrier2(cmd, &resultDependency);
            VkImage target = device.CurrentSwapchainImage;
            device.ImageBarrier(scanout, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            scanoutLayout = VkImageLayout.TransferSrcOptimal;
            device.ImageBarrier(target, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            width = device.SwapchainWidth;
            height = device.SwapchainHeight;
            int w = width;
            int h = height;
            if ((long)w * 3 > (long)h * 4)
                w = h * 4 / 3;
            else
                h = w * 3 / 4;
            int x = (width - w) / 2;
            int y = (height - h) / 2;
            var color = new VkClearColorValue();
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(cmd, target, VkImageLayout.TransferDstOptimal, &color, 1, &range);
            device.GlobalMemoryBarrier();

            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D(0, 0, 0),
                SourceEnd = new VkOffset3D(nativeWidth, nativeHeight, 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(x, y, 0),
                DestinationEnd = new VkOffset3D(x + w, y + h, 1)
            };
            api.vkCmdBlitImage(cmd, scanout, VkImageLayout.TransferSrcOptimal,
                target, VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, VkFilter.Nearest);
            device.ImageBarrier(scanout, VkImageLayout.TransferSrcOptimal, VkImageLayout.General,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
            scanoutLayout = VkImageLayout.General;
            if (!device.CapturePresent(target))
                device.ImageBarrier(target, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None);
            ulong before = device.PresentedFrameCount;
            device.EndFrameAndPresent();
            lastPresentationTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            bool accepted = device.PresentedFrameCount != before;
            frameResultSubmission[resultSlot] = device.SubmittedFrameCount;
            frameResultAccepted[resultSlot] = accepted;
            if (accepted)
            {
                // The completed image becomes the next comparison baseline. The
                // other image receives the next scanout, with no image copy.
                (scanout, previousScanout) = (previousScanout, scanout);
                (scanoutMemory, previousScanoutMemory) = (previousScanoutMemory, scanoutMemory);
                (scanoutView, previousScanoutView) = (previousScanoutView, scanoutView);
                (set, alternateSet) = (alternateSet, set);
                boundRecording = 0;
                hasPresentedScanout = true;
                presentedPicture = pendingPicture;
                presentedWidth = nativeWidth;
                presentedHeight = nativeHeight;
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BlitRegion
        {
            public VkImageSubresourceLayers Source;
            public VkOffset3D SourceStart, SourceEnd;
            public VkImageSubresourceLayers Destination;
            public VkOffset3D DestinationStart, DestinationEnd;
        }

        private void ReleaseGPU()
        {
            if (device.Device == VkDevice.Null)
                return;
            device.WaitIdle();
            VkDeviceApi api = device.Api;
            if (imageTransferPipeline != VkPipeline.Null) api.vkDestroyPipeline(imageTransferPipeline);
            if (pipeline != VkPipeline.Null) api.vkDestroyPipeline(pipeline);
            if (batchPipeline != VkPipeline.Null) api.vkDestroyPipeline(batchPipeline);
            if (comparePipeline != VkPipeline.Null) api.vkDestroyPipeline(comparePipeline);
            if (pipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(pipelineLayout);
            if (pool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(pool);
            if (setLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(setLayout);
            ReleaseScaledResources();
            if (frameResultMapped != null) api.vkUnmapMemory(frameResultMemory);
            if (frameResult != VkBuffer.Null) api.vkDestroyBuffer(frameResult);
            if (frameDifference != VkBuffer.Null) api.vkDestroyBuffer(frameDifference);
            if (frameResultMemory != VkDeviceMemory.Null) api.vkFreeMemory(frameResultMemory);
            if (frameDifferenceMemory != VkDeviceMemory.Null) api.vkFreeMemory(frameDifferenceMemory);
            if (readMapped != null) api.vkUnmapMemory(readMemory);
            if (drawList != null) api.vkUnmapMemory(drawMemory);
            if (readback != VkBuffer.Null) api.vkDestroyBuffer(readback);
            if (transfer != VkBuffer.Null) api.vkDestroyBuffer(transfer);
            if (drawBuffer != VkBuffer.Null) api.vkDestroyBuffer(drawBuffer);
            if (vram != VkBuffer.Null) api.vkDestroyBuffer(vram);
            if (readMemory != VkDeviceMemory.Null) api.vkFreeMemory(readMemory);
            if (transferMemory != VkDeviceMemory.Null) api.vkFreeMemory(transferMemory);
            if (drawMemory != VkDeviceMemory.Null) api.vkFreeMemory(drawMemory);
            if (vramMemory != VkDeviceMemory.Null) api.vkFreeMemory(vramMemory);
        }
    }
}
