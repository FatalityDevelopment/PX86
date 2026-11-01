using PX86;
using System;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal class Rom0 : IFileDevice
    {
        private RomDir romDir;

        public string Prefix => "rom0";

        public Rom0()
        {
            romDir = new RomDir();
        }
        public void Refresh()
        {
            romDir.Refresh();
        }

        public void Reset()
        {
            // A game may redirect rom0: lookups to an IOPRP image. The next
            // boot must resolve rom0: from BIOS ROM0 again.
            romDir.SetSource(null);
        }

        public void UseIoprpImage(byte[] image)
        {
            romDir.SetSource(image);
        }

        public bool TryOpen(string path, out ReadOnlySpan<byte> data)
        {
            data = default;

            string name = NormalizeName(path);
            if (string.IsNullOrEmpty(name))
                return false;

            if (!romDir.TryGetEntry(name, out RomDirEntry entry))
                return false;

            int romSizeBytes = romDir.SourceLength;

            if (entry.Offset < 0 || entry.Size < 0 || entry.Offset + entry.Size > romSizeBytes)
                return false;

            data = romDir.GetBytes(entry.Offset, entry.Size);
            return true;
        }

        public bool TryGetEntry(string name, out RomDirEntry entry)
        {
            return romDir.TryGetEntry(NormalizeName(name), out entry);
        }

        private static string NormalizeName(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return string.Empty;

            string name = path.Trim();

            if (name.StartsWith("rom0:", StringComparison.OrdinalIgnoreCase))
                name = name.Substring(5);

            name = name.TrimStart('\\', '/', ':');

            int slash = name.IndexOfAny(new[] { '\\', '/' });
            if (slash >= 0)
                name = name.Substring(0, slash);

            return name.ToUpperInvariant();
        }
    }
}
