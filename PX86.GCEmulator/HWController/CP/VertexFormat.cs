using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        internal struct VertexAttribute
        {
            public int Mode, Format, Components, Bytes, Input, Output, Array, ArrayOffset;
            public float Scale;
            // Inclusive source bound, grown in 256-entry spans during capture.
            // Derived host metadata; attribute conversion remains on the GPU.
            public uint MaxIndex;
        }

        internal struct VertexFormat
        {
            public int Bytes, Count;
            // Host capture/upload stride, rounded to a GPU storage-buffer word.
            public int RecordBytes;
            // Derived from the decoded position attribute, not guest state.
            // A direct position has no sentinel; indexed positions use 0xFF
            // or 0xFFFF to suppress that single vertex.
            public int PositionIndexOffset, PositionIndexWidth;
            // Array-indexed attributes whose capture bound can still grow.
            // LoadVertices removes entries once their full range is covered.
            public int IndexedCount;
            public fixed byte Indexed[23];
            public bool Valid;
        }

        // Derived execution layouts, rebuilt only after the corresponding CP
        // register changes or a state restore. They contain no guest memory.
        internal static readonly VertexFormat[] vertexFormats = new VertexFormat[8];
        internal static readonly VertexAttribute[] vertexAttributes = new VertexAttribute[8 * 23];
        public static uint VertexCount;

        // Draw-local boundaries for adjacent triangle strips and fans.
        // Only complete primitives enter this list. No FIFO or save-state data.
        internal static readonly ushort[] StripLengths = new ushort[RAM.GX_MAX_VERTICES / 3];
        internal static int StripCount;

        // GPU draw-state descriptor: one header and up to 23 ten-word attributes.
        // Kept outside the emulated CP register storage.
        public static void WriteVertexLayout(int slot, uint* output, uint arrayMapRoot)
        {
            ref VertexFormat layout = ref vertexFormats[slot];
            output[0] = arrayMapRoot;
            output[1] = (uint)layout.Count;
            output[2] = RAM.GX_CP_REGS[0x30] & 63;
            output[3] = (uint)layout.RecordBytes;
            for (int i = 0; i < 8; i++)
                output[4 + i] = i < 4 ? RAM.GX_CP_REGS[0x30] >> (6 + i * 6) & 63 : RAM.GX_CP_REGS[0x40] >> ((i - 4) * 6) & 63;
            for (int i = 12; i < 16; i++) output[i] = 0;
            for (int i = 0; i < layout.Count; i++)
            {
                ref VertexAttribute op = ref vertexAttributes[slot * 23 + i];
                uint* dest = output + 16 + i * 10;
                dest[0] = (uint)op.Input;
                dest[1] = (uint)op.Format;
                dest[2] = (uint)op.Components;
                dest[3] = (uint)op.Output;
                float scale = op.Scale;
                dest[4] = *(uint*)&scale;
                dest[5] = (uint)op.Bytes;
                dest[6] = (uint)op.Mode;
                dest[7] = op.Array >= 0 ? RAM.GX_CP_REGS[0xA0 + op.Array] : 0;
                dest[8] = op.Array >= 0 ? RAM.GX_CP_REGS[0xB0 + op.Array] : 0;
                dest[9] = (uint)op.ArrayOffset;
            }
        }
        public static int DecodeVertexFormat(int slot, ReadOnlySpan<uint> registers)
        {
            ref VertexFormat layout = ref vertexFormats[slot];
            layout = default;
            uint low = registers[0x50], high = registers[0x60];
            uint a = registers[0x70 + slot], b = registers[0x80 + slot], c = registers[0x90 + slot];
            int first = slot * 23;
            for (int matrix = 0; matrix < 9; matrix++)
            {
                if ((low & (1u << matrix)) == 0) continue;
                vertexAttributes[first + layout.Count++] = new VertexAttribute
                {
                    Mode = 1, Format = 0, Components = 1, Bytes = 1, Input = layout.Bytes++,
                    Output = matrix == 0 ? 3 : 39 + matrix, Array = -1, Scale = 1
                };
            }
            for (int array = 0; array < 12; array++)
            {
                int mode = array < 4 ? (int)(low >> (9 + array * 2) & 3) : (int)(high >> ((array - 4) * 2) & 3);
                if (mode == 0) continue;
                int format, components, fraction, output;
                switch (array)
                {
                    case 0:
                        format = (int)(a >> 1 & 7); components = (int)(a & 1) + 2;
                        fraction = (int)(a >> 4 & 31); output = 0;
                        break;
                    case 1:
                        format = (int)(a >> 10 & 7); components = (a & 0x200) != 0 ? 9 : 3;
                        fraction = format switch { 0 => 7, 1 => 6, 2 => 15, 3 => 14, _ => 0 }; output = 4;
                        break;
                    case 2: case 3:
                        format = (int)(a >> (array == 2 ? 14 : 18) & 7);
                        if (format > 5)
                        {
                            LastError = $"Reserved GX vertex color format {format}.";
                            return Gekko.Gekko.HardwareUnavailable;
                        }
                        components = 4; fraction = 0; output = 16 + (array - 2) * 4;
                        format += 8;
                        break;
                    default:
                        uint texture = array switch
                        {
                            4 => a >> 21,
                            5 => b,
                            6 => b >> 9,
                            7 => b >> 18,
                            8 => (b >> 27 & 15) | ((c & 31) << 4),
                            9 => c >> 5,
                            10 => c >> 14,
                            _ => c >> 23
                        };
                        format = (int)(texture >> 1 & 7); components = (int)(texture & 1) + 1;
                        fraction = (int)(texture >> 4 & 31); output = 24 + (array - 4) * 2;
                        break;
                }
                int elementBytes = format switch { 0 or 1 => 1, 2 or 3 => 2, _ => 4 };
                int bytes = format switch
                {
                    8 or 11 => 2,
                    9 or 12 => 3,
                    10 or 13 => 4,
                    _ => components * elementBytes
                };
                if (array != 1 && format < 2 && (a & 0x40000000) == 0) fraction = 0;
                float scale = format < 4 ? MathF.ScaleB(1, -fraction) : 1;
                bool nbt = array == 1 && components == 9;
                bool index3 = nbt && mode != 1 && (a & 0x80000000) != 0;
                int inputBytes = mode == 1 ? bytes : mode - 1;
                int input = layout.Bytes;
                if (array == 0 && mode != 1)
                {
                    layout.PositionIndexOffset = input;
                    layout.PositionIndexWidth = inputBytes;
                }
                for (int vector = 0; vector < (nbt ? 3 : 1); vector++)
                {
                    vertexAttributes[first + layout.Count++] = new VertexAttribute
                    {
                        Mode = mode, Format = format, Components = nbt ? 3 : components,
                        Bytes = nbt ? elementBytes * 3 : bytes,
                        Input = input + (nbt ? (mode == 1 ? vector * 3 * elementBytes : index3 ? vector * inputBytes : 0) : 0),
                        Output = output + vector * 4, Array = array,
                        ArrayOffset = nbt && mode != 1 ? vector * 3 * elementBytes : 0,
                        Scale = scale
                    };
                }
                layout.Bytes += inputBytes * (index3 ? 3 : 1);
            }
            if (layout.Bytes > RAM.GX_VERTEX_RECORD_BYTES || layout.Bytes > RAM.GX_VERTEX_FIFO.Length)
            {
                LastError = "GX vertex FIFO payload exceeds input storage.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            if ((low & 0x600) == 0)
            {
                LastError = "GX draw has no position attribute.";
                return Gekko.Gekko.HardwareUnavailable;
            }
            // A restored partial draw already contains captured vertices.
            // Keep its full index range until the next layout decode; this
            // preserves old save states without re-reading captured records.
            if (VertexCount != 0)
                for (int i = 0; i < layout.Count; i++)
                    if (vertexAttributes[first + i].Mode > 1)
                        vertexAttributes[first + i].MaxIndex = vertexAttributes[first + i].Mode == 2 ? 255u : 65535u;
            for (int i = 0; i < layout.Count; i++)
                if (vertexAttributes[first + i].Mode > 1 &&
                    vertexAttributes[first + i].MaxIndex < (vertexAttributes[first + i].Mode == 2 ? 255u : 65535u))
                    layout.Indexed[layout.IndexedCount++] = (byte)i;
            // The shader addresses individual FIFO bytes. Retain the guest
            // stride so a complete burst copies directly into the capture.
            layout.RecordBytes = layout.Bytes;
            layout.Valid = true;
            return 0;
        }
    }
}
