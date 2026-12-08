using System.Runtime.InteropServices;
using PX86.PS1Emulator.Memory;

namespace PX86.PS1Emulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(gpuBlockSize);
            writer.Write(gpuBlocks);
            writer.Write(gpuBlockRemaining);
            writer.Write(gpuActive);
            writer.Write(MemoryMarshal.AsBytes(blockRemaining.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(remaining.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(address.AsSpan()));
            writer.Write(cdChopWords);
            writer.Write(cdWait);
            writer.Write(gpuPacketWords);
            writer.Write(gpuPacketNext);
            writer.Write(gpuPacketAddress);
        }

        internal bool LoadState(BinaryReader reader, int version)
        {
            gpuBlockSize = reader.ReadUInt32();
            gpuBlocks = reader.ReadUInt32();
            gpuBlockRemaining = reader.ReadUInt32();
            gpuActive = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(blockRemaining.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(remaining.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(address.AsSpan()));
            cdChopWords = version >= 4 ? reader.ReadUInt32() : 0;
            cdWait = version >= 4 ? reader.ReadUInt32() : 0;
            gpuPacketWords = gpuPacketNext = gpuPacketAddress = 0;
            if (version == 5)
            {
                // The old implementation only stopped at whole packet boundaries.
                // Skip obsolete diagnostics and consume its pending completion state.
                bool listActive = reader.ReadBoolean();
                reader.ReadUInt32(); // first
                reader.ReadUInt32(); // previous
                reader.ReadUInt32(); // nodes
                reader.ReadUInt64(); // payload
                reader.ReadUInt32(); // bus wait
                int pendingCompletion = reader.ReadInt32();
                if (pendingCompletion != -1 && pendingCompletion != 2 && pendingCompletion != 6) return false;
                if (listActive)
                {
                    long length = RAM.SIZE_RAM / 32; // previous uint[SIZE_RAM / 128]
                    if (reader.BaseStream.Length - reader.BaseStream.Position < length) return false;
                    reader.BaseStream.Position += length;
                }
                // Complete any old partial OTC using the saved internal cursor.
                // RAM and HW_REGS have already been restored by SaveState.Load.
                if (remaining[6] > 0x10000u) return false;
                if (pendingCompletion == 6)
                    Complete(6);
                else if (remaining[6] != 0)
                {
                    uint count = remaining[6], addr = address[6];
                    for (; count != 0; count--)
                    {
                        if (addr >= 0x800000u)
                        {
                            RAM.HW_REGS[0xF4 >> 2] |= 0x8000u;
                            break;
                        }
                        int word = (int)((addr & 0x1FFFFCu) >> 2);
                        uint next = (addr - 4u) & 0xFFFFFFu;
                        RAM.MainRAM[word] = count == 1 ? 0xFFFFFFu : next;
                        cpu.InvalidateICacheWrite(word);
                        addr = next;
                    }
                    Complete(6);
                }
                if (pendingCompletion == 2) Complete(2);
            }
            else if (version >= 6)
            {
                gpuPacketWords = reader.ReadUInt32();
                gpuPacketNext = reader.ReadUInt32();
                gpuPacketAddress = reader.ReadUInt32();
                if (gpuPacketWords > 255 || gpuPacketNext > 0xFFFFFFu || gpuPacketAddress > 0xFFFFFFu || (gpuPacketAddress & 3u) != 0)
                    return false;
            }
            return true;
        }
    }
}
