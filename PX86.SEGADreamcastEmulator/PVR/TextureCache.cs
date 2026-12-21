using PX86.SEGADreamcastEmulator.HWController;
namespace PX86.SEGADreamcastEmulator.PVR
{
    // Textures the GPU holds decoded: untwiddled, VQ expanded, palette applied. A texture is
    // decoded when it is first used, and again in place when its memory or palette changed
    // since. The heap is one fixed GPU buffer handed out front to back; full, it starts over at
    // the next render, and until then further textures are read in their guest form.
    internal sealed class TextureCache
    {
        public const int HeapWords = 1 << 25;
        public const int DecodeWords = 4;           // tsp, tcw, heap word, 0
        private const int SlotBits = 13, Slots = 1 << SlotBits, MaxEntries = Slots * 3 / 4;

        private struct Entry
        {
            public ulong Key;                       // 0: free
            public uint Heap, Stamp, Checked;
            public ushort FirstPage, Pages;
            public byte FirstBank, Banks;
        }

        private static readonly int[] MipOffset16 = [0x6, 0x8, 0x10, 0x30, 0xB0, 0x2B0, 0xAB0, 0x2AB0, 0xAAB0, 0x2AAB0, 0xAAAB0];
        private static readonly int[] MipOffsetVQ = [0x0, 0x1, 0x2, 0x6, 0x16, 0x56, 0x156, 0x556, 0x1556, 0x5556, 0x15556];

        private readonly Entry[] entries = new Entry[Slots];
        private int used;
        private uint top = 16;
        private bool full;
        private ulong lastKey;
        private uint lastHeap;

        public void BeginRender()
        {
            lastKey = 0;
            if (!full) return;
            full = false;
            used = 0;
            top = 16;
            Array.Clear(entries);
        }

        // Heap word of the decoded texture, or 0 to read it in its guest form. New and changed
        // textures are added to the render's decode list.
        public uint Lookup(uint tsp, uint tcw, uint textControl, uint paletteControl, VideoChanges changes, uint[] decodes, ref int decodeCount)
        {
            uint format = (tcw >> 27) & 7;
            bool vq = (tcw & 0x40000000u) != 0, palette = format is 5 or 6;
            if (vq && (palette || format == 3)) return 0;
            bool twiddled = palette || vq || (tcw & 0x04000000u) == 0;
            bool strided = !twiddled && (tcw & 0x02000000u) != 0;
            ulong key = 1UL << 63 | tcw | (ulong)(tsp & 0x3F) << 32;
            if (strided) key |= (ulong)(textControl & 31) << 38;
            if (palette) key |= (ulong)(paletteControl & 3) << 43;
            if (key == lastKey) return lastHeap;
            lastKey = key;

            int slot = (int)((key * 0x9E3779B97F4A7C15UL) >> (64 - SlotBits));
            while (entries[slot].Key != key)
            {
                if (entries[slot].Key == 0)
                    return lastHeap = Add(slot, key, tsp, tcw, strided ? (int)(textControl & 31) * 32 : 0, vq, palette, strided, changes.Now, decodes, ref decodeCount);
                slot = (slot + 1) & (Slots - 1);
            }
            ref Entry e = ref entries[slot];
            if (e.Checked != changes.Now)
            {
                bool current = true;
                for (int n = 0; n < e.Pages && current; n++)
                    current = changes.PageStamp[(e.FirstPage + n) & (changes.PageStamp.Length - 1)] <= e.Stamp;
                for (int n = 0; n < e.Banks && current; n++)
                    current = changes.BankStamp[e.FirstBank + n] <= e.Stamp;
                if (!current)
                {
                    if ((decodeCount + 1) * DecodeWords > decodes.Length) return lastHeap = 0;
                    e.Stamp = changes.Now;
                    Decode(tsp, tcw, e.Heap, decodes, ref decodeCount);
                }
                e.Checked = changes.Now;
            }
            return lastHeap = e.Heap;
        }

        // Expanded colors and bump normals occupy a word each in the GPU heap.
        // Guest bump maps still use 16 bits per texel for addressing and invalidation.
        internal static bool FullWordTexel(uint format) => format is >= 3 and <= 6;

        private uint Add(int slot, ulong key, uint tsp, uint tcw, int stride, bool vq, bool palette, bool strided,
            uint now, uint[] decodes, ref int decodeCount)
        {
            uint format = (tcw >> 27) & 7;
            int logW = 3 + (int)((tsp >> 3) & 7), width = 1 << logW, height = 8 << (int)(tsp & 7);
            uint words = (uint)(width * height) >> (FullWordTexel(format) ? 0 : 1);
            if (full || used >= MaxEntries || top + words > HeapWords)
            {
                full = true;
                return 0;
            }
            if ((decodeCount + 1) * DecodeWords > decodes.Length) return 0;

            // The memory it is made of, as the shader's setupTexture and texel address it.
            bool mip = (tcw & 0x80000000u) != 0 && (palette || (tcw & 0x04000000u) == 0);
            int level = !mip ? 0 : (vq ? MipOffsetVQ : MipOffset16)[Math.Min(logW, 10)];
            uint first = (tcw & 0x1FFFFFu) << 3, end;
            if (vq) end = first + 2048 + (uint)(level + (width >> 1) * (height >> 1));
            else if (format == 5) end = first + (uint)((level >> 2) + width * height / 2);
            else if (format == 6) end = first + (uint)((level >> 1) + width * height);
            else end = first + (uint)(level + (strided ? stride * (height - 1) + width : width * height) * 2);
            uint selector = (tcw >> 21) & 0x3F;
            uint heap = top;
            entries[slot] = new Entry
            {
                Key = key, Heap = heap, Stamp = now, Checked = now,
                FirstPage = (ushort)(first >> 12), Pages = (ushort)(((end - 1) >> 12) - (first >> 12) + 1),
                FirstBank = (byte)(format == 6 ? selector & 0x30 : selector), Banks = (byte)(!palette ? 0 : format == 6 ? 16 : 1)
            };
            used++;
            top += (words + 15) & ~15u;
            Decode(tsp, tcw, heap, decodes, ref decodeCount);
            return heap;
        }

        private static void Decode(uint tsp, uint tcw, uint heap, uint[] decodes, ref int count)
        {
            int at = count++ * DecodeWords;
            decodes[at] = tsp;
            decodes[at + 1] = tcw;
            decodes[at + 2] = heap;
            decodes[at + 3] = 0;
        }
    }
}
