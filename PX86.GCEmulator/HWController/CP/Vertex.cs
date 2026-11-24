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
            int indexOffset = layout.PositionIndexOffset;
            int indexWidth = layout.PositionIndexWidth;
            fixed (byte* records = RAM.GX_VERTEX_RECORDS)
            {
                for (int i = 0; i < count; i++)
                {
                    byte* vertex = source + i * stride;
                    if (indexWidth == 1 && vertex[indexOffset] == 0xFF)
                        continue;
                    if (indexWidth == 2 && vertex[indexOffset] == 0xFF && vertex[indexOffset + 1] == 0xFF)
                        continue;
                    if (VertexCount >= RAM.GX_MAX_VERTICES)
                    {
                        LastError = "GX vertex count exceeds the FIFO record backing.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    byte* destination = records + (int)VertexCount * layout.RecordBytes;
                    Buffer.MemoryCopy(vertex, destination, layout.RecordBytes, stride);
                    VertexCount++;
                }
            }
            return 0;
        }

        public static int LoadVertex(int slot)
        {
            fixed (byte* fifo = RAM.GX_VERTEX_FIFO)
                return LoadVertices(slot, fifo, 1);
        }
    }
}
