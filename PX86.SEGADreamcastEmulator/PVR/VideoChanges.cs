using PX86.SEGADreamcastEmulator.HWController;
using System.Numerics;
using System.Runtime.InteropServices;
using PX86.SEGADreamcastEmulator.Memory;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // Texture memory and registers written since the renderer last took them. One bit per
    // 32-bit word, because only the written words may replace the GPU's copy (which also holds
    // the frames it rendered), in blocks of 64 words with one summary bit each. The data itself
    // is copied once, from the guest's memory to the GPU-visible block list.
    internal sealed unsafe class VideoChanges
    {
        public const int BlockWords = 64;
        public const int Blocks = PVR.GPUBytes / 4 / BlockWords;
        private const int RegisterBlock = RAM.SIZE_PVR_VRAM / 4 / BlockWords;
        // Palette RAM: registers 0x1000-0x1FFF, 64 entries to a block.
        private const int PaletteBlock = RegisterBlock + 0x1000 / 4 / BlockWords;

        private readonly ulong* dirty = (ulong*)NativeMemory.AllocZeroed(Blocks, 8);
        private readonly ulong* summary = (ulong*)NativeMemory.AllocZeroed(Blocks / 64 + 1, 8);

        // Order of changes: the stamp each 4 KB page of texture memory and each 16-entry
        // palette bank last changed at.
        public uint Now = 1;
        public readonly uint[] PageStamp = new uint[RAM.SIZE_PVR_VRAM >> 12];
        public readonly uint[] BankStamp = new uint[64];

        public void Mark(int word)
        {
            dirty[word >> 6] |= 1UL << word;
            summary[word >> 12] |= 1UL << (word >> 6);
        }

        // Whole words.
        public void MarkRange(int byteOffset, int bytes)
        {
            int end = byteOffset + bytes;
            for (int at = byteOffset; at < end;)
            {
                int block = at >> 8, count = Math.Min(end, (block + 1) << 8) - at;
                dirty[block] |= (count == 256 ? ulong.MaxValue : (1UL << (count >> 2)) - 1) << ((at >> 2) & 63);
                summary[block >> 6] |= 1UL << block;
                at += count;
            }
        }

        public void MarkAll() => MarkRange(0, Blocks * BlockWords * 4);

        // The GPU writes a frame to [first, end) of the 32-bit path.
        public void Rendered(uint first, uint end)
        {
            Now++;
            for (uint page = first >> 11; page <= (end - 1) >> 11; page++)
                PageStamp[page & (uint)(PageStamp.Length - 1)] = Now;
        }

        // Block list for the renderer: index and word mask at headers (4 words each), the
        // block's words at data. Returns the number of blocks and starts over.
        public int Take(uint* headers, uint* data, byte* vram, uint* registers)
        {
            Now++;
            int count = 0;
            for (int s = 0; s <= (Blocks - 1) >> 6; s++)
            {
                ulong group = summary[s];
                if (group == 0) continue;
                summary[s] = 0;
                while (group != 0)
                {
                    int block = (s << 6) + BitOperations.TrailingZeroCount(group);
                    group &= group - 1;
                    ulong mask = dirty[block];
                    dirty[block] = 0;
                    headers[0] = (uint)block;
                    headers[1] = (uint)mask;
                    headers[2] = (uint)(mask >> 32);
                    headers[3] = 0;
                    headers += 4;
                    uint* source = block < RegisterBlock ? (uint*)vram + block * BlockWords : registers + (block - RegisterBlock) * BlockWords;
                    Buffer.MemoryCopy(source, data, BlockWords * 4, BlockWords * 4);
                    data += BlockWords;
                    count++;
                    if (block < RegisterBlock) PageStamp[block >> 4] = Now;
                    else if (block >= PaletteBlock && block < PaletteBlock + 16)
                        for (int bank = 0; bank < 4; bank++)
                            if ((ushort)(mask >> (bank * 16)) != 0) BankStamp[(block - PaletteBlock) * 4 + bank] = Now;
                }
            }
            return count;
        }
    }
}
