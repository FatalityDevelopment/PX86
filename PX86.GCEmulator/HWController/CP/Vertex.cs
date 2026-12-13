using System.Runtime.CompilerServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        // CP captures raw FIFO records and handles only the position-index
        // sentinel. Attribute conversion and indexed RAM access remain on GPU.
        // A burst may contain several complete records; copy them directly
        // without staging each one into GX_VERTEX_FIFO or re-decoding layout.
        public static int LoadVertices(int slot, byte* source, int count)
        {
            ref VertexFormat layout = ref vertexFormats[slot];
            int stride = layout.Bytes;
            int recordBytes = layout.RecordBytes;
            int indexOffset = layout.PositionIndexOffset;
            int indexWidth = layout.PositionIndexWidth;
            int indexed = layout.IndexedCount;
            uint vertices = VertexCount;
            bool extended = false;
            ref VertexAttribute attributes = ref vertexAttributes[slot * 23];
            fixed (byte* records = RAM.GX_VERTEX_RECORDS)
            {
                byte* destination = records + (int)vertices * recordBytes;
                // Records exactly the guest stride and no skipped (sentinel)
                // record: the burst's records are contiguous in both backings,
                // so they move with one copy (the index scan stays per record).
                // A sentinel falls back to the per-record path; the scan's
                // MaxIndex growth is idempotent there.
                bool batch = recordBytes == stride && vertices + (uint)count <= RAM.GX_MAX_VERTICES;
                byte* record = source;
                for (int i = 0; batch && i < count; i++, record += stride)
                {
                    if (indexWidth == 1 ? record[indexOffset] == 0xFF :
                        indexWidth == 2 && *(ushort*)(record + indexOffset) == 0xFFFF)
                    {
                        batch = false;
                        break;
                    }
                    for (int k = 0; k < indexed; k++)
                    {
                        ref VertexAttribute op = ref Unsafe.Add(ref attributes, layout.Indexed[k]);
                        uint index = op.Mode == 2 ? record[op.Input] :
                            ((uint)record[op.Input] << 8) | record[op.Input + 1];
                        if (index > op.MaxIndex)
                        {
                            op.MaxIndex = index | 255u;
                            extended = true;
                            // Once the whole encoded range is covered, no
                            // later record can extend this attribute again.
                            if (op.MaxIndex == (op.Mode == 2 ? 255u : 65535u))
                            {
                                layout.Indexed[k--] = layout.Indexed[--indexed];
                                layout.IndexedCount = indexed;
                            }
                        }
                    }
                }
                if (batch)
                {
                    Unsafe.CopyBlockUnaligned(destination, source, (uint)(count * stride));
                    VertexCount = vertices + (uint)count;
                    if (extended) VertexArrayRevision++;
                    return 0;
                }
                for (int i = 0; i < count; i++, source += stride)
                {
                    if (indexWidth == 1 && source[indexOffset] == 0xFF)
                        continue;
                    if (indexWidth == 2 && *(ushort*)(source + indexOffset) == 0xFFFF)
                        continue;
                    if (vertices >= RAM.GX_MAX_VERTICES)
                    {
                        VertexCount = vertices;
                        LastError = "GX vertex count exceeds the FIFO record backing.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    // Capture source-array bounds in this same FIFO pass.
                    // The decoded attribute already owns its index location
                    // and width; attribute conversion remains on the GPU.
                    // Grow coverage in 256-entry spans so adjacent indices do
                    // not invalidate the retained draw state one vertex at a time.
                    // Only array-indexed attributes are visited (decoded list).
                    for (int k = 0; k < indexed; k++)
                    {
                        ref VertexAttribute op = ref Unsafe.Add(ref attributes, layout.Indexed[k]);
                        uint index = op.Mode == 2 ? source[op.Input] :
                            ((uint)source[op.Input] << 8) | source[op.Input + 1];
                        if (index > op.MaxIndex)
                        {
                            op.MaxIndex = index | 255u;
                            extended = true;
                            if (op.MaxIndex == (op.Mode == 2 ? 255u : 65535u))
                            {
                                layout.Indexed[k--] = layout.Indexed[--indexed];
                                layout.IndexedCount = indexed;
                            }
                        }
                    }
                    // Layout decoding bounds stride by recordBytes. Source and
                    // capture are separate backings; copy only the guest bytes.
                    Unsafe.CopyBlockUnaligned(destination, source, (uint)stride);
                    destination += recordBytes;
                    vertices++;
                }
            }
            VertexCount = vertices;
            if (extended) VertexArrayRevision++;
            return 0;
        }

        public static int LoadVertex(int slot)
        {
            fixed (byte* fifo = RAM.GX_VERTEX_FIFO)
                return LoadVertices(slot, fifo, 1);
        }
    }
}
