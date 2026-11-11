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
    static VkBuffer ram, tmem, hidden, packet, ops, versions, readback, opsHost, bins, binsHost;
    static VkDeviceMemory binsMemory, binsHostMemory;
    static uint* binsHostMapped;
    static VkDeviceMemory ramMemory, tmemMemory, hiddenMemory, packetMemory, opsMemory, versionsMemory, readbackMemory, opsHostMemory;
    static byte* readbackMapped, opsHostMapped;
    static VkDescriptorSetLayout setLayout;
    static VkPipelineLayout pipelineLayout;
    static VkDescriptorPool pool;
    static VkDescriptorSet setOld, setNew;
    static VkPipeline oldFill, oldTriangle, oldLoad, newTiles, newLoads, baseTiles, baseLoads;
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
        cpuRam = ramImage;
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
        // Optional run count (minimum GPU time over the runs; more runs ride out clock ramps).
        if (args.Length > 12) runs = int.Parse(args[12]);
        // [pass]: time only the load pass ("a") or the tile pass ("b").
        passes = args.Length > 5 ? args[5] : "ab";
        // [linked]: the candidate gets linked events, not event lists.
        candidateLists = !(args.Length > 6 && args[6] == "linked");
        binned = args.Length > 7 && args[7] == "binned";
        scale = args.Length > 9 ? int.Parse(args[9]) : 1;
        requiredWave = args.Length > 10 ? uint.Parse(args[10]) : 0u;
        // The candidate load pass's workgroup count (the reference dispatches one).
        loadGroups = args.Length > 11 && uint.Parse(args[11]) != 0 ? uint.Parse(args[11]) : 8u;
        cpuLoads = args.Length > 8 && args[8] == "cpuloads";
        InitBinner();
        int[] batchEnds = batch > 0
            ? Enumerable.Range(1, (count + batch - 1) / batch).Select(b => Math.Min(count, b * batch)).ToArray()
            : ends;
        Console.WriteLine($"{Path.GetFileName(args[0])}: {count} operations, {frames} full syncs; candidate batches: {batchEnds.Length}");

        hostOperationBytes = Math.Max(64UL * 1024 * 1024, (ulong)count * 512);
        if (Init(args[1]) < 0)
            return 2;

        double oldRecord = 0, oldGpu = double.MaxValue, newRecord = 0, newGpu = double.MaxValue;
        byte[] oldOut = null, newOut = null, oldEnh = null, newEnh = null;
        for (int run = 0; run < runs; run++)
        {
            Reset(ramImage);
            var sw = Stopwatch.StartNew();
            if (baseTiles != VkPipeline.Null)
            {
                new ReadOnlySpan<byte>(opImage).CopyTo(new Span<byte>(opsHostMapped, opImage.Length));
                Begin();
                currentTilesEnh = baseTilesEnh;
                useVariants = false;
                RecordTiled((DPC.DrawOperation*)opsHostMapped, batchEnds, baseTiles, baseLoads, false);
            }
            else
            {
                Begin();
                fixed (byte* p = opImage)
                    RecordOld((DPC.DrawOperation*)p, count);
            }
            oldRecord = sw.Elapsed.TotalMilliseconds;
            oldGpu = Math.Min(oldGpu, Submit());
            byte[] oldRun = Readback();
            oldEnh ??= lastEnhanced;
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
            newEnh ??= lastEnhanced;
            if (newOut != null && !newRun.AsSpan().SequenceEqual(newOut))
                Console.WriteLine($"candidate run {run} differs from run 0");
            newOut ??= newRun;
            if (run == 0)
                Console.WriteLine($"candidate segments: {segmentTotal}");
        }
        if (cpuLoads)
            Console.WriteLine($"CPU-loaded batches {cpuBatches}, GPU-loaded {gpuBatches}; CPU load time {cpuLoadTicks * 1000.0 / Stopwatch.Frequency:0.000} ms per run");
        if (cpuLoads)
        {
            // Event census of the capture (loads, versions, items).
            long loadsN = 0, versionsN = 0, itemsN = 0;
            {
                var o = (DPC.DrawOperation*)opsHostMapped;
                for (int i = 0; i < count; i++)
                {
                    uint* w = (uint*)(o + i);
                    if (w[0] == 3u) loadsN++;
                    else if (w[50] != 0) versionsN++;
                }
            }
            Console.WriteLine($"census: {loadsN} loads, {versionsN} TmemWrite draws");
        }
        if (binned)
            Console.WriteLine($"BuildTileBins: {binTicks * 1000.0 / Stopwatch.Frequency / binCalls:0.000} ms per batch over {binCalls} batches (all runs, both sides)");
        Console.WriteLine($"reference: record {oldRecord:0.00} ms, GPU {oldGpu:0.00} ms");
        Console.WriteLine($"TMEM chains (all runs, both sides): {chainSegments} segments, {chainEvents} events ({chainLoads} loads), longest {chainMax}");
        Console.WriteLine($"segments by tile variant: {string.Join(", ", variantSegments)}");
        Console.WriteLine($"candidate: record {newRecord:0.00} ms, GPU {newGpu:0.00} ms; RDPSegments.Build {buildTicks * 1000.0 / Stopwatch.Frequency / runs:0.000} ms per run");

        int bad = Compare("RDRAM", oldOut, newOut, 0, (int)RamSize, 4);
        if (oldEnh != null && newEnh != null)
        {
            bad += Compare("enhanced color", oldEnh, newEnh, 0, (int)enhImageBytes, 4);
            bad += Compare("enhanced depth", oldEnh, newEnh, (int)enhImageBytes, (int)enhImageBytes, 4);
        }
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

    static bool candidateLists = true;
    // [scale]: the emulator's upscaled path (enhanced pass + native resolve) at this scale.
    static int scale = 1;
    static VkImage enhColor, enhDepth;
    static VkImageView enhColorView, enhDepthView;
    static VkDeviceMemory enhColorMemory, enhDepthMemory;
    static ulong enhImageBytes;
    static uint enhSide, enhRows, enhLayers;
    static VkBuffer enhReadback;
    static VkDeviceMemory enhReadbackMemory;
    static byte* enhReadbackMapped;
    static VkPipeline newTilesEnh, baseTilesEnh, resolvePipeline;
    static System.Reflection.MethodInfo buildResolveRegions;
    static System.Reflection.FieldInfo resolveCountField, resolveRegionsField;
    // [binned]: both sides use the emulator's real tile bins (RDPVulkan.BuildTileBins).
    static bool binned;
    static object binner;
    static System.Reflection.MethodInfo buildTileBins;
    static System.Reflection.FieldInfo binnerSegments;
    static DPC binnerDpc;
    static byte* binnerStaging;
    const ulong BinnerOperationBytes = 4096UL * 512;

    // [cpuloads]: the candidate runs TMEM loads on the CPU (RDPTmemLoader) where a batch
    // qualifies, as the emulator does.
    static bool cpuLoads;
    static uint* cpuTmem;
    static bool cpuTmemValid;
    static byte[] cpuRam;
    static System.Reflection.MethodInfo buildWriteback;
    static System.Reflection.FieldInfo writebackRegionsField;
    static List<ulong> gpuWritten = new();
    static int cpuBatches, gpuBatches;
    static long cpuLoadTicks, binTicks, binCalls;

    static void InitBinner()
    {
        var t = typeof(RDPVulkan);
        const System.Reflection.BindingFlags F = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance;
        binnerDpc = (DPC)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(DPC));
        binner = new RDPVulkan(null, null, binnerDpc, null);
        t.GetField("dpc", F).SetValue(binner, binnerDpc);
        binnerSegments = t.GetField("segments", F);
        binnerSegments.SetValue(binner, new RDPSegment[4096]);
        t.GetField("segmentLoads", F).SetValue(binner, new bool[4096]);
        t.GetField("nativeFillSegments", F).SetValue(binner, new bool[4096]);
        t.GetField("tileBinCounts", F).SetValue(binner, new uint[128 * 128]);
        t.GetField("tileBinCursors", F).SetValue(binner, new uint[128 * 128]);
        t.GetField("triangleBinRanges", F).SetValue(binner, new uint[4096 * 128]);
        t.GetField("renderScale", F).SetValue(binner, scale);
        buildResolveRegions = t.GetMethod("BuildResolveRegions", F);
        resolveCountField = t.GetField("resolveRegionCount", F);
        resolveRegionsField = t.GetField("resolveRegions", F);
        t.GetField("slot", F).SetValue(binner, 0);
        ulong slotBytes = BinnerOperationBytes + 4UL * 1024 * 1024 + 2UL * 1024 * 1024;
        binnerStaging = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)slotBytes);
        t.GetField("stagingMapped", F).SetValue(binner, System.Reflection.Pointer.Box(binnerStaging, typeof(byte*)));
        buildTileBins = t.GetMethod("BuildTileBins", F);
        buildEventLists = t.GetMethod("BuildTmemEventLists", F);
        binnerLoads = new bool[4096];
        t.GetField("segmentLoads", F).SetValue(binner, binnerLoads);
        t.GetField("rdramWritebackIntervals", F).SetValue(binner, new ulong[4096 * 2]);
        writebackRegionsField = t.GetField("rdramWritebackRegions", F);
        writebackRegionsField.SetValue(binner, new VkBufferCopy[4096 * 2]);
        buildWriteback = t.GetMethod("BuildRDRAMWriteback", F);
    }
    static uint loadGroups = 1;
    static System.Reflection.MethodInfo buildEventLists;
    static bool[] binnerLoads;
    static long chainEvents, chainLoads, chainSegments, chainMax, chainStart;
    static VkPipeline currentTilesEnh;
    // Candidate tile variants (rdp_tiles_v<n>.spv / rdp_tiles_enh_v<n>.spv), selected per
    // segment by RDPSegments.Build; null entries use the full candidate shader.
    static VkPipeline[] variantTiles = new VkPipeline[RDPSegments.TileVariants];
    static VkPipeline[] variantTilesEnh = new VkPipeline[RDPSegments.TileVariants];
    static bool useVariants;
    static long[] variantSegments = new long[RDPSegments.TileVariants];
    static int RecordNew(DPC.DrawOperation* operations, int[] batchEnds)
    {
        currentTilesEnh = newTilesEnh;
        useVariants = true;
        if (cpuLoads)
        {
            if (cpuTmem == null)
                cpuTmem = (uint*)System.Runtime.InteropServices.NativeMemory.Alloc(4096);
            new Span<byte>(cpuTmem, 4096).Clear();
            cpuTmemValid = true;
            gpuWritten.Clear();
            cpuBatches = gpuBatches = 0;
            cpuLoadTicks = 0;
        }
        return RecordTiled(operations, batchEnds, newTiles, newLoads, candidateLists, cpuLoads);
    }

    static int RecordTiled(DPC.DrawOperation* operations, int[] batchEnds, VkPipeline tilePipeline, VkPipeline loadPipeline,
        bool eventLists = false, bool cpuMode = false)
    {
        int listCursor = 0;
        var segments = new RDPSegment[4096];
        var loads = new bool[4096];
        var variants = new byte[4096];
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
            fixed (byte* v = variants)
                segmentCount = RDPSegments.Build(operations + start, count, s, l, v);
            buildTicks += Stopwatch.GetTimestamp() - b0;
            total += segmentCount;
            // The command-scan path (the emulator's bins are a dispatch optimization only).
            for (int s = 0; s < segmentCount; s++)
            {
                segments[s].BinBase = uint.MaxValue;
                segments[s].EnhancedBinBase = uint.MaxValue;
            }
            int binnedWords = 0;
            // The candidate's TMEM event lists: GPU.BuildTmemEventLists, at the start of
            // the bin words (the reference follows linked events).
            int eventWords = 0;
            if (useVariants)
            {
                binnerDpc.Operations = operations + start;
                var real = (RDPSegment[])binnerSegments.GetValue(binner);
                Array.Copy(segments, real, segmentCount);
                Array.Copy(loads, binnerLoads, segmentCount);
                eventWords = (int)buildEventLists.Invoke(binner, [segmentCount]);
                Array.Copy(real, segments, segmentCount);
                binnedWords = eventWords;
            }
            if (binned)
            {
                binnerDpc.Operations = operations + start;
                var real = (RDPSegment[])binnerSegments.GetValue(binner);
                Array.Copy(segments, real, segmentCount);
                long bt = Stopwatch.GetTimestamp();
                binnedWords = (int)buildTileBins.Invoke(binner, [segmentCount, eventWords]);
                binTicks += Stopwatch.GetTimestamp() - bt;
                binCalls++;
                if (binCalls == 1)
                {
                    // Steady-state cost of one call on this batch.
                    for (int warm = 0; warm < 50; warm++)
                    {
                        Array.Copy(segments, real, segmentCount);
                        buildTileBins.Invoke(binner, [segmentCount, eventWords]);
                    }
                    long rt = Stopwatch.GetTimestamp();
                    for (int rep = 0; rep < 200; rep++)
                    {
                        Array.Copy(segments, real, segmentCount);
                        buildTileBins.Invoke(binner, [segmentCount, eventWords]);
                    }
                    Console.WriteLine($"BuildTileBins steady: {(Stopwatch.GetTimestamp() - rt) * 1000.0 / Stopwatch.Frequency / 200:0.000} ms per call ({segmentCount} segments, {count} ops)");
                    Array.Copy(segments, real, segmentCount);
                    binnedWords = (int)buildTileBins.Invoke(binner, [segmentCount, eventWords]);
                }
                Array.Copy(real, segments, segmentCount);
            }
            // TMEM event links, as the reference's load shader follows them.
            DPC.DrawOperation* batchOps = operations + start;
            for (int s = 0; s < segmentCount && !useVariants; s++)
            {
                ref RDPSegment segment = ref segments[s];
                uint next = 0;
                for (int i = (int)segment.End - 1; i >= (int)segment.First; i--)
                {
                    ref DPC.DrawOperation op = ref batchOps[i];
                    if (op.Kind != DPC.OperationLoad && op.TmemWrite == 0)
                        continue;
                    if (op.Kind == DPC.OperationLoad && i + 1 < (int)segment.End)
                    {
                        ref DPC.DrawOperation following = ref batchOps[i + 1];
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
                    batchOps[i].NextTmemEvent = next;
                    next = (uint)i + 1u;
                    chainEvents++;
                    if (op.Kind == DPC.OperationLoad) chainLoads++;
                }
                segment.BinMode = next;
                if (next != 0) chainSegments++;
                chainMax = Math.Max(chainMax, chainEvents - chainStart);
                chainStart = chainEvents;
            }
            bool batchCpu = false;
            int cpuVersions = 0;
            if (cpuMode)
            {
                binnerDpc.Operations = batchOps;
                int wb = (int)buildWriteback.Invoke(binner, [count]);
                var regions = (VkBufferCopy[])writebackRegionsField.GetValue(binner);
                for (int r = 0; r < wb; r++)
                {
                    gpuWritten.Add(regions[r].srcOffset);
                    gpuWritten.Add(regions[r].srcOffset + regions[r].size);
                }
                if (cpuTmemValid)
                {
                    ulong[] written = gpuWritten.ToArray();
                    long t0 = Stopwatch.GetTimestamp();
                    fixed (RDPSegment* sp = segments)
                    fixed (bool* lp = loads)
                    fixed (ulong* wp = written)
                    {
                        cpuVersions = RDPTmemLoader.Check(batchOps, sp, lp, segmentCount, wp, written.Length / 2);
                        if (cpuVersions >= 0)
                        {
                            fixed (byte* rp = cpuRam)
                                RDPTmemLoader.Run(batchOps, sp, lp, segmentCount, cpuTmem,
                                    binsHostMapped + listCursor + 1024, (uint*)rp);
                            batchCpu = true;
                        }
                        cpuLoadTicks += Stopwatch.GetTimestamp() - t0;
                    }
                }
                if (batchCpu) cpuBatches++; else { gpuBatches++; cpuTmemValid = false; }
            }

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
            if (batchCpu)
            {
                // TMEM (1024 words) then the versions, from the bin staging.
                Buffer.MemoryCopy(cpuTmem, binsHostMapped + listCursor, 4096, 4096);
                var tmemCopy = new VkBufferCopy { srcOffset = (ulong)listCursor * 4, dstOffset = 0, size = 4096 };
                api.vkCmdCopyBuffer(command, binsHost, tmem, 1, &tmemCopy);
                if (cpuVersions != 0)
                {
                    var versionCopy = new VkBufferCopy { srcOffset = (ulong)(listCursor + 1024) * 4, dstOffset = 0, size = (ulong)cpuVersions * 4096 };
                    api.vkCmdCopyBuffer(command, binsHost, versions, 1, &versionCopy);
                }
                listCursor += 1024 + cpuVersions * 1024;
            }
            if (binnedWords != 0)
            {
                // The bins as the emulator uploads them (staging after the operations).
                int binStart = listCursor;
                Buffer.MemoryCopy(binnerStaging + BinnerOperationBytes, binsHostMapped + listCursor, (long)binnedWords * 4, (long)binnedWords * 4);
                listCursor += binnedWords;
                var binCopy = new VkBufferCopy { srcOffset = (ulong)binStart * 4, dstOffset = 0, size = (ulong)binnedWords * 4 };
                api.vkCmdCopyBuffer(command, binsHost, bins, 1, &binCopy);
            }
            // The emulator's event lists (GPU.RecordRDP), for a candidate that reads them.
            if (eventLists && !binned && !useVariants)
            {
                int listStart = listCursor;
                for (int s = 0; s < segmentCount; s++)
                {
                    uint firstEvent = segments[s].BinMode;
                    if (!loads[s] || firstEvent == 0)
                        continue;
                    int events = 0;
                    for (uint e = firstEvent; e != 0; e = batchOps[(int)e - 1].NextTmemEvent)
                        events++;
                    uint listAt = (uint)(listCursor - listStart);
                    binsHostMapped[listCursor++] = (uint)events;
                    for (uint e = firstEvent; e != 0; e = batchOps[(int)e - 1].NextTmemEvent)
                        binsHostMapped[listCursor++] = e - 1;
                    segments[s].BinMode = 0x80000000u | listAt;
                }
                if (listCursor != listStart)
                {
                    var listCopy = new VkBufferCopy { srcOffset = (ulong)listStart * 4, dstOffset = 0, size = (ulong)(listCursor - listStart) * 4 };
                    api.vkCmdCopyBuffer(command, binsHost, bins, 1, &listCopy);
                }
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
                VkPipeline segmentTiles = tilePipeline, segmentTilesEnh = currentTilesEnh;
                if (useVariants)
                {
                    variantSegments[variants[s]]++;
                    if (variantTiles[variants[s]] != VkPipeline.Null)
                        segmentTiles = variantTiles[variants[s]];
                    if (variantTilesEnh[variants[s]] != VkPipeline.Null)
                        segmentTilesEnh = variantTilesEnh[variants[s]];
                }
                api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPSegment), &segment);
                if (loads[s] && passes.Contains('a') && !batchCpu)
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, loadPipeline);
                    api.vkCmdDispatch(command, useVariants ? loadGroups : 1u, 1, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
                if (segment.TilesX != 0 && segment.TilesY != 0 && passes.Contains('b') && scale > 1 &&
                    (segment.BinBase == uint.MaxValue || segment.BinTiles != 0))
                {
                    // GPU.RecordRDP's upscaled segment: the enhanced pass, then the native
                    // resolve (or the native pass where the segment needs it).
                    RDPSegment enhanced = segment;
                    enhanced.TilesX = (uint)scale;
                    enhanced.TilesY = BitConverter.SingleToUInt32Bits((float)scale);
                    if (segment.EnhancedBinBase != uint.MaxValue)
                    {
                        enhanced.BinBase = segment.EnhancedBinBase;
                        enhanced.BinTiles = segment.EnhancedBinTiles;
                    }
                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPSegment), &enhanced);
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, segmentTilesEnh);
                    if (segment.EnhancedBinBase != uint.MaxValue)
                        api.vkCmdDispatch(command, segment.EnhancedBinTiles, 1, 1);
                    else if (segment.BinBase != uint.MaxValue)
                        api.vkCmdDispatch(command, segment.BinTiles, (uint)(scale * scale), 1);
                    else
                        api.vkCmdDispatch(command, segment.TilesX * (uint)scale, segment.TilesY * (uint)scale, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                    binnerDpc.Operations = batchOps;
                    if ((bool)buildResolveRegions.Invoke(binner, [segment]))
                    {
                        int regionCount = (int)resolveCountField.GetValue(binner);
                        uint[] regions = (uint[])resolveRegionsField.GetValue(binner);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, resolvePipeline);
                        for (uint kind = 0; kind < 2; kind++)
                        {
                            if (kind == 1)
                                api.vkCmdPipelineBarrier2(command, &dependency);
                            for (int r = 0; r < regionCount; r++)
                            {
                                if (regions[r * 8] != kind)
                                    continue;
                                fixed (uint* region = &regions[r * 8])
                                {
                                    api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, 32, region);
                                    api.vkCmdDispatch(command, (region[5] - region[3] + 7u) / 8u, (region[6] - region[4] + 7u) / 8u, 1);
                                }
                            }
                        }
                    }
                    else
                    {
                        api.vkCmdPushConstants(command, pipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(RDPSegment), &segment);
                        api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, segmentTiles);
                        if (segment.BinBase != uint.MaxValue)
                            api.vkCmdDispatch(command, segment.BinTiles, 1, 1);
                        else
                            api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                    }
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
                else if (segment.TilesX != 0 && segment.TilesY != 0 && passes.Contains('b'))
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, segmentTiles);
                    if (segment.BinBase != uint.MaxValue)
                    {
                        if (segment.BinTiles != 0)
                            api.vkCmdDispatch(command, segment.BinTiles, 1, 1);
                    }
                    else
                        api.vkCmdDispatch(command, segment.TilesX, segment.TilesY, 1);
                    api.vkCmdPipelineBarrier2(command, &dependency);
                }
            }
            start = end;
        }
        return total;
    }

    // ---- shared state and submission

    static void CreateEnhancedImages()
    {
        ulong pixels = scale == 1 ? 1UL : (RamSize / 2) * (ulong)(scale * scale);
        var properties = ia.vkGetPhysicalDeviceProperties(physical);
        uint limit = properties.limits.maxImageDimension2D;
        uint side = 1;
        while ((ulong)side * side < pixels && side < limit)
            side <<= 1;
        side = Math.Min(side, limit);
        ulong totalRows = (pixels + side - 1) / side;
        uint layers = (uint)((totalRows + limit - 1) / limit);
        uint rows = (uint)((totalRows + layers - 1) / layers);
        enhSide = side; enhRows = rows; enhLayers = layers;
        enhImageBytes = (ulong)side * rows * layers * 4;
        for (int target = 0; target < 2; target++)
        {
            var imageInfo = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = VkFormat.R32Uint,
                extent = new VkExtent3D(side, rows, 1), mipLevels = 1, arrayLayers = layers,
                samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
            };
            Check(api.vkCreateImage(in imageInfo, out VkImage image), "enhanced image");
            api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            uint type = uint.MaxValue;
            for (uint i = 0; i < memory.memoryTypeCount && type == uint.MaxValue; i++)
                if ((requirements.memoryTypeBits & (1u << (int)i)) != 0 &&
                    (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0)
                    type = i;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = type };
            Check(api.vkAllocateMemory(&allocation, out VkDeviceMemory imageMemory), "enhanced memory");
            Check(api.vkBindImageMemory(image, imageMemory, 0), "enhanced bind");
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image, viewType = VkImageViewType.Image2DArray, format = VkFormat.R32Uint,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, layers)
            };
            Check(api.vkCreateImageView(in viewInfo, out VkImageView view), "enhanced view");
            if (target == 0) { enhColor = image; enhColorMemory = imageMemory; enhColorView = view; }
            else { enhDepth = image; enhDepthMemory = imageMemory; enhDepthView = view; }
        }
        const VkMemoryPropertyFlags host = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
        CreateBuffer(enhImageBytes * 2, VkBufferUsageFlags.TransferDst, host, out enhReadback, out enhReadbackMemory);
        void* mapped;
        Check(api.vkMapMemory(enhReadbackMemory, 0, enhImageBytes * 2, 0, &mapped), "map enhanced");
        enhReadbackMapped = (byte*)mapped;
    }

    static void Reset(byte[] ramImage)
    {
        fixed (byte* p = ramImage)
            Buffer.MemoryCopy(p, readbackMapped, RamSize, RamSize);
        Begin();
        var copy = new VkBufferCopy { size = RamSize };
        api.vkCmdCopyBuffer(command, readback, ram, 1, &copy);
        api.vkCmdFillBuffer(command, tmem, 0, 4096, 0);
        api.vkCmdFillBuffer(command, hidden, 0, CoverageSize, 7);
        // The enhanced images start uninitialized, as EnsureEnhancedReady leaves them.
        var layouts = stackalloc VkImageMemoryBarrier2[2];
        for (int i = 0; i < 2; i++)
            layouts[i] = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.General,
                image = i == 0 ? enhColor : enhDepth,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, enhLayers)
            };
        var layoutDependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = layouts };
        api.vkCmdPipelineBarrier2(command, &layoutDependency);
        var zero = new VkClearColorValue(0u, 0u, 0u, 0u);
        var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, enhLayers);
        api.vkCmdClearColorImage(command, enhColor, VkImageLayout.General, &zero, 1, &range);
        api.vkCmdClearColorImage(command, enhDepth, VkImageLayout.General, &zero, 1, &range);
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
        if (scale > 1)
        {
            for (int i = 0; i < 2; i++)
            {
                var region = new VkBufferImageCopy
                {
                    bufferOffset = enhImageBytes * (ulong)i,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, enhLayers),
                    imageExtent = new VkExtent3D(enhSide, enhRows, 1)
                };
                api.vkCmdCopyImageToBuffer(command, i == 0 ? enhColor : enhDepth, VkImageLayout.General, enhReadback, 1, &region);
            }
        }
        var toHost = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &toHost };
        api.vkCmdPipelineBarrier2(command, &dependency);
        Submit();
        lastEnhanced = scale > 1 ? new ReadOnlySpan<byte>(enhReadbackMapped, checked((int)(enhImageBytes * 2))).ToArray() : null;
        return new ReadOnlySpan<byte>(readbackMapped, (int)ReadbackBytes).ToArray();
    }

    static byte[] lastEnhanced;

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
        // Pipeline statistics (registers, occupancy) for the shaders under test.
        var executableInfo = new VkPhysicalDevicePipelineExecutablePropertiesFeaturesKHR { pipelineExecutableInfo = true };
        var enabled13 = new VkPhysicalDeviceVulkan13Features { pNext = &executableInfo, synchronization2 = true, subgroupSizeControl = true, computeFullSubgroups = true };
        byte* extensionName = (byte*)Marshal.StringToHGlobalAnsi("VK_KHR_pipeline_executable_properties");
        var deviceInfo = new VkDeviceCreateInfo
        {
            pNext = &enabled13, queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo,
            enabledExtensionCount = 1, ppEnabledExtensionNames = &extensionName
        };
        Check(ia.vkCreateDevice(physical, in deviceInfo, out device), "device");
        api = new VkDeviceApi(ia, device);
        api.vkGetDeviceQueue(family, 0, out queue);
        ia.vkGetPhysicalDeviceMemoryProperties(physical, out memory);

        const VkBufferUsageFlags storage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc;
        // RDRAM is device-local, as the emulator's GPU-local RDP copy is.
        CreateBuffer(RamSize, storage, VkMemoryPropertyFlags.DeviceLocal, out ram, out ramMemory);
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
        CreateBuffer(4 * 1024 * 1024, storage, VkMemoryPropertyFlags.DeviceLocal, out bins, out binsMemory);
        CreateBuffer(256UL * 1024 * 1024, VkBufferUsageFlags.TransferSrc, host, out binsHost, out binsHostMemory);
        Check(api.vkMapMemory(binsHostMemory, 0, 256UL * 1024 * 1024, 0, &mapped), "map");
        binsHostMapped = (uint*)mapped;

        // Bindings 0-5 and 8 (the tile bins; unused when a segment scans its commands).
        var bindings = stackalloc VkDescriptorSetLayoutBinding[9];
        for (uint b = 0; b < 7; b++)
            bindings[b] = new VkDescriptorSetLayoutBinding
            {
                binding = b < 6 ? b : 8u, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
        // 6, 7: the enhanced color and depth images.
        bindings[7] = new VkDescriptorSetLayoutBinding { binding = 6, descriptorType = VkDescriptorType.StorageImage, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
        bindings[8] = new VkDescriptorSetLayoutBinding { binding = 7, descriptorType = VkDescriptorType.StorageImage, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
        var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 9, pBindings = bindings };
        Check(api.vkCreateDescriptorSetLayout(in layoutInfo, out setLayout), "set layout");
        VkDescriptorSetLayout layout = setLayout;
        var push = new VkPushConstantRange { size = 128, stageFlags = VkShaderStageFlags.Compute };
        var pipelineInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &layout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
        Check(api.vkCreatePipelineLayout(in pipelineInfo, out pipelineLayout), "pipeline layout");
        var poolSizes = stackalloc VkDescriptorPoolSize[2];
        poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 14 };
        poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 4 };
        var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 2, poolSizeCount = 2, pPoolSizes = poolSizes };
        Check(api.vkCreateDescriptorPool(in poolInfo, out pool), "pool");
        var layouts = stackalloc VkDescriptorSetLayout[2] { setLayout, setLayout };
        var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 2, pSetLayouts = layouts };
        var sets = stackalloc VkDescriptorSet[2];
        Check(api.vkAllocateDescriptorSets(&allocation, sets), "sets");
        setOld = sets[0];
        setNew = sets[1];
        // Binding 1 is the VI image in the emulator; no RDP shader uses it.
        WriteSet(setOld, [ram, tmem, tmem, packet, hidden, versions, packet], [RamSize, 4096, 4096, 256, CoverageSize, VersionBytes, 256]);
        WriteSet(setNew, [ram, tmem, tmem, ops, hidden, versions, bins], [RamSize, 4096, 4096, OperationBytes, CoverageSize, VersionBytes, 4 * 1024 * 1024]);
        // The enhanced images, sized as RDPVulkan.CreateEnhancedImage sizes them.
        CreateEnhancedImages();
        var imageInfos = stackalloc VkDescriptorImageInfo[2];
        imageInfos[0] = new VkDescriptorImageInfo { imageView = enhColorView, imageLayout = VkImageLayout.General };
        imageInfos[1] = new VkDescriptorImageInfo { imageView = enhDepthView, imageLayout = VkImageLayout.General };
        var imageWrites = stackalloc VkWriteDescriptorSet[4];
        for (int w = 0; w < 4; w++)
            imageWrites[w] = new VkWriteDescriptorSet
            {
                dstSet = w < 2 ? setOld : setNew, dstBinding = (uint)(6 + (w & 1)), descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &imageInfos[w & 1]
            };
        api.vkUpdateDescriptorSets(4, imageWrites, 0, null);

        var pipelineClock = Stopwatch.StartNew();
        oldFill = Pipeline(Path.Combine(spvDirectory, "old_fill.spv"));
        oldTriangle = Pipeline(Path.Combine(spvDirectory, "old_triangle.spv"));
        oldLoad = Pipeline(Path.Combine(spvDirectory, "old_load.spv"));
        newTiles = Pipeline(Path.Combine(spvDirectory, "rdp_tiles.spv"));
        newLoads = Pipeline(Path.Combine(spvDirectory, "rdp_loads.spv"));
        if (scale > 1)
        {
            newTilesEnh = Pipeline(Path.Combine(spvDirectory, "rdp_tiles_enh.spv"));
            baseTilesEnh = Pipeline(Path.Combine(spvDirectory, "base_tiles_enh.spv"));
            PrintStatistics("enhanced tiles (candidate)", newTilesEnh);
            PrintStatistics("native tiles (candidate)", newTiles);
            PrintStatistics("loads (candidate)", newLoads);
            PrintStatistics("enhanced tiles (base)", baseTilesEnh);
            resolvePipeline = Pipeline(Path.Combine(spvDirectory, "rdp_resolve.spv"));
        }
        // base_tiles.spv / base_loads.spv: the shaders a candidate must match (else the
        // per-operation reference).
        if (File.Exists(Path.Combine(spvDirectory, "base_tiles.spv")))
        {
            baseTiles = Pipeline(Path.Combine(spvDirectory, "base_tiles.spv"));
            baseLoads = Pipeline(Path.Combine(spvDirectory, "base_loads.spv"));
            Console.WriteLine("reference: base_tiles.spv / base_loads.spv");
        }
        for (int v = 1; v < RDPSegments.TileVariants; v++)
        {
            string native = Path.Combine(spvDirectory, $"rdp_tiles_v{v}.spv");
            if (File.Exists(native))
            {
                var vc = Stopwatch.StartNew();
                variantTiles[v] = Pipeline(native);
                Console.WriteLine($"variant {v} native: {vc.ElapsedMilliseconds} ms");
                PrintStatistics($"native tiles v{v}", variantTiles[v]);
            }
            string enhanced = Path.Combine(spvDirectory, $"rdp_tiles_enh_v{v}.spv");
            if (scale > 1 && File.Exists(enhanced))
            {
                var vc = Stopwatch.StartNew();
                variantTilesEnh[v] = Pipeline(enhanced);
                Console.WriteLine($"variant {v} enhanced: {vc.ElapsedMilliseconds} ms");
                PrintStatistics($"enhanced tiles v{v}", variantTilesEnh[v]);
            }
        }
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
        var infos = stackalloc VkDescriptorBufferInfo[7];
        var writes = stackalloc VkWriteDescriptorSet[7];
        for (int b = 0; b < 7; b++)
        {
            infos[b] = new VkDescriptorBufferInfo { buffer = buffers[b], range = ranges[b] };
            writes[b] = new VkWriteDescriptorSet
            {
                dstSet = set, dstBinding = b < 6 ? (uint)b : 8u, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &infos[b]
            };
        }
        api.vkUpdateDescriptorSets(7, writes, 0, null);
    }

    static void PrintStatistics(string name, VkPipeline pipeline)
    {
        var executable = new VkPipelineExecutableInfoKHR { pipeline = pipeline, executableIndex = 0 };
        uint count = 0;
        api.vkGetPipelineExecutableStatisticsKHR(&executable, &count, null);
        var stats = new VkPipelineExecutableStatisticKHR[count];
        for (int i = 0; i < count; i++)
            stats[i] = new VkPipelineExecutableStatisticKHR();
        fixed (VkPipelineExecutableStatisticKHR* sp = stats)
            api.vkGetPipelineExecutableStatisticsKHR(&executable, &count, sp);
        var line = new System.Text.StringBuilder(name + ":");
        for (int i = 0; i < count; i++)
        {
            fixed (VkPipelineExecutableStatisticKHR* st = &stats[i])
            {
                string statName = Marshal.PtrToStringUTF8((IntPtr)st->name) ?? "?";
                string value = st->format switch
                {
                    VkPipelineExecutableStatisticFormatKHR.Bool32 => st->value.b32.ToString(),
                    VkPipelineExecutableStatisticFormatKHR.Int64 => st->value.i64.ToString(),
                    VkPipelineExecutableStatisticFormatKHR.Uint64 => st->value.u64.ToString(),
                    _ => st->value.f64.ToString("0.##")
                };
                line.Append($" {statName}={value};");
            }
        }
        Console.WriteLine(line.ToString());
    }

    // [wave] (args[10]): a required subgroup size for the enhanced tile pipelines (0 = driver's).
    static uint requiredWave;

    static VkPipeline Pipeline(string path)
    {
        byte[] spirv = File.ReadAllBytes(path);
        VkPipeline pipeline;
        fixed (byte* bytes = spirv)
        fixed (byte* entry = "main\0"u8)
        {
            var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)bytes };
            Check(api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module), "module " + path);
            var waveInfo = new VkPipelineShaderStageRequiredSubgroupSizeCreateInfo { requiredSubgroupSize = requiredWave };
            var info = new VkComputePipelineCreateInfo
            {
                flags = VkPipelineCreateFlags.CaptureStatisticsKHR,
                layout = pipelineLayout,
                stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry,
                    pNext = requiredWave != 0 && path.Contains("tiles_enh") ? &waveInfo : null }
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
