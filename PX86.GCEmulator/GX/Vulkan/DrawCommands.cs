using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Called only from CP command processing on the emulation thread, like
        // every other GX entry point; the renderer has no other thread that
        // could run concurrently (window resizes only set a flag, and teardown
        // happens on this thread after emulation stops). No per-draw lock:
        // ~450k draws/s, and the lock's try/finally also kept the whole body's
        // locals out of registers.
        // CPU copy of the current state slot's vertex layout (words 0x1180 on,
        // same indexing as the slot; the rest is unused).
        private const int DrawLayoutWords = 16 + 23 * 10;
        private static readonly uint[] drawLayoutShadow = GC.AllocateArray<uint>(0x1180 + DrawLayoutWords, pinned: true);
        private static uint* DrawLayoutShadow { get { fixed (uint* p = drawLayoutShadow) return p; } }

        public int Draw(uint primitive, uint vertexCount)
        {
            {
                if (device == VkDevice.Null || drawVertexShader == VkShaderModule.Null)
                {
                    ErrorContext = "GX draw requires an initialized Vulkan device.";
                    return -2;
                }
                if (vertexCount == 0) return 0;
                if ((RAM.GX_BP_REGS[0x41] & 3) == 2 && !logicOperations)
                {
                    ErrorContext = "Vulkan adapter does not support GX logic operations.";
                    return Gekko.Gekko.HardwareUnavailable;
                }
                uint format = RAM.GX_BP_REGS[0x43] & 7;
                if (format > 2 || (RAM.GX_BP_REGS[0] & 0x200) != 0)
                {
                    ErrorContext = $"GX draw EFB format {format} or multisampling is not implemented.";
                    return Gekko.Gekko.HardwareUnavailable;
                }

                // Triangle/line/point lists are native Vulkan draws. The
                // other primitive expansions use index patterns uploaded once
                // at initialization, with no host index generation per draw.
                int indexCount;
                uint topology = 0;
                bool indexed = true;
                uint firstIndex = 0;
                switch (primitive & 0xF8)
                {
                    case 0x80: case 0x88:
                        indexCount = (int)(vertexCount / 4 * 6);
                        firstIndex = drawIndexStarts[0];
                        break;
                    case 0x90:
                        indexed = false;
                        indexCount = (int)(vertexCount / 3 * 3);
                        break;
                    case 0x98:
                        indexCount = vertexCount > 2 ? (int)((vertexCount - 2) * 3) : 0;
                        firstIndex = drawIndexStarts[1];
                        break;
                    case 0xA0:
                        indexCount = vertexCount > 2 ? (int)((vertexCount - 2) * 3) : 0;
                        firstIndex = drawIndexStarts[2];
                        break;
                    case 0xA8:
                        topology = 1;
                        indexed = false;
                        indexCount = (int)(vertexCount / 2 * 2);
                        break;
                    case 0xB0:
                        topology = 1;
                        indexCount = vertexCount > 1 ? (int)((vertexCount - 1) * 2) : 0;
                        firstIndex = drawIndexStarts[3];
                        break;
                    case 0xB8:
                        topology = 2;
                        indexed = false;
                        indexCount = (int)vertexCount;
                        break;
                    default:
                        ErrorContext = $"Invalid GX primitive 0x{primitive:X2}.";
                        return Gekko.Gekko.HardwareUnavailable;
                }
                if (indexCount == 0) return 0;
                // Lines/points wider than one pixel (SU_LPSIZE, 1/6 pixel units)
                // are expanded into quads by the vertex shader.
                uint expandMode = 0;
                int expandSegments = 0;
                if (topology != 0 && ((RAM.GX_BP_REGS[0x22] >> (topology == 1 ? 0 : 8)) & 255) != 6)
                {
                    uint lpsize = RAM.GX_BP_REGS[0x22];
                    bool offsets = false;
                    for (int coordinate = 0; coordinate < 8; coordinate++)
                        if (((RAM.GX_BP_REGS[0x30 + coordinate * 2] >> (topology == 1 ? 18 : 19)) & 1) != 0) offsets = true;
                    if ((lpsize & 0x400000) != 0 || (offsets && ((lpsize >> (topology == 1 ? 16 : 19)) & 7) != 0))
                    {
                        ErrorContext = "GX wide line/point texture offsets or aspect adjustment are not implemented.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    expandMode = topology == 2 ? 3u : (primitive & 0xF8) == 0xA8 ? 1u : 2u;
                    expandSegments = expandMode == 3 ? (int)vertexCount :
                        expandMode == 1 ? (int)(vertexCount / 2) : (int)vertexCount - 1;
                    if (expandSegments <= 0) return 0;
                    topology = 0;
                    indexed = true;
                    firstIndex = drawIndexStarts[0];
                    indexCount = expandSegments * 6;
                }
                int formatSlot = (int)(primitive & 7);
                int recordBytes = HWController.CP.vertexFormats[formatSlot].RecordBytes;
                int vertexBytes = checked((int)vertexCount * recordBytes);
                uint expansion = primitive & 0xF8;
                bool dynamicIndices = multiDrawIndirect && indexed && expandMode == 0 && expansion is 0x98 or 0xA0 or 0xB0;
                bool sameState = drawStateValid &&
                    drawStatePE == HWController.PE.RenderStateRevision &&
                    drawStateXF == HWController.CP.XFRevision &&
                    drawStateCP == HWController.CP.VertexArrayRevision &&
                    drawStateTex == HWController.PE.TextureStateRevision &&
                    drawStateTMEM == HWController.PE.TextureSourceRevision &&
                    drawStateFormat == formatSlot;
                VkPipeline pipeline = lastPipeline;
                // Consecutive triangles already have their registers, descriptors,
                // array snapshot and dynamic state installed. Append their payload
                // directly while that state and the current batch remain valid.
                bool retained = sameState && drawStateRAM == RAM.GX_RAM_WRITE_EPOCH &&
                    drawGraphicsStateValid && drawRenderingOpen && !EfbChanged &&
                    topology == 0 && expandMode == 0 && (lastPipelineState & 0x30000) == 0 &&
                    drawLastCull == ((RAM.GX_BP_REGS[0] >> 14) & 3) &&
                    (!indexed || drawIndexBufferBound) &&
                    vertexBytesUsed + recordBytes - 1 + vertexBytes <= VertexBufferBytes &&
                    (!multiDrawIndirect || (indirectUsed < IndirectCapacity && indirectCount < indirectRunLimit)) &&
                    (!dynamicIndices || dynamicIndexUsed + indexCount <= DynamicIndexCapacity) &&
                    (indirectCount == 0 || indirectIndexed == indexed);
                if (retained)
                {
                    if (SystemMetrics.Enabled) SystemMetrics.GxStateReuses++;
                }
                else
                {
                    if (vertexBytesUsed + recordBytes - 1 + vertexBytes > VertexBufferBytes ||
                        (multiDrawIndirect && indirectUsed == IndirectCapacity) ||
                        (dynamicIndices && dynamicIndexUsed + indexCount > DynamicIndexCapacity))
                    {
                        int result = FlushDraws(false);
                        if (result < 0) return result;
                    }
                    if (gpuEfbFormat != format)
                    {
                        int result = ChangeEfbFormat(format);
                        if (result < 0) return result;
                    }
                    if (EfbChanged)
                    {
                        int result = UploadEfb();
                        if (result < 0) return result;
                    }
                    // Only blend state, EFB alpha storage and host topology select
                    // a pipeline. Unchanged inputs retain the previous selection.
                    uint pipelineState = (RAM.GX_BP_REGS[0x41] & 0xFFFF) |
                        (topology << 16) | (format == 1 ? 1u << 18 : 0);
                    if (pipeline == VkPipeline.Null || pipelineState != lastPipelineState)
                    {
                        long pipelineStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        int pipelineResult = CreateDrawPipeline(topology, out pipeline);
                        if (pipelineStart != 0) SystemMetrics.GxPipelineLookupTicks += System.Diagnostics.Stopwatch.GetTimestamp() - pipelineStart;
                        if (pipelineResult < 0) return pipelineResult;
                        lastPipelineState = pipelineState;
                    }
                    sameState = drawStateValid &&
                        drawStatePE == HWController.PE.RenderStateRevision &&
                        drawStateXF == HWController.CP.XFRevision &&
                        drawStateCP == HWController.CP.VertexArrayRevision &&
                        drawStateTex == HWController.PE.TextureStateRevision &&
                        drawStateTMEM == HWController.PE.TextureSourceRevision &&
                        drawStateFormat == formatSlot;
                    if (sameState && drawStateRAM != RAM.GX_RAM_WRITE_EPOCH)
                    {
                        // The FIFO itself is stored in guest main RAM. Its bursts
                        // advance the global RAM epoch without usually changing
                        // any indexed vertex or texture source. Check the actual
                        // dependencies before rebuilding a 19 KiB state snapshot.
                        if (!TextureSourcesUnchanged())
                            sameState = false;
                        else
                        {
                            // The current slot's layout, from its CPU copy (the slot
                            // itself is write-combined GPU memory: slow to read).
                            uint* cached = DrawLayoutShadow;
                            long vertexStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                            int upload = UploadVertexArrays(cached, formatSlot);
                            if (vertexStart != 0) SystemMetrics.GxVertexUploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - vertexStart;
                            if (upload < 0) return upload;
                            if (upload > 0)
                            {
                                int flush = FlushDraws(false);
                                if (flush < 0) return flush;
                                sameState = false;
                            }
                            else
                            {
                                drawStateRAM = RAM.GX_RAM_WRITE_EPOCH;
                                if (SystemMetrics.Enabled) SystemMetrics.GxRamSourceReuses++;
                            }
                        }
                    }
                    if (multiDrawIndirect && indirectCount != 0 &&
                        (!sameState || indirectPipeline != pipeline || indirectIndexed != indexed ||
                         indirectCount >= indirectRunLimit))
                        EmitPendingDraws();
                    if (SystemMetrics.Enabled)
                    {
                        if (sameState) SystemMetrics.GxStateReuses++;
                        else SystemMetrics.GxStateRebuilds++;
                    }
                    if (!sameState)
                    {
                        if (drawSlot == DrawSlots)
                        {
                            int flush = FlushDraws(false);
                            if (flush < 0) return flush;
                        }
                        long textureStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        int textureResult = BindTextures();
                        if (textureStart != 0) SystemMetrics.GxTextureBindTicks += System.Diagnostics.Stopwatch.GetTimestamp() - textureStart;
                        if (textureResult < 0) return textureResult;
                        // Bound state may have forced a batch change under texture pressure.
                        // The current slot is still the first unused descriptor in that batch.
                    retryUpload:
                        byte* registers = (byte*)drawMapped[2] + drawSlot * DrawStateBytes;
                        fixed (uint* xf = RAM.GX_XF_REGS)
                        fixed (uint* bp = RAM.GX_BP_REGS)
                        fixed (uint* tev = RAM.GX_TEV_REGS)
                        {
                            // Only the XF ranges the draw shaders read: position/texture
                            // matrices, normal matrices, post-transform matrices plus
                            // lights, and the XF registers (the rest of the mirror is
                            // never addressed by the GPU), 3.3 of 16.8 KiB.
                            Buffer.MemoryCopy(xf, registers, 0x100 * sizeof(uint), 0x100 * sizeof(uint));
                            Buffer.MemoryCopy(xf + 0x400, registers + 0x400 * sizeof(uint), 0x60 * sizeof(uint), 0x60 * sizeof(uint));
                            Buffer.MemoryCopy(xf + 0x500, registers + 0x500 * sizeof(uint), 0x180 * sizeof(uint), 0x180 * sizeof(uint));
                            Buffer.MemoryCopy(xf + 0x1000, registers + 0x1000 * sizeof(uint), 0x58 * sizeof(uint), 0x58 * sizeof(uint));
                            Buffer.MemoryCopy(bp, registers + 0x1058 * sizeof(uint),
                                DrawStateBytes - 0x1058 * sizeof(uint), RAM.GX_BP_REGS.Length * sizeof(uint));
                            Buffer.MemoryCopy(tev, registers + 0x1158 * sizeof(uint),
                                DrawStateBytes - 0x1158 * sizeof(uint), RAM.GX_TEV_REGS.Length * sizeof(uint));
                        }
                        // The vertex byte offset comes from the Vulkan draw's firstVertex/
                        // vertexOffset, so the same GPU register snapshot can serve many draws.
                        // Built in a CPU copy, which the vertex upload reads; the slot
                        // receives one sequential copy.
                        HWController.CP.WriteVertexLayout(formatSlot, DrawLayoutShadow + 0x1180, 0);
                        Buffer.MemoryCopy(DrawLayoutShadow + 0x1180, (uint*)registers + 0x1180,
                            DrawLayoutWords * sizeof(uint), DrawLayoutWords * sizeof(uint));
                        long vertexStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        int upload = UploadVertexArrays(DrawLayoutShadow, formatSlot);
                        if (vertexStart != 0) SystemMetrics.GxVertexUploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - vertexStart;
                        if (upload < 0) return upload;
                        if (upload > 0)
                        {
                            int flush = FlushDraws(false);
                            if (flush < 0) return flush;
                            textureStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                            textureResult = BindTextures();
                            if (textureStart != 0) SystemMetrics.GxTextureBindTicks += System.Diagnostics.Stopwatch.GetTimestamp() - textureStart;
                            if (textureResult < 0) return textureResult;
                            goto retryUpload;
                        }
                        drawCurrentStateSlot = drawSlot++;
                        drawStatePE = HWController.PE.RenderStateRevision;
                        drawStateXF = HWController.CP.XFRevision;
                        drawStateCP = HWController.CP.VertexArrayRevision;
                        drawStateTex = HWController.PE.TextureStateRevision;
                        drawStateTMEM = HWController.PE.TextureSourceRevision;
                        drawStateRAM = RAM.GX_RAM_WRITE_EPOCH;
                        drawStateFormat = formatSlot;
                        drawStateValid = true;
                    }
                    if (!drawCommandsOpen)
                    {
                        VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                        if (begin != VkResult.Success) { ErrorContext = $"GX command begin: {begin}."; return -2; }
                        drawCommandsOpen = true;
                    }
                    if (!drawRenderingOpen)
                    {
                        var barriers = stackalloc VkImageMemoryBarrier2[2];
                        for (int i = 0; i < 2; i++)
                        {
                            VkImageLayout layout = i == 0 ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.DepthStencilAttachmentOptimal;
                            barriers[i] = new VkImageMemoryBarrier2
                            {
                                srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                                dstStageMask = VkPipelineStageFlags2.AllGraphics, dstAccessMask = i == 0
                                    ? VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite
                                    : VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
                                oldLayout = efbLayouts[i], newLayout = layout,
                                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = efbImages[i],
                                subresourceRange = new VkImageSubresourceRange(i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth, 0, 1, 0, 1)
                            };
                            efbLayouts[i] = layout;
                        }
                        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = barriers };
                        api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                        var color = new VkRenderingAttachmentInfo
                        {
                            imageView = efbViews[0], imageLayout = efbLayouts[0], loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                        };
                        var depth = new VkRenderingAttachmentInfo
                        {
                            imageView = efbViews[1], imageLayout = efbLayouts[1], loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                        };
                        var rendering = new VkRenderingInfo
                        {
                            renderArea = new VkRect2D(0, 0, RAM.EFB_WIDTH, RAM.EFB_HEIGHT), layerCount = 1,
                            colorAttachmentCount = 1, pColorAttachments = &color, pDepthAttachment = &depth
                        };
                        api.vkCmdBeginRendering(drawCommand, &rendering);
                        drawRenderingOpen = true;
                    }
                    if (!drawGraphicsStateValid || drawLastPipeline != pipeline)
                    {
                        api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Graphics, pipeline);
                        drawLastPipeline = pipeline;
                    }
                    // Graphics bindings and dynamic state persist across consecutive
                    // draws in the same command buffer, including compute transfers.
                    uint depthState = RAM.GX_BP_REGS[0x40] & 31;
                    // GX does not cull lines or points (expanded ones included).
                    uint cullState = expandMode != 0 ? 0 : (RAM.GX_BP_REGS[0] >> 14) & 3;
                    if (!drawGraphicsStateValid || drawLastCull != cullState)
                    {
                        api.vkCmdSetCullMode(drawCommand, cullState switch
                        {
                            1 => VkCullModeFlags.Back,
                            2 => VkCullModeFlags.Front,
                            3 => VkCullModeFlags.FrontAndBack,
                            _ => VkCullModeFlags.None
                        });
                        drawLastCull = cullState;
                    }
                    if (!drawGraphicsStateValid || drawLastDepth != depthState)
                    {
                        api.vkCmdSetDepthTestEnable(drawCommand, (depthState & 1) != 0);
                        api.vkCmdSetDepthWriteEnable(drawCommand, (depthState & 17) == 17);
                        api.vkCmdSetDepthCompareOp(drawCommand, (VkCompareOp)((depthState >> 1) & 7));
                        drawLastDepth = depthState;
                    }
                    VkDescriptorSet set = drawSets[drawBatch * DrawSlots + drawCurrentStateSlot];
                    if (!drawGraphicsStateValid || drawLastDescriptor != set)
                    {
                        api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Graphics, drawPipelineLayout, 0, 1, &set, 0, null);
                        drawLastDescriptor = set;
                    }
                    if (indexed && !drawIndexBufferBound)
                    {
                        api.vkCmdBindIndexBuffer(drawCommand, drawBuffers[1], 0, VkIndexType.Uint32);
                        drawIndexBufferBound = true;
                    }
                    if (!drawGraphicsStateValid)
                    {
                        var viewport = new VkViewport(0, 0, RAM.EFB_WIDTH, RAM.EFB_HEIGHT, 0, 1);
                        api.vkCmdSetViewport(drawCommand, 0, 1, &viewport);
                    }
                    // The retained PE revision includes all three scissor latches.
                    // Recalculate only after a state change or command-buffer switch.
                    if (!sameState || !drawGraphicsStateValid)
                    {
                        int offsetX = (int)(RAM.GX_BP_REGS[0x59] & 511) * 2;
                        int offsetY = (int)(RAM.GX_BP_REGS[0x59] >> 10 & 511) * 2;
                        int left = Math.Clamp((int)(RAM.GX_BP_REGS[0x20] >> 12 & 2047) - offsetX, 0, RAM.EFB_WIDTH);
                        int top = Math.Clamp((int)(RAM.GX_BP_REGS[0x20] & 2047) - offsetY, 0, RAM.EFB_HEIGHT);
                        int right = Math.Clamp((int)(RAM.GX_BP_REGS[0x21] >> 12 & 2047) - offsetX + 1, left, RAM.EFB_WIDTH);
                        int bottom = Math.Clamp((int)(RAM.GX_BP_REGS[0x21] & 2047) - offsetY + 1, top, RAM.EFB_HEIGHT);
                        if (!drawGraphicsStateValid || left != drawLastScissorLeft || top != drawLastScissorTop ||
                            right != drawLastScissorRight || bottom != drawLastScissorBottom)
                        {
                            var scissor = new VkRect2D(left, top, (uint)(right - left), (uint)(bottom - top));
                            api.vkCmdSetScissor(drawCommand, 0, 1, &scissor);
                            drawLastScissorLeft = left;
                            drawLastScissorTop = top;
                            drawLastScissorRight = right;
                            drawLastScissorBottom = bottom;
                        }
                    }
                    drawGraphicsStateValid = true;
                }
                // Different VAT slots can have different capture strides. Align
                // this draw's start so baseVertex still identifies a whole record.
                int vertexOffset = (vertexBytesUsed + recordBytes - 1) / recordBytes * recordBytes;
                fixed (byte* vertexSource = RAM.GX_VERTEX_RECORDS)
                    Buffer.MemoryCopy(vertexSource, (byte*)drawMapped[0] + vertexOffset, vertexBytes, vertexBytes);

                // Vulkan adds baseVertex before the shader applies this VAT's
                // packed stride. Attribute decoding remains on the GPU.
                int baseVertex = vertexOffset / recordBytes;
                if (expandMode != 0)
                {
                    EmitPendingDraws();
                    const int QuadsPerDraw = (RAM.GX_MAX_VERTICES - 3) / 4;   // quad index pattern
                    for (int first = 0; first < expandSegments; first += QuadsPerDraw)
                    {
                        int count = Math.Min(QuadsPerDraw, expandSegments - first);
                        uint record = (uint)baseVertex + (uint)(expandMode == 1 ? first * 2 : first);
                        api.vkCmdDrawIndexed(drawCommand, (uint)(count * 6), 1, firstIndex, 0, record << 2 | expandMode);
                    }
                }
                else if (multiDrawIndirect)
                {
                    // GX draw boundaries do not affect independent list
                    // primitive assembly. Consecutive draws with the same
                    // retained state and adjacent vertex data can therefore
                    // use one GPU draw instead of another indirect command.
                    // Strips/fans and incomplete lists are NOT coalesced:
                    // their primitive-restart boundaries are observable.
                    byte mergePrimitive = (primitive & 0xF8) switch
                    {
                        0x80 or 0x88 when (vertexCount & 3) == 0 => (byte)1,
                        0x90 when vertexCount % 3 == 0 => (byte)2,
                        0xA8 when (vertexCount & 1) == 0 => (byte)3,
                        0xB8 => (byte)4,
                        _ => (byte)0
                    };
                    bool merged = false;
                    if (dynamicIndices)
                    {
                        // Strip/fan/line-strip run: the expansion pattern for this
                        // draw, with absolute vertex indices, appended after the
                        // previous one in the batch's dynamic index region.
                        uint start = (uint)(DynamicIndexStart + dynamicIndexUsed);
                        uint* indices = (uint*)drawMapped[1] + start;
                        uint first = (uint)baseVertex;
                        int at = 0;
                        if (expansion == 0x98)
                            for (uint vertex = 2; vertex < vertexCount; vertex++)
                            {
                                indices[at++] = first + vertex - 2 + (vertex & 1);
                                indices[at++] = first + vertex - 1 - (vertex & 1);
                                indices[at++] = first + vertex;
                            }
                        else if (expansion == 0xA0)
                            for (uint vertex = 2; vertex < vertexCount; vertex++)
                            {
                                indices[at++] = first;
                                indices[at++] = first + vertex - 1;
                                indices[at++] = first + vertex;
                            }
                        else
                            for (uint vertex = 1; vertex < vertexCount; vertex++)
                            {
                                indices[at++] = first + vertex - 1;
                                indices[at++] = first + vertex;
                            }
                        dynamicIndexUsed += indexCount;
                        // The command is tracked CPU-side: the indirect buffer is
                        // GPU-mapped memory and is only ever written.
                        if (indirectCount != 0 && indirectMergePrimitive == 5 && sameState &&
                            indirectIndexed && indirectPipeline == pipeline &&
                            dynamicCommandStart + lastCommand0 == start)
                        {
                            lastCommand0 += (uint)indexCount;
                            merged = true;
                        }
                        if (!merged)
                        {
                            if (indirectCount != 0)
                                ((uint*)drawMapped[6] + (indirectUsed - 1) * 5)[0] = lastCommand0;
                            if (indirectCount == 0)
                            {
                                indirectFirst = indirectUsed;
                                indirectIndexed = true;
                                indirectPipeline = pipeline;
                            }
                            uint* command = (uint*)drawMapped[6] + indirectUsed * 5;
                            command[0] = (uint)indexCount;
                            command[1] = 1;
                            command[2] = start;
                            command[3] = 0;
                            command[4] = 0;
                            indirectUsed++;
                            indirectCount++;
                            indirectMergePrimitive = 5;
                            dynamicCommandStart = start;
                            lastCommand0 = (uint)indexCount;
                        }
                        merged = true;
                    }
                    if (!merged && indirectCount != 0 && mergePrimitive != 0 &&
                        indirectMergePrimitive == mergePrimitive && sameState &&
                        indirectIndexed == indexed && indirectPipeline == pipeline)
                    {
                        // CPU copy of the last command (the mapped buffer is write-only).
                        uint oldCount = lastCommand0;
                        uint totalCount = oldCount + (uint)indexCount;
                        // The fixed quad-index pattern was generated only up
                        // to GX_MAX_VERTICES. All other supported lists use
                        // native linear vertex IDs, bounded by the existing
                        // 16 MiB vertex-buffer reservation above.
                        bool contiguous = mergePrimitive == 1
                            ? lastCommand3 + oldCount / 6 * 4 == (uint)baseVertex &&
                                lastCommand2 == firstIndex &&
                                totalCount <= (uint)(RAM.GX_MAX_VERTICES / 4 * 6)
                            : lastCommand2 + oldCount == (uint)baseVertex;
                        if (contiguous && totalCount >= oldCount)
                        {
                            lastCommand0 = totalCount;
                            merged = true;
                            if (SystemMetrics.Enabled) SystemMetrics.GxMergedNativeDraws++;
                        }
                    }
                    if (!merged)
                    {
                        if (indirectCount != 0)
                            ((uint*)drawMapped[6] + (indirectUsed - 1) * 5)[0] = lastCommand0;
                        if (indirectCount == 0)
                        {
                            indirectFirst = indirectUsed;
                            indirectIndexed = indexed;
                            indirectPipeline = pipeline;
                        }
                        uint* command = (uint*)drawMapped[6] + indirectUsed * 5;
                        command[0] = (uint)indexCount;
                        command[1] = 1;
                        command[2] = indexed ? firstIndex : (uint)baseVertex;
                        command[3] = indexed ? (uint)baseVertex : 0;
                        command[4] = 0;
                        indirectUsed++;
                        indirectCount++;
                        indirectMergePrimitive = mergePrimitive;
                        lastCommand0 = (uint)indexCount;
                        lastCommand2 = indexed ? firstIndex : (uint)baseVertex;
                        lastCommand3 = indexed ? (uint)baseVertex : 0;
                    }
                }
                else if (indexed)
                    api.vkCmdDrawIndexed(drawCommand, (uint)indexCount, 1, firstIndex, baseVertex, 0);
                else
                    api.vkCmdDraw(drawCommand, (uint)indexCount, 1, (uint)baseVertex, 0);
                vertexBytesUsed = vertexOffset + vertexBytes;
                DrawCount++;
                copyResultValid = false;
                gpuEfbDirty = true;
                EfbReadRequired = true;
                if (++drawsSinceKick >= KickInterval && kickCount[drawBatch] < KicksPerBatch)
                    return KickDraws();
                return 0;
            }
        }
    }
}
