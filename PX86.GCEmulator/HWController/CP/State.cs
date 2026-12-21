using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        public const int RuntimeOffset = 0x68 + 32 + 32 + 0x400 + 0x4160;
        public const int VertexStateOffset = RuntimeOffset + 40;
        public const int VertexDataOffset = VertexStateOffset + 4 + 129;
        public const int SavedStateSize = VertexDataOffset + RAM.GX_MAX_VERTICES * RAM.GX_VERTEX_STATE_BYTES;

        public static byte[] DumpState()
        {
            byte[] data = new byte[SavedStateSize];
            MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(0, 0x68 / 4)).CopyTo(data);
            RAM.GX_WRITE_GATHER.AsSpan(0, 32).CopyTo(data.AsSpan(0x68));
            RAM.GX_READ_FIFO.CopyTo(data, 0x88);
            MemoryMarshal.AsBytes(RAM.GX_CP_REGS.AsSpan()).CopyTo(data.AsSpan(0xA8));
            MemoryMarshal.AsBytes(RAM.GX_XF_REGS.AsSpan()).CopyTo(data.AsSpan(0x4A8));
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(RuntimeOffset), GatherCount);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(RuntimeOffset + 4), ReadPosition);
            MemoryMarshal.Write(data.AsSpan(RuntimeOffset + 8), in Packet);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(RuntimeOffset + 32), ListAddress);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(RuntimeOffset + 36), ListRemaining);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(VertexStateOffset), VertexCount);
            RAM.GX_VERTEX_FIFO.CopyTo(data, VertexStateOffset + 4);
            new Span<byte>(RAM.GX_VERTEX_RECORDS, RAM.SIZE_GX_VERTEX_RECORDS).CopyTo(data.AsSpan(VertexDataOffset));
            // The state format keeps its original 144-byte record slots. Only
            // live capture and GPU upload use the packed guest stride.
            int recordBytes = (int)Packet.Array;
            for (int vertex = 0; vertex < VertexCount; vertex++)
                new Span<byte>(RAM.GX_VERTEX_RECORDS + vertex * recordBytes, (int)Packet.Array).CopyTo(
                    data.AsSpan(VertexDataOffset + vertex * RAM.GX_VERTEX_RECORD_BYTES));
            return data;
        }

        public static void LoadState(byte[] data)
        {
            DisableFastBursts();
            if (data.Length != SavedStateSize)
                throw new InvalidDataException("Invalid CP state size.");
            ReadOnlySpan<uint> registers = MemoryMarshal.Cast<byte, uint>(data.AsSpan(0, 0x68));
            PacketState packet = MemoryMarshal.Read<PacketState>(data.AsSpan(RuntimeOffset + 8));
            if ((registers[STATUS_CONTROL] & ~0x001F003Fu) != 0 ||
                registers[CLEAR_PERF] > 7 || registers[2] > 255 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset)) > 31 ||
                BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset + 4)) > 32 ||
                packet.Command > Command.VertexData || packet.Bytes > (packet.Command == Command.VertexData ? 129 : 4) ||
                (packet.Command != Command.Opcode && packet.Bytes == 0) ||
                (packet.Command == Command.Opcode && (packet.Bytes | packet.Value | packet.Address | packet.Words | packet.Array) != 0) ||
                (packet.Command == Command.CPAddress && packet.Bytes != 1) ||
                (packet.Command == Command.CPValue && packet.Address > 255) ||
                (packet.Command == Command.XFData && (packet.Words == 0 || packet.Words > 16 ||
                    (ulong)packet.Address + packet.Words > (ulong)RAM.GX_XF_REGS.Length)) ||
                (packet.Command == Command.IndexedXF && (packet.Array < 12 || packet.Array > 15)))
                throw new InvalidDataException("Invalid CP FIFO or packet state.");
            uint vertices = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(VertexStateOffset));
            if (vertices > RAM.GX_MAX_VERTICES || (packet.Command != Command.VertexData && vertices != 0) ||
                (packet.Command == Command.VertexCount && (packet.Bytes > 2 || packet.Address < 0x80 || packet.Address > 0xBF)) ||
                (packet.Command == Command.VertexData && (packet.Address < 0x80 || packet.Address > 0xBF ||
                    packet.Words == 0 || packet.Words + (ulong)vertices > RAM.GX_MAX_VERTICES || packet.Value != 0)))
                throw new InvalidDataException("Invalid CP vertex packet state.");
            if (packet.Command == Command.VertexData)
            {
                int slot = (int)(packet.Address & 7);
                int decoded = DecodeVertexFormat(slot, MemoryMarshal.Cast<byte, uint>(data.AsSpan(0xA8, 0x400)));
                bool valid = decoded == 0 && packet.Bytes <= vertexFormats[slot].Bytes && packet.Array == vertexFormats[slot].Bytes;
                Array.Clear(vertexFormats);
                if (!valid) throw new InvalidDataException("Invalid CP vertex payload size.");
            }
            uint listAddress = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset + 32));
            uint listRemaining = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset + 36));
            if (((listAddress | listRemaining) & 31) != 0 || (ulong)listAddress + listRemaining > RAM.SIZE_MAIN_RAM ||
                (packet.Command == Command.ListSize && (packet.Address & ~0x03FFFFE0u) != 0))
                throw new InvalidDataException("Invalid CP display-list state.");
            for (int i = FIFO_BASE; i <= FIFO_BREAKPOINT; i++)
                if ((registers[i] & ~0x03FFFFE0u) != 0)
                    throw new InvalidDataException("Invalid CP FIFO register.");
            data.AsSpan(0, 0x68).CopyTo(MemoryMarshal.AsBytes(RAM.HW_REGS.AsSpan(0, 0x68 / 4)));
            data.AsSpan(0x68, 32).CopyTo(RAM.GX_WRITE_GATHER);
            data.AsSpan(0x88, 32).CopyTo(RAM.GX_READ_FIFO);
            data.AsSpan(0xA8, 0x400).CopyTo(MemoryMarshal.AsBytes(RAM.GX_CP_REGS.AsSpan()));
            data.AsSpan(0x4A8, 0x4160).CopyTo(MemoryMarshal.AsBytes(RAM.GX_XF_REGS.AsSpan()));
            GatherCount = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset));
            IssuedFifoBursts = RAM.HW_REGS[FIFO_DISTANCE] / 32;
            ConsumedFifoBursts = 0;
            ReadPosition = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(RuntimeOffset + 4));
            Packet = packet;
            ListAddress = listAddress;
            ListRemaining = listRemaining;
            VertexCount = vertices;
            data.AsSpan(VertexStateOffset + 4, 129).CopyTo(RAM.GX_VERTEX_FIFO);
            data.AsSpan(VertexDataOffset).CopyTo(new Span<byte>(RAM.GX_VERTEX_RECORDS, RAM.SIZE_GX_VERTEX_RECORDS));
            int recordBytes = (int)packet.Array;
            for (int vertex = 0; vertex < vertices; vertex++)
                data.AsSpan(VertexDataOffset + vertex * RAM.GX_VERTEX_RECORD_BYTES, (int)packet.Array).CopyTo(
                    new Span<byte>(RAM.GX_VERTEX_RECORDS + vertex * recordBytes, RAM.SIZE_GX_VERTEX_RECORDS - vertex * recordBytes));
            Array.Clear(vertexFormats);
            VertexArrayRevision++;
            XFRevision++;
            LastError = string.Empty;
            ReadStatus();
        }
    }
}
