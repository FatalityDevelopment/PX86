using Vortice.Vulkan;

namespace PX86;

// The metrics overlay, drawn over the presented game picture after recordings, streams and
// the debugger's view have taken theirs. Its corner of the image is copied out, blended and
// copied back, so every console's swapchain works as it is. Nothing is created until it is on.
public sealed unsafe partial class VulkanCapture
{
    private const string OverlayShader = """
        #version 450
        layout(local_size_x=8, local_size_y=8) in;
        layout(std430, binding=0) readonly buffer Overlay { uint overlay[]; };
        layout(std430, binding=1) buffer Screen { uint screen[]; };
        layout(push_constant) uniform Parameters { uint width, height, swapRedBlue; };
        void main() {
            uvec2 p = gl_GlobalInvocationID.xy;
            if (p.x >= width || p.y >= height) return;
            uint i = p.y * width + p.x;
            vec4 over = unpackUnorm4x8(overlay[i]);
            if (swapRedBlue != 0) over = over.bgra;
            vec4 under = unpackUnorm4x8(screen[i]);
            screen[i] = packUnorm4x8(vec4(over.rgb + under.rgb * (1.0 - over.a), 1.0));
        }
        """;

    private bool overlayUsable, overlayFailed, overlayUpload, overlayRecorded, overlayBusy;
    private int overlayVersion, overlayWidth, overlayHeight;
    private VkBuffer overlayStaging, overlayPixels, overlayScreen;
    private VkDeviceMemory overlayStagingMemory, overlayPixelsMemory, overlayScreenMemory;
    private byte* overlayMapped;
    private VkFence overlayFence;
    private VkDescriptorSetLayout overlaySetLayout;
    private VkDescriptorPool overlayPool;
    private VkDescriptorSet overlaySet;
    private VkPipelineLayout overlayLayout;
    private VkPipeline overlayPipeline;

    // The adapter as Windows knows it, for the readings.
    internal ulong AdapterLuid { get; private set; }
    internal bool PresentedWithin(int milliseconds) => Environment.TickCount64 - Volatile.Read(ref lastPresent) < milliseconds;
    private bool OverlayChanged => overlayVersion != MetricsOverlay.Version;
    // For a renderer that skips an unchanged picture: the overlay on it has changed, or a capture needs it.
    public bool NeedsPicture => pipeline != null || OverlayChanged;

    private VkImageUsageFlags ConfigureOverlay(VkImageUsageFlags supported)
    {
        const VkImageUsageFlags needed = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
        overlayUsable = tapUsable && (supported & needed) == needed;
        var id = new VkPhysicalDeviceIDProperties();
        var properties = new VkPhysicalDeviceProperties2 { pNext = &id };
        instance.vkGetPhysicalDeviceProperties2(physical, &properties);
        AdapterLuid = id.deviceLUIDValid ? *(ulong*)id.deviceLUID : 0;
        return overlayUsable ? needed : VkImageUsageFlags.None;
    }

    // Renderer thread: takes a new overlay picture if there is one; false when nothing is to be drawn.
    private bool PrepareOverlay()
    {
        MetricsOverlay.AttachReadings(this);
        if (!MetricsOverlay.Enabled || !overlayUsable || overlayFailed || overlayPipeline == VkPipeline.Null && !CreateOverlay())
        {
            overlayVersion = MetricsOverlay.Version;
            return false;
        }
        MetricsOverlay.Attach(this, extent.width, extent.height);
        if (overlayBusy && api.vkGetFenceStatus(overlayFence) == VkResult.Success)
        {
            VkFence fence = overlayFence;
            api.vkResetFences(1, &fence);
            overlayBusy = false;
        }
        if (!overlayBusy && OverlayChanged &&
            MetricsOverlay.TryCopy(overlayMapped, OverlayPicture.MaxPixels, ref overlayVersion, out int width, out int height))
        {
            (overlayWidth, overlayHeight) = (width, height);
            overlayUpload = width != 0;
        }
        return overlayWidth != 0 && overlayWidth <= extent.width && overlayHeight <= extent.height;
    }

