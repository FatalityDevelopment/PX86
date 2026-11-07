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
        // CPU-visible RDRAM remains authoritative at every synchronous DP completion.
        // If external host memory is not device-local, rasterize against a temporary
        // GPU-local copy and return its results to the imported backing in queue order.
        private VkBuffer rdramLocalBuffer;
        private VkDeviceMemory rdramLocalMemory;
        private bool rdramImportedDeviceLocal;
        private bool rdramTransferSupported;
        private bool rdramLocalEnabled;
        // Only the four-byte words touched by decoded drawing spans are returned
        // to CPU-visible memory. Each partial row is a separate interval;
        // merging the first and last pixel into one range overwrites untouched
        // guest RAM between those rows.
        // VkBufferCopy offsets and lengths are four-byte aligned.
        private const int RDRAMWritebackShift = 2;
        private const uint RDRAMWritebackBytes = 1u << RDRAMWritebackShift;
        // Most framebuffer commands cover whole rows or narrow rectangles.
        // Buffers grow only when a submission needs more row intervals; their
        // storage is reused on subsequent submissions, with no per-row objects.
        private ulong[] rdramWritebackIntervals = new ulong[DPC.MaximumOperations * 2];
        private VkBufferCopy[] rdramWritebackRegions = new VkBufferCopy[DPC.MaximumOperations * 2];
        private ulong[] rdramUploadIntervals = new ulong[DPC.MaximumOperations * 3];
        private VkBufferCopy[] rdramUploadRegions = new VkBufferCopy[DPC.MaximumOperations * 3];
        private VkDescriptorSet rdpDescriptorSet;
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
        private VkPipeline rdpFillPipeline;
        private VkPipeline enhancedFillPipeline;
        private VkPipeline enhancedTilePipeline;
        private VkPipeline rdpLoadPipeline;
        // Decoded operations: DPC writes them into a host staging slot; a
        // submission copies them to the device-local operation buffer that
        // the RDP passes read. TMEM versions are device-local only.
        private const ulong OperationBytes = (ulong)DPC.MaximumOperations * 512;
        // Each native tile has an ordered list of the segment's draws. The
        // enhanced subtiles reuse that same list rather than scanning the full
        // segment independently. The original shader remains the overflow path.
        private const ulong BinBytes = 4UL * 1024 * 1024;
        private const ulong SlotBytes = OperationBytes + BinBytes;
        private const int BinWordCapacity = (int)(BinBytes / sizeof(uint));
        private VkBuffer tileBinBuffer;
        private VkDeviceMemory tileBinMemory;
        private readonly uint[] tileBinCounts = new uint[128 * 128];
        private readonly uint[] tileBinCursors = new uint[128 * 128];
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
            var hostProperties = new VkMemoryHostPointerPropertiesEXT();
            VkResult result = api.vkGetMemoryHostPointerPropertiesEXT(
                VkExternalMemoryHandleTypeFlags.HostAllocationEXT, RAM.RDRAMPtr, &hostProperties);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan RDRAM host-pointer query failed: {result}.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
            const VkMemoryPropertyFlags required = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            // Prefer a transfer-capable import for GPU-local rasterization. If
            // its external-memory properties differ, retain the original direct
            // host-coherent storage import rather than disabling the renderer.
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool transfers = attempt == 0;
                var info = new VkBufferCreateInfo
                {
                    pNext = &external, size = RAM.RDRAMSize,
                    usage = transfers ? VkBufferUsageFlags.StorageBuffer |
                        VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst : VkBufferUsageFlags.StorageBuffer,
                    sharingMode = VkSharingMode.Exclusive
                };
                result = api.vkCreateBuffer(in info, out rdramBuffer);
                if (result != VkResult.Success)
                    continue;
                api.vkGetBufferMemoryRequirements(rdramBuffer, out VkMemoryRequirements requirements);
                uint types = requirements.memoryTypeBits & hostProperties.memoryTypeBits;
                uint selected = uint.MaxValue;
                if (requirements.size == RAM.RDRAMSize)
                {
                    // On UMA architectures a directly imported device-local
                    // pointer avoids the copies entirely.
                    for (int pass = 0; pass < 2 && selected == uint.MaxValue; pass++)
                    {
                        VkMemoryPropertyFlags wanted = pass == 0 ? required | VkMemoryPropertyFlags.DeviceLocal : required;
                        for (uint i = 0; i < memory.memoryTypeCount; i++)
                        {
                            if ((types & (1u << (int)i)) == 0 ||
                                (memory.memoryTypes[(int)i].propertyFlags & wanted) != wanted)
                                continue;
                            selected = i;
                            break;
                        }
                    }
                }
                if (selected != uint.MaxValue)
                {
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
                        memoryTypeIndex = selected
                    };
                    result = api.vkAllocateMemory(&allocation, out rdramMemory);
                    if (result == VkResult.Success)
                        result = api.vkBindBufferMemory(rdramBuffer, rdramMemory, 0);
                    if (result == VkResult.Success)
                    {
                        rdramImportedDeviceLocal = (memory.memoryTypes[(int)selected].propertyFlags &
                            VkMemoryPropertyFlags.DeviceLocal) != 0;
                        rdramTransferSupported = transfers;
                        return 0;
                    }
                    if (rdramMemory != VkDeviceMemory.Null)
                    {
                        api.vkFreeMemory(rdramMemory);
                        rdramMemory = VkDeviceMemory.Null;
                    }
                }
                api.vkDestroyBuffer(rdramBuffer);
                rdramBuffer = VkBuffer.Null;
            }
            ErrorContext = $"N64 Vulkan RDRAM coherent host import failed: {result}.";
            return -2;
        }

        private void CreateLocalRDRAM(in VkPhysicalDeviceMemoryProperties memory)
        {
            if (rdramImportedDeviceLocal || !rdramTransferSupported)
                return;

            var info = new VkBufferCreateInfo
            {
                size = RAM.RDRAMSize,
                usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in info, out rdramLocalBuffer);
            if (result != VkResult.Success)
                return;
            api.vkGetBufferMemoryRequirements(rdramLocalBuffer, out VkMemoryRequirements requirements);
            uint type = uint.MaxValue;
            for (uint i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((requirements.memoryTypeBits & (1u << (int)i)) == 0 ||
                    (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) == 0)
                    continue;
                type = i;
                break;
            }
            if (type != uint.MaxValue)
            {
                var allocation = new VkMemoryAllocateInfo
                {
                    allocationSize = requirements.size, memoryTypeIndex = type
                };
                result = api.vkAllocateMemory(&allocation, out rdramLocalMemory);
                if (result == VkResult.Success)
                    result = api.vkBindBufferMemory(rdramLocalBuffer, rdramLocalMemory, 0);
                if (result == VkResult.Success)
                {
                    rdramLocalEnabled = true;
                    return;
                }
            }
            // Device-local backing is an optional capability, not a new
            // requirement: fall back to the original coherent import.
            if (rdramLocalMemory != VkDeviceMemory.Null)
            {
                api.vkFreeMemory(rdramLocalMemory);
                rdramLocalMemory = VkDeviceMemory.Null;
            }
            api.vkDestroyBuffer(rdramLocalBuffer);
            rdramLocalBuffer = VkBuffer.Null;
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
            CreateLocalRDRAM(memory);
            SystemMetrics.RdpMemoryPath = rdramLocalEnabled ? 2 : rdramImportedDeviceLocal ? 1 : 0;
            if (CreateDeviceBuffer(memory, OperationBytes, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                    out operationBuffer, out operationMemory, "operation") < 0 ||
                CreateDeviceBuffer(memory, BinBytes, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                    out tileBinBuffer, out tileBinMemory, "tile bins") < 0 ||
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
                size = SlotBytes * CommandSlots, usage = VkBufferUsageFlags.TransferSrc,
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
            dpc.Operations = (DPC.DrawOperation*)(stagingMapped + SlotBytes * (ulong)slot);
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
            var bindings = stackalloc VkDescriptorSetLayoutBinding[9];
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
            bindings[8] = new VkDescriptorSetLayoutBinding
            {
                binding = 8, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 9, pBindings = bindings };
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
            uint setCount = rdramLocalEnabled ? 2u : 1u;
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 6u * setCount };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 3u * setCount };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = setCount, poolSizeCount = 2, pPoolSizes = sizes };
            result = api.vkCreateDescriptorPool(in pool, out descriptorPool);
            if (result == VkResult.Success)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = descriptorPool, descriptorSetCount = 1, pSetLayouts = &descriptorLayout
                };
                result = api.vkAllocateDescriptorSets(in allocation, out descriptorSet);
                if (result == VkResult.Success && rdramLocalEnabled)
                    result = api.vkAllocateDescriptorSets(in allocation, out rdpDescriptorSet);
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
            var bins = new VkDescriptorBufferInfo { buffer = tileBinBuffer, range = BinBytes };
            var enhanced = new VkDescriptorImageInfo { imageView = enhancedView, imageLayout = VkImageLayout.General };
            var depth = new VkDescriptorImageInfo { imageView = enhancedDepthView, imageLayout = VkImageLayout.General };
            var writes = stackalloc VkWriteDescriptorSet[9];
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
            writes[8] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 8, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &bins
            };
            api.vkUpdateDescriptorSets(9, writes, 0, null);
            if (rdramLocalEnabled)
            {
                // The two compatible sets differ only in binding 0: RDP and
                // TMEM-load shaders access GPU-local RDRAM, while VI always
                // scans the CPU-visible RDRAM containing the completed writes.
                var localBuffer = new VkDescriptorBufferInfo { buffer = rdramLocalBuffer, range = RAM.RDRAMSize };
                writes[0].pBufferInfo = &localBuffer;
                for (int binding = 0; binding < 9; binding++)
                    writes[binding].dstSet = rdpDescriptorSet;
                api.vkUpdateDescriptorSets(9, writes, 0, null);
            }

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
            if (GPUShader.CompileRDPFills(out byte[] fillBytes, out string fillError) < 0)
            {
                ErrorContext = fillError;
                return -2;
            }
            if (CreateComputePipeline(fillBytes, out rdpFillPipeline, "native fill") < 0)
                return -2;
            if (GPUShader.CompileEnhancedRDPFills(out byte[] enhancedFillBytes, out string enhancedFillError) < 0)
            {
                ErrorContext = enhancedFillError;
                return -2;
            }
            if (CreateComputePipeline(enhancedFillBytes, out enhancedFillPipeline, "enhanced fill") < 0)
                return -2;
            if (GPUShader.CompileEnhancedRDPTiles(rdramLocalEnabled, out byte[] enhancedBytes, out string enhancedError) < 0)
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

        private readonly bool[] nativeFillSegments = new bool[DPC.MaximumOperations];
        private readonly RDPSegment[] segments = new RDPSegment[DPC.MaximumOperations];
        private readonly bool[] segmentLoads = new bool[DPC.MaximumOperations];

        // Conservatively reject a triangle from tiles outside its edge-walker's
        // horizontal range for this tile row. The decoder's bounding rectangle
        // encloses the whole triangle, but long diagonal triangles occupy only
        // a small part of that rectangle at any particular Y.
        //
        // The RDP evaluates XH from YH, XM from YH and XL from YM, all in
        // quarter-scanline steps. Extremes of each linear edge occur at its
        // interval endpoints; taking both edges' extremes keeps the test valid
        // for either flip direction. Four extra pixels and one extra scanline
        // preserve subpixel coverage, aligned 16-bit pixel pairs and the
        // odd-width row-wrap behavior (which is handled separately below).
        private static void TriangleTileRange(ref DPC.DrawOperation op, uint tileY,
            out uint firstTile, out uint endTile)
        {
            firstTile = 0;
            endTile = 128;
            int yh = op.YH;
            int ym = op.YM;
            int yl = op.YL;
            int start = Math.Max(yh, (int)(tileY * RDPSegments.TileHeight * 4) - 4);
            int end = Math.Min(yl, (int)((tileY + 1) * RDPSegments.TileHeight * 4) + 4);
            if (end <= start)
            {
                firstTile = endTile = 0;
                return;
            }
            int baseY = yh & ~3;
            long xh = op.XH;
            long xm = op.XM;
            long xl = op.XL;
            long dxh = op.DxH;
            long dxm = op.DxM;
            long dxl = op.DxL;
            long min = Math.Min(xh + (start - baseY) * dxh,
                xh + (end - 1 - baseY) * dxh);
            long max = Math.Max(xh + (start - baseY) * dxh,
                xh + (end - 1 - baseY) * dxh);
            int middleEnd = Math.Min(end, ym);
            if (start < middleEnd)
            {
                long a = xm + (start - baseY) * dxm;
                long b = xm + (middleEnd - 1 - baseY) * dxm;
                min = Math.Min(min, Math.Min(a, b));
                max = Math.Max(max, Math.Max(a, b));
            }
            int lowerStart = Math.Max(start, ym);
            if (lowerStart < end)
            {
                long a = xl + (lowerStart - ym) * dxl;
                long b = xl + (end - 1 - ym) * dxl;
                min = Math.Min(min, Math.Min(a, b));
                max = Math.Max(max, Math.Max(a, b));
            }
            // The shader performs signed 32-bit edge arithmetic. If a
            // malformed command would overflow that range, preserve the
            // original shader path instead of predicting a different wrap.
            if (min < int.MinValue || max > int.MaxValue)
                return;
            long minPixel = (min >> 16) - 4;
            long maxPixel = (max >> 16) + 5;
            firstTile = (uint)Math.Clamp(minPixel / RDPSegments.TileWidth, 0L, 128L);
            endTile = (uint)Math.Clamp(
                (maxPixel + RDPSegments.TileWidth - 1) / RDPSegments.TileWidth, 0L, 128L);
        }

        // A framebuffer fill requires no texture, combiner or blender shader.
        // Restrict the path to aligned whole pixel pairs so each invocation
        // owns its native RDRAM and coverage words. Native 1x keeps the proven
        // 16-bit path; enhanced fills also support aligned 32-bit images.
        // Other segments retain the original rasterizer.
        private bool AlignedFillSegment(in RDPSegment segment, bool loads)
        {
            if (loads || segment.First >= segment.End)
                return false;
            uint address = uint.MaxValue, width = 0, size = 0;
            for (uint i = segment.First; i < segment.End; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind != DPC.OperationFill || (op.Size != 2u && (op.Size != 3u || renderScale == 1)) ||
                    op.Width == 0u || (op.Width & 1u) != 0u || (op.Address & 3u) != 0u ||
                    ((op.OtherModesHigh >> 20) & 3u) != 3u)
                    return false;
                uint left = Math.Max(op.Left, op.ScissorLeft);
                uint right = Math.Min(op.Right, Math.Min(op.ScissorRight, op.Width));
                if (left >= right || (left & 1u) != 0u || (right & 1u) != 0u ||
                    op.Top >= op.Bottom)
                    return false;
                if (address == uint.MaxValue)
                {
                    address = op.Address;
                    width = op.Width;
                    size = op.Size;
                }
                else if (address != op.Address || width != op.Width || size != op.Size)
                    return false;
            }
            return true;
        }

        // Each occupied tile gets one packed descriptor: (tile index,
        // ordered-command offset, count). GPU dispatches only these tiles;
        // empty tiles in the rectangular segment bounding box are skipped.
        // Overflow or unprofitable bins retain the original shader walk.
        private int BuildTileBins(int segmentCount)
        {
            const uint tileWidth = RDPSegments.TileWidth;
            const uint tileHeight = RDPSegments.TileHeight;
            uint* binWords = (uint*)(stagingMapped + SlotBytes * (ulong)slot + OperationBytes);
            int used = 0;
            for (int s = 0; s < segmentCount; s++)
            {
                ref RDPSegment segment = ref segments[s];
                segment.BinBase = uint.MaxValue;
                segment.BinStride = segment.TilesX;
                segment.BinTiles = 0;
                uint tileCount = segment.TilesX * segment.TilesY;
                if (tileCount == 0 || tileCount > tileBinCounts.Length)
                {
                    if (SystemMetrics.Enabled && renderScale > 1 && !nativeFillSegments[s] && tileCount != 0)
                    {
                        long groups = (long)tileCount * renderScale * renderScale;
                        long scans = groups * (segment.End - segment.First);
                        SystemMetrics.RdpEnhancedTiles += groups;
                        SystemMetrics.RdpEnhancedOriginalTiles += groups;
                        SystemMetrics.RdpEnhancedScans += scans;
                        SystemMetrics.RdpEnhancedOriginalScans += scans;
                    }
                    continue;
                }
                if (nativeFillSegments[s])
                {
                    if (SystemMetrics.Enabled)
                    {
                        SystemMetrics.RdpRectangleTiles += tileCount;
                        SystemMetrics.RdpDispatchedTiles += tileCount;
                        long commands = (long)tileCount * (segment.End - segment.First);
                        SystemMetrics.RdpRectangleCommands += commands;
                        SystemMetrics.RdpDispatchedCommands += commands;
                    }
                    continue;
                }

                int tiles = (int)tileCount;
                int active = 0;
                long entries = 0;
                Array.Clear(tileBinCounts, 0, tiles);
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int command = (int)segment.First; command < (int)segment.End; command++)
                    {
                        ref DPC.DrawOperation op = ref dpc.Operations[command];
                        if (op.Kind is not (DPC.OperationFill or DPC.OperationRectangle or DPC.OperationTriangle) ||
                            op.Size is not (2 or 3) || op.Width == 0 ||
                            op.Right <= op.Left || op.Bottom <= op.Top)
                            continue;

                        uint minX = op.Left > tileWidth ? (op.Left - tileWidth) / tileWidth : 0u;
                        uint minY = op.Top > tileHeight ? (op.Top - tileHeight) / tileHeight : 0u;
                        uint right = Math.Min(Math.Min(op.Right, op.Width), 1024u);
                        uint bodyEndX = (right + tileWidth - 1u) / tileWidth;
                        uint maxX = bodyEndX;
                        uint maxY = (Math.Min(op.Bottom, 1024u) + tileHeight - 1u) / tileHeight;
                        bool oddEdge = (op.Width & 1u) != 0 && op.Left == 0;
                        if (oddEdge)
                            maxX = Math.Max(maxX, (Math.Min(op.Width, 1024u) + tileWidth - 1u) / tileWidth);
                        minX = Math.Max(minX, segment.TileStartX);
                        minY = Math.Max(minY, segment.TileStartY);
                        maxX = Math.Min(maxX, segment.TileStartX + segment.TilesX);
                        maxY = Math.Min(maxY, segment.TileStartY + segment.TilesY);

                        // Exact coverage of DrawHitsTile's normal rectangular span.
                        // Compute its bounds once instead of re-testing every candidate
                        // tile on both the count and fill passes.
                        uint bodyStartX = Math.Max(minX, op.Left == 0 ? 0 : (op.Left - 1u) / tileWidth);
                        bodyEndX = Math.Min(bodyEndX, segment.TileStartX + segment.TilesX);
                        uint bodyStartY = Math.Max(minY, op.Top / tileHeight);

                        // The odd-width 16-bit framebuffer ownership rule can touch
                        // one extra column and one preceding row. It must remain in
                        // the bin, including when it lies outside the normal span.
                        uint edgeX = (op.Width - 1u) / tileWidth;
                        oddEdge &= edgeX >= minX && edgeX < maxX;
                        uint edgeStartY = op.Top == 0 ? 0 : (op.Top - 1u) / tileHeight;
                        uint edgeEndY = op.Bottom > 1 ? (op.Bottom - 2u) / tileHeight + 1u : 0u;
                        for (uint y = minY; y < maxY; y++)
                        {
                            int row = (int)((y - segment.TileStartY) * segment.TilesX);
                            uint triangleFirst = 0, triangleEnd = 128;
                            if (op.Kind == DPC.OperationTriangle)
                                TriangleTileRange(ref op, y, out triangleFirst, out triangleEnd);
                            if (y >= bodyStartY)
                            {
                                for (uint x = Math.Max(bodyStartX, triangleFirst);
                                    x < Math.Min(bodyEndX, triangleEnd); x++)
                                {
                                    int tile = row + (int)(x - segment.TileStartX);
                                    if (pass == 0)
                                        tileBinCounts[tile]++;
                                    else
                                        binWords[tileBinCursors[tile]++] = (uint)command;
                                }
                            }
                            if (oddEdge && y >= edgeStartY && y < edgeEndY &&
                                !(y >= bodyStartY && edgeX >= bodyStartX && edgeX < bodyEndX))
                            {
                                int tile = row + (int)(edgeX - segment.TileStartX);
                                if (pass == 0)
                                    tileBinCounts[tile]++;
                                else
                                    binWords[tileBinCursors[tile]++] = (uint)command;
                            }
                        }
                    }
                    if (pass != 0)
                        continue;

                    for (int tile = 0; tile < tiles; tile++)
                    {
                        if (tileBinCounts[tile] == 0)
                            continue;
                        active++;
                        entries += tileBinCounts[tile];
                    }
                    int commands = (int)(segment.End - segment.First);
                    // Dense short segments are cheaper to walk directly than to
                    // generate/upload a redundant list. Sparse segments and
                    // longer command lists benefit from compact bins.
                    long rectangularWork = (long)tiles * commands;
                    if (commands < 24 && active * 4 >= tiles * 3 &&
                        entries * 4 >= rectangularWork * 3)
                        break;
                    int metadataWords = active * 3;
                    if ((long)used + metadataWords + entries > BinWordCapacity)
                        break;

                    int cursor = used + metadataWords;
                    int packed = 0;
                    for (int tile = 0; tile < tiles; tile++)
                    {
                        uint count = tileBinCounts[tile];
                        if (count == 0)
                            continue;
                        binWords[used + packed * 3] = (uint)tile;
                        binWords[used + packed * 3 + 1] = (uint)cursor;
                        binWords[used + packed * 3 + 2] = count;
                        tileBinCursors[tile] = (uint)cursor;
                        cursor += (int)count;
                        packed++;
                    }
                    segment.BinBase = (uint)used;
                    segment.BinTiles = (uint)active;
                    used = cursor;
                }
                // Work counters measure actual tile dispatch dimensions and
                // ordered command indices. Unlike game FPS, they directly show
                // whether geometry compaction eliminated rasterizer work.
                if (SystemMetrics.Enabled)
                {
                    long rectangularCommands = (long)tiles * (segment.End - segment.First);
                    SystemMetrics.RdpRectangleTiles += tiles;
                    SystemMetrics.RdpDispatchedTiles += segment.BinBase != uint.MaxValue ? active : tiles;
                    SystemMetrics.RdpRectangleCommands += rectangularCommands;
                    long dispatchedCommands = segment.BinBase != uint.MaxValue ? entries : rectangularCommands;
                    SystemMetrics.RdpDispatchedCommands += dispatchedCommands;
                    if (renderScale > 1)
                    {
                        long enhancedTiles = (segment.BinBase != uint.MaxValue ? active : tiles) * (long)renderScale * renderScale;
                        long enhancedScans = dispatchedCommands * renderScale * renderScale;
                        SystemMetrics.RdpEnhancedTiles += enhancedTiles;
                        SystemMetrics.RdpEnhancedOriginalTiles += enhancedTiles;
                        SystemMetrics.RdpEnhancedScans += enhancedScans;
                        SystemMetrics.RdpEnhancedOriginalScans += enhancedScans;
                    }
                }
            }
            return used;
        }

        private static void AddRDRAMInterval(ref ulong[] buffer, ref int count, ulong first, ulong end)
        {
            if (first >= RAM.RDRAMSize || end <= first)
                return;
            uint startBlock = (uint)(first >> RDRAMWritebackShift);
            uint endBlock = (uint)((Math.Min(end, RAM.RDRAMSize) + RDRAMWritebackBytes - 1ul) >> RDRAMWritebackShift);
            if (count != 0)
            {
                ulong previous = buffer[count - 1];
                uint previousStart = (uint)(previous >> 32);
                uint previousEnd = (uint)previous;
                if (startBlock <= previousEnd && endBlock >= previousStart)
                {
                    buffer[count - 1] = ((ulong)Math.Min(startBlock, previousStart) << 32) |
                        Math.Max(endBlock, previousEnd);
                    return;
                }
            }
            if (count == buffer.Length)
                Array.Resize(ref buffer, buffer.Length * 2);
            buffer[count++] = ((ulong)startBlock << 32) | endBlock;
        }

        private void AddRDRAMRows(ref int count, uint baseAddress, uint width, uint bytesPerPixel,
            uint left, uint right, uint top, uint bottom)
        {
            ulong pitch = (ulong)width * bytesPerPixel;
            ulong start = (ulong)baseAddress + (ulong)top * pitch + (ulong)left * bytesPerPixel;
            ulong rowBytes = (ulong)(right - left) * bytesPerPixel;
            if (left == 0 && right == width)
            {
                // Whole rows are physically contiguous, so one copy suffices.
                AddRDRAMInterval(ref rdramWritebackIntervals, ref count, start, start + (bottom - top) * pitch);
                return;
            }
            // Copy only the words in each affected horizontal span. No middle
            // scanline may overwrite guest code/data just because the draw is tall.
            for (uint y = top; y < bottom && start < RAM.RDRAMSize; y++, start += pitch)
                AddRDRAMInterval(ref rdramWritebackIntervals, ref count, start, start + rowBytes);
        }

        // Address-sorted four-byte intervals become maximal, non-overlapping
        // VkBufferCopy ranges. Identical and adjacent intervals coalesce.
        // Only the populated prefix is sorted; no per-batch allocations.
        private static int MergeRDRAMIntervals(ulong[] intervals, int count, VkBufferCopy[] regions)
        {
            if (count == 0)
                return 0;
            Array.Sort(intervals, 0, count);
            uint first = (uint)(intervals[0] >> 32);
            uint last = (uint)intervals[0];
            int output = 0;
            for (int i = 1; i < count; i++)
            {
                ulong pair = intervals[i];
                uint start = (uint)(pair >> 32);
                uint end = (uint)pair;
                if (start <= last)
                {
                    if (end > last)
                        last = end;
                    continue;
                }
                ulong offset = (ulong)first * RDRAMWritebackBytes;
                regions[output++] = new VkBufferCopy
                {
                    srcOffset = offset, dstOffset = offset,
                    size = (ulong)(last - first) * RDRAMWritebackBytes
                };
                first = start;
                last = end;
            }
            ulong finalOffset = (ulong)first * RDRAMWritebackBytes;
            regions[output++] = new VkBufferCopy
            {
                srcOffset = finalOffset, dstOffset = finalOffset,
                size = (ulong)(last - first) * RDRAMWritebackBytes
            };
            return output;
        }

        private int BuildRDRAMWriteback(int count)
        {
            int intervals = 0;
            for (int i = 0; i < count; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind is not (DPC.OperationFill or DPC.OperationRectangle or DPC.OperationTriangle) ||
                    op.Width == 0 || op.Size is not (2 or 3) ||
                    op.Right <= op.Left || op.Bottom <= op.Top || op.Top > 1024u)
                    continue;

                // GPU-local rasterization writes only inside the operation's
                // pixel/scissor intersection. Copying the preceding and following
                // entire scanlines can restore stale GPU memory over unrelated
                // CPU or DMA writes, including code and OS structures.
                uint left = Math.Max(op.Left, op.ScissorLeft);
                uint right = Math.Min(op.Right, Math.Min(op.ScissorRight, op.Width));
                uint top = Math.Max(op.Top, op.ScissorTop);
                uint bottom = Math.Min(op.Bottom, Math.Min(op.ScissorBottom, 1024u));
                if (left >= right || top >= bottom)
                    continue;

                // Packed 16-bit pixels share four-byte backing words. The
                // interval helper rounds each row outward to those words; no
                // additional padding into adjacent guest memory is necessary.
                AddRDRAMRows(ref intervals, op.Address, op.Width, op.Size == 3 ? 4u : 2u,
                    left, right, top, bottom);
                if (op.Depth != 0 && (op.OtherModesLow & 0x30u) != 0)
                    AddRDRAMRows(ref intervals, op.Depth, op.Width, 2u, left, right, top, bottom);
            }
            if (rdramWritebackRegions.Length < intervals)
                Array.Resize(ref rdramWritebackRegions, intervals);
            return MergeRDRAMIntervals(rdramWritebackIntervals, intervals, rdramWritebackRegions);
        }

        private int BuildRDRAMUpload(int count, int writebackCount)
        {
            // Draws read the conservative writeback regions. Texture loads
            // add RDRAM source intervals but never expand the writeback set.
            int intervals = 0;
            for (int i = 0; i < writebackCount; i++)
            {
                VkBufferCopy copy = rdramWritebackRegions[i];
                AddRDRAMInterval(ref rdramUploadIntervals, ref intervals,
                    copy.srcOffset, copy.srcOffset + copy.size);
            }
            for (int i = 0; i < count; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind != DPC.OperationLoad)
                    continue;
                if (op.Opcode is not (0x30u or 0x33u or 0x34u) ||
                    op.TextureSize > 3u || op.Right < op.Left || op.Bottom < op.Top)
                    return -1;

                ulong bits = 4ul << (int)op.TextureSize;
                ulong columns = op.Opcode == 0x33u ? op.Right - op.Left + 1ul :
                    ((ulong)(op.Right - op.Left) >> 2) + 1ul;
                ulong rows = op.Opcode == 0x34u ?
                    ((ulong)(op.Bottom - op.Top) >> 2) + 1ul : 1ul;
                ulong stride = ((ulong)op.TextureWidth * bits + 7ul) >> 3;
                ulong sourceS = op.Opcode == 0x33u ? op.Left : op.Left >> 2;
                ulong sourceT = op.Opcode == 0x33u ? op.Top : op.Top >> 2;
                ulong first = op.TextureAddress + sourceT * stride + ((sourceS * bits) >> 3);
                ulong bytes;
                if (op.Opcode == 0x30u)
                    bytes = columns * 2ul;
                else if (op.TextureSize == 3u && op.TileSize == 3u)
                    bytes = ((columns + 1ul) >> 1) * 8ul + 4ul;
                else
                {
                    ulong perRow = (columns * bits + 7ul) >> 3;
                    bytes = ((perRow + 3ul) >> 2) * 4ul + 4ul;
                }
                ulong end = first + (rows - 1ul) * stride + bytes;
                AddRDRAMInterval(ref rdramUploadIntervals, ref intervals, first, end);
            }
            if (rdramUploadRegions.Length < intervals)
                Array.Resize(ref rdramUploadRegions, intervals);
            return MergeRDRAMIntervals(rdramUploadIntervals, intervals, rdramUploadRegions);
        }

        // Records the decoded operations in command order: per segment, the load
        // pass (TMEM loads and the TMEM versions the segment's draws sample),
        // then the tile pass over every tile of the segment's images.
        // Query pairs surround a dispatch and its existing dependency barrier.
        // Work remains on the same Vulkan queue and is harvested after the
        // original fence, without changing any guest-visible completion event.
        private uint BeginRdpDispatchProfile(bool enabled, uint batchBase, int count)
        {
            if (!enabled || count >= RdpGpuProfileMaxDispatches)
                return uint.MaxValue;
            uint query = batchBase + RdpGpuBatchTimestamps + (uint)(count * 2);
            api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.AllCommands, rdpGpuQueries, query);
            return query;
        }

        private void EndRdpDispatchProfile(uint query, byte kind, ref int count)
        {
            if (query == uint.MaxValue)
            {
                if (count >= RdpGpuProfileMaxDispatches)
                    count = RdpGpuProfileMaxDispatches + 1;
                return;
            }
            api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.AllCommands, rdpGpuQueries, query + 1u);
            rdpGpuProfileKinds[slot * RdpGpuProfileMaxDispatches + count] = kind;
            count++;
        }

        private void RecordRDP()
        {
            int count = dpc.OperationCount;
            if (count == 0)
                return;
            bool metrics = SystemMetrics.Enabled;
            if (metrics) SystemMetrics.RdpInternalScale = renderScale;
            bool measureGpu = metrics && rdpGpuQueries != VkQueryPool.Null;
            uint gpuQuery = (uint)slot * RdpGpuTimestampsPerSlot;
            bool sampleDispatches = measureGpu && (++rdpGpuProfileCounter % 32) == 0;
            int profileCount = 0;
            rdpGpuProfileCounts[slot] = 0;
            if (measureGpu)
            {
                uint queries = sampleDispatches ? RdpGpuTimestampsPerSlot : RdpGpuBatchTimestamps;
                api.vkCmdResetQueryPool(command, rdpGpuQueries, gpuQuery, queries);
                api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.TopOfPipe, rdpGpuQueries, gpuQuery);
                rdpGpuTimed[slot] = true;
            }
            long phaseStart = metrics ? FastClock.Now() : 0;
            int segmentCount;
            fixed (RDPSegment* segmentPointer = segments)
            fixed (bool* loadPointer = segmentLoads)
                segmentCount = RDPSegments.Build(dpc.Operations, count, segmentPointer, loadPointer);

            if (metrics)
                phaseStart = SystemMetrics.Mark(ref SystemMetrics.RdpSegments, -1, phaseStart);
            // Encode only real TMEM events. NextTmemEvent (operation word 51) is
            // the next event's one-based index; BinMode is the first event.
            // The load shader no longer serially scans every non-texture draw.
            for (int s = 0; s < segmentCount; s++)
            {
                ref RDPSegment segment = ref segments[s];
                uint next = 0;
                for (int i = (int)segment.End - 1; i >= (int)segment.First; i--)
                {
                    ref DPC.DrawOperation op = ref dpc.Operations[i];
                    if (op.Kind != DPC.OperationLoad && op.TmemWrite == 0)
                        continue;
                    dpc.Operations[i].NextTmemEvent = next;
                    next = (uint)i + 1u;
                }
                segment.BinMode = next;
            }
            for (int s = 0; s < segmentCount; s++)
                nativeFillSegments[s] = AlignedFillSegment(in segments[s], segmentLoads[s]);
            int binWordCount = BuildTileBins(segmentCount);
            int writebackCount = rdramLocalEnabled ? BuildRDRAMWriteback(count) : 0;
            // Conservative byte envelopes cover every texture DMA source,
            // including its padded/unaligned final word. Unknown formats
            // retain the original full upload for correctness.
            int uploadCount = rdramLocalEnabled ? BuildRDRAMUpload(count, writebackCount) : 0;
            if (metrics)
                phaseStart = SystemMetrics.Mark(ref SystemMetrics.RdpBins, -1, phaseStart);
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
            if (rdramLocalEnabled)
            {
                if (uploadCount < 0)
                {
                    var rdramCopy = new VkBufferCopy { size = RAM.RDRAMSize };
                    api.vkCmdCopyBuffer(command, rdramBuffer, rdramLocalBuffer, 1, &rdramCopy);
                }
                else if (uploadCount != 0)
                {
                    // Only framebuffer/Z ranges and texture DMA sources are
                    // read by this batch. Do not transfer unrelated guest RAM.
                    fixed (VkBufferCopy* regions = rdramUploadRegions)
                        api.vkCmdCopyBuffer(command, rdramBuffer, rdramLocalBuffer, (uint)uploadCount, regions);
                }
            }
            var copy = new VkBufferCopy
            {
                srcOffset = SlotBytes * (ulong)slot, dstOffset = 0, size = (ulong)count * 512
            };
            api.vkCmdCopyBuffer(command, stagingBuffer, operationBuffer, 1, &copy);
            if (binWordCount != 0)
            {
                var binCopy = new VkBufferCopy
                {
                    srcOffset = SlotBytes * (ulong)slot + OperationBytes,
                    dstOffset = 0, size = (ulong)binWordCount * sizeof(uint)
                };
                api.vkCmdCopyBuffer(command, stagingBuffer, tileBinBuffer, 1, &binCopy);
            }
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
            if (measureGpu)
                api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.AllCommands, rdpGpuQueries, gpuQuery + 1);

            VkDescriptorSet set = rdramLocalEnabled ? rdpDescriptorSet : descriptorSet;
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
                    uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpLoadPipeline);
                    api.vkCmdDispatch(command, 1, 1, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                    EndRdpDispatchProfile(profileQuery, ProfileLoad, ref profileCount);
                }
                if (segment.TilesX != 0 && segment.TilesY != 0 &&
                    (segment.BinBase == uint.MaxValue || segment.BinTiles != 0))
                {
                    if (nativeFillSegments[s] && renderScale > 1)
                    {
                        EnsureEnhancedReady();
                        RDPSegment fillSegment = segment;
                        fillSegment.BinTiles = (uint)renderScale;
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                            (uint)sizeof(RDPSegment), &fillSegment);
                        uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, enhancedFillPipeline);
                        api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                        if (s + 1 < segmentCount)
                            api.vkCmdPipelineBarrier2(command, &dependency);
                        EndRdpDispatchProfile(profileQuery, ProfileFill, ref profileCount);
                        continue;
                    }
                    if (nativeFillSegments[s])
                    {
                        uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpFillPipeline);
                        api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                        if (s + 1 < segmentCount)
                            api.vkCmdPipelineBarrier2(command, &dependency);
                        EndRdpDispatchProfile(profileQuery, ProfileFill, ref profileCount);
                        continue;
                    }
                    if (renderScale > 1)
                    {
                        // Preserve the RDRAM color and depth that existed before
                        // these draws. The enhanced pass reads that prior state
                        // for blending and depth tests, then the native pass
                        // commits the hardware-visible RDRAM updates.
                        EnsureEnhancedReady();
                        RDPSegment enhancedSegment = segment;
                        enhancedSegment.TilesX = (uint)renderScale;
                        enhancedSegment.TilesY = BitConverter.SingleToUInt32Bits((float)renderScale);
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                            (uint)sizeof(RDPSegment), &enhancedSegment);
                        uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, enhancedTilePipeline);
                        if (segment.BinBase != uint.MaxValue)
                            api.vkCmdDispatch(command, segment.BinTiles, (uint)(renderScale * renderScale), 1);
                        else
                            api.vkCmdDispatch(command, segment.TilesX * (uint)renderScale,
                                segment.TilesY * (uint)renderScale, 1);
                        api.vkCmdPipelineBarrier2(command, &dependency);
                        EndRdpDispatchProfile(profileQuery, ProfileEnhanced, ref profileCount);
                    }

                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                        (uint)sizeof(RDPSegment), &segment);
                    uint profileQueryNative = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpTilePipeline);
                    if (segment.BinBase != uint.MaxValue)
                        api.vkCmdDispatch(command, segment.BinTiles, 1, 1);
                    else
                        api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                    // The next segment requires this dependency. When this is
                    // the last segment, the next RDP upload or VI scanout
                    // supplies its own shader read/write memory dependency.
                    if (s + 1 < segmentCount)
                        api.vkCmdPipelineBarrier2(command, &dependency);
                    EndRdpDispatchProfile(profileQueryNative, ProfileNative, ref profileCount);
                }
            }
            if (sampleDispatches && profileCount <= RdpGpuProfileMaxDispatches)
                rdpGpuProfileCounts[slot] = profileCount;
            if (measureGpu)
                api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.AllCommands, rdpGpuQueries, gpuQuery + 2);
            if (rdramLocalEnabled && writebackCount != 0)
            {
                // Return only potentially written framebuffer and Z regions.
                // Copying the entire RDRAM image would overwrite unrelated
                // CPU writes made after an earlier asynchronous submission.
                var writesDone = new VkMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ComputeShader,
                    srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.TransferRead
                };
                dependency.pMemoryBarriers = &writesDone;
                api.vkCmdPipelineBarrier2(command, &dependency);
                fixed (VkBufferCopy* regions = rdramWritebackRegions)
                    api.vkCmdCopyBuffer(command, rdramLocalBuffer, rdramBuffer, (uint)writebackCount, regions);
                var writebackDone = new VkMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = VkAccessFlags2.HostRead | VkAccessFlags2.ShaderStorageRead
                };
                dependency.pMemoryBarriers = &writebackDone;
                api.vkCmdPipelineBarrier2(command, &dependency);
            }
            if (measureGpu)
                api.vkCmdWriteTimestamp2(command, VkPipelineStageFlags2.AllCommands, rdpGpuQueries, gpuQuery + 3);
            if (metrics)
                SystemMetrics.Update(ref SystemMetrics.RdpRecording, -1, FastClock.Now() - phaseStart);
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
            SystemMetrics.RdpGpuTimestampAvailable = false;
            if (rdpGpuQueries != VkQueryPool.Null)
                api.vkDestroyQueryPool(rdpGpuQueries);
            rdpGpuQueries = VkQueryPool.Null;
            ReleaseUpscaling();
            ReleaseEnhancedImage();
            if (enhancedTilePipeline != VkPipeline.Null) api.vkDestroyPipeline(enhancedTilePipeline);
            if (viPipeline != VkPipeline.Null) api.vkDestroyPipeline(viPipeline);
            if (rdpTilePipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpTilePipeline);
            if (rdpFillPipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpFillPipeline);
            if (enhancedFillPipeline != VkPipeline.Null) api.vkDestroyPipeline(enhancedFillPipeline);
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
            if (tileBinBuffer != VkBuffer.Null) api.vkDestroyBuffer(tileBinBuffer);
            if (tileBinMemory != VkDeviceMemory.Null) api.vkFreeMemory(tileBinMemory);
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
            if (rdramLocalBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramLocalBuffer);
            if (rdramLocalMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramLocalMemory);
            if (rdramBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramBuffer);
            if (rdramMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramMemory);
        }
    }
}
