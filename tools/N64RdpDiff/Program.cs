using System.Diagnostics;
using System.Runtime.InteropServices;
using PX86.N64Emulator.HWController;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

// Differential check of the RDP's tiled GPU passes against the per-operation shaders
// they replace.
//
//   N64RdpDiff <capture.rdpc> <spv dir> [batch operations]
//
// The capture (N64JitDiff rdpcap) holds RDRAM and the decoded operations of a few
// full-sync batches. Both renderers start from that RDRAM, zero TMEM and fully covered
// coverage memory, and run every operation; RDRAM, coverage and TMEM must then agree
// word for word. The reference records the old RecordRDP: one dispatch per operation
// with barriers between. The candidate records the new one: RDPSegments, then a load
// pass and a tile pass per segment, one submission-sized batch at a time (the capture's
// full syncs, or [batch operations]). The spv directory holds the shaders compiled from
// GPUShader.cs (rdp_tiles.spv, rdp_loads.spv) and its predecessor (old_fill.spv,
// old_triangle.spv, old_load.spv).
unsafe class Program
{
    const ulong RamSize = 8 * 1024 * 1024;
    const ulong CoverageSize = RamSize / 2 * 4;
    const ulong OperationBytes = 4096 * 512;
    const ulong VersionBytes = 4096UL * 4096;
    const ulong ReadbackBytes = RamSize + CoverageSize + 4096;

    static VkInstance instance;
    static VkInstanceApi ia;
    static VkPhysicalDevice physical;
    static VkDevice device;
    static VkDeviceApi api;
    static VkQueue queue;
    static uint family;
    static VkPhysicalDeviceMemoryProperties memory;
    static VkBuffer ram, tmem, hidden, packet, ops, versions, readback, opsHost;
    static VkDeviceMemory ramMemory, tmemMemory, hiddenMemory, packetMemory, opsMemory, versionsMemory, readbackMemory, opsHostMemory;
    static byte* readbackMapped, opsHostMapped;
    static VkDescriptorSetLayout setLayout;
    static VkPipelineLayout pipelineLayout;
    static VkDescriptorPool pool;
    static VkDescriptorSet setOld, setNew;
    static VkPipeline oldFill, oldTriangle, oldLoad, newTiles, newLoads;
    static VkCommandPool commandPool;
    static VkCommandBuffer command;
    static VkFence fence;
    static string passes = "ab";
    static long buildTicks;
    static ulong hostOperationBytes;

    [StructLayout(LayoutKind.Sequential)]
    struct RDPFillParameters
    {
        public uint Address, Stride, Size, Color;
        public uint Left, Top, Right, Bottom;
        public uint WordCount, Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RDPDrawParameters
    {
        public uint Address, Width, Size, Depth;
        public uint ScissorLeft, ScissorTop, ScissorRight, ScissorBottom;
        public uint Opcode, OtherModesHigh, OtherModesLow, Flags;
        public uint TextureAddress, TextureWidth, TextureSize, TextureFormat;
        public uint TileLine, TileTmem, TileFormat, TileSize;
        public uint TileS, TileT, TileBoundsS, TileBoundsT;
        public uint PrimitiveColor, EnvironmentColor, CombineHigh, CombineLow;
        public uint Left, Top, Right, Bottom;
    }

