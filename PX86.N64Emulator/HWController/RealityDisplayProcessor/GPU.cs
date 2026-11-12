using System.Numerics;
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
        // One tile pipeline per RDPSegments tile variant, native and enhanced: a segment
        // runs the variant RDPSegments.Build chose from the features its draws use.
        private readonly VkPipeline[] rdpTilePipelines = new VkPipeline[RDPSegments.TileVariants];
        private VkPipeline rdpFillPipeline;
        private VkPipeline enhancedFillPipeline;
        private readonly VkPipeline[] enhancedTilePipelines = new VkPipeline[RDPSegments.TileVariants];
        private VkPipeline rdpLoadPipeline;
        // Upscaled: the native RDRAM a segment draws, resolved from the high-resolution
        // samples instead of rasterized a second time (RDPResolveCompute).
        private VkPipeline rdpResolvePipeline;
        // A segment's resolve regions: kind (0 color, 1 depth), address, width (pixels),
        // left, top, right, bottom, scale; at most ResolveRegionLimit.
        private const int ResolveRegionLimit = 16;
        private readonly uint[] resolveRegions = new uint[ResolveRegionLimit * 8];
        private int resolveRegionCount;
        // Decoded operations: DPC writes them into a host staging slot; a
        // submission copies them to the device-local operation buffer that
        // the RDP passes read. TMEM versions are device-local only.
        private const ulong OperationBytes = (ulong)DPC.MaximumOperations * 512;
        // Each native tile has an ordered list of the segment's draws. The
        // enhanced subtiles reuse that same list rather than scanning the full
        // segment independently. The original shader remains the overflow path.
        private const ulong BinBytes = 4UL * 1024 * 1024;
        // A batch's RDRAM inputs, copied when it is recorded (asynchronous batches).
        private const ulong UploadBytes = 2UL * 1024 * 1024;
        private const ulong SlotBytes = OperationBytes + BinBytes + UploadBytes;
        // Asynchronous RDP: a batch's RDRAM inputs are frozen when it is recorded (copied
        // into its slot's staging) and it writes back only the words it changed, so the
        // CPU/RSP run on while the GPU draws; the DP interrupt is raised when the full
        // sync's batch completes. Needs GPU-local RDRAM and its pre-batch copy.
        private bool asyncRdp;
        // The most recently recorded batch could not freeze its inputs (too large): it is
        // waited for, as every batch once was.
        private bool lastBatchSync;
        private VkBuffer rdramBeforeBuffer;
        private VkDeviceMemory rdramBeforeMemory;
        private VkPipeline rdpWritebackPipeline;
        // The regions each slot's batch writes back, while it may still be running.
        private readonly VkBufferCopy[][] slotWriteback = new VkBufferCopy[CommandSlots][];
        private readonly int[] slotWritebackCount = new int[CommandSlots];
        private VkBufferCopy[] snapshotRegions = new VkBufferCopy[4096];
        // FreezeRDRAMUploads: running batches' writeback ranges, (start << 32) | end.
        private ulong[] runningRanges = new ulong[4096];
        private const int BinWordCapacity = (int)(BinBytes / sizeof(uint));
        private VkBuffer tileBinBuffer;
        private VkDeviceMemory tileBinMemory;
        private readonly uint[] tileBinCounts = new uint[128 * 128];
        private readonly uint[] tileBinCursors = new uint[128 * 128];
        // Used by the original compact-list path for scales above 4x.
        private readonly int[] enhancedBinCounts = new int[128 * 128 * 64];
        private ulong[] enhancedEntryMasks = new ulong[4096];
        // Packed native-tile X ranges, cached across the count and fill passes.
        // DrawOperation indices are bounded by MaximumOperations; Y is [0,128).
        private readonly uint[] triangleBinRanges = new uint[DPC.MaximumOperations * 128];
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
                    // The words a batch may write back, as they were before it: the
                    // writeback stores only what the batch changed. Without it the RDP
                    // stays synchronous.
                    if (api.vkCreateBuffer(in info, out rdramBeforeBuffer) == VkResult.Success)
                    {
                        api.vkGetBufferMemoryRequirements(rdramBeforeBuffer, out VkMemoryRequirements beforeReq);
                        var beforeAlloc = new VkMemoryAllocateInfo { allocationSize = beforeReq.size, memoryTypeIndex = type };
                        if ((beforeReq.memoryTypeBits & (1u << (int)type)) != 0 &&
                            api.vkAllocateMemory(&beforeAlloc, out rdramBeforeMemory) == VkResult.Success &&
                            api.vkBindBufferMemory(rdramBeforeBuffer, rdramBeforeMemory, 0) == VkResult.Success)
                            asyncRdp = true;
                    }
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
            var bindings = stackalloc VkDescriptorSetLayoutBinding[11];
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
            // 9: GPU-local RDRAM, 10: its pre-batch copy (the writeback pass).
            bindings[9] = new VkDescriptorSetLayoutBinding
            {
                binding = 9, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[10] = new VkDescriptorSetLayoutBinding
            {
                binding = 10, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 11, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layout, out setLayout);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan VI descriptor layout creation failed: {result}.";
                return -2;
            }

            VkDescriptorSetLayout descriptorLayout = setLayout;
            var push = new VkPushConstantRange { size = (uint)Math.Max(sizeof(VIParameters), sizeof(RDPSegment)), stageFlags = VkShaderStageFlags.Compute };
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
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 8u * setCount };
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
            var writes = stackalloc VkWriteDescriptorSet[11];
            var localWords = new VkDescriptorBufferInfo
            {
                buffer = rdramLocalEnabled ? rdramLocalBuffer : rdramBuffer, range = RAM.RDRAMSize
            };
            var beforeWords = new VkDescriptorBufferInfo
            {
                buffer = asyncRdp ? rdramBeforeBuffer : rdramBuffer, range = RAM.RDRAMSize
            };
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
            writes[9] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 9, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &localWords
            };
            writes[10] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 10, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &beforeWords
            };
            api.vkUpdateDescriptorSets(11, writes, 0, null);
            if (rdramLocalEnabled)
            {
                // The two compatible sets differ only in binding 0: RDP and
                // TMEM-load shaders access GPU-local RDRAM, while VI always
                // scans the CPU-visible RDRAM containing the completed writes.
                var localBuffer = new VkDescriptorBufferInfo { buffer = rdramLocalBuffer, range = RAM.RDRAMSize };
                writes[0].pBufferInfo = &localBuffer;
                for (int binding = 0; binding < 11; binding++)
                    writes[binding].dstSet = rdpDescriptorSet;
                api.vkUpdateDescriptorSets(11, writes, 0, null);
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
            if (asyncRdp)
            {
                if (GPUShader.CompileRDPWriteback(out byte[] writebackBytes, out string writebackError) < 0)
                {
                    ErrorContext = writebackError;
                    return -2;
                }
                if (CreateComputePipeline(writebackBytes, out rdpWritebackPipeline, "writeback") < 0)
                    return -2;
            }
            for (int variant = 0; variant < RDPSegments.TileVariants; variant++)
            {
                if (GPUShader.CompileRDPTiles(variant, out byte[] tileBytes, out string tileError) < 0)
                {
                    ErrorContext = tileError;
                    return -2;
                }
                if (CreateComputePipeline(tileBytes, out rdpTilePipelines[variant], "tile", tileSubgroupSize) < 0)
                    return -2;
                if (GPUShader.CompileEnhancedRDPTiles(rdramLocalEnabled, variant, out byte[] enhancedBytes, out string enhancedError) < 0)
                {
                    ErrorContext = enhancedError;
                    return -2;
                }
                if (CreateComputePipeline(enhancedBytes, out enhancedTilePipelines[variant], "enhanced tile", tileSubgroupSize) < 0)
                    return -2;
            }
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
            if (GPUShader.CompileRDPLoads(out byte[] loadBytes, out string loadError) < 0)
            {
                ErrorContext = loadError;
                return -2;
            }
            if (GPUShader.CompileRDPResolve(out byte[] resolveBytes, out string resolveError) < 0)
            {
                ErrorContext = resolveError;
                return -2;
            }
            if (CreateComputePipeline(resolveBytes, out rdpResolvePipeline, "resolve") < 0)
                return -2;
            return CreateComputePipeline(loadBytes, out rdpLoadPipeline, "texture-load");
        }

        // DIAG: register usage (and ISA) of every compute pipeline, to dumps/n64_shaders*.txt.
        private bool diagShaderInfoAvailable, diagShaderInfo;
        private int diagShaderIndex;
        private void DiagShaderInfo(VkPipeline pipeline, string name)
        {
            try
            {
                string root = System.IO.Path.Combine(Environment.CurrentDirectory, "dumps");
                System.IO.Directory.CreateDirectory(root);
                VkShaderStatisticsInfoAMD stats;
                nuint size = (nuint)sizeof(VkShaderStatisticsInfoAMD);
                VkResult r = api.vkGetShaderInfoAMD(pipeline, VkShaderStageFlags.Compute, (VkShaderInfoTypeAMD)0, &size, &stats);
                string line = $"#{diagShaderIndex} {name}: {r} vgpr {stats.numPhysicalVgprs}/{stats.numAvailableVgprs} used {stats.resourceUsage.numUsedVgprs} " +
                    $"sgpr used {stats.resourceUsage.numUsedSgprs} lds {stats.resourceUsage.ldsUsageSizeInBytes} scratch {stats.resourceUsage.scratchMemUsageInBytes}";
                System.IO.File.AppendAllText(System.IO.Path.Combine(root, "n64_shaders.txt"), line + Environment.NewLine);
                nuint textSize = 0;
                if (api.vkGetShaderInfoAMD(pipeline, VkShaderStageFlags.Compute, (VkShaderInfoTypeAMD)2, &textSize, null) == VkResult.Success && textSize != 0)
                {
                    byte[] text = new byte[(int)textSize];
                    fixed (byte* t = text)
                        api.vkGetShaderInfoAMD(pipeline, VkShaderStageFlags.Compute, (VkShaderInfoTypeAMD)2, &textSize, t);
                    System.IO.File.WriteAllBytes(System.IO.Path.Combine(root, $"n64_shader_{diagShaderIndex}_{name.Replace(' ', '_')}.txt"), text);
                }
            }
            catch { }
            diagShaderIndex++;
        }

        // Subgroup size required of the tile pipelines (0: the driver's choice); see CreateDevice.
        private uint tileSubgroupSize;

        private int CreateComputePipeline(byte[] spirv, out VkPipeline pipeline, string name, uint subgroupSize = 0)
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
                    var required = new VkPipelineShaderStageRequiredSubgroupSizeCreateInfo { requiredSubgroupSize = subgroupSize };
                    var info = new VkComputePipelineCreateInfo
                    {
                        layout = pipelineLayout,
                        stage = new VkPipelineShaderStageCreateInfo
                        {
                            pNext = subgroupSize != 0 ? &required : null,
                            stage = VkShaderStageFlags.Compute, module = module, pName = entry
                        }
                    };
                    result = api.vkCreateComputePipeline(VkPipelineCache.Null, info, out pipeline);
                    api.vkDestroyShaderModule(module);
                }
            }
            if (result == VkResult.Success)
            {
                if (diagShaderInfo) DiagShaderInfo(pipeline, name); // DIAG
                return 0;
            }

            ErrorContext = $"N64 Vulkan RDP {name} pipeline creation failed: {result}.";
            return -2;
        }

        private readonly bool[] nativeFillSegments = new bool[DPC.MaximumOperations];
        private readonly RDPSegment[] segments = new RDPSegment[DPC.MaximumOperations];
        private readonly bool[] segmentLoads = new bool[DPC.MaximumOperations];
        private readonly byte[] segmentVariants = new byte[DPC.MaximumOperations];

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
        // Conservative native-space bounds for an enhanced subtile. A false
        // positive only retains the shader's old tileHit rejection; false
        // negatives would drop pixels and are not permitted.
        // Every subtile of native tile (x, y) the operation may touch, as a bit mask
        // (bit sy * scale + sx; scale <= 8). A triangle is tested against the same edge
        // extrema as the native bins, restricted to each subtile row's quarter-scanline
        // interval with eight pixels of slack (wider than the GPU's four-pixel coverage
        // fallback); extremal/overflowing triangles are kept, as the shader keeps them.
        // The extrema depend only on the row, so they are evaluated once per row
        // (6 times at 6x, not 36).
        private static ulong EnhancedSubtileMask(ref DPC.DrawOperation op, uint x, uint y, uint scale)
        {
            uint firstX = x * RDPSegments.TileWidth;
            uint firstY = y * RDPSegments.TileHeight;
            // Entirely covered rectangular tiles (clears, full-screen passes).
            if (op.Kind != DPC.OperationTriangle && op.Left <= firstX &&
                op.Right >= firstX + RDPSegments.TileWidth &&
                op.Top <= firstY && op.Bottom >= firstY + RDPSegments.TileHeight &&
                op.Width >= firstX + RDPSegments.TileWidth)
                return scale >= 8u ? ulong.MaxValue : (1ul << (int)(scale * scale)) - 1ul;

            // Native-space column bounds of each subtile column whose bounds test passes.
            uint columns = 0;
            uint* columnFirst = stackalloc uint[8];
            uint* columnLast = stackalloc uint[8];
            for (uint sx = 0; sx < scale; sx++)
            {
                uint px = (x * RDPSegments.TileWidth * scale + sx * RDPSegments.TileWidth) / scale;
                uint lastX = (x * RDPSegments.TileWidth * scale + (sx + 1u) * RDPSegments.TileWidth - 1u) / scale;
                columnFirst[sx] = px;
                columnLast[sx] = lastX;
                if (!(px >= op.Width || op.Left > lastX || op.Right <= px))
                    columns |= 1u << (int)sx;
            }
            if (columns == 0)
                return 0;

            bool triangle = op.Kind == DPC.OperationTriangle;
            ulong mask = 0;
            for (uint sy = 0; sy < scale; sy++)
            {
                uint py = (y * RDPSegments.TileHeight * scale + sy * RDPSegments.TileHeight) / scale;
                uint lastY = (y * RDPSegments.TileHeight * scale + (sy + 1u) * RDPSegments.TileHeight - 1u) / scale;
                if (op.Top > lastY || op.Bottom <= py)
                    continue;
                uint row = columns;
                if (triangle)
                {
                    int start = Math.Max(op.YH, (int)(py * 4u));
                    int end = Math.Min(op.YL, (int)((lastY + 1u) * 4u));
                    if (end <= start)
                        continue;
                    int baseY = op.YH & ~3;
                    long xh = op.XH, xm = op.XM, xl = op.XL;
                    long dxh = op.DxH, dxm = op.DxM, dxl = op.DxL;
                    long a = xh + (start - baseY) * dxh;
                    long b = xh + (end - baseY) * dxh;
                    long low = Math.Min(a, b), high = Math.Max(a, b);
                    if (start < op.YM)
                    {
                        a = xm + (start - baseY) * dxm;
                        b = xm + (Math.Min(end, op.YM) - baseY) * dxm;
                        low = Math.Min(low, Math.Min(a, b));
                        high = Math.Max(high, Math.Max(a, b));
                    }
                    if (end > op.YM)
                    {
                        a = xl + (Math.Max(start, op.YM) - op.YM) * dxl;
                        b = xl + (end - op.YM) * dxl;
                        low = Math.Min(low, Math.Min(a, b));
                        high = Math.Max(high, Math.Max(a, b));
                    }
                    if (!(low < -2147480000L || high > 2147480000L))
                    {
                        long left = (low >> 16) - 8, right = (high >> 16) + 8;
                        for (uint sx = 0; sx < scale; sx++)
                            if (!(left <= columnLast[sx] && right >= columnFirst[sx]))
                                row &= ~(1u << (int)sx);
                    }
                }
                mask |= (ulong)row << (int)(sy * scale);
            }
            return mask;
        }

        // When a native tile is already binned, retain its ordered operation
        // list and encode the occupied enhanced subtiles in each list word.
        // 16 low bits hold the operation index (MaximumOperations = 4096),
        // and the high 16 bits hold a 2x/3x/4x subtile-intersection mask.
        // This adds no new GPU buffer or command-list upload and performs
        // the conservative triangle test once on the CPU, not 64 times in
        // each GPU workgroup. The native rasterizer ignores the upper bits.
        private void MaskEnhancedTileBins(ref RDPSegment segment, uint* words, int active,
            out long activeSubtiles, out long acceptedScans)
        {
            int scale = renderScale;
            int subtiles = scale * scale;
            int nativeBase = (int)segment.BinBase;
            activeSubtiles = acceptedScans = 0;
            for (int tile = 0; tile < active; tile++)
            {
                int descriptor = nativeBase + tile * 3;
                uint tileIndex = words[descriptor];
                uint tileX = segment.TileStartX + tileIndex % segment.BinStride;
                uint tileY = segment.TileStartY + tileIndex / segment.BinStride;
                int first = (int)words[descriptor + 1];
                int count = (int)words[descriptor + 2];
                uint union = 0;
                for (int n = 0; n < count; n++)
                {
                    uint command = words[first + n];
                    ref DPC.DrawOperation op = ref dpc.Operations[(int)command];
                    uint mask = (uint)EnhancedSubtileMask(ref op, tileX, tileY, (uint)scale);
                    words[first + n] = command | (mask << 16);
                    union |= mask;
                    acceptedScans += BitOperations.PopCount(mask);
                }
                words[descriptor] = tileIndex | (union << 16);
                activeSubtiles += BitOperations.PopCount(union);
            }
        }

        // A compact dispatch can further avoid launching empty subtiles. The
        // masks above already encode the complete ordered native-bin lists,
        // so building compact lists now requires only bit tests, not a second
        // round of triangle-edge evaluation. Dense scenes keep the mask path.
        private int CompactEnhancedTileBins(ref RDPSegment segment, uint* words, int used,
            int active, long activeSubtiles, long acceptedScans, long replayScans)
        {
            if (activeSubtiles == 0 || acceptedScans == 0 ||
                activeSubtiles > int.MaxValue / 3 || acceptedScans > int.MaxValue)
                return used;
            long compactWords = activeSubtiles * 3 + acceptedScans;
            // An extra list upload pays for itself only when its descriptors
            // and indices are substantially smaller than parent-bin replay.
            // Otherwise the packed masks reject nonintersecting operations
            // without a second buffer range or any additional GPU traffic.
            if (compactWords * 2 >= replayScans || used + compactWords > BinWordCapacity)
                return used;

            int scale = renderScale;
            int subtiles = scale * scale;
            int nativeBase = (int)segment.BinBase;
            int baseWord = used;
            int cursor = baseWord + (int)activeSubtiles * 3;
            int packed = 0;
            for (int tile = 0; tile < active; tile++)
            {
                int descriptor = nativeBase + tile * 3;
                uint tileIndex = words[descriptor] & 65535u;
                uint union = words[descriptor] >> 16;
                int first = (int)words[descriptor + 1];
                int count = (int)words[descriptor + 2];
                for (int sub = 0; sub < subtiles; sub++)
                {
                    uint bit = 1u << sub;
                    if ((union & bit) == 0u)
                        continue;
                    int meta = baseWord + packed++ * 3;
                    words[meta] = tileIndex * (uint)subtiles + (uint)sub;
                    words[meta + 1] = (uint)cursor;
                    int before = cursor;
                    for (int i = 0; i < count; i++)
                    {
                        uint entry = words[first + i];
                        if (((entry >> 16) & bit) != 0u)
                            words[cursor++] = entry & 65535u;
                    }
                    words[meta + 2] = (uint)(cursor - before);
                }
            }
            segment.EnhancedBinBase = (uint)baseWord;
            segment.EnhancedBinTiles = (uint)activeSubtiles;
            return cursor;
        }

        // For internal scales above 4x, a 16-bit mask cannot represent every
        // subtile. Keep the original ordered compact-list implementation rather
        // than regressing those resolutions to unconditional parent replay.
        // Build ordered lists for *occupied enhanced subtiles* from the native
        // tile bins. The native list is never rewritten and remains the normal
        // 1x RDP path. If extra CPU work or staging traffic would exceed the
        // saved traversal, reuse the old parent-list shader path instead.
        private int BuildEnhancedTileBins(ref RDPSegment segment, uint* words, int used,
            int active, ref int testBudgetRemaining)
        {
            int scale = renderScale;
            if (scale <= 1 || scale > 8 || active == 0)
                return used;
            int subtiles = scale * scale;
            int nativeBase = (int)segment.BinBase;
            // Do not turn an already dense batch into millions of CPU tests.
            // The untouched parent-bin path is preferable above this budget.
            long testBudget = 0;
            for (int tile = 0; tile < active; tile++)
            {
                testBudget += (long)words[nativeBase + tile * 3 + 2] * subtiles;
                if (testBudget > testBudgetRemaining)
                    return used;
            }
            testBudgetRemaining -= (int)testBudget;
            int countLength = active * subtiles;
            Array.Clear(enhancedBinCounts, 0, countLength);
            // One subtile mask per (tile, operation) entry, in native-bin order, so the
            // write pass below reuses the tests instead of evaluating them again.
            int entries = 0;
            for (int tile = 0; tile < active; tile++)
                entries += (int)words[nativeBase + tile * 3 + 2];
            if (enhancedEntryMasks.Length < entries)
                enhancedEntryMasks = new ulong[Math.Max(entries, enhancedEntryMasks.Length * 2)];
            int compactTiles = 0;
            long compactEntries = 0;
            long replayEntries = 0;
            int entry = 0;
            for (int tile = 0; tile < active; tile++)
            {
                int descriptor = nativeBase + tile * 3;
                uint nativeTile = words[descriptor];
                uint x = segment.TileStartX + nativeTile % segment.BinStride;
                uint y = segment.TileStartY + nativeTile / segment.BinStride;
                int first = (int)words[descriptor + 1];
                int count = (int)words[descriptor + 2];
                replayEntries += (long)count * subtiles;
                int countBase = tile * subtiles;
                for (int i = 0; i < count; i++)
                {
                    ref DPC.DrawOperation op = ref dpc.Operations[(int)words[first + i]];
                    ulong mask = EnhancedSubtileMask(ref op, x, y, (uint)scale);
                    enhancedEntryMasks[entry++] = mask;
                    while (mask != 0)
                    {
                        enhancedBinCounts[countBase + BitOperations.TrailingZeroCount(mask)]++;
                        mask &= mask - 1;
                    }
                }
            }
            for (int i = 0; i < countLength; i++)
            {
                if (enhancedBinCounts[i] == 0)
                    continue;
                compactTiles++;
                compactEntries += enhancedBinCounts[i];
            }
            // No extra GPU traffic for dense screens or tiny command lists.
            // A 25% reduction is required before uploading a second bin set.
            if (compactEntries == 0 ||
                (compactEntries + compactTiles * 3L) * 4 >= replayEntries * 3 ||
                (long)used + compactTiles * 3 + compactEntries > BinWordCapacity)
                return used;

            int baseWord = used;
            int cursor = used + compactTiles * 3;
            int packed = 0;
            entry = 0;
            for (int tile = 0; tile < active; tile++)
            {
                int descriptor = nativeBase + tile * 3;
                uint nativeTile = words[descriptor];
                int first = (int)words[descriptor + 1];
                int count = (int)words[descriptor + 2];
                for (int sub = 0; sub < subtiles; sub++)
                {
                    int hits = enhancedBinCounts[tile * subtiles + sub];
                    if (hits == 0)
                        continue;
                    int meta = baseWord + packed++ * 3;
                    words[meta] = nativeTile * (uint)subtiles + (uint)sub;
                    words[meta + 1] = (uint)cursor;
                    words[meta + 2] = (uint)hits;
                    ulong bit = 1ul << sub;
                    for (int i = 0; i < count; i++)
                        if ((enhancedEntryMasks[entry + i] & bit) != 0)
                            words[cursor++] = words[first + i];
                }
                entry += count;
            }
            segment.EnhancedBinBase = (uint)baseWord;
            segment.EnhancedBinTiles = (uint)compactTiles;
            return cursor;
        }

        // Each segment's TMEM events, in RDP order, as a list at the start of the bin
        // words: the event count, then each event's operation index. An event is a
        // texture load, or the textured draw that stores the TMEM it samples
        // (TmemWrite). Of two consecutive identical loads only the later is listed:
        // both leave exactly the same TMEM. BinMode is the list's word offset; the
        // load pass reads only the lists of segments with loads. Returns the words used.
        private int BuildTmemEventLists(int segmentCount)
        {
            uint* binWords = (uint*)(stagingMapped + SlotBytes * (ulong)slot + OperationBytes);
            int used = 0;
            for (int s = 0; s < segmentCount; s++)
            {
                ref RDPSegment segment = ref segments[s];
                segment.BinMode = 0;
                if (!segmentLoads[s])
                    continue;
                int listAt = used++;
                for (int i = (int)segment.First; i < (int)segment.End; i++)
                {
                    ref DPC.DrawOperation op = ref dpc.Operations[i];
                    if (op.Kind != DPC.OperationLoad && op.TmemWrite == 0)
                        continue;
                    if (op.Kind == DPC.OperationLoad && i + 1 < (int)segment.End)
                    {
                        ref DPC.DrawOperation following = ref dpc.Operations[i + 1];
                        if (following.Kind == DPC.OperationLoad &&
                            op.Opcode == following.Opcode &&
                            op.Left == following.Left && op.Right == following.Right &&
                            op.Top == following.Top && op.Bottom == following.Bottom &&
                            op.TextureAddress == following.TextureAddress &&
                            op.TextureWidth == following.TextureWidth &&
                            op.TextureSize == following.TextureSize &&
                            op.TileSize == following.TileSize &&
                            op.TileLine == following.TileLine &&
                            op.TileTmem == following.TileTmem &&
                            op.LoadDxt == following.LoadDxt)
                            continue;
                    }
                    binWords[used++] = (uint)i;
                }
                binWords[listAt] = (uint)(used - listAt - 1);
                segment.BinMode = (uint)listAt;
            }
            return used;
        }

        // The tile bins follow the TMEM event lists (eventWords words).
        private int BuildTileBins(int segmentCount, int eventWords)
        {
            const uint tileWidth = RDPSegments.TileWidth;
            const uint tileHeight = RDPSegments.TileHeight;
            uint* binWords = (uint*)(stagingMapped + SlotBytes * (ulong)slot + OperationBytes);
            int used = eventWords;
            int enhancedTestBudget = 250_000;
            for (int s = 0; s < segmentCount; s++)
            {
                ref RDPSegment segment = ref segments[s];
                segment.BinBase = uint.MaxValue;
                segment.EnhancedBinBase = uint.MaxValue;
                segment.EnhancedBinTiles = 0;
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
                            op.Size is not (1 or 2 or 3) || op.Width == 0 ||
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
                            {
                                if (pass == 0 || y >= 128u)
                                {
                                    TriangleTileRange(ref op, y, out triangleFirst, out triangleEnd);
                                    if (y < 128u)
                                        triangleBinRanges[command * 128 + (int)y] =
                                            (triangleFirst << 16) | triangleEnd;
                                }
                                else
                                {
                                    uint packedTriangleRange = triangleBinRanges[command * 128 + (int)y];
                                    triangleFirst = packedTriangleRange >> 16;
                                    triangleEnd = packedTriangleRange & 65535u;
                                }
                            }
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
                    // Dense short segments remain direct at 1x. At enhanced
                    // resolutions, triangles benefit from native lists even
                    // when those lists are dense: their per-subtile masks can
                    // remove expensive rasterizer edge tests and draws.
                    bool enhancedTriangles = false;
                    if (renderScale > 1 && renderScale <= 4)
                        for (int command = (int)segment.First; command < (int)segment.End; command++)
                            if (dpc.Operations[command].Kind == DPC.OperationTriangle)
                            {
                                enhancedTriangles = true;
                                break;
                            }
                    long rectangularWork = (long)tiles * commands;
                    if (!enhancedTriangles && commands < 24 && active * 4 >= tiles * 3 &&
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
                long maskedTiles = 0, maskedScans = 0;
                if (segment.BinBase != uint.MaxValue && renderScale > 1 && renderScale <= 4)
                {
                    // One triangle/subtile coverage pass regardless of whether
                    // an additional compact list turns out to be worthwhile.
                    MaskEnhancedTileBins(ref segment, binWords, active,
                        out maskedTiles, out maskedScans);
                    used = CompactEnhancedTileBins(ref segment, binWords, used, active,
                        maskedTiles, maskedScans, entries * renderScale * renderScale);
                }
                else if (segment.BinBase != uint.MaxValue && renderScale > 4)
                    used = BuildEnhancedTileBins(ref segment, binWords, used, active,
                        ref enhancedTestBudget);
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
                        SystemMetrics.RdpEnhancedOriginalTiles += enhancedTiles;
                        SystemMetrics.RdpEnhancedOriginalScans += enhancedScans;
                        if (segment.BinBase != uint.MaxValue && renderScale <= 4)
                        {
                            // A masked workgroup dispatches but returns before
                            // raster work if its subtile union is empty.
                            SystemMetrics.RdpEnhancedTiles += maskedTiles;
                            SystemMetrics.RdpEnhancedScans += maskedScans;
                        }
                        else if (segment.EnhancedBinBase != uint.MaxValue)
                        {
                            SystemMetrics.RdpEnhancedTiles += segment.EnhancedBinTiles;
                            for (uint n = 0; n < segment.EnhancedBinTiles; n++)
                                SystemMetrics.RdpEnhancedScans += binWords[segment.EnhancedBinBase + n * 3u + 2u];
                        }
                        else
                        {
                            SystemMetrics.RdpEnhancedTiles += enhancedTiles;
                            SystemMetrics.RdpEnhancedScans += enhancedScans;
                        }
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
            // Region collection already produces increasing addresses for
            // ordered scanlines and merged framebuffer writebacks. Skip the
            // comparison sort in that case; texture loads and target changes
            // can still arrive out of order and take the original sort path.
            int ordered = 1;
            while (ordered < count && intervals[ordered - 1] <= intervals[ordered])
                ordered++;
            if (ordered != count)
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

        // The color and depth rectangles a segment's draws write, merged per image, for the
        // native resolve. False when the segment needs the native pass instead: a 32-bit
        // color image (its alpha is not in the samples) or more images than the limit.
        private bool BuildResolveRegions(in RDPSegment segment)
        {
            resolveRegionCount = 0;
            for (int i = (int)segment.First; i < (int)segment.End; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind is not (DPC.OperationFill or DPC.OperationRectangle or DPC.OperationTriangle) ||
                    op.Width == 0 || op.Size is not (1 or 2 or 3) ||
                    op.Right <= op.Left || op.Bottom <= op.Top || op.Top > 1024u)
                    continue;
                // 32-bit images keep alpha the samples lack; 8-bit images have no
                // enhanced samples at all (they draw only in the native pass).
                if (op.Size != 2)
                    return false;
                uint left = Math.Max(op.Left, op.ScissorLeft);
                uint right = Math.Min(op.Right, Math.Min(op.ScissorRight, op.Width));
                uint top = Math.Max(op.Top, op.ScissorTop);
                uint bottom = Math.Min(op.Bottom, Math.Min(op.ScissorBottom, 1024u));
                if (left >= right || top >= bottom)
                    continue;
                if (!AddResolveRegion(0, op.Address, op.Width, left, top, right, bottom))
                    return false;
                if (op.Depth != 0 && (op.OtherModesLow & 0x30u) != 0 &&
                    !AddResolveRegion(1, op.Depth, op.Width, left, top, right, bottom))
                    return false;
            }
            return true;
        }

        private bool AddResolveRegion(uint kind, uint address, uint width, uint left, uint top, uint right, uint bottom)
        {
            for (int r = 0; r < resolveRegionCount; r++)
            {
                int o = r * 8;
                if (resolveRegions[o] != kind || resolveRegions[o + 1] != address || resolveRegions[o + 2] != width)
                    continue;
                resolveRegions[o + 3] = Math.Min(resolveRegions[o + 3], left);
                resolveRegions[o + 4] = Math.Min(resolveRegions[o + 4], top);
                resolveRegions[o + 5] = Math.Max(resolveRegions[o + 5], right);
                resolveRegions[o + 6] = Math.Max(resolveRegions[o + 6], bottom);
                return true;
            }
            if (resolveRegionCount == ResolveRegionLimit)
                return false;
            int n = resolveRegionCount++ * 8;
            resolveRegions[n] = kind;
            resolveRegions[n + 1] = address;
            resolveRegions[n + 2] = width;
            resolveRegions[n + 3] = left;
            resolveRegions[n + 4] = top;
            resolveRegions[n + 5] = right;
            resolveRegions[n + 6] = bottom;
            resolveRegions[n + 7] = (uint)renderScale;
            return true;
        }

        private int BuildRDRAMWriteback(int count)
        {
            int intervals = 0;
            for (int i = 0; i < count; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind is not (DPC.OperationFill or DPC.OperationRectangle or DPC.OperationTriangle) ||
                    op.Width == 0 || op.Size is not (1 or 2 or 3) ||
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
                AddRDRAMRows(ref intervals, op.Address, op.Width, op.Size == 3 ? 4u : op.Size == 2 ? 2u : 1u,
                    left, right, top, bottom);
                if (op.Depth != 0 && (op.OtherModesLow & 0x30u) != 0)
                    AddRDRAMRows(ref intervals, op.Depth, op.Width, 2u, left, right, top, bottom);
            }
            if (rdramWritebackRegions.Length < intervals)
                Array.Resize(ref rdramWritebackRegions, intervals);
            return MergeRDRAMIntervals(rdramWritebackIntervals, intervals, rdramWritebackRegions);
        }

        // Copies this batch's RDRAM inputs into its slot's staging now and points the
        // upload regions at the copies. A range a still-running batch writes back is left
        // out: GPU-local RDRAM already holds that batch's result there (guest RDRAM gets it
        // only at its writeback). Returns the region count, or -1 when they do not fit.
        private int FreezeRDRAMUploads(int uploadCount)
        {
            ulong slotBase = SlotBytes * (ulong)slot + OperationBytes + BinBytes;
            byte* staging = stagingMapped + slotBase;
            // Every range a still-running batch writes back (fences checked once), as
            // one sorted list of disjoint ranges. Each slot's list is already sorted and
            // disjoint, and so are the upload regions: one sweep over both replaces a scan
            // of every running range for every region (quadratic in the batch's rows).
            int rangeCount = 0;
            for (int s = 0; s < CommandSlots; s++)
            {
                if (s == slot || !submittedSlots[s] || slotWritebackCount[s] == 0 ||
                    api.vkGetFenceStatus(fences[s]) == VkResult.Success)
                    continue;
                if (runningRanges.Length < rangeCount + slotWritebackCount[s])
                    Array.Resize(ref runningRanges, Math.Max(runningRanges.Length * 2, rangeCount + slotWritebackCount[s]));
                VkBufferCopy[] ranges = slotWriteback[s];
                for (int w = 0; w < slotWritebackCount[s]; w++)
                    runningRanges[rangeCount++] = (ranges[w].srcOffset << 32) | (ranges[w].srcOffset + ranges[w].size);
            }
            if (rangeCount > 1)
            {
                Array.Sort(runningRanges, 0, rangeCount);
                int merged = 0;
                for (int i = 1; i < rangeCount; i++)
                {
                    ulong current = runningRanges[merged];
                    ulong next = runningRanges[i];
                    if ((next >> 32) <= (uint)current)
                        runningRanges[merged] = (current & 0xFFFFFFFF00000000UL) | Math.Max((uint)current, (uint)next);
                    else
                        runningRanges[++merged] = next;
                }
                rangeCount = merged + 1;
            }
            ulong used = 0;
            int frozen = 0;
            int k = 0;
            for (int r = 0; r < uploadCount; r++)
            {
                ulong start = rdramUploadRegions[r].srcOffset;
                ulong end = start + rdramUploadRegions[r].size;
                while (start < end)
                {
                    // Skip what a running writeback covers here; otherwise copy up to the
                    // next running range.
                    while (k < rangeCount && (uint)runningRanges[k] <= start)
                        k++;
                    if (k < rangeCount && (runningRanges[k] >> 32) <= start)
                    {
                        start = Math.Min(end, (uint)runningRanges[k]);
                        continue;
                    }
                    ulong next = k < rangeCount ? Math.Min(end, runningRanges[k] >> 32) : end;
                    ulong bytes = next - start;
                    if (used + bytes > UploadBytes || frozen == snapshotRegions.Length)
                        return -1;
                    Buffer.MemoryCopy(RAM.RDRAMPtr + start, staging + used, bytes, bytes);
                    Diagnostics.FrozenBytes += (long)bytes; // DIAG
                    snapshotRegions[frozen++] = new VkBufferCopy { srcOffset = slotBase + used, dstOffset = start, size = bytes };
                    used += bytes;
                    start = next;
                }
            }
            return frozen;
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
        // DIAG: the shape of each sampled dispatch's segment, for the slow-dispatch log.
        internal readonly string?[] DiagDispatchInfo = new string?[CommandSlots * RdpGpuProfileMaxDispatches];
        private string? diagSegment;
        private string DescribeSegment(in RDPSegment segment, int index, int total)
        {
            uint ops = segment.End - segment.First, tiles = 0, maxBin = 0, sumBin = 0;
            if (segment.BinBase != uint.MaxValue)
            {
                uint* binWords = (uint*)(stagingMapped + SlotBytes * (ulong)slot + OperationBytes);
                tiles = segment.BinTiles;
                for (uint t = 0; t < tiles; t++)
                {
                    uint n = binWords[segment.BinBase + t * 3 + 2];
                    sumBin += n;
                    maxBin = Math.Max(maxBin, n);
                }
            }
            else
                tiles = segment.TilesX * segment.TilesY;
            int tris = 0, rects = 0, fills = 0, loads = 0, eight = 0, thirtyTwo = 0;
            for (uint i = segment.First; i < segment.End; i++)
            {
                ref DPC.DrawOperation op = ref dpc.Operations[i];
                if (op.Kind == DPC.OperationLoad) { loads++; continue; }
                if (op.Kind == DPC.OperationTriangle) tris++;
                else if (op.Kind == DPC.OperationFill) fills++;
                else rects++;
                if (op.Size == 1) eight++;
                if (op.Size == 3) thirtyTwo++;
            }
            return $"seg {index + 1}/{total} ops {ops} (tri {tris} rect {rects} fill {fills} load {loads} 8b {eight} 32b {thirtyTwo}) " +
                $"tiles {tiles} ({segment.TilesX}x{segment.TilesY}) bins sum {sumBin} max {maxBin} variant {segmentVariants[index]} scale {renderScale}";
        }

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
            DiagDispatchInfo[slot * RdpGpuProfileMaxDispatches + count] = diagSegment; // DIAG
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
            bool sampleDispatches = measureGpu && (++rdpGpuProfileCounter % (Diagnostics.GpuProfileAll ? 1 : 32)) == 0; // DIAG: every batch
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
            fixed (byte* variantPointer = segmentVariants)
                segmentCount = RDPSegments.Build(dpc.Operations, count, segmentPointer, loadPointer, variantPointer);
            Diagnostics.CountBatches++; Diagnostics.CountSegments += segmentCount; Diagnostics.CountOps += count; for (int sl = 0; sl < segmentCount; sl++) if (segmentLoads[sl]) Diagnostics.CountLoadSegments++; // DIAG

            if (metrics)
                phaseStart = SystemMetrics.Mark(ref SystemMetrics.RdpSegments, -1, phaseStart);
            int eventWords = BuildTmemEventLists(segmentCount);
            for (int s = 0; s < segmentCount; s++)
                nativeFillSegments[s] = AlignedFillSegment(in segments[s], segmentLoads[s]);
            int binWordCount = BuildTileBins(segmentCount, eventWords);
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
            lastBatchSync = !asyncRdp;
            if (rdramLocalEnabled)
            {
                // Asynchronous: the inputs as they are now, so the CPU/RSP may write RDRAM
                // while the batch waits to run.
                long diagFreeze = System.Diagnostics.Stopwatch.GetTimestamp(); // DIAG
                int frozen = asyncRdp && uploadCount >= 0 ? FreezeRDRAMUploads(uploadCount) : -1;
                Diagnostics.FreezeTicks += System.Diagnostics.Stopwatch.GetTimestamp() - diagFreeze; if (frozen < 0) Diagnostics.FreezeFailed++; else Diagnostics.FrozenRegions += frozen; // DIAG
                if (frozen < 0)
                {
                    lastBatchSync = true;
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
                else if (frozen != 0)
                {
                    fixed (VkBufferCopy* regions = snapshotRegions)
                        api.vkCmdCopyBuffer(command, stagingBuffer, rdramLocalBuffer, (uint)frozen, regions);
                }
                if (asyncRdp && writebackCount != 0)
                {
                    // The pre-batch value of every word the batch may write back.
                    var uploadsDone = new VkMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
                        dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead
                    };
                    var uploadsDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &uploadsDone };
                    api.vkCmdPipelineBarrier2(command, &uploadsDependency);
                    fixed (VkBufferCopy* regions = rdramWritebackRegions)
                        api.vkCmdCopyBuffer(command, rdramLocalBuffer, rdramBeforeBuffer, (uint)writebackCount, regions);
                }
                // The regions this batch writes back while it runs.
                if (slotWriteback[slot] == null || slotWriteback[slot].Length < writebackCount)
                    slotWriteback[slot] = new VkBufferCopy[Math.Max(64, writebackCount)];
                Array.Copy(rdramWritebackRegions, slotWriteback[slot], writebackCount);
                slotWritebackCount[slot] = writebackCount;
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
                if (sampleDispatches) diagSegment = DescribeSegment(in segment, s, segmentCount); // DIAG
                api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                    (uint)sizeof(RDPSegment), &segment);
                if (segmentLoads[s])
                {
                    uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpLoadPipeline);
                    api.vkCmdDispatch(command, GPUShader.LoadGroups, 1, 1);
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
                        if (segment.EnhancedBinBase != uint.MaxValue)
                        {
                            enhancedSegment.BinBase = segment.EnhancedBinBase;
                            enhancedSegment.BinTiles = segment.EnhancedBinTiles;
                        }
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                            (uint)sizeof(RDPSegment), &enhancedSegment);
                        uint profileQuery = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, enhancedTilePipelines[segmentVariants[s]]);
                        if (segment.EnhancedBinBase != uint.MaxValue)
                            api.vkCmdDispatch(command, segment.EnhancedBinTiles, 1, 1);
                        else if (segment.BinBase != uint.MaxValue)
                            api.vkCmdDispatch(command, segment.BinTiles, (uint)(renderScale * renderScale), 1);
                        else
                            api.vkCmdDispatch(command, segment.TilesX * (uint)renderScale,
                                segment.TilesY * (uint)renderScale, 1);
                        api.vkCmdPipelineBarrier2(command, &dependency);
                        EndRdpDispatchProfile(profileQuery, ProfileEnhanced, ref profileCount);
                    }

                    if (renderScale > 1 && BuildResolveRegions(in segment))
                    {
                        // Rasterized once, at the internal resolution: the native RDRAM is
                        // resolved from its samples, colors first (a fill's hidden word),
                        // then depth (its delta bits).
                        uint profileQueryResolve = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpResolvePipeline);
                        for (uint kind = 0; kind < 2; kind++)
                        {
                            if (kind == 1)
                                api.vkCmdPipelineBarrier2(command, &dependency);
                            for (int r = 0; r < resolveRegionCount; r++)
                            {
                                if (resolveRegions[r * 8] != kind)
                                    continue;
                                fixed (uint* region = &resolveRegions[r * 8])
                                {
                                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, 32, region);
                                    api.vkCmdDispatch(command, (region[5] - region[3] + 7u) / 8u, (region[6] - region[4] + 7u) / 8u, 1);
                                }
                            }
                        }
                        if (s + 1 < segmentCount)
                            api.vkCmdPipelineBarrier2(command, &dependency);
                        EndRdpDispatchProfile(profileQueryResolve, ProfileNative, ref profileCount);
                        continue;
                    }
                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0,
                        (uint)sizeof(RDPSegment), &segment);
                    uint profileQueryNative = BeginRdpDispatchProfile(sampleDispatches, gpuQuery, profileCount);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpTilePipelines[segmentVariants[s]]);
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
                if (asyncRdp)
                {
                    // Only the words this batch changed reach guest RDRAM: a CPU write made
                    // while the batch ran survives wherever the RDP did not draw.
                    writesDone.dstStageMask = VkPipelineStageFlags2.ComputeShader;
                    writesDone.dstAccessMask = VkAccessFlags2.ShaderStorageRead;
                }
                dependency.pMemoryBarriers = &writesDone;
                api.vkCmdPipelineBarrier2(command, &dependency);
                if (asyncRdp)
                {
                    VkDescriptorSet guestSet = descriptorSet;
                    api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &guestSet, 0, null);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, rdpWritebackPipeline);
                    uint* range = stackalloc uint[2];
                    for (int r = 0; r < writebackCount; r++)
                    {
                        range[0] = (uint)(rdramWritebackRegions[r].srcOffset >> 2);
                        range[1] = (uint)(rdramWritebackRegions[r].size >> 2);
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, 8, range);
                        api.vkCmdDispatch(command, (range[1] + 255u) / 256u, 1, 1);
                    }
                }
                else
                {
                    fixed (VkBufferCopy* regions = rdramWritebackRegions)
                        api.vkCmdCopyBuffer(command, rdramLocalBuffer, rdramBuffer, (uint)writebackCount, regions);
                }
                var writebackDone = new VkMemoryBarrier2
                {
                    srcStageMask = asyncRdp ? VkPipelineStageFlags2.ComputeShader : VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = asyncRdp ? VkAccessFlags2.ShaderStorageWrite : VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.HostRead | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.TransferRead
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
            DiagRecordFrameDump((int)MathF.Ceiling(scanoutWidth * renderFactor), (int)MathF.Ceiling(scanoutHeight * renderFactor)); // DIAG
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
            for (int variant = 0; variant < RDPSegments.TileVariants; variant++)
            {
                if (enhancedTilePipelines[variant] != VkPipeline.Null) api.vkDestroyPipeline(enhancedTilePipelines[variant]);
                if (rdpTilePipelines[variant] != VkPipeline.Null) api.vkDestroyPipeline(rdpTilePipelines[variant]);
                enhancedTilePipelines[variant] = rdpTilePipelines[variant] = VkPipeline.Null;
            }
            if (viPipeline != VkPipeline.Null) api.vkDestroyPipeline(viPipeline);
            if (rdpFillPipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpFillPipeline);
            if (enhancedFillPipeline != VkPipeline.Null) api.vkDestroyPipeline(enhancedFillPipeline);
            if (rdpLoadPipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpLoadPipeline);
            if (rdpResolvePipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpResolvePipeline);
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
            if (rdpWritebackPipeline != VkPipeline.Null) api.vkDestroyPipeline(rdpWritebackPipeline);
            if (rdramBeforeBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramBeforeBuffer);
            if (rdramBeforeMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramBeforeMemory);
            if (rdramLocalBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramLocalBuffer);
            if (rdramLocalMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramLocalMemory);
            if (rdramBuffer != VkBuffer.Null) api.vkDestroyBuffer(rdramBuffer);
            if (rdramMemory != VkDeviceMemory.Null) api.vkFreeMemory(rdramMemory);
        }
    }
}
