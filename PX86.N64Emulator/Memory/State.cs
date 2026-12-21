using System.IO;
using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator.Memory
{
    public sealed unsafe partial class Bus
    {
        internal void WriteState(BinaryWriter writer, long rspCyclesPending)
        {
            writer.Write(rspCyclesPending);
            writer.Write(MemoryMarshal.AsBytes(RAM.RDRAM));
            writer.Write(new Span<byte>(RAM.SPDMEMPtr, (int)RAM.SPMemorySize));
            writer.Write(new Span<byte>(RAM.SPIMEMPtr, (int)RAM.SPMemorySize));
            writer.Write(mi.Mode);
            writer.Write(mi.Pending);
            writer.Write(mi.Mask);
            cartridge.WriteState(writer);
            pif.WriteState(writer);
            pi.WriteState(writer);
            si.WriteState(writer);
            ai.WriteState(writer);
            vi.WriteState(writer);
            ri.WriteState(writer);
            rdram.WriteState(writer);
            dpc.WriteState(writer);
            sp.WriteState(writer);
        }

        internal void ReadState(BinaryReader reader, int version, out long rspCyclesPending)
        {
            rspCyclesPending = reader.ReadInt64();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(RAM.RDRAM));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.SPDMEMPtr, (int)RAM.SPMemorySize));
            reader.BaseStream.ReadExactly(new Span<byte>(RAM.SPIMEMPtr, (int)RAM.SPMemorySize));
            mi.Mode = reader.ReadUInt32();
            mi.Pending = reader.ReadUInt32();
            mi.Mask = reader.ReadUInt32();
            cartridge.ReadState(reader, version);
            pif.ReadState(reader);
            pi.ReadState(reader, version);
            si.ReadState(reader, version);
            ai.ReadState(reader, version);
            vi.ReadState(reader, version);
            ri.ReadState(reader);
            rdram.ReadState(reader);
            dpc.ReadState(reader, version);
            sp.ReadState(reader, version);
        }
    }
}
