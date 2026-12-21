using System;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Decode the GX tiled texture stream on Vulkan. The source buffer contains
        // the actual guest bytes; no host-side RGBA image is constructed.
        private const string TextureDecodeSource = """
            #version 450
            layout(local_size_x = 8, local_size_y = 8) in;
            layout(std430, binding = 0) readonly buffer Source { uint words[]; } source;
            layout(std430, binding = 1) writeonly buffer Destination { uint words[]; } destination;
            layout(push_constant) uniform Parameters
            {
                int width;
                int height;
                int format;
                int paletteFormat;
                int sourceOffset;
                int paletteOffset;
                int outputOffset;
                int split;
                int splitBytes;
            } pc;

            uint getByte(int address)
            {
                // The staging words retain the original host numeric GX word
                // values. Select guest byte lanes in the shader, not on the CPU.
                int relative = address - pc.sourceOffset;
                if (pc.split != 0 && relative >= 0 && relative < pc.splitBytes * 2)
                {
                    int tile = relative / 64;
                    int inTile = relative % 64;
                    address = pc.sourceOffset + (inTile / 32) * pc.splitBytes +
                        tile * 32 + (inTile % 32);
                }
                uint packed = source.words[address >> 2];
                return (packed >> uint((3 - (address & 3)) * 8)) & 255u;
            }

            uint getWord(int address)
            {
                return (getByte(address) << 8) | getByte(address + 1);
            }

            uvec3 rgb565(uint value)
            {
                uint r = value >> 11;
                uint g = (value >> 5) & 63u;
                uint b = value & 31u;
                return uvec3((r << 3) | (r >> 2), (g << 2) | (g >> 4), (b << 3) | (b >> 2));
            }

            void main()
            {
                ivec2 xy = ivec2(gl_GlobalInvocationID.xy);
                if (xy.x >= pc.width || xy.y >= pc.height) return;
                int f = pc.format;
                int bw = (f == 0 || f == 1 || f == 2 || f == 8 || f == 9 || f == 14) ? 8 : 4;
                int bh = (f == 0 || f == 8 || f == 14) ? 8 : 4;
                int tileBytes = f == 6 ? 64 : 32;
                int columns = (pc.width + bw - 1) / bw;
                int tile = pc.sourceOffset + ((xy.y / bh) * columns + xy.x / bw) * tileBytes;
                int pixel = (xy.y % bh) * bw + xy.x % bw;
                uint r = 0u, g = 0u, b = 0u, a = 255u;
                uint value = 0u;
                int colorFormat = f;

                if (f == 0 || f == 8)
                    value = (getByte(tile + pixel / 2) >> uint((1 - (pixel & 1)) * 4)) & 15u;
                else if (f == 1 || f == 2 || f == 9)
                    value = getByte(tile + pixel);
                else if (f == 3 || f == 4 || f == 5 || f == 10)
                    value = getWord(tile + pixel * 2);
                else if (f == 6)
                {
                    a = getByte(tile + pixel * 2);
                    r = getByte(tile + pixel * 2 + 1);
                    g = getByte(tile + 32 + pixel * 2);
                    b = getByte(tile + 33 + pixel * 2);
                }
                else if (f == 14)
                {
                    int offset = tile + ((xy.y & 4) + ((xy.x & 4) >> 1)) * 4;
                    uint c0 = getWord(offset);
                    uint c1 = getWord(offset + 2);
                    uvec3 first = rgb565(c0);
                    uvec3 second = rgb565(c1);
                    uint code = (getByte(offset + 4 + (xy.y & 3)) >> uint(6 - (xy.x & 3) * 2)) & 3u;
                    uvec3 c;
                    if (code == 0u) c = first;
                    else if (code == 1u) c = second;
                    else if (c0 > c1)
                        c = (code == 2u ? 5u * first + 3u * second : 3u * first + 5u * second) >> 3;
                    else
                    {
                        c = (first + second) >> 1;
                        if (code == 3u) a = 0u;
                    }
                    r = c.r;
                    g = c.g;
                    b = c.b;
                }

                if (f == 8 || f == 9 || f == 10)
                {
                    value = getWord(pc.paletteOffset + int(value & 0x3fffu) * 2);
                    colorFormat = pc.paletteFormat == 0 ? 3 : (pc.paletteFormat == 1 ? 4 : 5);
                }
                if (colorFormat == 0)
                    r = g = b = a = value * 17u;
                else if (colorFormat == 1)
                    r = g = b = a = value;
                else if (colorFormat == 2)
                {
                    r = g = b = (value & 15u) * 17u;
                    a = (value >> 4) * 17u;
                }
                else if (colorFormat == 3)
                {
                    r = g = b = value & 255u;
                    a = value >> 8;
                }
                else if (colorFormat == 4)
                {
                    uvec3 c = rgb565(value);
                    r = c.r; g = c.g; b = c.b;
                }
                else if (colorFormat == 5)
                {
                    if ((value & 0x8000u) != 0u)
                    {
                        r = (value >> 10) & 31u;
                        g = (value >> 5) & 31u;
                        b = value & 31u;
                        r = (r << 3) | (r >> 2);
                        g = (g << 3) | (g >> 2);
                        b = (b << 3) | (b >> 2);
                    }
                    else
                    {
                        a = value >> 12;
                        a = (a << 5) | (a << 2) | (a >> 1);
                        r = ((value >> 8) & 15u) * 17u;
                        g = ((value >> 4) & 15u) * 17u;
                        b = (value & 15u) * 17u;
                    }
                }
                destination.words[pc.outputOffset + xy.y * pc.width + xy.x] =
                    r | (g << 8) | (b << 16) | (a << 24);
            }
            """;

        private const int TextureDescriptorCapacity = 1024;
        private VkDescriptorSetLayout textureDecodeSetLayout;
        private VkDescriptorPool textureDecodePool;
        private VkPipelineLayout textureDecodePipelineLayout;
        private VkPipeline textureDecodePipeline;
        private int textureDescriptorCount;

        private struct TextureDecodeParameters
        {
            public int Width, Height, Format, PaletteFormat, SourceOffset, PaletteOffset, OutputOffset, Split, SplitBytes;
        }

        private int InitializeTextureDecoder()
        {
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (int i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i,
                    descriptorType = VkDescriptorType.StorageBuffer,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute
                };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layout, out textureDecodeSetLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX texture decode descriptor layout: {result}."; return -2; }
            VkDescriptorSetLayout setLayout = textureDecodeSetLayout;
            var push = new VkPushConstantRange
            {
                offset = 0,
                size = (uint)sizeof(TextureDecodeParameters),
                stageFlags = VkShaderStageFlags.Compute
            };
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineLayout, out textureDecodePipelineLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX texture decode pipeline layout: {result}."; return -2; }
            var poolSize = new VkDescriptorPoolSize
            {
                type = VkDescriptorType.StorageBuffer, descriptorCount = TextureDescriptorCapacity * 2
            };
            var pool = new VkDescriptorPoolCreateInfo
            {
                flags = VkDescriptorPoolCreateFlags.FreeDescriptorSet,
                maxSets = TextureDescriptorCapacity, poolSizeCount = 1, pPoolSizes = &poolSize
            };
            result = api.vkCreateDescriptorPool(in pool, out textureDecodePool);
            if (result != VkResult.Success) { ErrorContext = $"GX texture decode descriptor pool: {result}."; return -2; }
            if (CopyShader.Compile(TextureDecodeSource, "texture_decode", out byte[] bytecode, out string error) < 0)
            {
                ErrorContext = error;
                return -2;
            }
            fixed (byte* bytes = bytecode)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    codeSize = (nuint)bytecode.Length, pCode = (uint*)bytes
                };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success) { ErrorContext = $"GX texture decode shader: {result}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute, module = module, pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo
                {
                    stage = stage, layout = textureDecodePipelineLayout
                };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out textureDecodePipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) { ErrorContext = $"GX texture decode pipeline: {result}."; return -2; }
            }
            textureDescriptorCount = 0;
            return 0;
        }

        private void ReleaseTextureDecoder()
        {
            if (textureDecodePipeline != VkPipeline.Null) api.vkDestroyPipeline(textureDecodePipeline);
            if (textureDecodePool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(textureDecodePool);
            if (textureDecodePipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(textureDecodePipelineLayout);
            if (textureDecodeSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(textureDecodeSetLayout);
            textureDecodePipeline = VkPipeline.Null;
            textureDecodePool = VkDescriptorPool.Null;
            textureDecodePipelineLayout = VkPipelineLayout.Null;
            textureDecodeSetLayout = VkDescriptorSetLayout.Null;
            textureDescriptorCount = 0;
        }

        private int DecodeTexture(VkCommandBuffer command, TextureImage texture, int sourceBytes, int paletteBytes,
            int format, int paletteFormat, int width, int height, int levels, bool split,
            ReadOnlySpan<int> starts, ReadOnlySpan<int> sizes, VkBufferImageCopy* copies)
        {
            VkDescriptorSetLayout layout = textureDecodeSetLayout;
            if (texture.DecodeSet == VkDescriptorSet.Null)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = textureDecodePool,
                    descriptorSetCount = 1, pSetLayouts = &layout
                };
                VkResult allocated = api.vkAllocateDescriptorSets(in allocation, out texture.DecodeSet);
                if (allocated != VkResult.Success) { ErrorContext = $"GX texture decode descriptor allocation: {allocated}."; return -2; }
                textureDescriptorCount++;
            }
            var encoded = new VkDescriptorBufferInfo
            {
                buffer = texture.Upload, offset = 0, range = (ulong)(sourceBytes + paletteBytes)
            };
            ulong decodedSize = copies[levels - 1].bufferOffset + (ulong)Math.Max(1, width >> (levels - 1)) * (ulong)Math.Max(1, height >> (levels - 1)) * 4UL;
            var decoded = new VkDescriptorBufferInfo
            {
                buffer = texture.Decoded, offset = 0, range = decodedSize
            };
            var writes = stackalloc VkWriteDescriptorSet[2];
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = texture.DecodeSet, dstBinding = 0,
                descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &encoded
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = texture.DecodeSet, dstBinding = 1,
                descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &decoded
            };
            api.vkUpdateDescriptorSets(2, writes, 0, null);

            // Host writes of the encoded source are visible to this submission;
            // GPU-filled sources are ordered by RecordDecodeSourceBarrier. The
            // pipeline is bound once per decode command buffer.
            VkDescriptorSet set = texture.DecodeSet;
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, textureDecodePipelineLayout,
                0, 1, &set, 0, null);
            for (int level = 0; level < levels; level++)
            {
                TextureDecodeParameters parameters = new()
                {
                    Width = Math.Max(1, width >> level), Height = Math.Max(1, height >> level),
                    Format = format, PaletteFormat = paletteFormat,
                    SourceOffset = starts[level], PaletteOffset = sourceBytes,
                    OutputOffset = (int)(copies[level].bufferOffset / 4),
                    Split = split ? 1 : 0, SplitBytes = split ? sizes[level] / 2 : 0
                };
                api.vkCmdPushConstants(command, textureDecodePipelineLayout, VkShaderStageFlags.Compute,
                    0, (uint)sizeof(TextureDecodeParameters), &parameters);
                api.vkCmdDispatch(command, (uint)((parameters.Width + 7) / 8),
                    (uint)((parameters.Height + 7) / 8), 1);
            }
            return 0;
        }

        // Texture decodes of the part being recorded go to a separate command
        // buffer submitted just ahead of the part's draws, so all of them share
        // one set of barriers and never interrupt the EFB render pass. Running
        // them before the part's earlier draws is safe: a decoded image is new,
        // or a recycled one no draw of this batch references; decode storage is
        // only rented after its last use completed; and pending-copy sources
        // were written by earlier, already submitted parts.
        private readonly VkCommandBuffer[,] decodeCommands = new VkCommandBuffer[DrawBatches, KicksPerBatch + 1];
        private VkCommandBuffer decodeCommand;
        private bool decodeOpen;
        private readonly List<(VkImage Image, VkBuffer Decoded, int Levels, int Regions)> decodeJobs = new();
        private readonly List<VkBufferImageCopy> decodeRegions = new();

        private int BeginTextureDecodes()
        {
            if (decodeOpen) return 0;
            decodeCommand = decodeCommands[drawBatch, kickCount[drawBatch]];
            VkResult result = api.vkBeginCommandBuffer(decodeCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (result != VkResult.Success) { ErrorContext = $"GX texture decode begin: {result}."; return -2; }
            decodeOpen = true;
            api.vkCmdBindPipeline(decodeCommand, VkPipelineBindPoint.Compute, textureDecodePipeline);
            return 0;
        }

        // A pending EFB copy's bytes, copied into an upload buffer, feed the decode.
        private void RecordDecodeSourceBarrier()
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader, dstAccessMask = VkAccessFlags2.ShaderStorageRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(decodeCommand, &dependency);
        }

        // Copies every decoded buffer into its image and makes the images
        // readable by the part's draws; ends the decode command buffer.
        private VkResult FinishTextureDecodes()
        {
            int count = decodeJobs.Count;
            var images = new VkImageMemoryBarrier2[count];
            for (int i = 0; i < count; i++)
                images[i] = new VkImageMemoryBarrier2
                {
                    dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferWrite,
                    oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.TransferDstOptimal,
                    srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                    image = decodeJobs[i].Image,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, (uint)decodeJobs[i].Levels, 0, 1)
                };
            var decodedWrites = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead
            };
            fixed (VkImageMemoryBarrier2* imageBarriers = images)
            fixed (VkBufferImageCopy* regions = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(decodeRegions))
            {
                var dependency = new VkDependencyInfo
                {
                    memoryBarrierCount = 1, pMemoryBarriers = &decodedWrites,
                    imageMemoryBarrierCount = (uint)count, pImageMemoryBarriers = imageBarriers
                };
                api.vkCmdPipelineBarrier2(decodeCommand, &dependency);
                for (int i = 0; i < count; i++)
                    api.vkCmdCopyBufferToImage(decodeCommand, decodeJobs[i].Decoded, decodeJobs[i].Image,
                        VkImageLayout.TransferDstOptimal, (uint)decodeJobs[i].Levels, regions + decodeJobs[i].Regions);
                for (int i = 0; i < count; i++)
                {
                    imageBarriers[i].srcStageMask = VkPipelineStageFlags2.AllTransfer;
                    imageBarriers[i].srcAccessMask = VkAccessFlags2.TransferWrite;
                    imageBarriers[i].dstStageMask = VkPipelineStageFlags2.FragmentShader;
                    imageBarriers[i].dstAccessMask = VkAccessFlags2.ShaderSampledRead;
                    imageBarriers[i].oldLayout = VkImageLayout.TransferDstOptimal;
                    imageBarriers[i].newLayout = VkImageLayout.ShaderReadOnlyOptimal;
                }
                dependency.memoryBarrierCount = 0;
                dependency.pMemoryBarriers = null;
                api.vkCmdPipelineBarrier2(decodeCommand, &dependency);
            }
            decodeJobs.Clear();
            decodeRegions.Clear();
            decodeOpen = false;
            return api.vkEndCommandBuffer(decodeCommand);
        }
    }
}