    private void RecordOverlay(VkCommandBuffer command, VkImage target, VkImageLayout from, VkImageLayout to)
    {
        ulong bytes = (ulong)(overlayWidth * overlayHeight * 4);
        if (overlayUpload)
        {
            // Earlier presents may still be reading the previous picture.
            OverlayBarrier(command);
            var copy = new VkBufferCopy { size = bytes };
            api.vkCmdCopyBuffer(command, overlayStaging, overlayPixels, 1, &copy);
            overlayUpload = false;
            overlayRecorded = true;
        }

        const int margin = 8;
        int right = (int)extent.width - overlayWidth, bottom = (int)extent.height - overlayHeight;
        // Positions run left to right, top to bottom, without the middle of the screen.
        int cell = MetricsOverlay.Position + (MetricsOverlay.Position >= 4 ? 1 : 0);
        int x = (cell % 3) switch { 0 => Math.Min(margin, right), 1 => right / 2, _ => Math.Max(0, right - margin) };
        int y = (cell / 3) switch { 0 => Math.Min(margin, bottom), 1 => bottom / 2, _ => Math.Max(0, bottom - margin) };
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageOffset = new VkOffset3D(x, y, 0),
            imageExtent = new VkExtent3D((uint)overlayWidth, (uint)overlayHeight, 1)
        };
        TapBarrier(command, target, from, VkImageLayout.TransferSrcOptimal);
        OverlayBarrier(command);
        api.vkCmdCopyImageToBuffer(command, target, VkImageLayout.TransferSrcOptimal, overlayScreen, 1, &region);
        OverlayBarrier(command);

