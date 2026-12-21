using Vortice.Vulkan;
using PX86.SEGADreamcastEmulator.HWController;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // The GPU's copy of texture memory and the heap of decoded textures, both written by
    // compute: changed words are scattered into the copy, and textures are decoded from it.
    public sealed unsafe partial class DreamcastVulkan
    {
        private VkBuffer textureHeap;
        private VkDeviceMemory textureHeapMemory;
        private VkDescriptorSetLayout memorySetLayout;      // two storage buffers, compute
        private VkDescriptorPool memoryPool;
        private VkDescriptorSet decodeSet;
        private VkPipelineLayout memoryPipelineLayout;
        private VkPipeline changePipeline, decodePipeline;

        private int InitializeTextureMemory()
        {
            var bufferInfo = new VkBufferCreateInfo
            {
                size = (ulong)TextureCache.HeapWords * 4, usage = VkBufferUsageFlags.StorageBuffer, sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in bufferInfo, out textureHeap);
            if (result != VkResult.Success) return RasterFailure("texture heap", result);
            api.vkGetBufferMemoryRequirements(textureHeap, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) return type;
            var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocate, out textureHeapMemory);
            if (result == VkResult.Success) result = api.vkBindBufferMemory(textureHeap, textureHeapMemory, 0);
            if (result != VkResult.Success) return RasterFailure("texture heap memory", result);

            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
                };
            var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            result = api.vkCreateDescriptorSetLayout(in layoutInfo, out memorySetLayout);
            if (result != VkResult.Success) return RasterFailure("memory descriptor layout", result);
            VkDescriptorSetLayout setLayout = memorySetLayout;
            var push = new VkPushConstantRange { offset = 0, size = 16, stageFlags = VkShaderStageFlags.Compute };
            var pipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineInfo, out memoryPipelineLayout);
            if (result != VkResult.Success) return RasterFailure("memory pipeline layout", result);
            var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 1, pPoolSizes = &poolSize };
            result = api.vkCreateDescriptorPool(in poolInfo, out memoryPool);
            if (result != VkResult.Success) return RasterFailure("memory descriptor pool", result);
            var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = memoryPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            result = api.vkAllocateDescriptorSets(in allocation, out decodeSet);
            if (result != VkResult.Success) return RasterFailure("memory descriptor set", result);
            WriteStorageBuffer(decodeSet, 0, gpuStateBuffers[0], (ulong)GPUInputBytes);
            WriteStorageBuffer(decodeSet, 1, textureHeap, (ulong)TextureCache.HeapWords * 4);

            int built = BuildMemoryPipeline("memory changes", PVRRasterShaders.Changes, out changePipeline);
            return built < 0 ? built : BuildMemoryPipeline("texture decode", PVRRasterShaders.Decode, out decodePipeline);
        }

        private int BuildMemoryPipeline(string name, string source, out VkPipeline pipeline)
        {
            pipeline = VkPipeline.Null;
            int compiled = DreamcastShaders.CompileShader(source, out byte[] bytecode, out string context);
            if (compiled < 0) { ErrorContext = $"PVR {name} shader: {context}"; return compiled; }
            fixed (byte* code = bytecode)
            fixed (byte* entry = "main\0"u8)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)bytecode.Length, pCode = (uint*)code };
                VkResult result = api.vkCreateShaderModule(in info, out VkShaderModule module);
                if (result != VkResult.Success) return RasterFailure(name + " module", result);
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var create = new VkComputePipelineCreateInfo { stage = stage, layout = memoryPipelineLayout };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, create, out pipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                return result == VkResult.Success ? 0 : RasterFailure(name + " pipeline", result);
            }
        }

        private void ReleaseTextureMemory()
        {
            if (changePipeline != VkPipeline.Null) api.vkDestroyPipeline(changePipeline);
            if (decodePipeline != VkPipeline.Null) api.vkDestroyPipeline(decodePipeline);
            if (memoryPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(memoryPool);
            if (memoryPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(memoryPipelineLayout);
            if (memorySetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(memorySetLayout);
            if (textureHeap != VkBuffer.Null) api.vkDestroyBuffer(textureHeap);
            if (textureHeapMemory != VkDeviceMemory.Null) api.vkFreeMemory(textureHeapMemory);
            changePipeline = decodePipeline = VkPipeline.Null;
            memoryPool = VkDescriptorPool.Null;
            memoryPipelineLayout = VkPipelineLayout.Null;
            memorySetLayout = VkDescriptorSetLayout.Null;
            textureHeap = VkBuffer.Null;
            textureHeapMemory = VkDeviceMemory.Null;
        }

        private void ShaderMemoryBarrier(VkCommandBuffer command, VkPipelineStageFlags2 from, VkPipelineStageFlags2 to)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = from, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = to, dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        private const VkPipelineStageFlags2 ShaderStages =
            VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader;

        // Texture memory and registers as they were when the batch was made, then the textures
        // its render needs decoded from them.
        private void RecordMemory(VkCommandBuffer command, VideoBatch batch)
        {
            int decodes = batch.Kind == VideoBatch.KindRaster ? batch.DecodeCount : 0;
            if (batch.ChangedBlocks == 0 && decodes == 0) return;
            // Earlier work may still read what is replaced here.
            ShaderMemoryBarrier(command, ShaderStages, VkPipelineStageFlags2.ComputeShader);
            uint* constants = stackalloc uint[4];
            if (batch.ChangedBlocks != 0)
            {
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, changePipeline);
                VkDescriptorSet set = batch.ChangeSet;
                api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, memoryPipelineLayout, 0, 1, &set, 0, null);
                constants[0] = VideoBatch.ChangeDataStart;
                constants[1] = constants[2] = constants[3] = 0;
                api.vkCmdPushConstants(command, memoryPipelineLayout, VkShaderStageFlags.Compute, 0, 16, constants);
                api.vkCmdDispatch(command, (uint)batch.ChangedBlocks, 1, 1);
                ShaderMemoryBarrier(command, VkPipelineStageFlags2.ComputeShader, ShaderStages);
                Interlocked.Add(ref uploadedWords, (long)batch.ChangedBlocks * VideoChanges.BlockWords);
            }
            if (decodes != 0)
            {
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, decodePipeline);
                VkDescriptorSet set = decodeSet;
                api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, memoryPipelineLayout, 0, 1, &set, 0, null);
                fixed (uint* list = batch.Decodes)
                    for (int i = 0; i < decodes; i++)
                    {
                        uint* decode = list + i * TextureCache.DecodeWords;
                        api.vkCmdPushConstants(command, memoryPipelineLayout, VkShaderStageFlags.Compute, 0, 16, decode);
                        uint format = (decode[1] >> 27) & 7, width = 8u << (int)((decode[0] >> 3) & 7), height = 8u << (int)(decode[0] & 7);
                        // One invocation per heap word: two 16-bit texels, or one.
                        api.vkCmdDispatch(command, TextureCache.FullWordTexel(format) ? width / 4 : width / 8, height / 8, 1);
                    }
                ShaderMemoryBarrier(command, VkPipelineStageFlags2.ComputeShader, ShaderStages);
            }
        }
    }
}