    static int Main(string[] args)
    {
        byte[] file = File.ReadAllBytes(args[0]);
        if (file.Length < 16 || file[0] != (byte)'R' || file[3] != (byte)'C')
        {
            Console.WriteLine("not an rdpcap file");
            return 2;
        }
        int frames = BitConverter.ToInt32(file, 8);
        int count = BitConverter.ToInt32(file, 12);
        int[] ends = new int[frames];
        for (int i = 0; i < frames; i++)
            ends[i] = BitConverter.ToInt32(file, 16 + 4 * i);
        int ramOffset = 16 + 4 * frames;
        byte[] ramImage = file.AsSpan(ramOffset, (int)RamSize).ToArray();
        byte[] opImage = file.AsSpan(ramOffset + (int)RamSize, count * 512).ToArray();
        int batch = args.Length > 2 ? int.Parse(args[2]) : 0;
        // [limit]: only the first operations (bisecting a difference).
        if (args.Length > 4 && int.Parse(args[4]) > 0)
        {
            count = Math.Min(count, int.Parse(args[4]));
            ends = ends.Select(e => Math.Min(e, count)).Distinct().ToArray();
            if (ends[^1] != count) ends = [.. ends, count];
        }
        int runs = args.Length > 4 && int.Parse(args[4]) > 0 ? 1 : 5;
        // [pass]: time only the load pass ("a") or the tile pass ("b").
        passes = args.Length > 5 ? args[5] : "ab";
        int[] batchEnds = batch > 0
            ? Enumerable.Range(1, (count + batch - 1) / batch).Select(b => Math.Min(count, b * batch)).ToArray()
            : ends;
        Console.WriteLine($"{Path.GetFileName(args[0])}: {count} operations, {frames} full syncs; candidate batches: {batchEnds.Length}");

        hostOperationBytes = Math.Max(64UL * 1024 * 1024, (ulong)count * 512);
        if (Init(args[1]) < 0)
            return 2;

        double oldRecord = 0, oldGpu = double.MaxValue, newRecord = 0, newGpu = double.MaxValue;
        byte[] oldOut = null, newOut = null;
        for (int run = 0; run < runs; run++)
        {
            Reset(ramImage);
            var sw = Stopwatch.StartNew();
            Begin();
            fixed (byte* p = opImage)
                RecordOld((DPC.DrawOperation*)p, count);
            oldRecord = sw.Elapsed.TotalMilliseconds;
            oldGpu = Math.Min(oldGpu, Submit());
            byte[] oldRun = Readback();
            if (oldOut != null && !oldRun.AsSpan().SequenceEqual(oldOut))
                Console.WriteLine($"reference run {run} differs from run 0");
            oldOut ??= oldRun;

            Reset(ramImage);
            sw.Restart();
            new ReadOnlySpan<byte>(opImage).CopyTo(new Span<byte>(opsHostMapped, opImage.Length));
            Begin();
            int segmentTotal = RecordNew((DPC.DrawOperation*)opsHostMapped, batchEnds);
            newRecord = sw.Elapsed.TotalMilliseconds;
            newGpu = Math.Min(newGpu, Submit());
            byte[] newRun = Readback();
            if (newOut != null && !newRun.AsSpan().SequenceEqual(newOut))
                Console.WriteLine($"candidate run {run} differs from run 0");
            newOut ??= newRun;
            if (run == 0)
                Console.WriteLine($"candidate segments: {segmentTotal}");
        }
        Console.WriteLine($"reference: record {oldRecord:0.00} ms, GPU {oldGpu:0.00} ms");
        Console.WriteLine($"candidate: record {newRecord:0.00} ms, GPU {newGpu:0.00} ms; RDPSegments.Build {buildTicks * 1000.0 / Stopwatch.Frequency / runs:0.000} ms per run");

        int bad = Compare("RDRAM", oldOut, newOut, 0, (int)RamSize, 4);
        bad += Compare("coverage", oldOut, newOut, (int)RamSize, (int)CoverageSize, 4);
        bad += Compare("TMEM", oldOut, newOut, (int)(RamSize + CoverageSize), 4096, 4);
        if (args.Length > 3 && args[3] != "-")
        {
            File.WriteAllBytes(args[3] + ".old.bin", oldOut);
            File.WriteAllBytes(args[3] + ".new.bin", newOut);
        }
        Console.WriteLine(bad == 0 ? "IDENTICAL" : "DIFFERENT");
        return bad == 0 ? 0 : 1;
    }

    static int Compare(string name, byte[] a, byte[] b, int offset, int length, int unit)
    {
        int differ = 0, first = -1;
        uint lowest = uint.MaxValue, highest = 0;
        for (int i = 0; i < length; i += unit)
        {
            if (BitConverter.ToUInt32(a, offset + i) == BitConverter.ToUInt32(b, offset + i))
                continue;
            if (first < 0) first = i;
            differ++;
            lowest = Math.Min(lowest, (uint)i);
            highest = Math.Max(highest, (uint)i);
        }
        if (differ == 0)
        {
            Console.WriteLine($"{name}: identical");
            return 0;
        }
        Console.WriteLine($"{name}: {differ} words differ in 0x{lowest:X6}..0x{highest:X6}");
        int shown = 0;
        for (int i = first; i < length && shown < 12; i += unit)
        {
            uint x = BitConverter.ToUInt32(a, offset + i), y = BitConverter.ToUInt32(b, offset + i);
            if (x == y) continue;
            Console.WriteLine($"  +0x{i:X6}: reference {x:X8} candidate {y:X8}");
            shown++;
        }
        return 1;
    }

    // ---- reference: the old RecordRDP

