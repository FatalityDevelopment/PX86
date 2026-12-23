using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        // The opcode is decoded once. Header and payload state survive FIFO
        // bursts; completed bytes are never revisited when the next burst arrives.
        public static int Decode(byte* data, int length, out int consumed, bool displayList = false)
        {
            // Only this decoder consumes the current packet. Keep its fields
            // and byte cursor local while processing a burst, then publish
            // both at every return, including partial packets and errors.
            // Calls into PE/GX do not consume or replace CP packet state.
            PacketState packet = Packet;
            int position = 0;
            while (position < length)
            {
                // BP commands are frequently streamed back-to-back. Decode
                // complete 5-byte commands without entering the generic
                // opcode/header/payload state machine twice for each write.
                // Partial commands still go through the byte-accurate path.
                if (packet.Command == Command.Opcode && length - position >= 5 && data[position] == 0x61)
                {
                    do
                    {
                        uint raw = *(uint*)(data + position + 1);
                        uint value = BinaryPrimitives.ReverseEndianness(raw);
                        position += 5;
                        int result = PE.WriteBP(value);
                        if (result < 0)
                        {
                            LastError = PE.LastError;
                            Packet = packet;
                            consumed = position;
                            return result;
                        }
                        if (value >> 24 == 0x52)
                        {
                            Packet = packet;
                            consumed = position;
                            return 0;
                        }
                    }
                    while (length - position >= 5 && data[position] == 0x61);
                    continue;
                }

                // XF sequences contain up to 16 contiguous 32-bit values.
                // The command header has already established a validated XF
                // range; consume entire words directly until a burst ends.
                // A header or value split across bursts still uses packet.
                if (packet.Command == Command.XFData && packet.Bytes == 4 && length - position >= 4)
                {
                    int words = Math.Min((int)packet.Words, (length - position) / 4);
                    for (int i = 0; i < words; i++)
                    {
                        uint raw = *(uint*)(data + position);
                        uint value = BinaryPrimitives.ReverseEndianness(raw);
                        position += 4;
                        if (RAM.GX_XF_REGS[packet.Address] != value) XFRevision++;
                        RAM.GX_XF_REGS[packet.Address++] = value;
                    }
                    packet.Words -= (uint)words;
                    if (packet.Words == 0) packet = default;
                    continue;
                }

                if (packet.Command == Command.Opcode)
                {
                    byte value = data[position++];
                    packet.Value = 0;
                    packet.Bytes = 4;
                    switch (value)
                    {
                        case 0x00:
                            // Padding ends at the next nonzero opcode or the
                            // current bus span. A partial payload never enters here.
                            int next = new ReadOnlySpan<byte>(data + position, length - position).IndexOfAnyExcept((byte)0);
                            position = next < 0 ? length : position + next;
                            packet.Bytes = 0;
                            continue;
                        case 0x44: case 0x48:
                            packet.Bytes = 0;
                            continue;
                        case 0x08:
                            packet.Command = Command.CPAddress;
                            packet.Bytes = 1;
                            break;
                        case 0x10:
                            packet.Command = Command.XFHeader;
                            break;
                        case 0x20: case 0x28: case 0x30: case 0x38:
                            packet.Command = Command.IndexedXF;
                            packet.Array = 12 + ((uint)(value - 0x20) >> 3);
                            break;
                        case 0x61:
                            packet.Command = Command.BPValue;
                            break;
                        case 0x40:
                            packet.Command = Command.ListAddress;
                            break;
                        case >= 0x80 and <= 0xBF:
                            packet.Command = Command.VertexCount;
                            packet.Address = value;
                            packet.Bytes = 2;
                            break;
                        default:
                            packet.Bytes = 0;
                            LastError = $"Unimplemented GX FIFO command 0x{value:X2}.";
                            Packet = packet;
                            consumed = position;
                            return Gekko.Gekko.HardwareUnavailable;
                    }
                }

                // Finish a header from this burst before consuming its payload.
                // packet retains only an actually split header between calls.
                if (packet.Command == Command.CPAddress && position < length)
                {
                    packet.Address = data[position++];
                    packet.Command = Command.CPValue;
                    packet.Bytes = 4;
                    packet.Value = 0;
                }
                if (packet.Command == Command.VertexCount)
                {
                    if (packet.Bytes == 2 && length - position >= 2)
                    {
                        packet.Value = (uint)((data[position] << 8) | data[position + 1]);
                        position += 2;
                        packet.Bytes = 0;
                    }
                    else
                    {
                        int count = Math.Min((int)packet.Bytes, length - position);
                        for (int i = 0; i < count; i++)
                            packet.Value = (packet.Value << 8) | data[position++];
                        packet.Bytes -= (uint)count;
                        if (packet.Bytes != 0) break;
                    }
                    VertexCount = 0;
                    if (packet.Value == 0)
                    {
                        packet = default;
                        continue;
                    }
                    int slot = (int)(packet.Address & 7);
                    int result = vertexFormats[slot].Valid ? 0 : DecodeVertexFormat(slot, RAM.GX_CP_REGS);
                    if (result < 0)
                    {
                        Packet = packet;
                        consumed = position;
                        return result;
                    }
                    packet.Command = Command.VertexData;
                    packet.Words = packet.Value;
                    packet.Value = 0;
                    packet.Bytes = (uint)vertexFormats[slot].Bytes;
                    packet.Array = packet.Bytes;
                }

                if (packet.Command == Command.VertexData)
                {
                    int slot = (int)(packet.Address & 7);
                    int result = vertexFormats[slot].Valid ? 0 : DecodeVertexFormat(slot, RAM.GX_CP_REGS);
                    if (result < 0)
                    {
                        Packet = packet;
                        consumed = position;
                        return result;
                    }
                    int stride = vertexFormats[slot].Bytes;
                    // Decode full records directly from this FIFO/display-list
                    // burst; only a record split across bursts uses the partial
                    // GX_VERTEX_FIFO staging buffer. The guest byte ordering,
                    // sentinel, and draw/interrupt order are unchanged.
                    if (packet.Bytes == (uint)stride && length - position >= stride)
                    {
                        int records = Math.Min((int)packet.Words, (length - position) / stride);
                        result = LoadVertices(slot, data + position, records);
                        if (result < 0)
                        {
                            Packet = packet;
                            consumed = position;
                            return result;
                        }
                        position += records * stride;
                        packet.Words -= (uint)records;
                    }
                    else
                    {
                        int count = Math.Min((int)packet.Bytes, length - position);
                        int destination = stride - (int)packet.Bytes;
                        fixed (byte* fifo = RAM.GX_VERTEX_FIFO)
                            Buffer.MemoryCopy(data + position, fifo + destination, count, count);
                        position += count;
                        packet.Bytes -= (uint)count;
                        if (packet.Bytes != 0) break;
                        result = LoadVertex(slot);
                        if (result < 0)
                        {
                            Packet = packet;
                            consumed = position;
                            return result;
                        }
                        packet.Words--;
                    }
                    if (packet.Words != 0)
                    {
                        packet.Bytes = (uint)stride;
                        continue;
                    }
                    if (HWController.gx == null)
                    {
                        LastError = "GX primitive requires the Vulkan renderer.";
                        Packet = packet;
                        consumed = position;
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    // Adjacent complete packets share GX state and the same
                    // RAM view. Stop at a different command or a split packet.
                    int drawEnd = position;
                    uint firstDrawVertices = VertexCount;
                    uint primitive = packet.Address & 0xF8;
                    uint primitiveSize = primitive switch
                    {
                        0x80 or 0x88 => 4,
                        0x90 or 0x98 or 0xA0 => 3,
                        0xA8 => 2,
                        0xB8 => 1,
                        _ => 0
                    };
                    bool stripOrFan = primitive is 0x98 or 0xA0;
                    int mergedDraws = 0, strips = 0;
                    if (primitiveSize != 0 && VertexCount >= primitiveSize)
                    {
                        while (length - position >= 3 && data[position] == packet.Address &&
                            (stripOrFan || VertexCount % primitiveSize == 0))
                        {
                            int records = (data[position + 1] << 8) | data[position + 2];
                            if (records == 0 || (stripOrFan && records < 3) ||
                                records > RAM.GX_MAX_VERTICES - VertexCount ||
                                records * stride > length - position - 3) break;
                            uint firstVertex = VertexCount;
                            result = LoadVertices(slot, data + position + 3, records);
                            if (result < 0)
                            {
                                Packet = packet;
                                consumed = position;
                                return result;
                            }
                            position += 3 + records * stride;
                            uint captured = VertexCount - firstVertex;
                            if (stripOrFan)
                            {
                                // Restart at each original boundary after removing
                                // position sentinels. Short strips have no triangle.
                                if (captured < 3)
                                {
                                    VertexCount = firstVertex;
                                    continue;
                                }
                                if (strips == 0) StripLengths[strips++] = (ushort)firstDrawVertices;
                                StripLengths[strips++] = (ushort)captured;
                            }
                            if (captured >= primitiveSize) mergedDraws++;
                        }
                    }
                    long drawStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                    StripCount = strips;
                    result = HWController.gx.Draw(packet.Address, VertexCount);
                    StripCount = 0;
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
                        position = drawEnd;
                        VertexCount = firstDrawVertices;
                        LastError = HWController.gx.ErrorContext;
                        Packet = packet;
                        consumed = position;
                        return result;
                    }
                    VertexCount = 0;
                    packet = default;
                    continue;
                }

                if (packet.Bytes == 4 && length - position >= 4)
                {
                    // Decode the complete 32-bit FIFO payload as one native
                    // load. Partial packets still use the byte staging path.
                    uint value = *(uint*)(data + position);
                    packet.Value = BinaryPrimitives.ReverseEndianness(value);
                    position += 4;
                    packet.Bytes = 0;
                }
                else
                {
                    int count = Math.Min((int)packet.Bytes, length - position);
                    for (int i = 0; i < count; i++)
                        packet.Value = (packet.Value << 8) | data[position++];
                    packet.Bytes -= (uint)count;
                    if (packet.Bytes != 0) break;
                }

                switch (packet.Command)
                {
                    case Command.CPValue:
                    {
                        // CP register loads are latches, not change events. Rewriting an
                        // identical VCD/VAT/array value must not discard the decoded
                        // format or invalidate the GPU's immutable draw-state snapshot.
                        // Mask values before comparing: those are the actual CP latches.
                        uint address = packet.Address;
                        uint target = address;
                        uint value = packet.Value;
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
                        packet.Address = packet.Value & 0x03FFFFE0;
                        packet.Command = Command.ListSize;
                        packet.Bytes = 4;
                        packet.Value = 0;
                        continue;
                    case Command.ListSize:
                        // Flipper has a single display-list source. Calls inside
                        // a list consume their operands without nesting the bus.
                        if (displayList) break;
                        if ((ulong)packet.Address + (packet.Value & ~31u) > RAM.SIZE_MAIN_RAM)
                        {
                            LastError = "GX display list exceeds main RAM.";
                            Packet = packet;
                            consumed = position;
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        ListAddress = packet.Address;
                        ListRemaining = packet.Value & ~31u;
                        packet = default;
                        if (ListRemaining != 0)
                        {
                            Packet = packet;
                            consumed = position;
                            return 0;
                        }
                        continue;
                    case Command.XFHeader:
                        packet.Address = packet.Value & 0xFFFF;
                        packet.Words = ((packet.Value >> 16) & 15) + 1;
                        if (packet.Address + packet.Words > RAM.GX_XF_REGS.Length)
                        {
                            LastError = $"GX XF load exceeds its register backing: 0x{packet.Address:X4}, {packet.Words} words.";
                            Packet = packet;
                            consumed = position;
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        packet.Command = Command.XFData;
                        packet.Bytes = 4;
                        packet.Value = 0;
                        continue;
                    case Command.XFData:
                        if (RAM.GX_XF_REGS[packet.Address] != packet.Value) XFRevision++;
                        RAM.GX_XF_REGS[packet.Address++] = packet.Value;
                        if (--packet.Words != 0)
                        {
                            packet.Bytes = 4;
                            packet.Value = 0;
                            continue;
                        }
                        break;
                    case Command.IndexedXF:
                    {
                        uint target = packet.Value & 0xFFF;
                        uint count = ((packet.Value >> 12) & 15) + 1;
                        ulong address = (RAM.GX_CP_REGS[0xA0 + packet.Array] & 0x03FFFFFFu) +
                            (ulong)(packet.Value >> 16) * (RAM.GX_CP_REGS[0xB0 + packet.Array] & 255);
                        if (target + count > 0x1000 || address + count * 4 > RAM.SIZE_MAIN_RAM)
                        {
                            LastError = "GX indexed XF load exceeds its source or destination backing.";
                            Packet = packet;
                            consumed = position;
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        RAM.ResolveGpuWrites((uint)address, count * 4);
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Device((uint)address, count * 4, false);
                        if ((address & 3) == 0)
                        {
                            // Both arrays hold numeric guest words. Compare four
                            // at a time, retaining one revision per changed word.
                            int source = (int)(address >> 2);
                            uint i = 0;
                            ref uint input = ref RAM.MAIN_RAM[source];
                            ref uint output = ref RAM.GX_XF_REGS[target];
                            for (; i + 4 <= count; i += 4)
                            {
                                Vector128<uint> words = Vector128.LoadUnsafe(ref input, i);
                                Vector128<uint> old = Vector128.LoadUnsafe(ref output, i);
                                uint same = Vector128.Equals(old, words).ExtractMostSignificantBits();
                                XFRevision += (uint)BitOperations.PopCount(same ^ 15);
                                words.StoreUnsafe(ref output, i);
                            }
                            for (; i < count; i++)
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
                        bool refreshSource = packet.Value >> 24 == 0x52;
                        int result = PE.WriteBP(packet.Value);
                        if (result < 0)
                        {
                            LastError = PE.LastError;
                            Packet = packet;
                            consumed = position;
                            return result;
                        }
                        packet = default;
                        if (refreshSource)
                        {
                            Packet = packet;
                            consumed = position;
                            return 0;
                        }
                        continue;
                    }
                }
                packet = default;
            }
            Packet = packet;
            consumed = position;
            return 0;
        }
    }
}
