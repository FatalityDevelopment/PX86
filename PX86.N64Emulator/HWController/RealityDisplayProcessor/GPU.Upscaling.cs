using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class RDPVulkan
    {
        // Output enhancement does not modify emulated VRAM or the native framebuffer.
        private const int UpscaleFactor = 4;
        private VkImage upscaledImage;
        private VkImageView upscaledView;
        private VkDeviceMemory upscaledMemory;
        private VkImageLayout upscaledLayout = VkImageLayout.Undefined;
        private VkDescriptorSetLayout upscaledSetLayout;
        private VkDescriptorPool upscaledPool;
        private VkDescriptorSet upscaledSet;
        private VkPipelineLayout upscaledPipelineLayout;
        private VkPipeline upscaledPipeline;

        private int CreateUpscaledImage()
        {
            var imageInfo = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D(OutputWidth * (uint)Math.Max(UpscaleFactor, renderScale),
                    OutputHeight * (uint)Math.Max(UpscaleFactor, renderScale), 1),
                mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
            };
            VkResult result = api.vkCreateImage(in imageInfo, out upscaledImage);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement image allocation failed: {result}.";
                return -2;
            }
            api.vkGetImageMemoryRequirements(upscaledImage, out VkMemoryRequirements requirements);
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
            uint memoryType = uint.MaxValue;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((requirements.memoryTypeBits & (1u << (int)i)) == 0 ||
                    (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) == 0)
                    continue;
                memoryType = i;
                break;
            }
            if (memoryType == uint.MaxValue)
            {
                ErrorContext = "N64 Vulkan has no compatible enhancement image memory.";
                return -2;
            }
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)memoryType };
            result = api.vkAllocateMemory(&allocation, out upscaledMemory);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement image memory allocation failed: {result}.";
                return -2;
            }
            result = api.vkBindImageMemory(upscaledImage, upscaledMemory, 0);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement image bind failed: {result}.";
                return -2;
            }
            var view = new VkImageViewCreateInfo
            {
                image = upscaledImage, viewType = VkImageViewType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            result = api.vkCreateImageView(in view, out upscaledView);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement image view failed: {result}.";
                return -2;
            }

            var input = new VkDescriptorImageInfo { imageView = outputView, imageLayout = VkImageLayout.General };
            var output = new VkDescriptorImageInfo { imageView = upscaledView, imageLayout = VkImageLayout.General };
            var writes = stackalloc VkWriteDescriptorSet[2];
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = upscaledSet, dstBinding = 0, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &input
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = upscaledSet, dstBinding = 1, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &output
            };
            api.vkUpdateDescriptorSets(2, writes, 0, null);
            return 0;
        }

        private int InitializeUpscaling()
        {
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layoutInfo, out upscaledSetLayout);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement descriptor layout failed: {result}.";
                return -2;
            }
            VkDescriptorSetLayout layout = upscaledSetLayout;
            var constant = new VkPushConstantRange { offset = 0, size = 16, stageFlags = VkShaderStageFlags.Compute };
            var pipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &layout,
                pushConstantRangeCount = 1, pPushConstantRanges = &constant
            };
            result = api.vkCreatePipelineLayout(in pipelineInfo, out upscaledPipelineLayout);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement pipeline layout failed: {result}.";
                return -2;
            }
            var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 2 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &poolSize };
            result = api.vkCreateDescriptorPool(in poolInfo, out upscaledPool);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement descriptor pool failed: {result}.";
                return -2;
            }
            var descriptorInfo = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = upscaledPool, descriptorSetCount = 1, pSetLayouts = &layout
            };
            result = api.vkAllocateDescriptorSets(in descriptorInfo, out upscaledSet);
            if (result != VkResult.Success)
            {
                ErrorContext = $"Vulkan enhancement descriptor set failed: {result}.";
                return -2;
            }
            int compiled = GPUShader.CompileUpscale(out byte[] code, out string context);
            if (compiled < 0)
            {
                ErrorContext = context;
                return compiled;
            }
            fixed (byte* bytes = code)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)code.Length, pCode = (uint*)bytes };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"Vulkan enhancement shader module failed: {result}.";
                    return -2;
                }
                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute, module = module, pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = upscaledPipelineLayout };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out upscaledPipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"Vulkan enhancement compute pipeline failed: {result}.";
                    return -2;
                }
            }
            return 0;
        }

        private void RecordUpscaling(VkCommandBuffer command, int sourceWidth, int sourceHeight, int filter)
        {
            TransitionUpscale(command, outputImage, VkImageLayout.TransferSrcOptimal, VkImageLayout.General,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
            TransitionUpscale(command, upscaledImage, upscaledLayout, VkImageLayout.General,
                upscaledLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                upscaledLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
            upscaledLayout = VkImageLayout.General;

            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, upscaledPipeline);
            VkDescriptorSet set = upscaledSet;
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, upscaledPipelineLayout, 0, 1, &set, 0, null);
            float targetFactor = Math.Max(UpscaleFactor, renderFactor);
            int* parameters = stackalloc int[4] { sourceWidth, sourceHeight, filter, BitConverter.SingleToInt32Bits(renderFactor) };
            api.vkCmdPushConstants(command, upscaledPipelineLayout, VkShaderStageFlags.Compute, 0, 16, parameters);
            api.vkCmdDispatch(command, (uint)((int)MathF.Ceiling(sourceWidth * targetFactor / renderFactor) + 15) / 16,
                (uint)((int)MathF.Ceiling(sourceHeight * targetFactor / renderFactor) + 15) / 16, 1);
            TransitionUpscale(command, upscaledImage, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            upscaledLayout = VkImageLayout.TransferSrcOptimal;
            TransitionUpscale(command, outputImage, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
        }

        private void TransitionUpscale(VkCommandBuffer command, VkImage image, VkImageLayout before, VkImageLayout after,
            VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess,
            VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = sourceStage, srcAccessMask = sourceAccess,
                dstStageMask = destinationStage, dstAccessMask = destinationAccess,
                oldLayout = before, newLayout = after,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                image = image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        private void ReleaseUpscaledImage()
        {
            if (upscaledView != VkImageView.Null) api.vkDestroyImageView(upscaledView);
            if (upscaledImage != VkImage.Null) api.vkDestroyImage(upscaledImage);
            if (upscaledMemory != VkDeviceMemory.Null) api.vkFreeMemory(upscaledMemory);
            upscaledView = VkImageView.Null;
            upscaledImage = VkImage.Null;
            upscaledMemory = VkDeviceMemory.Null;
            upscaledLayout = VkImageLayout.Undefined;
        }

        private void ReleaseUpscaling()
        {
            ReleaseUpscaledImage();
            if (upscaledPipeline != VkPipeline.Null) api.vkDestroyPipeline(upscaledPipeline);
            if (upscaledPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(upscaledPool);
            if (upscaledPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(upscaledPipelineLayout);
            if (upscaledSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(upscaledSetLayout);
            upscaledPipeline = VkPipeline.Null;
            upscaledPool = VkDescriptorPool.Null;
            upscaledPipelineLayout = VkPipelineLayout.Null;
            upscaledSetLayout = VkDescriptorSetLayout.Null;
        }
    }
}
