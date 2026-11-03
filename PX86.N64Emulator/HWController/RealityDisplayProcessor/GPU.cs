using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;
using Vortice.Vulkan;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class RDPVulkan
    {
        private const uint OutputWidth = 1024, OutputHeight = 512;
        // One GPU-resident coverage/depth-delta entry per 16-bit RDRAM location.
        // Each draw invocation owns a packed 32-bit color word, so its two
        // coverage entries cannot race with another invocation.
        private const ulong CoverageSize = RAM.RDRAMSize / 2 * sizeof(uint);
        private VkBuffer rdramBuffer;
        private VkDeviceMemory rdramMemory;
        private VkImage outputImage;
        private VkImageView outputView;
        private VkDeviceMemory outputMemory;
        private VkImageLayout outputLayout = VkImageLayout.Undefined;
        private VkDescriptorSetLayout setLayout;
        private VkDescriptorPool descriptorPool;
        private VkDescriptorSet descriptorSet;
        private VkPipelineLayout pipelineLayout;
        private VkPipeline viPipeline;
        private VkPipeline rdpTilePipeline;
        private VkPipeline enhancedTilePipeline;
        private VkPipeline rdpLoadPipeline;
        // Decoded operations: DPC writes them into a host staging slot; a
        // submission copies them to the device-local operation buffer that
        // the RDP passes read. TMEM versions are device-local only.
        private const ulong OperationBytes = (ulong)DPC.MaximumOperations * 512;
        private const ulong VersionBytes = (ulong)DPC.MaximumOperations * 4096;
        private VkBuffer operationBuffer;
        private VkDeviceMemory operationMemory;
        private VkBuffer versionBuffer;
        private VkDeviceMemory versionMemory;
        private VkBuffer stagingBuffer;
        private VkDeviceMemory stagingMemory;
        private byte* stagingMapped;
        private VkBuffer tmemBuffer;
        private VkDeviceMemory tmemMemory;
        private VkBuffer coverageBuffer;
        private VkDeviceMemory coverageMemory;
        private VkBuffer coverageReadbackBuffer;
        private VkDeviceMemory coverageReadbackMemory;
        private bool coverageInitialized;
        private VkBuffer tmemReadbackBuffer;
        private VkDeviceMemory tmemReadbackMemory;
        private bool tmemInitialized;
        private uint scanoutWidth, scanoutHeight;
        // The previous field's first line (VVideo start): interlaced fields alternate it.
        private uint lastFieldStart;
        // The Y step the VI pass sampled with (halved when weaving interlaced fields).
        private uint scanoutStepY;
        private bool srgbPresentation;

        [StructLayout(LayoutKind.Sequential)]
        private struct VIParameters
        {
            public uint Width, Height, Origin, Stride;
            public uint Control, XScale, YScale, SrgbPresentation, RenderScale;
            public float RenderFactor;
        }


        [StructLayout(LayoutKind.Sequential)]
        private struct BlitRegion
        {
            public VkImageSubresourceLayers Source;
            public VkOffset3D SourceStart, SourceEnd;
            public VkImageSubresourceLayers Destination;
            public VkOffset3D DestinationStart, DestinationEnd;
        }

        private int ImportRDRAM()
        {
            var external = new VkExternalMemoryBufferCreateInfo
            {
                handleTypes = VkExternalMemoryHandleTypeFlags.HostAllocationEXT
            };
            var info = new VkBufferCreateInfo
            {
                pNext = &external, size = RAM.RDRAMSize,
                usage = VkBufferUsageFlags.StorageBuffer,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in info, out rdramBuffer);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan RDRAM buffer creation failed: {result}.";
                return -2;
            }

            api.vkGetBufferMemoryRequirements(rdramBuffer, out VkMemoryRequirements requirements);
            if (requirements.size != RAM.RDRAMSize)
            {
                ErrorContext = $"N64 Vulkan RDRAM import needs {requirements.size} bytes; the shared backing is {RAM.RDRAMSize} bytes.";
                return -2;
            }
            var hostProperties = new VkMemoryHostPointerPropertiesEXT();
            result = api.vkGetMemoryHostPointerPropertiesEXT(VkExternalMemoryHandleTypeFlags.HostAllocationEXT, RAM.RDRAMPtr, &hostProperties);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan RDRAM host-pointer query failed: {result}.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
            uint typeBits = requirements.memoryTypeBits & hostProperties.memoryTypeBits;
            uint memoryType = uint.MaxValue;
            const VkMemoryPropertyFlags required = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((typeBits & (1u << (int)i)) == 0 || (memory.memoryTypes[(int)i].propertyFlags & required) != required)
                    continue;
                memoryType = i;
                break;
            }
            if (memoryType == uint.MaxValue)
            {
                ErrorContext = "N64 Vulkan RDRAM import requires coherent, host-visible memory; this adapter exposes no compatible type.";
                return -2;
            }

            var dedicated = new VkMemoryDedicatedAllocateInfo { buffer = rdramBuffer };
            var import = new VkImportMemoryHostPointerInfoEXT
            {
                pNext = &dedicated,
                handleType = VkExternalMemoryHandleTypeFlags.HostAllocationEXT,
                pHostPointer = RAM.RDRAMPtr
            };
            var allocation = new VkMemoryAllocateInfo
            {
                pNext = &import, allocationSize = RAM.RDRAMSize,
                memoryTypeIndex = memoryType
            };
            result = api.vkAllocateMemory(&allocation, out rdramMemory);
            if (result == VkResult.Success)
                result = api.vkBindBufferMemory(rdramBuffer, rdramMemory, 0);
            if (result == VkResult.Success)
                return 0;

            ErrorContext = $"N64 Vulkan RDRAM import/binding failed: {result}.";
            return -2;
        }

        private int CreateOutputImage()
        {
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D(OutputWidth * (uint)renderScale, OutputHeight * (uint)renderScale, 1),
                mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
            };
            VkResult result = api.vkCreateImage(in info, out outputImage);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI image creation failed: {result}.";
                return -2;
            }

            api.vkGetImageMemoryRequirements(outputImage, out VkMemoryRequirements requirements);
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
                ErrorContext = "N64 Vulkan has no compatible device-local VI image memory.";
                return -2;
            }
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size, memoryTypeIndex = memoryType
            };
            result = api.vkAllocateMemory(&allocation, out outputMemory);
            if (result == VkResult.Success)
                result = api.vkBindImageMemory(outputImage, outputMemory, 0);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI image allocation/binding failed: {result}.";
                return -2;
            }

            var view = new VkImageViewCreateInfo
            {
                image = outputImage, viewType = VkImageViewType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            result = api.vkCreateImageView(in view, out outputView);
            if (result == VkResult.Success)
                return 0;

            ErrorContext = $"N64 Vulkan VI image view creation failed: {result}.";
            return -2;
        }

        private int CreateRDPBuffers()
        {
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
            if (CreateDeviceBuffer(memory, OperationBytes, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                    out operationBuffer, out operationMemory, "operation") < 0 ||
                CreateDeviceBuffer(memory, VersionBytes, VkBufferUsageFlags.StorageBuffer,
                    out versionBuffer, out versionMemory, "TMEM version") < 0 ||
                CreateDeviceBuffer(memory, 4096, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                    out tmemBuffer, out tmemMemory, "TMEM") < 0 ||
                CreateDeviceBuffer(memory, CoverageSize, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                    out coverageBuffer, out coverageMemory, "coverage") < 0)
                return -2;

            // Staging: one slot per command slot. DPC reads back what it decodes
            // (triangle bounds), so host-cached memory is preferred.
            var stagingInfo = new VkBufferCreateInfo
            {
                size = OperationBytes * CommandSlots, usage = VkBufferUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in stagingInfo, out stagingBuffer);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 RDP staging buffer creation failed: {result}.";
                return -2;
            }
            api.vkGetBufferMemoryRequirements(stagingBuffer, out VkMemoryRequirements stagingReq);
            const VkMemoryPropertyFlags coherent = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            uint stagingType = uint.MaxValue;
            for (int pass = 0; pass < 2 && stagingType == uint.MaxValue; pass++)
            {
                VkMemoryPropertyFlags wanted = pass == 0 ? coherent | VkMemoryPropertyFlags.HostCached : coherent;
                for (uint i = 0; i < memory.memoryTypeCount; i++)
                {
                    if ((stagingReq.memoryTypeBits & (1u << (int)i)) == 0 ||
                        (memory.memoryTypes[(int)i].propertyFlags & wanted) != wanted)
                        continue;
                    stagingType = i;
                    break;
                }
            }
            if (stagingType == uint.MaxValue)
            {
                ErrorContext = "N64 RDP staging requires coherent host-visible memory.";
                return -2;
            }
            var stagingAlloc = new VkMemoryAllocateInfo { allocationSize = stagingReq.size, memoryTypeIndex = stagingType };
            result = api.vkAllocateMemory(&stagingAlloc, out stagingMemory);
            if (result == VkResult.Success)
                result = api.vkBindBufferMemory(stagingBuffer, stagingMemory, 0);
            void* mapped = null;
            if (result == VkResult.Success)
                result = api.vkMapMemory(stagingMemory, 0, stagingReq.size, 0, &mapped);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 RDP staging memory allocation failed: {result}.";
                return -2;
            }
            stagingMapped = (byte*)mapped;
            dpc.Operations = (DPC.DrawOperation*)(stagingMapped + OperationBytes * (ulong)slot);
            dpc.OperationCount = 0;

            // The GPU owns TMEM during emulation. A small coherent readback buffer
            // is used only when a save state explicitly captures the GPU contents.
            var readbackInfo = new VkBufferCreateInfo
            {
                size = 4096, usage = VkBufferUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive
            };
            result = api.vkCreateBuffer(in readbackInfo, out tmemReadbackBuffer);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 TMEM state readback buffer creation failed: {result}.";
                return -2;
            }
            api.vkGetBufferMemoryRequirements(tmemReadbackBuffer, out VkMemoryRequirements readbackReq);
            uint readbackType = uint.MaxValue;
            VkMemoryPropertyFlags readbackFlags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((readbackReq.memoryTypeBits & (1u << (int)i)) == 0 ||
                    (memory.memoryTypes[(int)i].propertyFlags & readbackFlags) != readbackFlags)
                    continue;
                readbackType = i;
                break;
            }
            if (readbackType == uint.MaxValue)
            {
                ErrorContext = "N64 TMEM state readback requires coherent host-visible memory.";
                return -2;
            }
            var readbackAllocation = new VkMemoryAllocateInfo
            {
                allocationSize = readbackReq.size, memoryTypeIndex = readbackType
            };
            result = api.vkAllocateMemory(&readbackAllocation, out tmemReadbackMemory);
            if (result == VkResult.Success)
                result = api.vkBindBufferMemory(tmemReadbackBuffer, tmemReadbackMemory, 0);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 TMEM state readback allocation failed: {result}.";
                return -2;
            }
            var coverageReadbackInfo = new VkBufferCreateInfo
            {
                size = CoverageSize, usage = VkBufferUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive
            };
            result = api.vkCreateBuffer(in coverageReadbackInfo, out coverageReadbackBuffer);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 coverage readback buffer creation failed: {result}.";
                return -2;
            }
            api.vkGetBufferMemoryRequirements(coverageReadbackBuffer, out VkMemoryRequirements coverageReadbackReq);
            uint coverageReadbackType = uint.MaxValue;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((coverageReadbackReq.memoryTypeBits & (1u << (int)i)) != 0 &&
                    (memory.memoryTypes[(int)i].propertyFlags & readbackFlags) == readbackFlags)
                {
                    coverageReadbackType = i;
                    break;
                }
            }
            if (coverageReadbackType == uint.MaxValue)
            {
                ErrorContext = "N64 coverage state readback requires coherent host-visible memory.";
                return -2;
            }
            var coverageReadbackAlloc = new VkMemoryAllocateInfo
            {
                allocationSize = coverageReadbackReq.size, memoryTypeIndex = coverageReadbackType
            };
            result = api.vkAllocateMemory(&coverageReadbackAlloc, out coverageReadbackMemory);
            if (result == VkResult.Success)
                result = api.vkBindBufferMemory(coverageReadbackBuffer, coverageReadbackMemory, 0);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 coverage readback memory allocation failed: {result}.";
                return -2;
            }
            return 0;
        }

        private int CreateDeviceBuffer(in VkPhysicalDeviceMemoryProperties memory, ulong size, VkBufferUsageFlags usage,
            out VkBuffer buffer, out VkDeviceMemory bufferMemory, string name)
        {
            bufferMemory = VkDeviceMemory.Null;
            var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
            VkResult result = api.vkCreateBuffer(in info, out buffer);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 RDP {name} buffer creation failed: {result}.";
                return -2;
            }
            api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
            uint type = uint.MaxValue;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((requirements.memoryTypeBits & (1u << (int)i)) == 0 ||
                    (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) == 0)
                    continue;
                type = i;
                break;
            }
            if (type == uint.MaxValue)
            {
                ErrorContext = $"N64 RDP has no device-local memory type for its {name} buffer.";
                return -2;
            }
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = type };
            result = api.vkAllocateMemory(&allocation, out bufferMemory);
            if (result == VkResult.Success)
                result = api.vkBindBufferMemory(buffer, bufferMemory, 0);
            if (result == VkResult.Success)
                return 0;
            ErrorContext = $"N64 RDP {name} memory allocation failed: {result}.";
            return -2;
        }

        public void InvalidateTMEM()
        {
            tmemInitialized = false;
        }

        // Save-state transfers are explicit, fully synchronized GPU operations.
        // Normal texture storage and sampling remain entirely GPU resident.
        public bool CaptureTMEM(Span<byte> destination)
        {
            if (!initialized || destination.Length != 4096)
                return false;
            if (SubmitRDP(true) < 0)
                return false;
            if (!tmemInitialized)
            {
                destination.Clear();
                return true;
            }
            if (api.vkDeviceWaitIdle() != VkResult.Success ||
                api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None) != VkResult.Success ||
                api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success)
                return false;

            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.TransferRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            var copy = new VkBufferCopy { size = 4096 };
            api.vkCmdCopyBuffer(command, tmemBuffer, tmemReadbackBuffer, 1, &copy);
            barrier.srcStageMask = VkPipelineStageFlags2.AllTransfer;
            barrier.srcAccessMask = VkAccessFlags2.TransferWrite;
            barrier.dstStageMask = VkPipelineStageFlags2.Host;
            barrier.dstAccessMask = VkAccessFlags2.HostRead;
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success ||
                api.vkResetFences(frameFence) != VkResult.Success)
                return false;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo
            };
            if (api.vkQueueSubmit2(queue, submit, frameFence) != VkResult.Success ||
                api.vkWaitForFences(frameFence, true, ulong.MaxValue) != VkResult.Success)
                return false;
            void* mapped = null;
            if (api.vkMapMemory(tmemReadbackMemory, 0, 4096, 0, &mapped) != VkResult.Success)
                return false;
            new ReadOnlySpan<byte>(mapped, 4096).CopyTo(destination);
            api.vkUnmapMemory(tmemReadbackMemory);
            return true;
        }

        public bool RestoreTMEM(ReadOnlySpan<byte> source)
        {
            if (!initialized || source.Length != 4096)
                return false;
            if (api.vkDeviceWaitIdle() != VkResult.Success ||
                api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None) != VkResult.Success ||
                api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success)
                return false;
            fixed (byte* bytes = source)
                api.vkCmdUpdateBuffer(command, tmemBuffer, 0, 4096, bytes);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success ||
                api.vkResetFences(frameFence) != VkResult.Success)
                return false;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo
            };
            if (api.vkQueueSubmit2(queue, submit, frameFence) != VkResult.Success ||
                api.vkWaitForFences(frameFence, true, ulong.MaxValue) != VkResult.Success)
                return false;
            tmemInitialized = true;
            return true;
        }

        public void InvalidateCoverage()
        {
            coverageInitialized = false;
        }

        public bool CaptureCoverage(Span<byte> destination)
        {
            if (!initialized || destination.Length != (int)CoverageSize)
                return false;
            if (SubmitRDP(true) < 0)
                return false;
            if (!coverageInitialized)
            {
                MemoryMarshal.Cast<byte, uint>(destination).Fill(7u);
                return true;
            }
            if (api.vkDeviceWaitIdle() != VkResult.Success ||
                api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None) != VkResult.Success ||
                api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success)
                return false;

            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.TransferRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            var copy = new VkBufferCopy { size = CoverageSize };
            api.vkCmdCopyBuffer(command, coverageBuffer, coverageReadbackBuffer, 1, &copy);
            barrier.srcStageMask = VkPipelineStageFlags2.AllTransfer;
            barrier.srcAccessMask = VkAccessFlags2.TransferWrite;
            barrier.dstStageMask = VkPipelineStageFlags2.Host;
            barrier.dstAccessMask = VkAccessFlags2.HostRead;
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success ||
                api.vkResetFences(frameFence) != VkResult.Success)
                return false;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo };
            if (api.vkQueueSubmit2(queue, submit, frameFence) != VkResult.Success ||
                api.vkWaitForFences(frameFence, true, ulong.MaxValue) != VkResult.Success)
                return false;
            void* mapped = null;
            if (api.vkMapMemory(coverageReadbackMemory, 0, CoverageSize, 0, &mapped) != VkResult.Success)
                return false;
            new ReadOnlySpan<byte>(mapped, (int)CoverageSize).CopyTo(destination);
            api.vkUnmapMemory(coverageReadbackMemory);
            return true;
        }

        public bool RestoreCoverage(ReadOnlySpan<byte> source)
        {
            if (!initialized || source.Length != (int)CoverageSize)
                return false;
            if (api.vkDeviceWaitIdle() != VkResult.Success ||
                api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None) != VkResult.Success ||
                api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success)
                return false;

            // vkCmdUpdateBuffer allows only 64 KiB per operation and requires
            // four-byte aligned ranges. Copy in-order into the GPU-only buffer.
            fixed (byte* bytes = source)
            {
                for (ulong offset = 0; offset < CoverageSize; offset += 65536)
                    api.vkCmdUpdateBuffer(command, coverageBuffer, offset, 65536, bytes + (int)offset);
            }
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success ||
                api.vkResetFences(frameFence) != VkResult.Success)
                return false;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo };
            if (api.vkQueueSubmit2(queue, submit, frameFence) != VkResult.Success ||
                api.vkWaitForFences(frameFence, true, ulong.MaxValue) != VkResult.Success)
                return false;
            coverageInitialized = true;
            return true;
        }

        private int CreateVIPipeline()
        {
            var bindings = stackalloc VkDescriptorSetLayoutBinding[8];
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[3] = new VkDescriptorSetLayoutBinding
            {
                binding = 3, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[4] = new VkDescriptorSetLayoutBinding
            {
                binding = 4, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[5] = new VkDescriptorSetLayoutBinding
            {
                binding = 5, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[6] = new VkDescriptorSetLayoutBinding
            {
                binding = 6, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[7] = new VkDescriptorSetLayoutBinding
            {
                binding = 7, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 8, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layout, out setLayout);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI descriptor layout creation failed: {result}.";
                return -2;
            }

            VkDescriptorSetLayout descriptorLayout = setLayout;
            var push = new VkPushConstantRange { size = (uint)sizeof(VIParameters), stageFlags = VkShaderStageFlags.Compute };
            var pipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &descriptorLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineInfo, out pipelineLayout);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI pipeline layout creation failed: {result}.";
                return -2;
            }

            var sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 5 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 3 };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = 1, poolSizeCount = 2, pPoolSizes = sizes };
            result = api.vkCreateDescriptorPool(in pool, out descriptorPool);
            if (result == VkResult.Success)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = descriptorPool, descriptorSetCount = 1, pSetLayouts = &descriptorLayout
                };
                result = api.vkAllocateDescriptorSets(in allocation, out descriptorSet);
            }
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI descriptor allocation failed: {result}.";
                return -2;
            }

            var buffer = new VkDescriptorBufferInfo { buffer = rdramBuffer, range = RAM.RDRAMSize };
            var image = new VkDescriptorImageInfo { imageView = outputView, imageLayout = VkImageLayout.General };
            var texture = new VkDescriptorBufferInfo { buffer = tmemBuffer, range = 4096 };
            var operations = new VkDescriptorBufferInfo { buffer = operationBuffer, range = OperationBytes };
            var coverage = new VkDescriptorBufferInfo { buffer = coverageBuffer, range = CoverageSize };
            var versions = new VkDescriptorBufferInfo { buffer = versionBuffer, range = VersionBytes };
            var enhanced = new VkDescriptorImageInfo { imageView = enhancedView, imageLayout = VkImageLayout.General };
            var depth = new VkDescriptorImageInfo { imageView = enhancedDepthView, imageLayout = VkImageLayout.General };
            var writes = stackalloc VkWriteDescriptorSet[8];
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 0, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffer
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 1, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &image
            };
            writes[2] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 2, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &texture
            };
            writes[3] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 3, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &operations
            };
            writes[4] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 4, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &coverage
            };
            writes[5] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 5, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &versions
            };
            writes[6] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 6, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &enhanced
            };
            writes[7] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 7, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &depth
            };
            api.vkUpdateDescriptorSets(8, writes, 0, null);

            if (GPUShader.CompileVI(out byte[] bytecode, out string context) < 0)
            {
                ErrorContext = context;
                return -2;
            }
            fixed (byte* code = bytecode)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)bytecode.Length, pCode = (uint*)code };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule shader);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 Vulkan VI shader module creation failed: {result}.";
                    return -2;
                }
                var pipeline = new VkComputePipelineCreateInfo
                {
                    layout = pipelineLayout,
                    stage = new VkPipelineShaderStageCreateInfo
                    {
                        stage = VkShaderStageFlags.Compute, module = shader, pName = entry
                    }
                };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out viPipeline);
                api.vkDestroyShaderModule(shader);
            }
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI pipeline creation failed: {result}.";
                return -2;
            }
            if (GPUShader.CompileRDPTiles(out byte[] tileBytes, out string tileError) < 0)
            {
                ErrorContext = tileError;
                return -2;
            }
            if (CreateComputePipeline(tileBytes, out rdpTilePipeline, "tile") < 0)
                return -2;
            if (GPUShader.CompileEnhancedRDPTiles(out byte[] enhancedBytes, out string enhancedError) < 0)
            {
                ErrorContext = enhancedError;
                return -2;
            }
            if (CreateComputePipeline(enhancedBytes, out enhancedTilePipeline, "enhanced tile") < 0)
                return -2;
            if (GPUShader.CompileRDPLoads(out byte[] loadBytes, out string loadError) < 0)
            {
                ErrorContext = loadError;
                return -2;
            }
            return CreateComputePipeline(loadBytes, out rdpLoadPipeline, "texture-load");
        }

        private int CreateComputePipeline(byte[] spirv, out VkPipeline pipeline, string name)
        {
            pipeline = VkPipeline.Null;
            VkResult result;
            fixed (byte* bytes = spirv)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)bytes };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result == VkResult.Success)
                {
                    var info = new VkComputePipelineCreateInfo
                    {
                        layout = pipelineLayout,
                        stage = new VkPipelineShaderStageCreateInfo
                        {
                            stage = VkShaderStageFlags.Compute, module = module, pName = entry
                        }
                    };
                    result = api.vkCreateComputePipeline(VkPipelineCache.Null, info, out pipeline);
                    api.vkDestroyShaderModule(module);
                }
            }
            if (result == VkResult.Success)
                return 0;

            ErrorContext = $"N64 Vulkan RDP {name} pipeline creation failed: {result}.";
            return -2;
        }

        private readonly RDPSegment[] segments = new RDPSegment[DPC.MaximumOperations];
        private readonly bool[] segmentLoads = new bool[DPC.MaximumOperations];

        // Records the decoded operations in command order: per segment, the load
        // pass (TMEM loads and the TMEM versions the segment's draws sample),
        // then the tile pass over every tile of the segment's images.
        private void RecordRDP()
        {
            int count = dpc.OperationCount;
            if (count == 0)
                return;
            int segmentCount;
            fixed (RDPSegment* segmentPointer = segments)
            fixed (bool* loadPointer = segmentLoads)
                segmentCount = RDPSegments.Build(dpc.Operations, count, segmentPointer, loadPointer);

            var before = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.HostWrite | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer | VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite |
                    VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &before };
            api.vkCmdPipelineBarrier2(command, &dependency);
            var copy = new VkBufferCopy
            {
                srcOffset = OperationBytes * (ulong)slot, dstOffset = 0, size = (ulong)count * 512
            };
            api.vkCmdCopyBuffer(command, stagingBuffer, operationBuffer, 1, &copy);
            if (!tmemInitialized)
            {
                api.vkCmdFillBuffer(command, tmemBuffer, 0, 4096, 0);
                tmemInitialized = true;
            }
            if (!coverageInitialized)
            {
                // Fully covered memory on cold start; frame-to-frame coverage
                // is persistent and is never reset at a VI presentation.
                api.vkCmdFillBuffer(command, coverageBuffer, 0, CoverageSize, 7);
                coverageInitialized = true;
            }
            var uploaded = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            dependency.pMemoryBarriers = &uploaded;
            api.vkCmdPipelineBarrier2(command, &dependency);

            VkDescriptorSet set = descriptorSet;
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
            var between = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            dependency.pMemoryBarriers = &between;
            for (int s = 0; s < segmentCount; s++)
            {
                RDPSegment segment = segments[s];
                api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                    (uint)sizeof(RDPSegment), &segment);
                if (segmentLoads[s])
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpLoadPipeline);
                    api.vkCmdDispatch(command, 1, 1, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
                if (segment.TilesX != 0 && segment.TilesY != 0)
                {
                    if (renderScale > 1)
                    {
                        // Preserve the RDRAM color and depth that existed before
                        // these draws. The enhanced pass reads that prior state
                        // for blending and depth tests, then the native pass
                        // commits the hardware-visible RDRAM updates.
                        EnsureEnhancedReady();
                        RDPSegment enhancedSegment = segment;
                        // Render at the allocated integer sample lattice. Fractional
                        // presentation sizes are resolved by VI, not by changing
                        // the RDP's subpixel ownership within framebuffer words.
                        enhancedSegment.TilesX = (uint)renderScale;
                        enhancedSegment.TilesY = BitConverter.SingleToUInt32Bits((float)renderScale);
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                            (uint)sizeof(RDPSegment), &enhancedSegment);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, enhancedTilePipeline);
                        api.vkCmdDispatch(command, segment.TilesX * (uint)renderScale,
                            segment.TilesY * (uint)renderScale, 1);
                        api.vkCmdPipelineBarrier2(command, &dependency);
                    }

                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                        (uint)sizeof(RDPSegment), &segment);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpTilePipeline);
                    api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                    // The next segment requires this dependency. When this is
                    // the last segment, the next RDP upload or VI scanout
                    // supplies its own shader read/write memory dependency.
                    if (s + 1 < segmentCount)
                        api.vkCmdPipelineBarrier2(command, &dependency);
                }
            }
        }

        private void RecordVI()
        {
            if (!coverageInitialized)
            {
                api.vkCmdFillBuffer(command, coverageBuffer, 0, CoverageSize, 7u);
                var coverageReady = new VkMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = VkAccessFlags2.ShaderStorageRead
                };
                var ready = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &coverageReady };
                api.vkCmdPipelineBarrier2(command, &ready);
                coverageInitialized = true;
            }
            uint[] registers = vi.Registers;
            int horizontal = (int)(registers[VI.HVideo] & 0x3ff) - (int)((registers[VI.HVideo] >> 16) & 0x3ff);
            int vertical = (int)(registers[VI.VVideo] & 0x3ff) - (int)((registers[VI.VVideo] >> 16) & 0x3ff);
            scanoutWidth = (uint)Math.Clamp(horizontal, 1, (int)OutputWidth);
            scanoutHeight = (uint)Math.Clamp(vertical / 2, 1, (int)OutputHeight);
            uint origin = registers[VI.Origin];
            uint yScale = registers[VI.YScale];

            // Interlaced output (serrate, fields reading every other line): the fields
            // alternate their first line (VVideo start) and origin by one framebuffer line,
            // and a TV weaves them half a scanline apart. Show the whole frame -- the lower
            // field's origin back to the frame's first line, every line at half the step --
            // so both fields give the same stable picture.
            uint vStart = (registers[VI.VVideo] >> 16) & 0x3ff;
            uint stepY = yScale & 4095u;
            bool interlaced = (registers[VI.Control] & 0x40u) != 0 && stepY >= 0x800 && vStart != lastFieldStart;
            if (interlaced)
            {
                uint bytesPerPixel = (registers[VI.Control] & 3u) == 3u ? 4u : 2u;
                if (vStart > lastFieldStart)
                    origin -= registers[VI.Width] * bytesPerPixel;
                scanoutHeight = (uint)Math.Clamp(vertical, 1, (int)OutputHeight);
                yScale = (yScale & 0x0fff0000u) | (stepY / 2);
            }
            lastFieldStart = vStart;
            scanoutStepY = yScale & 4095u;
            var parameters = new VIParameters
            {
                Width = scanoutWidth, Height = scanoutHeight,
                Origin = origin, Stride = registers[VI.Width],
                Control = horizontal > 0 && vertical > 1 ? registers[VI.Control] : 0,
                XScale = registers[VI.XScale], YScale = yScale,
                SrgbPresentation = srgbPresentation ? 1u : 0u,
                RenderScale = (uint)renderScale,
                RenderFactor = renderFactor
            };

            var host = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.HostWrite | VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader, dstAccessMask = VkAccessFlags2.ShaderStorageRead
            };
            var image = new VkImageMemoryBarrier2
            {
                srcStageMask = outputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = outputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                dstStageMask = VkPipelineStageFlags2.ComputeShader, dstAccessMask = VkAccessFlags2.ShaderStorageWrite,
                oldLayout = outputLayout, newLayout = VkImageLayout.General,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                image = outputImage,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo
            {
                memoryBarrierCount = 1, pMemoryBarriers = &host,
                imageMemoryBarrierCount = 1, pImageMemoryBarriers = &image
            };
            api.vkCmdPipelineBarrier2(command, &dependency);
            EnsureEnhancedReady();
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, viPipeline);
            VkDescriptorSet set = descriptorSet;
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(VIParameters), &parameters);
            api.vkCmdDispatch(command, ((uint)MathF.Ceiling(scanoutWidth * renderFactor) + 15) / 16,
                ((uint)MathF.Ceiling(scanoutHeight * renderFactor) + 15) / 16, 1);
            // Enhanced color persists across VI frames, just like native RDRAM.
            // VI often scans a framebuffer rendered during an earlier frame.

            image.srcStageMask = VkPipelineStageFlags2.ComputeShader;
            image.srcAccessMask = VkAccessFlags2.ShaderStorageWrite;
            image.dstStageMask = VkPipelineStageFlags2.AllTransfer;
            image.dstAccessMask = VkAccessFlags2.TransferRead;
            image.oldLayout = VkImageLayout.General;
            image.newLayout = VkImageLayout.TransferSrcOptimal;
            dependency.memoryBarrierCount = 0;
            dependency.pMemoryBarriers = null;
            api.vkCmdPipelineBarrier2(command, &dependency);
            outputLayout = VkImageLayout.TransferSrcOptimal;
        }

        private void RecordPresentation(uint imageIndex)
        {
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            var barrier = new VkImageMemoryBarrier2
            {
                dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferWrite,
                oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.TransferDstOptimal,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                image = images[imageIndex], subresourceRange = range
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            var black = new VkClearColorValue(0, 0, 0, 1);
            api.vkCmdClearColorImage(command, images[imageIndex], VkImageLayout.TransferDstOptimal, &black, 1, &range);

            // Order the clear before the overlapping blit (both write the image).
            barrier.srcStageMask = VkPipelineStageFlags2.AllTransfer;
            barrier.srcAccessMask = VkAccessFlags2.TransferWrite;
            barrier.oldLayout = VkImageLayout.TransferDstOptimal;
            api.vkCmdPipelineBarrier2(command, &dependency);

            // VI scanout clocks are not framebuffer pixels: the X/Y scale registers
            // select how many native source texels the active scanout samples.
            // Determine the presentation ratio from that source, not H/V timing.
            uint stepX = vi.Registers[VI.XScale] & 4095u;
            uint stepY = scanoutStepY;
            long sourceWidth = Math.Max(1, (long)scanoutWidth * (stepX == 0 ? 1024 : stepX) / 1024);
            long sourceHeight = Math.Max(1, (long)scanoutHeight * (stepY == 0 ? 1024 : stepY) / 1024);
            int destinationWidth = width;
            int destinationHeight = height;
            if ((long)width * sourceHeight > (long)height * sourceWidth)
                destinationWidth = Math.Max(1, (int)((long)height * sourceWidth / sourceHeight));
            else
                destinationHeight = Math.Max(1, (int)((long)width * sourceHeight / sourceWidth));
            int halfScale = Volatile.Read(ref outputHalfScale);
            if (halfScale >= 2)
            {
                int selectedWidth = (int)(sourceWidth * halfScale / 2);
                int selectedHeight = (int)(sourceHeight * halfScale / 2);
                if (selectedWidth <= width && selectedHeight <= height)
                {
                    destinationWidth = selectedWidth;
                    destinationHeight = selectedHeight;
                }
            }
            int x = (width - destinationWidth) / 2, y = (height - destinationHeight) / 2;
            int mode = Volatile.Read(ref graphicsMode);
            if (mode >= 2)
                RecordUpscaling(command, (int)MathF.Ceiling(scanoutWidth * renderFactor),
                    (int)MathF.Ceiling(scanoutHeight * renderFactor), mode);

            bool filteredNative = mode >= 2;
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceEnd = new VkOffset3D(filteredNative
                        ? (int)MathF.Ceiling(MathF.Ceiling(scanoutWidth * renderFactor) * Math.Max(UpscaleFactor, renderFactor) / renderFactor)
                        : (int)MathF.Ceiling(scanoutWidth * renderFactor),
                    filteredNative
                        ? (int)MathF.Ceiling(MathF.Ceiling(scanoutHeight * renderFactor) * Math.Max(UpscaleFactor, renderFactor) / renderFactor)
                        : (int)MathF.Ceiling(scanoutHeight * renderFactor), 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(x, y, 0),
                DestinationEnd = new VkOffset3D(x + destinationWidth, y + destinationHeight, 1)
            };
            api.vkCmdBlitImage(command, filteredNative ? upscaledImage : outputImage, VkImageLayout.TransferSrcOptimal,
                images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region,
                mode == 0 ? VkFilter.Nearest : VkFilter.Linear);

            barrier.dstStageMask = VkPipelineStageFlags2.None;
            barrier.dstAccessMask = VkAccessFlags2.None;
            barrier.newLayout = VkImageLayout.PresentSrcKHR;
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        private void ReleaseGPU()
        {
            ReleaseUpscaling();
            ReleaseEnhancedImage();
            if (enhancedTilePipeline != VkPipeline.Null) api.vkDestroyPipeline(enhancedTilePipeline);
            if (viPipeline != VkPipeline.Null) api.vkDestroyPipeline(viPipeline);
            if (rdpTilePipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpTilePipeline);
            if (rdpLoadPipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpLoadPipeline);
            if (stagingMapped != null)
            {
                // DPC decodes into its own block again.
                dpc.Operations = dpc.OwnedOperations;
                dpc.OperationCount = 0;
                api.vkUnmapMemory(stagingMemory);
                stagingMapped = null;
            }
            if (stagingBuffer != VkBuffer.Null) api.vkDestroyBuffer(stagingBuffer);
            if (stagingMemory != VkDeviceMemory.Null) api.vkFreeMemory(stagingMemory);
            if (operationBuffer != VkBuffer.Null) api.vkDestroyBuffer(operationBuffer);
            if (operationMemory != VkDeviceMemory.Null) api.vkFreeMemory(operationMemory);
            if (versionBuffer != VkBuffer.Null) api.vkDestroyBuffer(versionBuffer);
            if (versionMemory != VkDeviceMemory.Null) api.vkFreeMemory(versionMemory);
            if (tmemBuffer != VkBuffer.Null) api.vkDestroyBuffer(tmemBuffer);
            if (tmemMemory != VkDeviceMemory.Null) api.vkFreeMemory(tmemMemory);
            if (coverageBuffer != VkBuffer.Null) api.vkDestroyBuffer(coverageBuffer);
            if (coverageMemory != VkDeviceMemory.Null) api.vkFreeMemory(coverageMemory);
            if (coverageReadbackBuffer != VkBuffer.Null) api.vkDestroyBuffer(coverageReadbackBuffer);
            if (coverageReadbackMemory != VkDeviceMemory.Null) api.vkFreeMemory(coverageReadbackMemory);
            if (tmemReadbackBuffer != VkBuffer.Null) api.vkDestroyBuffer(tmemReadbackBuffer);
            if (tmemReadbackMemory != VkDeviceMemory.Null) api.vkFreeMemory(tmemReadbackMemory);
            if (descriptorPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(descriptorPool);
            if (pipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(pipelineLayout);
            if (setLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(setLayout);
            if (outputView != VkImageView.Null) api.vkDestroyImageView(outputView);
            if (outputImage != VkImage.Null) api.vkDestroyImage(outputImage);
            if (outputMemory != VkDeviceMemory.Null) api.vkFreeMemory(outputMemory);
            if (rdramBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramBuffer);
            if (rdramMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramMemory);
        }
    }
}
