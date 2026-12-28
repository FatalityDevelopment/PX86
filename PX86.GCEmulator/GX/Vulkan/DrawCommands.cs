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
        // Every Vulkan structure and barrier element is initialized before use.
        // Retained draws do not need the cold state's scratch frame cleared.
        [System.Runtime.CompilerServices.SkipLocalsInit]
        public int Draw(uint primitive, uint vertexCount)
        {
            {
                if (device == VkDevice.Null || drawPipelines.Count == 0)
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
                // GenMode multisampling (the RGB565_Z16 anti-aliasing mode, e.g.
                // the IPL menu) is rendered with one sample per pixel.
                if (format > 2)
                {
                    ErrorContext = $"GX draw EFB format {format} or multisampling is not implemented.";
                    return Gekko.Gekko.HardwareUnavailable;
                }

                // Triangle/line/point lists are native Vulkan draws. The
                // other primitive expansions use index patterns uploaded once
                // at initialization, with no host index generation per draw.
                int indexCount;
                int strips = HWController.CP.StripCount;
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
                        indexCount = vertexCount > 2 ? ((int)vertexCount - 2 * Math.Max(1, strips)) * 3 : 0;
                        firstIndex = drawIndexStarts[1];
                        break;
                    case 0xA0:
                        indexCount = vertexCount > 2 ? ((int)vertexCount - 2 * Math.Max(1, strips)) * 3 : 0;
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
                // Neither color, alpha nor depth is written.
                if ((RAM.GX_BP_REGS[0x41] & 8) == 0 && (format != 1 || (RAM.GX_BP_REGS[0x41] & 16) == 0) &&
                    (RAM.GX_BP_REGS[0x40] & 17) != 17 && gpuEfbFormat == format && !EfbChanged) return 0;
                // Lines/points wider than one pixel (SU_LPSIZE, 1/6 pixel units)
                // are expanded into quads by the vertex shader.
                uint expandMode = 0;
                int expandSegments = 0;
                // Texture coordinate offsets and the field-mode aspect adjustment
                // are applied by the same shader expansion. A 1-pixel line or
                // point with offsets also takes the expansion (the native
                // topology has no corners to offset).
                uint lpsizeRegister = RAM.GX_BP_REGS[0x22];
                bool coordinateOffsets = false;
                if (topology != 0 && ((lpsizeRegister >> (topology == 1 ? 16 : 19)) & 7) != 0)
                    for (int coordinate = 0; coordinate < 8; coordinate++)
                        if (((RAM.GX_BP_REGS[0x30 + coordinate * 2] >> (topology == 1 ? 18 : 19)) & 1) != 0) coordinateOffsets = true;
                // Above native size every line and point does: one EFB pixel is several here.
                if (topology != 0 && (Enhanced || ((lpsizeRegister >> (topology == 1 ? 0 : 8)) & 255) != 6 || coordinateOffsets))
                {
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
                    if (drawShaderPE != HWController.PE.RenderStateRevision)
                    {
                        drawShader = SelectDrawShader();
                        drawShaderPE = HWController.PE.RenderStateRevision;
                    }
                    uint pipelineState = (uint)(topology == 0 ? drawShader : 0) << 20 | (RAM.GX_BP_REGS[0x41] & 0xFFFF) |
                        (topology << 16) | (format == 1 ? 1u << 18 : 0) | ((RAM.GX_BP_REGS[0x42] & 0x100) << 11);
                    if (pipeline == VkPipeline.Null || pipelineState != lastPipelineState)
                    {
                        long pipelineStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                        int pipelineResult = CreateDrawPipeline(topology, topology == 0 ? drawShader : 0, out pipeline);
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
                        {
                            sameState = false;
                        }
                        else
                        {
                            int upload = UploadVertexArrays(formatSlot);
                            if (upload < 0) return upload;
                            if (upload > 0)
                            {
                                int flush = FlushDraws(false);
                                if (flush < 0) return flush;
                                sameState = false;
                            }
                            else
                            {
                                sameState = drawStateValid;
                                drawStateRAM = RAM.GX_RAM_WRITE_EPOCH;
                                if (SystemMetrics.Enabled) SystemMetrics.GxRamSourceReuses++;
                            }
                        }
                    }
                    // Images and descriptor sets are immutable while referenced.
                    // A BP texture write can resolve to the same bindings. Record
                    // the old run at the actual descriptor change below.
                    if (multiDrawIndirect && indirectCount != 0 &&
                        (indirectPipeline != pipeline || indirectIndexed != indexed || indirectCount >= indirectRunLimit))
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
                        int upload = UploadVertexArrays(formatSlot);
                        if (upload < 0) return upload;
                        while (upload > 0)
                        {
                            int flush = FlushDraws(false);
                            if (flush < 0) return flush;
                            textureStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                            textureResult = BindTextures();
                            if (textureStart != 0) SystemMetrics.GxTextureBindTicks += System.Diagnostics.Stopwatch.GetTimestamp() - textureStart;
                            if (textureResult < 0) return textureResult;
                            upload = UploadVertexArrays(formatSlot);
                            if (upload < 0) return upload;
                        }
                        // Bindings and source storage now belong to the current batch.
                        byte* registers = (byte*)drawMapped[2] + drawSlot * DrawStateBytes;
                        fixed (uint* xf = RAM.GX_XF_REGS)
                        fixed (uint* bp = RAM.GX_BP_REGS)
                        fixed (uint* tev = RAM.GX_TEV_REGS)
                        {
                            // Only the XF ranges the draw shaders read: position/texture
                            // matrices, normal matrices, post-transform matrices plus
                            // lights, and the XF registers (the rest of the mirror is
                            // never addressed by the GPU), 3.3 of 16.8 KiB.
                            CopyToGpu(xf, registers, 0x100 * sizeof(uint));
                            CopyToGpu(xf + 0x400, registers + 0x400 * sizeof(uint), 0x60 * sizeof(uint));
                            CopyToGpu(xf + 0x500, registers + 0x500 * sizeof(uint), 0x180 * sizeof(uint));
                            CopyToGpu(xf + 0x1000, registers + 0x1000 * sizeof(uint), 0x58 * sizeof(uint));
                            CopyToGpu(bp, registers + 0x1058 * sizeof(uint), RAM.GX_BP_REGS.Length * sizeof(uint));
                            CopyToGpu(tev, registers + 0x1158 * sizeof(uint), RAM.GX_TEV_REGS.Length * sizeof(uint));
                        }
                        // The vertex byte offset comes from the Vulkan draw's firstVertex/
                        // vertexOffset, so the same GPU register snapshot can serve many draws.
                        // Capture the immutable array-map root in this state slot.
                        // Later source writes cannot change already queued vertices.
                        HWController.CP.WriteVertexLayout(formatSlot, (uint*)registers + 0x1180,
                            vertexMapRoot[drawBatch]);
                        WritePixelState((uint*)registers);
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
                    int opened = OpenDrawRendering();
                    if (opened < 0) return opened;
                    // Every command-buffer state change below first records the
                    // pending indirect draws, which use the previous state.
                    if (!drawGraphicsStateValid || drawLastPipeline != pipeline)
                    {
                        EmitPendingDraws();
                        api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Graphics, pipeline);
                        drawLastPipeline = pipeline;
                        // A dual-source pipeline's static blend state leaves the
                        // dynamic blend state to be set again after it.
                        if ((lastPipelineKey & DualSourceKey) != 0) drawLastBlend = uint.MaxValue;
                    }
                    if (dynamicBlend && (lastPipelineKey & DualSourceKey) == 0 &&
                        (!drawGraphicsStateValid || drawLastBlend != ((uint)lastPipelineKey & 0xFFFFFF)))
                    {
                        EmitPendingDraws();
                        VkBool32 enabled = drawBlend.blendEnable;
                        VkColorComponentFlags mask = drawBlend.colorWriteMask;
                        var equation = new VkColorBlendEquationEXT
                        {
                            srcColorBlendFactor = drawBlend.srcColorBlendFactor,
                            dstColorBlendFactor = drawBlend.dstColorBlendFactor,
                            colorBlendOp = drawBlend.colorBlendOp,
                            srcAlphaBlendFactor = drawBlend.srcAlphaBlendFactor,
                            dstAlphaBlendFactor = drawBlend.dstAlphaBlendFactor,
                            alphaBlendOp = drawBlend.alphaBlendOp
                        };
                        api.vkCmdSetColorBlendEnableEXT(drawCommand, 0, 1, &enabled);
                        api.vkCmdSetColorBlendEquationEXT(drawCommand, 0, 1, &equation);
                        api.vkCmdSetColorWriteMaskEXT(drawCommand, 0, 1, &mask);
                        drawLastBlend = (uint)lastPipelineKey & 0xFFFFFF;
                    }
                    if (!drawGraphicsStateValid)
                    {
                        // The vertex shader declares this range for expanded
                        // primitives; ordinary draws must initialize it too.
                        uint expandSlot = 0;
                        api.vkCmdPushConstants(drawCommand, drawPipelineLayout, VkShaderStageFlags.Vertex, 0, 4, &expandSlot);
                    }
                    // Graphics bindings and dynamic state persist across consecutive
                    // draws in the same command buffer, including compute transfers.
                    uint depthState = RAM.GX_BP_REGS[0x40] & 31;
                    // GX does not cull lines or points (expanded ones included).
                    uint cullState = expandMode != 0 ? 0 : (RAM.GX_BP_REGS[0] >> 14) & 3;
                    if (!drawGraphicsStateValid || drawLastCull != cullState)
                    {
                        EmitPendingDraws();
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
                        EmitPendingDraws();
                        api.vkCmdSetDepthTestEnable(drawCommand, (depthState & 1) != 0);
                        api.vkCmdSetDepthWriteEnable(drawCommand, (depthState & 17) == 17);
                        api.vkCmdSetDepthCompareOp(drawCommand, (VkCompareOp)((depthState >> 1) & 7));
                        drawLastDepth = depthState;
                    }
                    VkDescriptorSet set = drawTextureSet;
                    if (!drawGraphicsStateValid || drawLastDescriptor != set)
                    {
                        EmitPendingDraws();
                        api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Graphics, drawPipelineLayout, 0, 1, &set, 0, null);
                        drawLastDescriptor = set;
                    }
                    if (indexed && !drawIndexBufferBound)
                    {
                        EmitPendingDraws();
                        api.vkCmdBindIndexBuffer(drawCommand, drawBuffers[1], 0, VkIndexType.Uint32);
                        drawIndexBufferBound = true;
                    }
                    if (!drawGraphicsStateValid)
                    {
                        EmitPendingDraws();
                        var viewport = new VkViewport(0, 0, EfbWidth, EfbHeight, 0, 1);
                        api.vkCmdSetViewport(drawCommand, 0, 1, &viewport);
                    }
                    // The retained PE revision includes all three scissor latches.
                    // Recalculate only after a state change or command-buffer switch.
                    if (!sameState || !drawGraphicsStateValid)
                    {
                        int offsetX = (int)(RAM.GX_BP_REGS[0x59] & 1023) * 2;
                        int offsetY = (int)(RAM.GX_BP_REGS[0x59] >> 10 & 1023) * 2;
                        int left = Math.Clamp((int)(RAM.GX_BP_REGS[0x20] >> 12 & 2047) - offsetX, 0, RAM.EFB_WIDTH);
                        int top = Math.Clamp((int)(RAM.GX_BP_REGS[0x20] & 2047) - offsetY, 0, RAM.EFB_HEIGHT);
                        int right = Math.Clamp((int)(RAM.GX_BP_REGS[0x21] >> 12 & 2047) - offsetX + 1, left, RAM.EFB_WIDTH);
                        int bottom = Math.Clamp((int)(RAM.GX_BP_REGS[0x21] & 2047) - offsetY + 1, top, RAM.EFB_HEIGHT);
                        if (!drawGraphicsStateValid || left != drawLastScissorLeft || top != drawLastScissorTop ||
                            right != drawLastScissorRight || bottom != drawLastScissorBottom)
                        {
                            EmitPendingDraws();
                            VkRect2D scissor = ScaledRect(left, top, right, bottom);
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
                int baseVertex = (vertexBytesUsed + recordBytes - 1) / recordBytes;
                int vertexOffset = baseVertex * recordBytes;
                CopyToGpu(RAM.GX_VERTEX_RECORDS, (byte*)drawMapped[0] + vertexOffset, vertexBytes);

                // Vulkan adds baseVertex before the shader applies this VAT's
                // packed stride. Attribute decoding remains on the GPU.
                if (expandMode != 0)
                {
                    EmitPendingDraws();
                    const int QuadsPerDraw = (RAM.GX_MAX_VERTICES - 3) / 4;   // quad index pattern
                    for (int first = 0; first < expandSegments; first += QuadsPerDraw)
                    {
                        int count = Math.Min(QuadsPerDraw, expandSegments - first);
                        uint record = (uint)baseVertex + (uint)(expandMode == 1 ? first * 2 : first);
                        uint expandSlot = (uint)drawCurrentStateSlot;
                        api.vkCmdPushConstants(drawCommand, drawPipelineLayout, VkShaderStageFlags.Vertex, 0, 4, &expandSlot);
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
                        if (expansion == 0xB0)
                        {
                            for (uint vertex = 1; vertex < vertexCount; vertex++)
                            {
                                indices[at++] = first + vertex - 1;
                                indices[at++] = first + vertex;
                            }
                        }
                        else
                        {
                            int strip = 0;
                            do
                            {
                                uint count = strips == 0 ? vertexCount : HWController.CP.StripLengths[strip];
                                if (expansion == 0x98)
                                {
                                    for (uint vertex = 2; vertex < count; vertex++)
                                    {
                                        indices[at++] = first + vertex - 2 + (vertex & 1);
                                        indices[at++] = first + vertex - 1 - (vertex & 1);
                                        indices[at++] = first + vertex;
                                    }
                                }
                                else
                                {
                                    for (uint vertex = 2; vertex < count; vertex++)
                                    {
                                        indices[at++] = first;
                                        indices[at++] = first + vertex - 1;
                                        indices[at++] = first + vertex;
                                    }
                                }
                                first += count;
                            } while (++strip < strips);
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
                            if (SystemMetrics.Enabled) SystemMetrics.GxMergedNativeDraws++;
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
                            command[4] = (uint)drawCurrentStateSlot << 2;   // firstInstance: state slot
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
                        // firstInstance (the state slot): word 4 of an indexed
                        // command, word 3 of a non-indexed one.
                        command[2] = indexed ? firstIndex : (uint)baseVertex;
                        command[3] = indexed ? (uint)baseVertex : (uint)drawCurrentStateSlot << 2;
                        command[4] = indexed ? (uint)drawCurrentStateSlot << 2 : 0;
                        indirectUsed++;
                        indirectCount++;
                        indirectMergePrimitive = mergePrimitive;
                        lastCommand0 = (uint)indexCount;
                        lastCommand2 = indexed ? firstIndex : (uint)baseVertex;
                        lastCommand3 = indexed ? (uint)baseVertex : 0;
                    }
                }
                else if (strips != 0)
                {
                    // Adapters without indirect drawing reuse the fixed pattern
                    // from its start for every strip in the captured records.
                    for (int strip = 0; strip < strips; strip++)
                    {
                        int count = HWController.CP.StripLengths[strip];
                        api.vkCmdDrawIndexed(drawCommand, (uint)((count - 2) * 3), 1, firstIndex,
                            baseVertex, (uint)drawCurrentStateSlot << 2);
                        baseVertex += count;
                    }
                }
                else if (indexed)
                    api.vkCmdDrawIndexed(drawCommand, (uint)indexCount, 1, firstIndex, baseVertex, (uint)drawCurrentStateSlot << 2);
                else
                    api.vkCmdDraw(drawCommand, (uint)indexCount, 1, (uint)baseVertex, (uint)drawCurrentStateSlot << 2);
                vertexBytesUsed = vertexOffset + vertexBytes;
                DrawCount++;
                NoteEfbDraw(formatSlot, vertexCount, recordBytes, topology == 0 && expandMode == 0);
                gpuEfbDirty = true;
                EfbReadRequired = true;
                // A full partial-command array finishes this batch through the
                // existing ring. Do not hold further draws until a guest copy.
                verticesSinceKick += (int)vertexCount;
                if (verticesSinceKick >= kickInterval)
                    return kickCount[drawBatch] < KicksPerBatch ? KickDraws() : FlushDraws(false);
                return 0;
            }
        }
    }
}
