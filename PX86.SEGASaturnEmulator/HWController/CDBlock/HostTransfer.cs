using PX86.SEGASaturnEmulator.Memory;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class CDBlock
    {
        private void PutLayout(out int offset, out int length)
        {
            switch (putLength)
            {
                case 1: offset = 16; length = 2336; break;
                case 2: offset = 12; length = 2340; break;
                case 3: offset = 0; length = 2352; break;
                default: offset = 24; length = 2048; break;
            }
        }
        private void FinishPutBlock(int block)
        {
            int address = block * SectorBytes;
            int m = RAM.CD_BUFFER[address + 12], s = RAM.CD_BUFFER[address + 13], f = RAM.CD_BUFFER[address + 14];
            fad[block] = putLength >= 2 ? ((m >> 4) * 10 + (m & 15)) * 4500 + ((s >> 4) * 10 + (s & 15)) * 75 + (f >> 4) * 10 + (f & 15) : 0;
            partitions[transferPartition, counts[transferPartition]++] = block;
            lastPartition = transferPartition;
        }
        private void AbortPut()
        {
            if (!transferPut) return;
            for (int i = transferBlock; i < transferCount; i++)
            {
                occupied[transferBlocks[i]] = false; free++;
            }
            if (free > 0) hirq &= unchecked((ushort)~BFUL);
            transferPut = false;
        }
        private static byte Bcd(int n) => (byte)((n / 10 << 4) | n % 10);
        private bool BuildSubcode()
        {
            foreach (var track in disc.Tracks)
            {
                if (position - 150 < track.FileStart || position - 150 >= track.End) continue;
                int relative = position - 150 - track.Start;
                int absolute = position;
                metadata[0] = (byte)(track.Audio ? 0x01 : 0x41);
                metadata[1] = Bcd(track.Number); metadata[2] = (byte)(relative < 0 ? 0 : 1);
                relative = Math.Abs(relative);
                metadata[3] = Bcd(relative / 4500); metadata[4] = Bcd(relative / 75 % 60); metadata[5] = Bcd(relative % 75);
                metadata[6] = 0;
                metadata[7] = Bcd(absolute / 4500); metadata[8] = Bcd(absolute / 75 % 60); metadata[9] = Bcd(absolute % 75);
                return true;
            }
            return false;
        }
    }
}