        VkDescriptorSet set = overlaySet;
        uint* parameters = stackalloc uint[3];
        parameters[0] = (uint)overlayWidth;
        parameters[1] = (uint)overlayHeight;
        parameters[2] = format is VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb ? 1u : 0u;
        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, overlayPipeline);
        api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, overlayLayout, 0, 1, &set, 0, null);
        api.vkCmdPushConstants(command, overlayLayout, VkShaderStageFlags.Compute, 0, 12, parameters);
        api.vkCmdDispatch(command, (uint)(overlayWidth + 7) / 8, (uint)(overlayHeight + 7) / 8, 1);

        OverlayBarrier(command);
        TapBarrier(command, target, VkImageLayout.TransferSrcOptimal, VkImageLayout.TransferDstOptimal);
        api.vkCmdCopyBufferToImage(command, overlayScreen, target, VkImageLayout.TransferDstOptimal, 1, &region);
        TapBarrier(command, target, VkImageLayout.TransferDstOptimal, to);
    }

    // After the present submission: a fence behind it frees the staging memory for the next picture.
    private void SubmitOverlay(VkQueue queue, bool submitted)
    {
        if (!overlayRecorded) return;
        overlayRecorded = false;
        var empty = new VkSubmitInfo2();
        if (submitted && api.vkQueueSubmit2(queue, empty, overlayFence) == VkResult.Success) overlayBusy = true;
    }

    private void OverlayBarrier(VkCommandBuffer command)
    {
        const VkPipelineStageFlags2 stages = VkPipelineStageFlags2.AllTransfer | VkPipelineStageFlags2.ComputeShader;
        var barrier = new VkMemoryBarrier2
        {
            srcStageMask = stages, srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = stages, dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(command, &dependency);
    }

    private bool CreateOverlay()
    {
        try
        {
            const uint bytes = OverlayPicture.MaxPixels * 4;
            CreateOverlayBuffer(bytes, VkBufferUsageFlags.TransferSrc,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out overlayStaging, out overlayStagingMemory);
            CreateOverlayBuffer(bytes, VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.StorageBuffer,
                VkMemoryPropertyFlags.DeviceLocal, out overlayPixels, out overlayPixelsMemory);
            CreateOverlayBuffer(bytes, VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.StorageBuffer,
                VkMemoryPropertyFlags.DeviceLocal, out overlayScreen, out overlayScreenMemory);
            void* mapped;
            OverlayCheck(api.vkMapMemory(overlayStagingMemory, 0, bytes, 0, &mapped));
            overlayMapped = (byte*)mapped;
            var fenceInfo = new VkFenceCreateInfo();
            OverlayCheck(api.vkCreateFence(&fenceInfo, null, out overlayFence));

            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++)
                bindings[i] = new() { binding = i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
            var setInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            OverlayCheck(api.vkCreateDescriptorSetLayout(&setInfo, out overlaySetLayout));
            var setLayout = overlaySetLayout;
            var push = new VkPushConstantRange { stageFlags = VkShaderStageFlags.Compute, size = 12 };
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            OverlayCheck(api.vkCreatePipelineLayout(&layoutInfo, out overlayLayout));
            var size = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &size };
            OverlayCheck(api.vkCreateDescriptorPool(&poolInfo, out overlayPool));
            var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = overlayPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            OverlayCheck(api.vkAllocateDescriptorSets(in allocate, out overlaySet));
            var pixels = new VkDescriptorBufferInfo { buffer = overlayPixels, range = ulong.MaxValue };
            var screen = new VkDescriptorBufferInfo { buffer = overlayScreen, range = ulong.MaxValue };
            var writes = stackalloc VkWriteDescriptorSet[2];
            writes[0] = new() { dstSet = overlaySet, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &pixels };
            writes[1] = new() { dstSet = overlaySet, dstBinding = 1, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &screen };
            api.vkUpdateDescriptorSets(2, writes, 0, null);

            if (ShaderCompiler.Compile(OverlayShader, "metrics_overlay", ShaderKind.Compute, true, out byte[] code, out string error) < 0)
                throw new InvalidOperationException(error);
            fixed (byte* data = code)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { pCode = (uint*)data, codeSize = (nuint)code.Length };
                OverlayCheck(api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module));
                var build = new VkComputePipelineCreateInfo
                {
                    layout = overlayLayout, stage = new() { stage = VkShaderStageFlags.Compute, module = module, pName = entry }
                };
                VkResult built = api.vkCreateComputePipeline(VkPipelineCache.Null, build, out overlayPipeline);
                api.vkDestroyShaderModule(module);
                OverlayCheck(built);
            }
            return true;
        }
        catch (InvalidOperationException failure)
        {
            // The game goes on without the overlay.
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Metrics overlay unavailable: " + failure.Message);
            overlayFailed = true;
            FreeOverlay();
            return false;
        }
    }

    private static void OverlayCheck(VkResult result)
    {
        if (result != VkResult.Success) throw new InvalidOperationException(result.ToString());
    }

    private void CreateOverlayBuffer(uint bytes, VkBufferUsageFlags usage, VkMemoryPropertyFlags wanted, out VkBuffer buffer, out VkDeviceMemory memory)
    {
        memory = VkDeviceMemory.Null;
        var info = new VkBufferCreateInfo { size = bytes, usage = usage, sharingMode = VkSharingMode.Exclusive };
        OverlayCheck(api.vkCreateBuffer(&info, null, out buffer));
        api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements needs);
        int type = TapMemoryType(needs.memoryTypeBits, wanted);
        if (type < 0) throw new InvalidOperationException("no suitable memory");
        var allocate = new VkMemoryAllocateInfo { allocationSize = needs.size, memoryTypeIndex = (uint)type };
        OverlayCheck(api.vkAllocateMemory(&allocate, null, out memory));
        OverlayCheck(api.vkBindBufferMemory(buffer, memory, 0));
    }

    private void FreeOverlay()
    {
        if (overlayPipeline != VkPipeline.Null) api.vkDestroyPipeline(overlayPipeline);
        if (overlayLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(overlayLayout);
        if (overlayPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(overlayPool);
        if (overlaySetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(overlaySetLayout);
        if (overlayFence != VkFence.Null) api.vkDestroyFence(overlayFence, null);
        foreach (VkBuffer buffer in new[] { overlayStaging, overlayPixels, overlayScreen })
            if (buffer != VkBuffer.Null) api.vkDestroyBuffer(buffer, null);
        foreach (VkDeviceMemory memory in new[] { overlayStagingMemory, overlayPixelsMemory, overlayScreenMemory })
            if (memory != VkDeviceMemory.Null) api.vkFreeMemory(memory, null);
        overlayPipeline = VkPipeline.Null; overlayLayout = VkPipelineLayout.Null; overlayPool = VkDescriptorPool.Null;
        overlaySetLayout = VkDescriptorSetLayout.Null; overlayFence = VkFence.Null;
        overlayStaging = overlayPixels = overlayScreen = VkBuffer.Null;
        overlayStagingMemory = overlayPixelsMemory = overlayScreenMemory = VkDeviceMemory.Null;
        overlayMapped = null;
        overlayWidth = overlayHeight = 0;
        overlayUpload = overlayRecorded = overlayBusy = false;
        overlayVersion = -1;
    }

    // After the renderer has quiesced (Dispose).
    private void ReleaseOverlay()
    {
        MetricsOverlay.Detach(this);
        if (api != null) FreeOverlay();
        overlayUsable = overlayFailed = false;
    }
}