    static void RecordOld(DPC.DrawOperation* operations, int count)
    {
        VkDescriptorSet set = setOld;
        api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, pipelineLayout, 0, 1, &set, 0, null);
        for (int i = 0; i < count; i++)
        {
            ref DPC.DrawOperation op = ref operations[i];
            var between = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite
            };
            var order = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &between };
            api.vkCmdPipelineBarrier2(command, &order);

            if (op.Kind == DPC.OperationFill && ((op.OtherModesHigh >> 20) & 3u) == 3u)
            {
                uint left = Math.Max(op.Left, op.ScissorLeft);
                uint top = Math.Max(op.Top, op.ScissorTop);
                uint right = Math.Min(op.Right, Math.Min(op.ScissorRight, op.Width));
                uint bottom = Math.Min(op.Bottom, op.ScissorBottom);
                if (left >= right || top >= bottom || (op.Size != 2 && op.Size != 3))
                    continue;
                uint bpp = op.Size == 2 ? 2u : 4u;
                if ((ulong)op.Address + (ulong)op.Width * bottom * bpp > RamSize)
                    continue;
                uint words = (uint)(((ulong)op.Width * bottom * bpp + 3) / 4);
                var fill = new RDPFillParameters
                {
                    Address = op.Address, Stride = op.Width, Size = op.Size, Color = op.FillColor,
                    Left = left, Top = top, Right = right, Bottom = bottom, WordCount = words
                };
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, oldFill);
                api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPFillParameters), &fill);
                api.vkCmdDispatch(command, (words + 127u) / 128u, 1, 1);
                continue;
            }

            var parameters = new RDPDrawParameters
            {
                Address = op.Address, Width = op.Width, Size = op.Size, Depth = op.Depth,
                ScissorLeft = op.ScissorLeft, ScissorTop = op.ScissorTop,
                ScissorRight = op.ScissorRight, ScissorBottom = op.ScissorBottom,
                Opcode = op.Opcode, OtherModesHigh = op.OtherModesHigh,
                OtherModesLow = op.OtherModesLow, Flags = op.TilePalette | ((op.BlendColor & 255u) << 8) |
                    ((op.Kind == DPC.OperationLoad ? op.LoadDxt : op.PrimitiveDepth) << 16),
                TextureAddress = op.TextureAddress, TextureWidth = op.TextureWidth,
                TextureSize = op.TextureSize, TextureFormat = op.TextureFormat,
                TileLine = op.TileLine, TileTmem = op.TileTmem,
                TileFormat = op.TileFormat, TileSize = op.TileSize,
                TileS = op.TileS, TileT = op.TileT,
                TileBoundsS = op.TileBoundsS, TileBoundsT = op.TileBoundsT,
                PrimitiveColor = op.PrimitiveColor, EnvironmentColor = op.EnvironmentColor,
                CombineHigh = op.CombineHigh, CombineLow = op.CombineLow,
                Left = op.Left, Top = op.Top, Right = op.Right, Bottom = op.Bottom
            };
            fixed (uint* words = op.Packet)
                api.vkCmdUpdateBuffer(command, packet, 0, 256, words);
            var packetReady = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead
            };
            var packetBarrier = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &packetReady };
            api.vkCmdPipelineBarrier2(command, &packetBarrier);
            api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPDrawParameters), &parameters);

            if (op.Kind == DPC.OperationLoad)
            {
                if (op.Opcode != 0x30 && op.Opcode != 0x33 && op.Opcode != 0x34)
                    continue;
                uint columns = op.Opcode == 0x33 ? op.Right - op.Left + 1u : ((op.Right - op.Left) >> 2) + 1u;
                uint rows = op.Opcode == 0x34 ? ((op.Bottom - op.Top) >> 2) + 1u : 1u;
                uint bytes = op.TextureSize switch
                {
                    0 => (columns + 1u) / 2u,
                    1 => columns,
                    2 => columns * 2u,
                    _ => columns * 4u
                };
                uint words = op.Opcode == 0x30 ? columns :
                    op.TextureSize == 3 && op.TileSize == 3 ? ((columns + 1u) / 2u) * rows :
                    ((bytes + 3u) / 4u) * rows;
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, oldLoad);
                api.vkCmdDispatch(command, (words + 63u) / 64u, 1, 1);
                continue;
            }
            if (op.Kind != DPC.OperationTriangle && op.Kind != DPC.OperationRectangle && op.Kind != DPC.OperationFill)
                continue;
            if (op.Right <= op.Left || op.Bottom <= op.Top)
                continue;
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, oldTriangle);
            uint firstX = op.Left & ~1u;
            uint lastX = Math.Min(op.Right, op.Width);
            if (firstX >= lastX)
                continue;
            uint pairsPerRow = (lastX - firstX + 1u) / 2u;
            bool compact = (op.Width & 1u) == 0u && ((pairsPerRow + 127u) / 128u) * 128u < op.Width / 2u;
            if (compact)
                api.vkCmdDispatch(command, (pairsPerRow + 127u) / 128u, op.Bottom - op.Top, 1);
            else
            {
                uint firstWord = (op.Top * op.Width) / 2u;
                uint lastWord = (op.Bottom * op.Width + 1u) / 2u;
                api.vkCmdDispatch(command, (lastWord - firstWord + 127u) / 128u, 1, 1);
            }
        }
    }

    // ---- candidate: the new RecordRDP, one batch (submission) at a time

    static int RecordNew(DPC.DrawOperation* operations, int[] batchEnds)
    {
        var segments = new RDPSegment[4096];
        var loads = new bool[4096];
        int total = 0;
        int start = 0;
        VkDescriptorSet set = setNew;
        foreach (int end in batchEnds)
        {
            int count = end - start;
            if (count <= 0)
                continue;
            int segmentCount;
            long b0 = Stopwatch.GetTimestamp();
            fixed (RDPSegment* s = segments)
            fixed (bool* l = loads)
                segmentCount = RDPSegments.Build(operations + start, count, s, l);
            buildTicks += Stopwatch.GetTimestamp() - b0;
            total += segmentCount;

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
            var copy = new VkBufferCopy { srcOffset = (ulong)start * 512, dstOffset = 0, size = (ulong)count * 512 };
            api.vkCmdCopyBuffer(command, opsHost, ops, 1, &copy);
            var uploaded = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            dependency.pMemoryBarriers = &uploaded;
            api.vkCmdPipelineBarrier2(command, &dependency);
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
                api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPSegment), &segment);
                if (loads[s] && passes.Contains('a'))
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, newLoads);
                    api.vkCmdDispatch(command, 1, 1, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
                if (segment.TilesX != 0 && segment.TilesY != 0 && passes.Contains('b'))
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, newTiles);
                    api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
            }
            start = end;
        }
        return total;
    }

    // ---- shared state and submission

    static void Reset(byte[] ramImage)
    {
        fixed (byte* p = ramImage)
            Buffer.MemoryCopy(p, readbackMapped, RamSize, RamSize);
        Begin();
        var copy = new VkBufferCopy { size = RamSize };
        api.vkCmdCopyBuffer(command, readback, ram, 1, &copy);
        api.vkCmdFillBuffer(command, tmem, 0, 4096, 0);
        api.vkCmdFillBuffer(command, hidden, 0, CoverageSize, 7);
        Barrier();
        Submit();
    }

    static byte[] Readback()
    {
        Begin();
        Barrier();
        var copy = new VkBufferCopy { size = RamSize };
        api.vkCmdCopyBuffer(command, ram, readback, 1, &copy);
        copy = new VkBufferCopy { dstOffset = RamSize, size = CoverageSize };
        api.vkCmdCopyBuffer(command, hidden, readback, 1, &copy);
        copy = new VkBufferCopy { dstOffset = RamSize + CoverageSize, size = 4096 };
        api.vkCmdCopyBuffer(command, tmem, readback, 1, &copy);
        var toHost = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &toHost };
        api.vkCmdPipelineBarrier2(command, &dependency);
        Submit();
        return new ReadOnlySpan<byte>(readbackMapped, (int)ReadbackBytes).ToArray();
    }

    static void Barrier()
    {
        var all = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands,
            srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands,
            dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &all };
        api.vkCmdPipelineBarrier2(command, &dependency);
    }

    static void Begin()
    {
        Check(api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None), "reset pool");
        Check(api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit), "begin");
    }

    // Returns the submission's wall time (submit to fence) in milliseconds.
    static double Submit()
    {
        Check(api.vkEndCommandBuffer(command), "end");
        Check(api.vkResetFences(fence), "reset fence");
        var commands = new VkCommandBufferSubmitInfo { commandBuffer = command };
        var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &commands };
        long t0 = Stopwatch.GetTimestamp();
        Check(api.vkQueueSubmit2(queue, submit, fence), "submit");
        Check(api.vkWaitForFences(fence, true, ulong.MaxValue), "wait");
        return (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
    }

    static void Check(VkResult result, string what)
    {
        if (result != VkResult.Success)
            throw new InvalidOperationException($"{what}: {result}");
    }

    // ---- setup

    static int Init(string spvDirectory)
    {
        Check(vkInitialize(), "loader");
        fixed (byte* name = "N64RdpDiff\0"u8)
        {
            var application = new VkApplicationInfo { pApplicationName = name, pEngineName = name, apiVersion = VkVersion.Version_1_3 };
            var info = new VkInstanceCreateInfo { pApplicationInfo = &application };
            Check(vkCreateInstance(in info, out instance), "instance");
        }
        ia = new VkInstanceApi(instance);
        ia.vkEnumeratePhysicalDevices(out uint count);
        var candidates = new VkPhysicalDevice[count];
        ia.vkEnumeratePhysicalDevices(candidates);
        int best = -1;
        foreach (VkPhysicalDevice candidate in candidates)
        {
            var properties = ia.vkGetPhysicalDeviceProperties(candidate);
            if (properties.apiVersion < VkVersion.Version_1_3)
                continue;
            ia.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
            var families = new VkQueueFamilyProperties[familyCount];
            ia.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);
            for (uint f = 0; f < familyCount; f++)
            {
                if ((families[f].queueFlags & VkQueueFlags.Compute) == 0)
                    continue;
                int score = properties.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2 : 1;
                if (score <= best)
                    continue;
                best = score;
                physical = candidate;
                family = f;
            }
        }
        if (best < 0)
        {
            Console.WriteLine("no Vulkan 1.3 compute device");
            return -1;
        }
        var chosen = ia.vkGetPhysicalDeviceProperties(physical);
        Console.WriteLine($"device: {Marshal.PtrToStringUTF8((IntPtr)chosen.deviceName)}");
        float priority = 1;
        var queueInfo = new VkDeviceQueueCreateInfo { queueFamilyIndex = family, queueCount = 1, pQueuePriorities = &priority };
        var enabled13 = new VkPhysicalDeviceVulkan13Features { synchronization2 = true };
        var deviceInfo = new VkDeviceCreateInfo { pNext = &enabled13, queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo };
        Check(ia.vkCreateDevice(physical, in deviceInfo, out device), "device");
        api = new VkDeviceApi(ia, device);
        api.vkGetDeviceQueue(family, 0, out queue);
        ia.vkGetPhysicalDeviceMemoryProperties(physical, out memory);

        const VkBufferUsageFlags storage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc;
        // RDRAM lives in host memory, as the emulator's imported RDRAM does.
        CreateBuffer(RamSize, storage, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, out ram, out ramMemory, true);
        CreateBuffer(4096, storage, VkMemoryPropertyFlags.DeviceLocal, out tmem, out tmemMemory);
        CreateBuffer(CoverageSize, storage, VkMemoryPropertyFlags.DeviceLocal, out hidden, out hiddenMemory);
        CreateBuffer(256, storage, VkMemoryPropertyFlags.DeviceLocal, out packet, out packetMemory);
        CreateBuffer(OperationBytes, storage, VkMemoryPropertyFlags.DeviceLocal, out ops, out opsMemory);
        CreateBuffer(VersionBytes, storage, VkMemoryPropertyFlags.DeviceLocal, out versions, out versionsMemory);
        const VkMemoryPropertyFlags host = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        CreateBuffer(ReadbackBytes, VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc, host, out readback, out readbackMemory);
        // Staging as the emulator prefers it: host-cached (DPC and RDPSegments read it back).
        CreateBuffer(hostOperationBytes, VkBufferUsageFlags.TransferSrc, host | VkMemoryPropertyFlags.HostCached, out opsHost, out opsHostMemory);
        void* mapped;
        Check(api.vkMapMemory(readbackMemory, 0, ReadbackBytes, 0, &mapped), "map");
        readbackMapped = (byte*)mapped;
        Check(api.vkMapMemory(opsHostMemory, 0, hostOperationBytes, 0, &mapped), "map");
        opsHostMapped = (byte*)mapped;

        var bindings = stackalloc VkDescriptorSetLayoutBinding[6];
        for (uint b = 0; b < 6; b++)
            bindings[b] = new VkDescriptorSetLayoutBinding
            {
                binding = b, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 6, pBindings = bindings };
        Check(api.vkCreateDescriptorSetLayout(in layoutInfo, out setLayout), "set layout");
        VkDescriptorSetLayout layout = setLayout;
        var push = new VkPushConstantRange { size = 128, stageFlags = VkShaderStageFlags.Compute };
        var pipelineInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &layout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
        Check(api.vkCreatePipelineLayout(in pipelineInfo, out pipelineLayout), "pipeline layout");
        var size = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 12 };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 2, poolSizeCount = 1, pPoolSizes = &size };
        Check(api.vkCreateDescriptorPool(in poolInfo, out pool), "pool");
        var layouts = stackalloc VkDescriptorSetLayout[2] { setLayout, setLayout };
        var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 2, pSetLayouts = layouts };
        var sets = stackalloc VkDescriptorSet[2];
        Check(api.vkAllocateDescriptorSets(&allocation, sets), "sets");
        setOld = sets[0];
        setNew = sets[1];
        // Binding 1 is the VI image in the emulator; no RDP shader uses it.
        WriteSet(setOld, [ram, tmem, tmem, packet, hidden, versions], [RamSize, 4096, 4096, 256, CoverageSize, VersionBytes]);
        WriteSet(setNew, [ram, tmem, tmem, ops, hidden, versions], [RamSize, 4096, 4096, OperationBytes, CoverageSize, VersionBytes]);

        var pipelineClock = Stopwatch.StartNew();
        oldFill = Pipeline(Path.Combine(spvDirectory, "old_fill.spv"));
        oldTriangle = Pipeline(Path.Combine(spvDirectory, "old_triangle.spv"));
        oldLoad = Pipeline(Path.Combine(spvDirectory, "old_load.spv"));
        newTiles = Pipeline(Path.Combine(spvDirectory, "rdp_tiles.spv"));
        newLoads = Pipeline(Path.Combine(spvDirectory, "rdp_loads.spv"));
        Console.WriteLine($"pipelines: {pipelineClock.ElapsedMilliseconds} ms");
        var tileClock = Stopwatch.StartNew();
        Pipeline(Path.Combine(spvDirectory, "rdp_tiles.spv"));
        Console.WriteLine($"tile pipeline alone: {tileClock.ElapsedMilliseconds} ms");

        Check(api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, family, out commandPool), "command pool");
        Check(api.vkAllocateCommandBuffer(commandPool, out command), "command buffer");
        Check(api.vkCreateFence(out fence), "fence");
        return 0;
    }

    static void WriteSet(VkDescriptorSet set, VkBuffer[] buffers, ulong[] ranges)
    {
        var infos = stackalloc VkDescriptorBufferInfo[6];
        var writes = stackalloc VkWriteDescriptorSet[6];
        for (int b = 0; b < 6; b++)
        {
            infos[b] = new VkDescriptorBufferInfo { buffer = buffers[b], range = ranges[b] };
            writes[b] = new VkWriteDescriptorSet
            {
                dstSet = set, dstBinding = (uint)b, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[b]
            };
        }
        api.vkUpdateDescriptorSets(6, writes, 0, null);
    }

    static VkPipeline Pipeline(string path)
    {
        byte[] spirv = File.ReadAllBytes(path);
        VkPipeline pipeline;
        fixed (byte* bytes = spirv)
        fixed (byte* entry = "main\0"u8)
        {
            var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)bytes };
            Check(api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module), "module " + path);
            var info = new VkComputePipelineCreateInfo
            {
                layout = pipelineLayout,
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry }
            };
            Check(api.vkCreateComputePipeline(VkPipelineCache.Null, info, out pipeline), "pipeline " + path);
            api.vkDestroyShaderModule(module);
        }
        return pipeline;
    }

    static void CreateBuffer(ulong size, VkBufferUsageFlags usage, VkMemoryPropertyFlags flags, out VkBuffer buffer, out VkDeviceMemory bufferMemory, bool hostOnly = false)
    {
        var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
        Check(api.vkCreateBuffer(in info, out buffer), "buffer");
        api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
        uint type = uint.MaxValue;
        for (uint i = 0; i < memory.memoryTypeCount; i++)
        {
            if ((requirements.memoryTypeBits & (1u << (int)i)) == 0 || (memory.memoryTypes[(int)i].propertyFlags & flags) != flags)
                continue;
            if (hostOnly && (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0)
                continue;
            type = i;
            break;
        }
        var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = type };
        Check(api.vkAllocateMemory(&allocation, out bufferMemory), "memory");
        Check(api.vkBindBufferMemory(buffer, bufferMemory, 0), "bind");
    }
}
