using System.Buffers.Binary;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        // The opcode is decoded once. Header and payload state survive FIFO
        // bursts; completed bytes are never revisited when the next burst arrives.
        public static int Decode(byte* data, int length, out int consumed, bool displayList = false)
        {
            consumed = 0;
            while (consumed < length)
            {
                // BP commands are frequently streamed back-to-back. Decode
                // complete 5-byte commands without entering the generic
                // opcode/header/payload state machine twice for each write.
                // Partial commands still go through the byte-accurate path.
                if (Packet.Command == Command.Opcode && length - consumed >= 5 && data[consumed] == 0x61)
                {
                    do
                    {
                        uint raw = *(uint*)(data + consumed + 1);
                        uint value = BinaryPrimitives.ReverseEndianness(raw);
                        consumed += 5;
                        int result = PE.WriteBP(value);
                        if (result < 0)
                        {
                            LastError = PE.LastError;
                            return result;
                        }
                        if (value >> 24 == 0x52) return 0;
                    }
                    while (length - consumed >= 5 && data[consumed] == 0x61);
                    continue;
                }

                // XF sequences contain up to 16 contiguous 32-bit values.
                // The command header has already established a validated XF
                // range; consume entire words directly until a burst ends.
                // A header or value split across bursts still uses Packet.
                if (Packet.Command == Command.XFData && Packet.Bytes == 4 && length - consumed >= 4)
                {
                    int words = Math.Min((int)Packet.Words, (length - consumed) / 4);
                    for (int i = 0; i < words; i++)
                    {
                        uint raw = *(uint*)(data + consumed);
                        uint value = BinaryPrimitives.ReverseEndianness(raw);
                        consumed += 4;
                        if (RAM.GX_XF_REGS[Packet.Address] != value) XFRevision++;
                        RAM.GX_XF_REGS[Packet.Address++] = value;
                    }
                    Packet.Words -= (uint)words;
                    if (Packet.Words == 0) Packet = default;
                    continue;
                }

                if (Packet.Command == Command.Opcode)
                {
                    byte value = data[consumed++];
                    Packet.Value = 0;
                    Packet.Bytes = 4;
                    switch (value)
                    {
                        case 0x00: case 0x44: case 0x48:
                            Packet.Bytes = 0;
                            continue;
                        case 0x08:
                            Packet.Command = Command.CPAddress;
                            Packet.Bytes = 1;
                            continue;
                        case 0x10:
                            Packet.Command = Command.XFHeader;
                            continue;
                        case 0x20: case 0x28: case 0x30: case 0x38:
                            Packet.Command = Command.IndexedXF;
                            Packet.Array = 12 + ((uint)(value - 0x20) >> 3);
                            continue;
                        case 0x61:
                            Packet.Command = Command.BPValue;
                            continue;
                        case 0x40:
                            Packet.Command = Command.ListAddress;
                            continue;
                        case >= 0x80 and <= 0xBF:
                            Packet.Command = Command.VertexCount;
                            Packet.Address = value;
                            Packet.Bytes = 2;
                            continue;
                        default:
                            Packet.Bytes = 0;
                            LastError = $"Unimplemented GX FIFO command 0x{value:X2}.";
                            return Gekko.Gekko.HardwareUnavailable;
                    }
                }

                if (Packet.Command == Command.VertexData)
                {
                    int slot = (int)(Packet.Address & 7);
                    int result = vertexFormats[slot].Valid ? 0 : DecodeVertexFormat(slot, RAM.GX_CP_REGS);
                    if (result < 0) return result;
                    int stride = vertexFormats[slot].Bytes;
                    // Decode full records directly from this FIFO/display-list
                    // burst; only a record split across bursts uses the partial
                    // GX_VERTEX_FIFO staging buffer. The guest byte ordering,
                    // sentinel, and draw/interrupt order are unchanged.
                    if (Packet.Bytes == (uint)stride && length - consumed >= stride)
                    {
                        int records = Math.Min((int)Packet.Words, (length - consumed) / stride);
                        result = LoadVertices(slot, data + consumed, records);
                        if (result < 0) return result;
                        consumed += records * stride;
                        Packet.Words -= (uint)records;
                    }
                    else
                    {
                        int count = Math.Min((int)Packet.Bytes, length - consumed);
                        int destination = stride - (int)Packet.Bytes;
                        fixed (byte* fifo = RAM.GX_VERTEX_FIFO)
                            Buffer.MemoryCopy(data + consumed, fifo + destination, count, count);
                        consumed += count;
                        Packet.Bytes -= (uint)count;
                        if (Packet.Bytes != 0) break;
                        result = LoadVertex(slot);
                        if (result < 0) return result;
                        Packet.Words--;
                    }
                    if (Packet.Words != 0)
                    {
                        Packet.Bytes = (uint)stride;
                        continue;
                    }
                    if (HWController.gx == null)
                    {
                        LastError = "GX primitive requires the Vulkan renderer.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    // A run of complete list primitives has one unchanged CP/XF/BP
                    // state and one RAM view. Append adjacent records before draw
                    // preparation; never cross a command, partial packet or burst.
                    int drawEnd = consumed;
                    uint firstDrawVertices = VertexCount;
                    uint drawPrimitive = Packet.Address;
                    uint primitiveSize = (Packet.Address & 0xF8) switch
                    {
                        0x80 or 0x88 => 4,
                        0x90 => 3,
                        0xA8 => 2,
                        0xB8 => 1,
                        0x98 or 0xA0 when VertexCount == 3 => 3,
                        _ => 0
                    };
                    bool singleTriangle = (Packet.Address & 0xF8) is 0x98 or 0xA0;
                    int mergedDraws = 0, mergedCalls = 0;
                    if (primitiveSize != 0 && VertexCount != 0)
                    {
                        while (VertexCount % primitiveSize == 0 && length - consumed >= 3 &&
                            data[consumed] == Packet.Address)
                        {
                            int records = (data[consumed + 1] << 8) | data[consumed + 2];
                            if (records == 0 || (singleTriangle && records != 3) ||
                                records > RAM.GX_MAX_VERTICES - VertexCount ||
                                records > (length - consumed - 3) / stride) break;
                            uint firstVertex = VertexCount;
                            result = LoadVertices(slot, data + consumed + 3, records);
                            if (result < 0) return result;
                            consumed += 3 + records * stride;
                            mergedCalls++;
                            if (VertexCount - firstVertex >= primitiveSize) mergedDraws++;
                        }
                        // Separate three-vertex strips/fans are independent triangles.
                        if (mergedCalls != 0 && singleTriangle) drawPrimitive = 0x90u | (Packet.Address & 7);
                    }
                    long drawStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    result = HWController.gx.Draw(drawPrimitive, VertexCount);
                    if (result >= 0 && mergedDraws != 0)
                    {
                        HWController.gx.DrawCount += (ulong)mergedDraws;
                        if (SystemMetrics.Enabled) SystemMetrics.GxMergedNativeDraws += (ulong)mergedDraws;
                    }
                    if (drawStart != 0)
                    {
                        SystemMetrics.CpDrawTicks += System.Diagnostics.Stopwatch.GetTimestamp() - drawStart;
                        SystemMetrics.CpDrawCalls++;
                    }
                    if (result < 0)
                    {
                        consumed = drawEnd;
                        VertexCount = firstDrawVertices;
                        LastError = HWController.gx.ErrorContext;
                        return result;
                    }
                    VertexCount = 0;
                    Packet = default;
                    continue;
                }

                if (Packet.Bytes == 4 && length - consumed >= 4)
                {
                    // Decode the complete 32-bit FIFO payload as one native
                    // load. Partial packets still use the byte staging path.
                    uint value = *(uint*)(data + consumed);
                    Packet.Value = BinaryPrimitives.ReverseEndianness(value);
                    consumed += 4;
                    Packet.Bytes = 0;
                }
                else
                {
                    int count = Math.Min((int)Packet.Bytes, length - consumed);
                    for (int i = 0; i < count; i++)
                        Packet.Value = (Packet.Value << 8) | data[consumed++];
                    Packet.Bytes -= (uint)count;
                    if (Packet.Bytes != 0) break;
                }

                switch (Packet.Command)
                {
                    case Command.VertexCount:
                    {
                        VertexCount = 0;
                        if (Packet.Value == 0) break;
                        int slot = (int)(Packet.Address & 7);
                        int result = vertexFormats[slot].Valid ? 0 : DecodeVertexFormat(slot, RAM.GX_CP_REGS);
                        if (result < 0) return result;
                        Packet.Command = Command.VertexData;
                        Packet.Words = Packet.Value;
                        Packet.Value = 0;
                        Packet.Bytes = (uint)vertexFormats[slot].Bytes;
                        Packet.Array = Packet.Bytes;
                        continue;
                    }
                    case Command.CPAddress:
                        Packet.Address = Packet.Value;
                        Packet.Command = Command.CPValue;
                        Packet.Bytes = 4;
                        Packet.Value = 0;
                        continue;
                    case Command.CPValue:
                    {
                        // CP register loads are latches, not change events. Rewriting an
                        // identical VCD/VAT/array value must not discard the decoded
                        // format or invalidate the GPU's immutable draw-state snapshot.
                        // Mask values before comparing: those are the actual CP latches.
                        uint address = Packet.Address;
                        uint target = address;
                        uint value = Packet.Value;
                        bool layoutChange = false;
                        bool vertexSourceChange = false;
                        switch (address & 0xF0)
                        {
                            case 0x30: case 0x40: case 0x50: case 0x60:
                                target = address & 0xF0;
                                layoutChange = target is 0x50 or 0x60;
                                // Matrix-index selection is part of the GPU
                                // vertex descriptor even though it does not
                                // change the byte stride of the FIFO records.
                                vertexSourceChange = target is 0x30 or 0x40;
                                break;
                            case 0x70: case 0x80: case 0x90:
                                target = address & 0xF7;
                                layoutChange = true;
                                break;
                            case 0xA0:
                                value &= 0x03FFFFFF;
                                vertexSourceChange = true;
                                break;
                            case 0xB0:
                                value &= 255;
                                vertexSourceChange = true;
                                break;
                        }
                        if (RAM.GX_CP_REGS[target] != value)
                        {
                            RAM.GX_CP_REGS[target] = value;
                            if (layoutChange)
                            {
                                if (target is 0x50 or 0x60) Array.Clear(vertexFormats);
                                else vertexFormats[address & 7].Valid = false;
                                VertexArrayRevision++;
                            }
                            else if (vertexSourceChange)
                                VertexArrayRevision++;
                        }
                        else if ((layoutChange || vertexSourceChange) && SystemMetrics.Enabled)
                            SystemMetrics.CpUnchangedConfigWrites++;
                        break;
                    }
                    case Command.ListAddress:
                        Packet.Address = Packet.Value & 0x03FFFFE0;
                        Packet.Command = Command.ListSize;
                        Packet.Bytes = 4;
                        Packet.Value = 0;
                        continue;
                    case Command.ListSize:
                        // Flipper has a single display-list source. Calls inside
                        // a list consume their operands without nesting the bus.
                        if (displayList) break;
                        if ((ulong)Packet.Address + (Packet.Value & ~31u) > RAM.SIZE_MAIN_RAM)
                        {
                            LastError = "GX display list exceeds main RAM.";
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        ListAddress = Packet.Address;
                        ListRemaining = Packet.Value & ~31u;
                        Packet = default;
                        if (ListRemaining != 0) return 0;
                        continue;
                    case Command.XFHeader:
                        Packet.Address = Packet.Value & 0xFFFF;
                        Packet.Words = ((Packet.Value >> 16) & 15) + 1;
                        if (Packet.Address + Packet.Words > RAM.GX_XF_REGS.Length)
                        {
                            LastError = $"GX XF load exceeds its register backing: 0x{Packet.Address:X4}, {Packet.Words} words.";
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        Packet.Command = Command.XFData;
                        Packet.Bytes = 4;
                        Packet.Value = 0;
                        continue;
                    case Command.XFData:
                        if (RAM.GX_XF_REGS[Packet.Address] != Packet.Value) XFRevision++;
                        RAM.GX_XF_REGS[Packet.Address++] = Packet.Value;
                        if (--Packet.Words != 0)
                        {
                            Packet.Bytes = 4;
                            Packet.Value = 0;
                            continue;
                        }
                        break;
                    case Command.IndexedXF:
                    {
                        uint target = Packet.Value & 0xFFF;
                        uint count = ((Packet.Value >> 12) & 15) + 1;
                        ulong address = (RAM.GX_CP_REGS[0xA0 + Packet.Array] & 0x03FFFFFFu) +
                            (ulong)(Packet.Value >> 16) * (RAM.GX_CP_REGS[0xB0 + Packet.Array] & 255);
                        if (target + count > 0x1000 || address + count * 4 > RAM.SIZE_MAIN_RAM)
                        {
                            LastError = "GX indexed XF load exceeds its source or destination backing.";
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        RAM.ResolveGpuWrites((uint)address, count * 4);
                        if ((address & 3) == 0)
                        {
                            // XF indexed arrays already contain numeric guest
                            // uint words. Aligned transfers need only one host
                            // load per XF word; no CPU byte-format conversion.
                            int source = (int)(address >> 2);
                            for (uint i = 0; i < count; i++)
                            {
                                uint word = RAM.MAIN_RAM[source + (int)i];
                                if (RAM.GX_XF_REGS[target + i] != word) XFRevision++;
                                RAM.GX_XF_REGS[target + i] = word;
                            }
                        }
                        else
                        {
                            // Preserve the exact four-lane guest bus read for
                            // an unaligned indexed-XF source.
                            for (uint i = 0; i < count; i++)
                            {
                                uint word = 0;
                                for (int lane = 0; lane < 4; lane++, address++)
                                    word = (word << 8) | ((RAM.MAIN_RAM[(int)(address >> 2)] >> ((3 - (int)(address & 3)) * 8)) & 255);
                                if (RAM.GX_XF_REGS[target + i] != word) XFRevision++;
                                RAM.GX_XF_REGS[target + i] = word;
                            }
                        }
                        break;
                    }
                    case Command.BPValue:
                    {
                        bool refreshSource = Packet.Value >> 24 == 0x52;
                        int result = PE.WriteBP(Packet.Value);
                        if (result < 0)
                        {
                            LastError = PE.LastError;
                            return result;
                        }
                        Packet = default;
                        if (refreshSource) return 0;
                        continue;
                    }
                }
                Packet = default;
            }
            return 0;
        }
    }
}
