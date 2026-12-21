using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        private const int ScalePasses = 2;
        private readonly VkImage[] scaledImages = new VkImage[ScalePasses];
        private readonly VkImageView[] scaledViews = new VkImageView[ScalePasses];
        private readonly VkDeviceMemory[] scaledMemory = new VkDeviceMemory[ScalePasses];
        private readonly VkImageLayout[] scaledLayouts = new VkImageLayout[ScalePasses];
        private readonly VkDescriptorSet[] scaleSets = new VkDescriptorSet[ScalePasses];
        private VkDescriptorSetLayout scaleSetLayout;
        private VkDescriptorPool scalePool;
        private VkPipelineLayout scalePipelineLayout;
        private VkPipeline scalePipeline;

        private int CreateScaledImage(int pass)
        {
            int scale = 2 << pass;
            var imageInfo = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D((uint)(renderWidth * scale), (uint)(renderHeight * scale), 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            VkResult created = api.vkCreateImage(in imageInfo, out scaledImages[pass]);
            if (created != VkResult.Success)
            {
                ErrorContext = $"vkCreateImage for GBA scale pass {pass} failed: {created}.";
                return -2;
            }

            api.vkGetImageMemoryRequirements(scaledImages[pass], out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (memoryType < 0)
                return memoryType;

            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)memoryType
            };
            VkResult allocated = api.vkAllocateMemory(&allocation, out scaledMemory[pass]);
            if (allocated != VkResult.Success)
            {
                ErrorContext = $"vkAllocateMemory for GBA scale pass {pass} failed: {allocated}.";
                return -2;
            }
            VkResult bound = api.vkBindImageMemory(scaledImages[pass], scaledMemory[pass], 0);
            if (bound != VkResult.Success)
            {
                ErrorContext = $"vkBindImageMemory for GBA scale pass {pass} failed: {bound}.";
                return -2;
            }

            var viewInfo = new VkImageViewCreateInfo
            {
                image = scaledImages[pass],
                viewType = VkImageViewType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            VkResult viewed = api.vkCreateImageView(in viewInfo, out scaledViews[pass]);
            if (viewed != VkResult.Success)
            {
                ErrorContext = $"vkCreateImageView for GBA scale pass {pass} failed: {viewed}.";
                return -2;
            }

            scaledLayouts[pass] = VkImageLayout.Undefined;
            return 0;
        }

        private int InitializeScaling()
        {
            for (int pass = 0; pass < ScalePasses; pass++)
            {
                int result = CreateScaledImage(pass);
                if (result < 0)
                    return result;
            }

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
            var setInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult created = api.vkCreateDescriptorSetLayout(in setInfo, out scaleSetLayout);
            if (created != VkResult.Success)
            {
                ErrorContext = $"vkCreateDescriptorSetLayout for GBA scaling failed: {created}.";
                return -2;
            }

            var constant = new VkPushConstantRange { offset = 0, size = 12, stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout setLayout = scaleSetLayout;
            var pipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &constant
            };
            created = api.vkCreatePipelineLayout(in pipelineInfo, out scalePipelineLayout);
            if (created != VkResult.Success)
            {
                ErrorContext = $"vkCreatePipelineLayout for GBA scaling failed: {created}.";
                return -2;
            }

            var poolSize = new VkDescriptorPoolSize
            {
                type = VkDescriptorType.StorageImage,
                descriptorCount = ScalePasses * 2
            };
            var poolInfo = new VkDescriptorPoolCreateInfo
            {
                maxSets = ScalePasses,
                poolSizeCount = 1,
                pPoolSizes = &poolSize
            };
            created = api.vkCreateDescriptorPool(in poolInfo, out scalePool);
            if (created != VkResult.Success)
            {
                ErrorContext = $"vkCreateDescriptorPool for GBA scaling failed: {created}.";
                return -2;
            }

            for (int pass = 0; pass < ScalePasses; pass++)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = scalePool,
                    descriptorSetCount = 1,
                    pSetLayouts = &setLayout
                };
                created = api.vkAllocateDescriptorSets(in allocation, out scaleSets[pass]);
                if (created != VkResult.Success)
                {
                    ErrorContext = $"vkAllocateDescriptorSets for GBA scaling failed: {created}.";
                    return -2;
                }
            }

            UpdateScalingDescriptors();

            int compiled = GPUShader.CompileEnhanced(out byte[] bytecode, out string context);
            if (compiled < 0)
            {
                ErrorContext = context;
                return compiled;
            }

            fixed (byte* code = bytecode)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    codeSize = (nuint)bytecode.Length,
                    pCode = (uint*)code
                };
                created = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (created != VkResult.Success)
                {
                    ErrorContext = $"vkCreateShaderModule for GBA scaling failed: {created}.";
                    return -2;
                }

                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = module,
                    pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = scalePipelineLayout };
                VkResult built = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out scalePipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (built != VkResult.Success)
                {
                    ErrorContext = $"vkCreateComputePipeline for GBA scaling failed: {built}.";
                    return -2;
                }
            }

            return 0;
        }

        private void RecordScaling(VkCommandBuffer command)
        {
            Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);

            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, scalePipeline);

            for (int pass = 0; pass < ScalePasses; pass++)
            {
                VkImageLayout previous = scaledLayouts[pass];
                Transition(command, scaledImages[pass], previous, VkImageLayout.General,
                    previous == VkImageLayout.Undefined ? VkPipelineStageFlags2.None :
                    previous == VkImageLayout.TransferSrcOptimal ? VkPipelineStageFlags2.AllTransfer : VkPipelineStageFlags2.ComputeShader,
                    previous == VkImageLayout.Undefined ? VkAccessFlags2.None :
                    previous == VkImageLayout.TransferSrcOptimal ? VkAccessFlags2.TransferRead : VkAccessFlags2.ShaderStorageRead,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
                scaledLayouts[pass] = VkImageLayout.General;

                if (pass != 0)
                {
                    Transition(command, scaledImages[pass - 1], VkImageLayout.General, VkImageLayout.General,
                        VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                        VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
                }

                VkDescriptorSet set = scaleSets[pass];
                api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, scalePipelineLayout, 0, 1, &set, 0, null);
                int inputWidth = renderWidth << pass;
                int inputHeight = renderHeight << pass;
                int* dimensions = stackalloc int[3] { inputWidth, inputHeight, pass };
                api.vkCmdPushConstants(command, scalePipelineLayout, VkShaderStageFlags.Compute, 0, 12, dimensions);
                api.vkCmdDispatch(command, (uint)((inputWidth * 2 + 15) / 16), (uint)((inputHeight * 2 + 15) / 16), 1);
            }

            Transition(command, scaledImages[1], VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            scaledLayouts[1] = VkImageLayout.TransferSrcOptimal;
        }

        private void UpdateScalingDescriptors()
        {
            for (int pass = 0; pass < ScalePasses; pass++)
            {
                var source = new VkDescriptorImageInfo
                {
                    imageView = pass == 0 ? gpuOutputView : scaledViews[0],
                    imageLayout = VkImageLayout.General
                };
                var destination = new VkDescriptorImageInfo
                {
                    imageView = scaledViews[pass],
                    imageLayout = VkImageLayout.General
                };
                var writes = stackalloc VkWriteDescriptorSet[2];
                writes[0] = new VkWriteDescriptorSet
                {
                    dstSet = scaleSets[pass], dstBinding = 0,
                    descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage,
                    pImageInfo = &source
                };
                writes[1] = new VkWriteDescriptorSet
                {
                    dstSet = scaleSets[pass], dstBinding = 1,
                    descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage,
                    pImageInfo = &destination
                };
                api.vkUpdateDescriptorSets(2, writes, 0, null);
            }
        }

        private void ReleaseScaledImages()
        {
            for (int pass = 0; pass < ScalePasses; pass++)
            {
                if (scaledViews[pass] != VkImageView.Null)
                    api.vkDestroyImageView(scaledViews[pass]);
                if (scaledImages[pass] != VkImage.Null)
                    api.vkDestroyImage(scaledImages[pass]);
                if (scaledMemory[pass] != VkDeviceMemory.Null)
                    api.vkFreeMemory(scaledMemory[pass]);
                scaledViews[pass] = VkImageView.Null;
                scaledImages[pass] = VkImage.Null;
                scaledMemory[pass] = VkDeviceMemory.Null;
                scaledLayouts[pass] = VkImageLayout.Undefined;
            }
        }

        private int CreateScaledImages()
        {
            for (int pass = 0; pass < ScalePasses; pass++)
            {
                int result = CreateScaledImage(pass);
                if (result < 0)
                    return result;
            }
            UpdateScalingDescriptors();
            return 0;
        }

        private void ReleaseScaling()
        {
            if (scalePipeline != VkPipeline.Null)
                api.vkDestroyPipeline(scalePipeline);
            if (scalePool != VkDescriptorPool.Null)
                api.vkDestroyDescriptorPool(scalePool);
            if (scalePipelineLayout != VkPipelineLayout.Null)
                api.vkDestroyPipelineLayout(scalePipelineLayout);
            if (scaleSetLayout != VkDescriptorSetLayout.Null)
                api.vkDestroyDescriptorSetLayout(scaleSetLayout);

            ReleaseScaledImages();
        }
    }
}
