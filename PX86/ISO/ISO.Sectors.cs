using System;
using System.IO;

namespace PX86
{
    public sealed partial class ISO
    {
        private static bool Probe(FileStream s, int physicalSize, int offset, long fileBase = 0)
        {
            long position = fileBase + 16L * physicalSize + offset;
            try
            {
                s.Position = position;
                Span<byte> bytes = stackalloc byte[7];
                s.ReadExactly(bytes);
                return bytes[0] == 1 && bytes[1] == 'C' && bytes[2] == 'D' && bytes[3] == '0' && bytes[4] == '0' && bytes[5] == '1' && bytes[6] == 1;
            }
            catch (IOException)
            {
                return false;
            }
        }

        public bool TryReadSector(uint lba, byte[] output)
        {
            lock (sync)
            {
                CheckDisposed();
                if (output == null || output.Length < SectorBytes)
                    throw new ArgumentException("Sector output requires 2048 bytes.", nameof(output));
                if (directory != null)
                    return lba < SectorCount && TryReadVirtualIsoSector(lba, output);
                if (chd != null)
                    return lba < SectorCount && chd.ReadSector((int)lba, output) == 0;
                long position = fileBase + (long)lba * physicalSectorBytes + userDataOffset;
                if (stream == null || (mediaLength != 0 && lba >= SectorCount))
                    return false;
                stream.Position = position;
                try
                {
                    stream.ReadExactly(output.AsSpan(0, SectorBytes));
                    return true;
                }
                catch (IOException)
                {
                    return false;
                }
            }
        }
    }
}
