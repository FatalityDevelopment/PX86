namespace PX86
{
    public sealed class VideoWrites
    {
        public readonly uint[] Words;
        public readonly int[] Indices;
        private readonly bool[] dirty;
        public int Count { get; private set; }

        public VideoWrites(int bytes)
        {
            Words = new uint[bytes / 4];
            Indices = new int[Words.Length];
            dirty = new bool[Words.Length];
        }

        public void Write(int byteAddress, uint value, int width, bool bigEndian)
        {
            for (int b = 0; b < width; b++)
            {
                int address = byteAddress + b;
                int word = address >> 2;
                int shift = (address & 3) * 8;
                uint data = (value >> ((bigEndian ? width - 1 - b : b) * 8)) & 255;
                Words[word] = (Words[word] & ~(255u << shift)) | (data << shift);
                if (!dirty[word])
                {
                    dirty[word] = true;
                    Indices[Count++] = word;
                }
            }
        }

        // Whole aligned word (no per-byte merge).
        public void WriteWord(int word, uint value)
        {
            Words[word] = value;
            if (!dirty[word])
            {
                dirty[word] = true;
                Indices[Count++] = word;
            }
        }

        public void Clear()
        {
            for (int i = 0; i < Count; i++) dirty[Indices[i]] = false;
            Count = 0;
        }

        public void Reset()
        {
            Clear();
            Array.Clear(Words);
        }
    }
}
